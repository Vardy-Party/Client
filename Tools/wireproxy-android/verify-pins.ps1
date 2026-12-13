#Requires -Version 7
<#
.SYNOPSIS
  Rebuilds libwireproxy.so for every Android ABI and checks each SHA-256
  against the ExpectedSha256 pins in Directory.WireProxy.targets.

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
$sourceSha = $props["WireProxyAndroidSourceSha256"]
if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($sourceSha)) {
    throw "WireProxyVersion / WireProxyAndroidSourceSha256 missing from $targetsPath"
}

$pins = [ordered]@{}
foreach ($spec in $targets.SelectNodes("//_WireProxySpec[Kind='AndroidNative']")) {
    $pins[$spec.Abi.Trim()] = $spec.ExpectedSha256.Trim().ToUpperInvariant()
}
if ($pins.Count -eq 0) {
    throw "No AndroidNative pins found in $targetsPath"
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

Write-Host "All Android wireproxy pins match on $([System.Runtime.InteropServices.RuntimeInformation]::OSDescription)."
