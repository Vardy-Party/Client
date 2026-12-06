#Requires -Version 7
<#
.SYNOPSIS
  Builds windtf/wireproxy for Android (GOOS=android) with the Landlock sandbox
  disabled, reproducibly on Windows, Linux and macOS hosts.

.DESCRIPTION
  Produces libwireproxy.so per ABI under the WireProxy cache root used by
  Directory.WireProxy.targets, which checks each one against a pinned SHA-256.
  The output is the same on every build host: -trimpath, -buildvcs=false,
  an empty Go build id and -fno-ident for cgo C objects (the NDK clang on
  Windows and Linux otherwise stamp different .comment strings).

  Patches are the committed files next to this script, applied with git apply:
    0001-drop-sandbox.patch     wireproxy cmd/wireproxy/main.go (every ABI)
    0002-android32-time32.patch Go runtime, applied to a private GOROOT clone
                                for 32-bit ABIs (armeabi-v7a, x86)

  Requires go and git on PATH, and the Android NDK (r27c) for cgo ABIs
  (armeabi-v7a, x86_64): ANDROID_NDK_HOME / ANDROID_NDK_ROOT, or ndk/<version>
  under ANDROID_HOME / ANDROID_SDK_ROOT / the default SDK folder for the OS.
#>
param(
    # Named-only so stray ABI tokens never bind as Version (pwsh -File arg splitting).
    [Parameter(Mandatory = $false)]
    [string]$Version = "1.1.3",

    # SHA-256 of the GitHub source archive for the v$Version tag.
    [Parameter(Mandatory = $false)]
    [string]$SourceSha256 = "B62E925D9EFE402A14C6501DFA56137C49ECE6A5BE264095295D2565D747B1C7",

    [Parameter(Mandatory = $false)]
    [string]$CacheRoot = "",

    [Parameter(Mandatory = $false)]
    [string[]]$Abis = @("armeabi-v7a", "arm64-v8a", "x86_64"),

    [switch]$Force
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$sandboxPatch = Join-Path $scriptDir "0001-drop-sandbox.patch"
$time32Patch = Join-Path $scriptDir "0002-android32-time32.patch"

# windtf/wireproxy v1.1.3 go.mod needs this toolchain; pin so every host builds the same bytes.
$GoToolchain = "go1.26.0"
$GoExeName = if ($IsWindows) { "go.exe" } else { "go" }

foreach ($tool in @("go", "git", "tar")) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        throw "'$tool' is required to build Android wireproxy and was not found on PATH."
    }
}

foreach ($patch in @($sandboxPatch, $time32Patch)) {
    if (-not (Test-Path -LiteralPath $patch)) {
        throw "Missing patch file: $patch"
    }
}

if ([string]::IsNullOrWhiteSpace($CacheRoot)) {
    $CacheRoot = Join-Path ([System.IO.Path]::GetTempPath()) "vardyparty-wireproxy-v$Version"
}

$srcRoot = Join-Path $CacheRoot "_src-android"
$repoDir = Join-Path $srcRoot "wireproxy-$Version"
$tag = "v$Version"

New-Item -ItemType Directory -Force -Path $CacheRoot, $srcRoot | Out-Null

function Get-TextSha256([string]$Text) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
    return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))
}

function Read-Lf([string]$Path) {
    return ([System.IO.File]::ReadAllText($Path)) -replace "`r`n", "`n"
}

# Any change to this script, a patch, the tag or the source pin invalidates
# cached trees and .so files (a stale cache would otherwise fail the pin check).
$recipe = Get-TextSha256 ((Read-Lf $MyInvocation.MyCommand.Path) + (Read-Lf $sandboxPatch) + (Read-Lf $time32Patch) + $Version + $SourceSha256.ToUpperInvariant())

function Test-Stamp([string]$StampPath) {
    return (Test-Path -LiteralPath $StampPath) -and ((Get-Content -LiteralPath $StampPath -Raw).Trim() -eq $recipe)
}

function Write-Stamp([string]$StampPath) {
    Set-Content -LiteralPath $StampPath -Value $recipe -NoNewline
}

# git apply with LF patch text (a CRLF checkout must not break the hunks), and
# no git repository discovery above the target (paths stay relative to it).
function Invoke-GitApply([string]$TargetDir, [string]$PatchPath) {
    $lfPatch = Join-Path $CacheRoot ("_" + [System.IO.Path]::GetFileName($PatchPath))
    [System.IO.File]::WriteAllText($lfPatch, (Read-Lf $PatchPath), (New-Object System.Text.UTF8Encoding $false))
    $previousCeiling = $env:GIT_CEILING_DIRECTORIES
    $env:GIT_CEILING_DIRECTORIES = Split-Path -Parent $TargetDir
    try {
        & git -C $TargetDir apply --check --whitespace=nowarn $lfPatch
        if ($LASTEXITCODE -ne 0) {
            throw "Patch $([System.IO.Path]::GetFileName($PatchPath)) does not apply to $TargetDir (upstream source changed?)."
        }

        & git -C $TargetDir apply --whitespace=nowarn $lfPatch
        if ($LASTEXITCODE -ne 0) {
            throw "git apply failed for $([System.IO.Path]::GetFileName($PatchPath)) in $TargetDir"
        }
    }
    finally {
        if ($null -eq $previousCeiling) { Remove-Item Env:GIT_CEILING_DIRECTORIES -ErrorAction SilentlyContinue } else { $env:GIT_CEILING_DIRECTORIES = $previousCeiling }
        Remove-Item -LiteralPath $lfPatch -Force -ErrorAction SilentlyContinue
    }

    Write-Host "[wireproxy-android] Applied $([System.IO.Path]::GetFileName($PatchPath)) to $TargetDir"
}

function Ensure-Source {
    $stamp = Join-Path $repoDir ".vardyparty-recipe"
    if ((Test-Path -LiteralPath (Join-Path $repoDir "cmd/wireproxy/main.go")) -and (Test-Stamp $stamp) -and -not $Force) {
        return
    }

    if (Test-Path -LiteralPath $repoDir) {
        Remove-Item -LiteralPath $repoDir -Recurse -Force
    }

    $archiveUrl = "https://github.com/windtf/wireproxy/archive/refs/tags/$tag.tar.gz"
    $archivePath = Join-Path $srcRoot "wireproxy-$Version-src.tar.gz"
    Write-Host "[wireproxy-android] Downloading $archiveUrl"
    Invoke-WebRequest -Uri $archiveUrl -OutFile $archivePath -UseBasicParsing

    $archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
    if ($archiveHash -ne $SourceSha256.ToUpperInvariant()) {
        throw "wireproxy source archive $archiveUrl has SHA-256 $archiveHash, expected $($SourceSha256.ToUpperInvariant()). The upstream tag or GitHub's archive changed; check it before updating the pin."
    }

    $extractDir = Join-Path $srcRoot "_extract-$Version"
    if (Test-Path -LiteralPath $extractDir) {
        Remove-Item -LiteralPath $extractDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $extractDir | Out-Null
    tar -xzf $archivePath -C $extractDir
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to extract wireproxy source from $archivePath"
    }
    $extracted = Get-ChildItem -LiteralPath $extractDir -Directory | Select-Object -First 1
    if (-not $extracted) {
        throw "Failed to extract wireproxy source from $archivePath"
    }

    Move-Item -LiteralPath $extracted.FullName -Destination $repoDir
    Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue

    Invoke-GitApply -TargetDir $repoDir -PatchPath $sandboxPatch
    Write-Stamp $stamp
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

# The pinned stock toolchain's GOROOT; `go` downloads it on first use (same on every OS).
function Get-StockGoRoot {
    $previous = $env:GOTOOLCHAIN
    $env:GOTOOLCHAIN = $GoToolchain
    try {
        $root = (& go env GOROOT | Select-Object -Last 1)
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($root)) {
            throw "Could not resolve the $GoToolchain toolchain (go env GOROOT failed)."
        }
    }
    finally {
        if ($null -eq $previous) { Remove-Item Env:GOTOOLCHAIN -ErrorAction SilentlyContinue } else { $env:GOTOOLCHAIN = $previous }
    }

    $root = $root.Trim()
    if (-not (Test-Path -LiteralPath (Join-Path $root "bin/$GoExeName"))) {
        throw "$GoToolchain toolchain not found at $root"
    }

    return $root
}

function Ensure-Android32PatchedGoRoot {
    $patched = Join-Path $CacheRoot "$GoToolchain-android32"
    $stamp = Join-Path $patched ".vardyparty-recipe"
    if ((Test-Path -LiteralPath (Join-Path $patched "bin/$GoExeName")) -and (Test-Stamp $stamp) -and -not $Force) {
        return $patched
    }

    $stock = Get-StockGoRoot
    Write-Host "[wireproxy-android] Cloning $stock for the Android-32 time32 patch"
    if (Test-Path -LiteralPath $patched) {
        if (-not $IsWindows) { & chmod -R u+w $patched }
        Remove-Item -LiteralPath $patched -Recurse -Force
    }

    Copy-Item -LiteralPath $stock -Destination $patched -Recurse
    # The module cache is read-only; the clone must be writable to patch and to delete later.
    if ($IsWindows) {
        Get-ChildItem -LiteralPath $patched -Recurse -File | ForEach-Object { $_.IsReadOnly = $false }
    }
    else {
        & chmod -R u+w $patched
        if ($LASTEXITCODE -ne 0) { throw "chmod failed for $patched" }
    }

    Invoke-GitApply -TargetDir $patched -PatchPath $time32Patch
    Write-Stamp $stamp
    return $patched
}

function Get-DefaultAndroidSdk {
    if ($IsWindows) { return Join-Path $env:LOCALAPPDATA "Android/Sdk" }
    if ($IsMacOS) { return Join-Path $HOME "Library/Android/sdk" }
    return Join-Path $HOME "Android/Sdk"
}

function Get-NdkHostTags {
    if ($IsWindows) { return @("windows-x86_64") }
    if ($IsMacOS) { return @("darwin-x86_64", "darwin-arm64") }
    return @("linux-x86_64")
}

function Get-NdkClangDir([string]$Ndk) {
    foreach ($hostName in (Get-NdkHostTags)) {
        $dir = Join-Path $Ndk "toolchains/llvm/prebuilt/$hostName/bin"
        if ((Test-Path -LiteralPath (Join-Path $dir "clang")) -or (Test-Path -LiteralPath (Join-Path $dir "clang.exe"))) {
            return $dir
        }
    }

    return $null
}

function Resolve-AndroidNdk {
    $candidates = @()
    foreach ($root in @($env:ANDROID_NDK_HOME, $env:ANDROID_NDK_ROOT)) {
        if (-not [string]::IsNullOrWhiteSpace($root)) {
            $candidates += $root
        }
    }

    foreach ($sdk in @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT, (Get-DefaultAndroidSdk))) {
        if ([string]::IsNullOrWhiteSpace($sdk)) {
            continue
        }

        $ndkSideBySide = Join-Path $sdk "ndk"
        if (Test-Path -LiteralPath $ndkSideBySide) {
            $candidates += Get-ChildItem -LiteralPath $ndkSideBySide -Directory |
                Sort-Object Name -Descending |
                ForEach-Object { $_.FullName }
        }
    }

    foreach ($c in $candidates) {
        if (Get-NdkClangDir $c) {
            return $c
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
    $outStamp = Join-Path $outDir "libwireproxy.recipe"
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null

    if ((Test-Path -LiteralPath $outFile) -and (Test-Stamp $outStamp) -and -not $Force) {
        $hash = (Get-FileHash -LiteralPath $outFile -Algorithm SHA256).Hash
        Write-Host "[wireproxy-android] Cached $abi -> $outFile ($hash)"
        $built += [pscustomobject]@{ Abi = $abi; Path = $outFile; Sha256 = $hash }
        continue
    }

    $saved = @{}
    foreach ($name in @("GOOS", "GOARCH", "GOARM", "CGO_ENABLED", "CGO_CFLAGS", "CC", "CXX", "GOROOT", "GOTOOLCHAIN", "GOFLAGS")) {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    }

    try {
        $env:GOOS = "android"
        $env:GOARCH = $arch.GOARCH
        $env:GOFLAGS = ""
        if ($arch.GOARM) { $env:GOARM = $arch.GOARM } else { Remove-Item Env:GOARM -ErrorAction SilentlyContinue }

        if ([bool]$arch.NeedsCgo) {
            if (-not $ndkHome) {
                throw "ABI $abi requires the Android NDK (cgo). Set ANDROID_NDK_HOME or install NDK r27c under $(Get-DefaultAndroidSdk)/ndk."
            }

            $clangDir = Get-NdkClangDir $ndkHome
            if (-not $clangDir) {
                throw "NDK clang bin directory not found under $ndkHome"
            }

            $cc = $null
            $names = if ($IsWindows) { @("$($arch.ClangTriple)-clang.cmd", "$($arch.ClangTriple)-clang") } else { @("$($arch.ClangTriple)-clang") }
            foreach ($name in $names) {
                $candidate = Join-Path $clangDir $name
                if (Test-Path -LiteralPath $candidate) { $cc = $candidate; break }
            }
            if (-not $cc) {
                throw "NDK clang not found for $($arch.ClangTriple) under $clangDir"
            }

            $env:CGO_ENABLED = "1"
            # -fno-ident: no compiler version string in .comment, which differs
            # between the Windows and Linux NDK clang builds.
            $env:CGO_CFLAGS = "-O2 -g -fno-ident"
            $env:CC = $cc
            $env:CXX = if ($cc.EndsWith(".cmd")) { $cc -replace '-clang\.cmd$', '-clang++.cmd' } else { $cc -replace '-clang$', '-clang++' }
        }
        else {
            $env:CGO_ENABLED = "0"
            Remove-Item Env:CGO_CFLAGS, Env:CC, Env:CXX -ErrorAction SilentlyContinue
        }

        if ([bool]$arch.NeedsAndroid32TimePatch) {
            $goRoot = Ensure-Android32PatchedGoRoot
            Write-Host "[wireproxy-android] Using patched GOROOT for Android-32: $goRoot"
        }
        else {
            $goRoot = Get-StockGoRoot
        }

        $env:GOROOT = $goRoot
        $env:GOTOOLCHAIN = "local"
        $goExe = Join-Path $goRoot "bin/$GoExeName"

        Write-Host "[wireproxy-android] Building $abi (GOOS=android GOARCH=$($arch.GOARCH) CGO=$($env:CGO_ENABLED))"
        Push-Location $repoDir
        try {
            & $goExe build -trimpath -buildvcs=false -ldflags "-s -w -buildid=" -o $outFile ./cmd/wireproxy
            if ($LASTEXITCODE -ne 0) {
                throw "go build failed for $abi (exit $LASTEXITCODE)"
            }
        }
        finally {
            Pop-Location
        }
    }
    finally {
        foreach ($name in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($name, $saved[$name])
        }
    }

    if (-not (Test-Path -LiteralPath $outFile)) {
        throw "Expected output missing: $outFile"
    }

    Write-Stamp $outStamp
    $hash = (Get-FileHash -LiteralPath $outFile -Algorithm SHA256).Hash
    Write-Host "[wireproxy-android] Built $abi -> $outFile ($hash)"
    $built += [pscustomobject]@{ Abi = $abi; Path = $outFile; Sha256 = $hash }
}

Write-Host "[wireproxy-android] Done."
$built | Format-Table -AutoSize | Out-String | Write-Host
return $built
