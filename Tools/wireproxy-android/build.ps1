#Requires -Version 7
<#
.SYNOPSIS
  Builds windtf/wireproxy v1.1.3 for Android (GOOS=android) with Landlock disabled.

.DESCRIPTION
  Produces libwireproxy.so per ABI under the WireProxy cache root used by
  Directory.WireProxy.targets. Requires go on PATH.
#>
param(
    # Named-only so stray ABI tokens never bind as Version (pwsh -File arg splitting).
    [Parameter(Mandatory = $false)]
    [string]$Version = "1.1.3",

    [Parameter(Mandatory = $false)]
    [string]$CacheRoot = "",

    [Parameter(Mandatory = $false)]
    [string[]]$Abis = @("armeabi-v7a", "arm64-v8a", "x86_64"),

    [switch]$Force
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$patchPath = Join-Path $scriptDir "0001-drop-sandbox.patch"

if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
    throw "Go is required to build Android wireproxy. Install from https://go.dev/dl/ and ensure 'go' is on PATH."
}

# windtf/wireproxy v1.1.3 go.mod needs this toolchain; pin so CI/local hashes match.
if ([string]::IsNullOrWhiteSpace($env:GOTOOLCHAIN)) {
    $env:GOTOOLCHAIN = "go1.26.0"
}

if (-not (Test-Path -LiteralPath $patchPath)) {
    throw "Missing patch file: $patchPath"
}

if ([string]::IsNullOrWhiteSpace($CacheRoot)) {
    $CacheRoot = Join-Path ([System.IO.Path]::GetTempPath()) "vardyparty-wireproxy-v$Version"
}

$srcRoot = Join-Path $CacheRoot "_src-android"
$repoDir = Join-Path $srcRoot "wireproxy-$Version"
$tag = "v$Version"

New-Item -ItemType Directory -Force -Path $CacheRoot, $srcRoot | Out-Null

function Ensure-Source {
    if ((Test-Path -LiteralPath (Join-Path $repoDir "cmd\wireproxy\main.go")) -and -not $Force) {
        return
    }

    if (Test-Path -LiteralPath $repoDir) {
        Remove-Item -LiteralPath $repoDir -Recurse -Force
    }

    $archiveUrl = "https://github.com/windtf/wireproxy/archive/refs/tags/$tag.tar.gz"
    $archivePath = Join-Path $srcRoot "wireproxy-$Version-src.tar.gz"
    Write-Host "[wireproxy-android] Downloading $archiveUrl"
    Invoke-WebRequest -Uri $archiveUrl -OutFile $archivePath -UseBasicParsing

    $extractDir = Join-Path $srcRoot "_extract-$Version"
    if (Test-Path -LiteralPath $extractDir) {
        Remove-Item -LiteralPath $extractDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $extractDir | Out-Null
    tar -xzf $archivePath -C $extractDir
    $extracted = Get-ChildItem -LiteralPath $extractDir -Directory | Select-Object -First 1
    if (-not $extracted) {
        throw "Failed to extract wireproxy source from $archivePath"
    }

    Move-Item -LiteralPath $extracted.FullName -Destination $repoDir
    Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "[wireproxy-android] Applying drop-sandbox patch"
    Apply-DropSandboxPatch -RepoDir $repoDir
}

function Apply-DropSandboxPatch([string]$RepoDir) {
    $mainPath = Join-Path $RepoDir "cmd\wireproxy\main.go"
    if (-not (Test-Path -LiteralPath $mainPath)) {
        throw "Missing $mainPath"
    }

    $text = [System.IO.File]::ReadAllText($mainPath)
    if ($text -match 'runtime\.GOOS == "android"') {
        Write-Host "[wireproxy-android] Patch already applied"
        return
    }

    if ($text -notmatch '(?m)^\t"os/signal"\r?\n\t"strconv"') {
        throw "Unexpected import block in $mainPath; cannot insert runtime import"
    }

    $text = [regex]::Replace(
        $text,
        '(?m)^(\t"os/signal"\r?\n)(\t"strconv")',
        { param($m) $m.Groups[1].Value + "`t`"runtime`"`n" + $m.Groups[2].Value },
        1)

    $androidGuard = @"
	// Do not use sandbox-related operations on Android (seccomp SIGSYS).
	if runtime.GOOS == "android" {
		return
	}

"@

    if ($text -notmatch '(?m)^func lock\(stage string, roFilles \.\.\.string\) \{\r?\n') {
        throw "Could not find lock() in $mainPath"
    }

    $text = [regex]::Replace(
        $text,
        '(?m)^(func lock\(stage string, roFilles \.\.\.string\) \{\r?\n)',
        { param($m) $m.Groups[1].Value + $androidGuard },
        1)

    if ($text -notmatch '(?m)^func lockNetwork\(sections \[\]wireproxy\.RoutineSpawner, infoAddr \*string\) \{\r?\n') {
        throw "Could not find lockNetwork() in $mainPath"
    }

    $text = [regex]::Replace(
        $text,
        '(?m)^(func lockNetwork\(sections \[\]wireproxy\.RoutineSpawner, infoAddr \*string\) \{\r?\n)',
        { param($m) $m.Groups[1].Value + $androidGuard },
        1)

    if ($text -notmatch 'runtime\.GOOS == "android"') {
        throw "Failed to apply Android sandbox skip to $mainPath"
    }

    # Keep LF to match upstream Go sources.
    $utf8NoBom = New-Object System.Text.UTF8Encoding $false
    [System.IO.File]::WriteAllText($mainPath, ($text -replace "`r`n", "`n"), $utf8NoBom)
    Write-Host "[wireproxy-android] Patched $mainPath"
}

function Get-GoArch([string]$Abi) {
    switch ($Abi) {
        # android/arm and android/amd64 need the NDK linker; arm64 is pure Go.
        # NeedsAndroid32TimePatch: Go 1.26 tries futex_time64 first on 32-bit; Android
        # app seccomp KILLs that (exit 159) instead of ENOSYS (golang/go#83366).
        "armeabi-v7a" { return @{ GOARCH = "arm"; GOARM = "7"; NeedsCgo = $true; NeedsAndroid32TimePatch = $true; ClangTriple = "armv7a-linux-androideabi28" } }
        "arm64-v8a" { return @{ GOARCH = "arm64"; GOARM = $null; NeedsCgo = $false; NeedsAndroid32TimePatch = $false; ClangTriple = $null } }
        "x86_64" { return @{ GOARCH = "amd64"; GOARM = $null; NeedsCgo = $true; NeedsAndroid32TimePatch = $false; ClangTriple = "x86_64-linux-android28" } }
        "x86" { return @{ GOARCH = "386"; GOARM = $null; NeedsCgo = $true; NeedsAndroid32TimePatch = $true; ClangTriple = "i686-linux-android28" } }
        default { throw "Unsupported Android ABI: $Abi" }
    }
}

function Ensure-Android32PatchedGoRoot([string]$CacheRoot) {
    $srcToolchain = Join-Path $env:USERPROFILE "go\pkg\mod\golang.org\toolchain@v0.0.1-go1.26.0.windows-amd64"
    if (-not (Test-Path -LiteralPath (Join-Path $srcToolchain "bin\go.exe"))) {
        # Trigger download via the default go, then re-check.
        & go env GOROOT | Out-Null
        $env:GOTOOLCHAIN = "go1.26.0"
        & go version | Out-Null
    }
    if (-not (Test-Path -LiteralPath (Join-Path $srcToolchain "bin\go.exe"))) {
        throw "Go 1.26.0 toolchain not found at $srcToolchain (needed to patch 32-bit Android futex)."
    }

    $patched = Join-Path $CacheRoot "go1.26.0-android32"
    $osFile = Join-Path $patched "src\runtime\os_linux32.go"
    if (-not (Test-Path -LiteralPath (Join-Path $patched "bin\go.exe"))) {
        Write-Host "[wireproxy-android] Cloning Go 1.26 toolchain for Android-32 time32 patch"
        if (Test-Path -LiteralPath $patched) {
            Remove-Item -LiteralPath $patched -Recurse -Force
        }
        Copy-Item -LiteralPath $srcToolchain -Destination $patched -Recurse
        Get-ChildItem -LiteralPath $patched -Recurse -File | ForEach-Object { $_.IsReadOnly = $false }
    }

    $text = [System.IO.File]::ReadAllText($osFile) -replace "`r`n", "`n"
    if ($text -notmatch 'Android app seccomp') {
        $oldFutex = "//go:nosplit`nfunc futex(addr unsafe.Pointer, op int32, val uint32, ts *timespec, addr2 unsafe.Pointer, val3 uint32) int32 {`n`tif !isFutexTime32bitOnly.Load() {"
        $newFutex = "//go:nosplit`nfunc futex(addr unsafe.Pointer, op int32, val uint32, ts *timespec, addr2 unsafe.Pointer, val3 uint32) int32 {`n`t// Android app seccomp (API <= 10) KILLs futex_time64 instead of ENOSYS.`n`t// See golang/go#83366 / Vardy Party Android TV.`n`tif GOOS == `"android`" {`n`t`tisFutexTime32bitOnly.Store(true)`n`t}`n`tif !isFutexTime32bitOnly.Load() {"
        $oldTimer = "//go:nosplit`nfunc timer_settime(timerid int32, flags int32, new, old *itimerspec) int32 {`n`tif !isSetTime32bitOnly.Load() {"
        $newTimer = "//go:nosplit`nfunc timer_settime(timerid int32, flags int32, new, old *itimerspec) int32 {`n`tif GOOS == `"android`" {`n`t`tisSetTime32bitOnly.Store(true)`n`t}`n`tif !isSetTime32bitOnly.Load() {"
        if (-not $text.Contains($oldFutex) -or -not $text.Contains($oldTimer)) {
            throw "Could not patch $osFile for Android-32 time32 (Go toolchain layout changed?)."
        }
        $text = $text.Replace($oldFutex, $newFutex).Replace($oldTimer, $newTimer)
        Get-Item -LiteralPath $osFile | ForEach-Object { $_.IsReadOnly = $false }
        $utf8NoBom = New-Object System.Text.UTF8Encoding $false
        [System.IO.File]::WriteAllText($osFile, $text, $utf8NoBom)
        Write-Host "[wireproxy-android] Patched runtime futex/timer for Android-32 seccomp"
    }

    return $patched
}

function Resolve-AndroidNdk {
    $candidates = @()
    foreach ($root in @($env:ANDROID_NDK_HOME, $env:ANDROID_NDK_ROOT)) {
        if (-not [string]::IsNullOrWhiteSpace($root)) {
            $candidates += $root
        }
    }

    $sdk = $env:ANDROID_HOME
    if ([string]::IsNullOrWhiteSpace($sdk)) {
        $sdk = $env:ANDROID_SDK_ROOT
    }
    if ([string]::IsNullOrWhiteSpace($sdk)) {
        $sdk = Join-Path $env:LOCALAPPDATA "Android\Sdk"
    }

    $ndkSideBySide = Join-Path $sdk "ndk"
    if (Test-Path -LiteralPath $ndkSideBySide) {
        $candidates += Get-ChildItem -LiteralPath $ndkSideBySide -Directory |
            Sort-Object Name -Descending |
            ForEach-Object { $_.FullName }
    }

    $prebuiltHosts = @("windows-x86_64", "linux-x86_64", "darwin-x86_64", "darwin-arm64")
    foreach ($c in $candidates) {
        foreach ($hostName in $prebuiltHosts) {
            $clangDir = Join-Path $c "toolchains/llvm/prebuilt/$hostName/bin"
            $clang = Join-Path $clangDir "clang"
            $clangExe = Join-Path $clangDir "clang.exe"
            if ((Test-Path -LiteralPath $clang) -or (Test-Path -LiteralPath $clangExe)) {
                return $c
            }
        }
    }

    return $null
}

Ensure-Source

$ndkHome = Resolve-AndroidNdk
if ($ndkHome) {
    Write-Host "[wireproxy-android] Using NDK at $ndkHome"
}

$built = @()
foreach ($abi in $Abis) {
    $arch = Get-GoArch $abi
    $outDir = Join-Path $CacheRoot "android-$abi"
    $outFile = Join-Path $outDir "libwireproxy.so"
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null

    if ((Test-Path -LiteralPath $outFile) -and -not $Force) {
        $hash = (Get-FileHash -LiteralPath $outFile -Algorithm SHA256).Hash
        Write-Host "[wireproxy-android] Cached $abi -> $outFile ($hash)"
        $built += [pscustomobject]@{ Abi = $abi; Path = $outFile; Sha256 = $hash }
        continue
    }

    $env:GOOS = "android"
    $env:GOARCH = $arch.GOARCH
    if ($arch.GOARM) {
        $env:GOARM = $arch.GOARM
    }
    else {
        Remove-Item Env:GOARM -ErrorAction SilentlyContinue
    }

    $cgo = [bool]$arch.NeedsCgo
    if ($cgo) {
        if (-not $ndkHome) {
            throw "ABI $abi requires the Android NDK (cgo). Set ANDROID_NDK_HOME or install an NDK under %LOCALAPPDATA%\Android\Sdk\ndk."
        }

        $prebuiltHosts = @("windows-x86_64", "linux-x86_64", "darwin-x86_64", "darwin-arm64")
        $clangDir = $null
        foreach ($hostName in $prebuiltHosts) {
            $candidate = Join-Path $ndkHome "toolchains/llvm/prebuilt/$hostName/bin"
            if ((Test-Path -LiteralPath (Join-Path $candidate "clang")) -or
                (Test-Path -LiteralPath (Join-Path $candidate "clang.exe"))) {
                $clangDir = $candidate
                break
            }
        }
        if (-not $clangDir) {
            throw "NDK clang bin directory not found under $ndkHome"
        }

        $cc = Join-Path $clangDir "$($arch.ClangTriple)-clang.cmd"
        if (-not (Test-Path -LiteralPath $cc)) {
            $cc = Join-Path $clangDir "$($arch.ClangTriple)-clang"
        }
        if (-not (Test-Path -LiteralPath $cc)) {
            throw "NDK clang not found for $($arch.ClangTriple) under $clangDir"
        }

        $env:CGO_ENABLED = "1"
        $env:CC = $cc
        if ($cc.EndsWith(".cmd")) {
            $env:CXX = $cc -replace '-clang\.cmd$', '-clang++.cmd'
        }
        else {
            $env:CXX = $cc -replace '-clang$', '-clang++'
        }
    }
    else {
        $env:CGO_ENABLED = "0"
        Remove-Item Env:CC -ErrorAction SilentlyContinue
        Remove-Item Env:CXX -ErrorAction SilentlyContinue
    }

    $goExe = "go"
    $previousGoroot = $env:GOROOT
    $previousGotoolchain = $env:GOTOOLCHAIN
    if ([bool]$arch.NeedsAndroid32TimePatch) {
        $patchedRoot = Ensure-Android32PatchedGoRoot -CacheRoot $CacheRoot
        $env:GOROOT = $patchedRoot
        $env:GOTOOLCHAIN = "local"
        $goExe = Join-Path $patchedRoot "bin\go.exe"
        Write-Host "[wireproxy-android] Using patched GOROOT for Android-32: $patchedRoot"
    }

    Write-Host "[wireproxy-android] Building $abi (GOOS=android GOARCH=$($arch.GOARCH) CGO=$($env:CGO_ENABLED))"
    Push-Location $repoDir
    try {
        & $goExe build -trimpath -ldflags "-s -w" -o $outFile ./cmd/wireproxy
        if ($LASTEXITCODE -ne 0) {
            throw "go build failed for $abi (exit $LASTEXITCODE)"
        }
    }
    finally {
        Pop-Location
        Remove-Item Env:GOOS -ErrorAction SilentlyContinue
        Remove-Item Env:GOARCH -ErrorAction SilentlyContinue
        Remove-Item Env:CGO_ENABLED -ErrorAction SilentlyContinue
        Remove-Item Env:GOARM -ErrorAction SilentlyContinue
        Remove-Item Env:CC -ErrorAction SilentlyContinue
        Remove-Item Env:CXX -ErrorAction SilentlyContinue
        if ($null -eq $previousGoroot) { Remove-Item Env:GOROOT -ErrorAction SilentlyContinue } else { $env:GOROOT = $previousGoroot }
        if ($null -eq $previousGotoolchain) { Remove-Item Env:GOTOOLCHAIN -ErrorAction SilentlyContinue } else { $env:GOTOOLCHAIN = $previousGotoolchain }
    }

    if (-not (Test-Path -LiteralPath $outFile)) {
        throw "Expected output missing: $outFile"
    }

    $hash = (Get-FileHash -LiteralPath $outFile -Algorithm SHA256).Hash
    Write-Host "[wireproxy-android] Built $abi -> $outFile ($hash)"
    $built += [pscustomobject]@{ Abi = $abi; Path = $outFile; Sha256 = $hash }
}

Write-Host "[wireproxy-android] Done."
$built | Format-Table -AutoSize
return $built
