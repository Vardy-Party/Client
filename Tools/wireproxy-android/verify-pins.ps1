#Requires -Version 7
<#
.SYNOPSIS
  Rebuilds wireproxy for every target (Android ABIs, Windows, Linux), checks
  each SHA-256 against the ExpectedSha256 pins in Directory.WireProxy.targets,
  then runs the build for this host against a local tunnel (smoke.ps1).

.DESCRIPTION
  Used by the ci.yml wireproxy-android job on ubuntu-latest (the release host)
  and runnable on a Windows dev box: the build is host-independent, so the
  same pins must hold on both. Exits non-zero on any mismatch or missing pin.
#>
param(
    [Parameter(Mandatory = $false)]
    [string]$CacheRoot = ""
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = (Resolve-Path (Join-Path $scriptDir "../..")).Path
$targetsPath = Join-Path $repoRoot "Directory.WireProxy.targets"

[xml]$targets = Get-Content -LiteralPath $targetsPath -Raw
$props = @{}
foreach ($group in $targets.Project.PropertyGroup) {
    foreach ($node in $group.ChildNodes) {
        if ($node.NodeType -eq "Element") { $props[$node.Name] = $node.InnerText.Trim() }
    }
}

$version = $props["WireProxyVersion"]
$sourceSha = $props["WireProxySourceSha256"]
if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($sourceSha)) {
    throw "WireProxyVersion / WireProxySourceSha256 missing from $targetsPath"
}

$pins = [ordered]@{}
foreach ($spec in $targets.SelectNodes("//_WireProxySpec")) {
    $pins[$spec.BuildTarget.Trim()] = $spec.ExpectedSha256.Trim().ToUpperInvariant()
}
if ($pins.Count -eq 0) {
    throw "No wireproxy pins found in $targetsPath"
}

if ([string]::IsNullOrWhiteSpace($CacheRoot)) {
    $CacheRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("vardyparty-wireproxy-verify-" + [guid]::NewGuid().ToString("N"))
}

$built = & (Join-Path $scriptDir "build.ps1") -Version $version -SourceSha256 $sourceSha -CacheRoot $CacheRoot -Abis ([string[]]$pins.Keys) -Force

$failed = $false
foreach ($abi in $pins.Keys) {
    $row = $built | Where-Object { $_.Abi -eq $abi } | Select-Object -First 1
    if (-not $row) {
        Write-Host "::error::wireproxy $abi was not built"
        $failed = $true
        continue
    }

    if ($row.Sha256 -ne $pins[$abi]) {
        Write-Host "::error::wireproxy $abi SHA-256 $($row.Sha256) does not match the pin $($pins[$abi]) in Directory.WireProxy.targets"
        $failed = $true
    }
    else {
        Write-Host "OK $abi $($row.Sha256)"
    }
}

if ($failed) {
    exit 1
}

# THIRD_PARTY_NOTICES.md must name exactly the modules compiled into the binaries.
$compiled = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($row in $built) {
    $info = & go version -m $row.Path
    if ($LASTEXITCODE -ne 0) { throw "go version -m failed for $($row.Path)" }
    foreach ($line in $info) {
        $fields = $line.Trim() -split "`t"
        if ($fields[0] -eq "dep") { [void]$compiled.Add("$($fields[1]) $($fields[2])") }
    }
}
if ($compiled.Count -eq 0) { throw "No module information found in the built binaries" }

$noticed = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($line in (Get-Content -LiteralPath (Join-Path $repoRoot "THIRD_PARTY_NOTICES.md"))) {
    if ($line -cmatch '^## (\S+\.\S+/\S+) (v\S+)$') { [void]$noticed.Add("$($Matches[1]) $($Matches[2])") }
}

$missing = @($compiled | Where-Object { -not $noticed.Contains($_) })
$stale = @($noticed | Where-Object { -not $compiled.Contains($_) })
foreach ($module in $missing) { Write-Host "::error::THIRD_PARTY_NOTICES.md has no licence for $module" }
foreach ($module in $stale) { Write-Host "::error::THIRD_PARTY_NOTICES.md lists $module, which no wireproxy build contains" }
if ($missing.Count -gt 0 -or $stale.Count -gt 0) {
    exit 1
}
Write-Host "THIRD_PARTY_NOTICES.md covers all $($compiled.Count) modules."

Write-Host "All wireproxy pins match on $([System.Runtime.InteropServices.RuntimeInformation]::OSDescription)."

$hostTarget = if ($IsWindows) { "win-x64" } elseif ($IsLinux) { "linux-x64" } else { $null }
if ($hostTarget) {
    $binary = ($built | Where-Object { $_.Abi -eq $hostTarget } | Select-Object -First 1).Path
    & (Join-Path $scriptDir "smoke.ps1") -WireProxy $binary
}
