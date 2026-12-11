#!/usr/bin/env pwsh
<#
.SYNOPSIS
  The Sagaro / Gauge check for QuerySense. Run from anywhere: ./tools/gauge-check.ps1

.DESCRIPTION
  Fails (exit 1) when any of these checks fails:
    version   Directory.Build.props <Version>, the VSIX manifest Identity/@Version and
              ProductInfo.Version (shown in Help > About) are equal.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$failures = [System.Collections.Generic.List[string]]::new()

function Write-Section([string]$name) { Write-Host "`n== $name ==" }
function Add-Failure([string]$message) { $failures.Add($message); Write-Host "FAIL: $message" }

# --- Version consistency ----------------------------------------------------------------------
Write-Section 'Version consistency'
[xml]$props = Get-Content -Raw (Join-Path $repo 'Directory.Build.props')
$propsVersion = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
[xml]$manifest = Get-Content -Raw (Join-Path $repo 'src/SqlLense.Vsix/source.extension.vsixmanifest')
$manifestVersion = $manifest.PackageManifest.Metadata.Identity.Version
$productInfo = Get-Content -Raw (Join-Path $repo 'src/SqlLense.Vsix/ProductInfo.cs')
$constVersion = if ($productInfo -match 'const\s+string\s+Version\s*=\s*"([^"]+)"') { $Matches[1] } else { $null }
Write-Host "Directory.Build.props: $propsVersion; manifest: $manifestVersion; ProductInfo.Version: $constVersion"
if (-not $propsVersion -or $propsVersion -ne $manifestVersion -or $propsVersion -ne $constVersion) {
    Add-Failure 'Versions differ. Set the same version in Directory.Build.props, source.extension.vsixmanifest and ProductInfo.cs.'
}

# --- Result -----------------------------------------------------------------------------------
Write-Host ''
if ($failures.Count -gt 0) {
    Write-Host "Gauge check failed: $($failures.Count) problem(s)."
    exit 1
}
Write-Host 'Gauge check passed.'
