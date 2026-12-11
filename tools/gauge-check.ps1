#!/usr/bin/env pwsh
<#
.SYNOPSIS
  The Sagaro / Gauge check for QuerySense. Run from anywhere: ./tools/gauge-check.ps1

.DESCRIPTION
  Fails (exit 1) when any of these checks fails:
    drift     tools/gauge/tokens.json and check-contrast.py match tools/gauge/SHA256SUMS. If $env:GAUGE_KIT
              points at a gauge-design-kit checkout, they also match the commit in tools/gauge/GAUGE_COMMIT
              byte for byte.
    contrast  The kit's check-contrast.py passes on the vendored tokens, and PresetContrastTests passes:
              every color preset meets 4.5:1 on the VS editors and the Gauge preset equals the syn-* tokens.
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

$gauge = Join-Path $repo 'tools/gauge'
$vendored = 'tokens.json', 'check-contrast.py'

# --- Drift ------------------------------------------------------------------------------------
Write-Section 'Drift'
$commit = (Get-Content -Raw (Join-Path $gauge 'GAUGE_COMMIT')).Trim()
$expected = @{}
foreach ($line in Get-Content (Join-Path $gauge 'SHA256SUMS')) {
    if ($line -match '^([0-9a-f]{64})\s+\*?(\S+)$') { $expected[$Matches[2]] = $Matches[1] }
}
foreach ($file in $vendored) {
    $hash = (Get-FileHash -Algorithm SHA256 (Join-Path $gauge $file)).Hash.ToLowerInvariant()
    if ($expected[$file] -ne $hash) {
        Add-Failure "tools/gauge/$file has changed (sha256 $hash, SHA256SUMS says $($expected[$file])). Copy it unmodified from kit $commit."
    }
    else { Write-Host "tools/gauge/$file matches SHA256SUMS" }
}
if ($env:GAUGE_KIT) {
    foreach ($file in $vendored) {
        $kitFile = New-TemporaryFile
        try {
            # Write git's raw bytes; PowerShell pipelines would re-encode them.
            $psi = [Diagnostics.ProcessStartInfo]::new('git', "-C `"$env:GAUGE_KIT`" show ${commit}:$file")
            $psi.RedirectStandardOutput = $true
            $psi.UseShellExecute = $false
            $proc = [Diagnostics.Process]::Start($psi)
            $stream = [IO.File]::Create($kitFile.FullName)
            $proc.StandardOutput.BaseStream.CopyTo($stream)
            $stream.Dispose()
            $proc.WaitForExit()
            if ($proc.ExitCode -ne 0) { Add-Failure "Could not read $file at $commit from GAUGE_KIT=$env:GAUGE_KIT"; continue }
            $kitHash = (Get-FileHash -Algorithm SHA256 $kitFile.FullName).Hash
            $ourHash = (Get-FileHash -Algorithm SHA256 (Join-Path $gauge $file)).Hash
            if ($kitHash -ne $ourHash) { Add-Failure "tools/gauge/$file differs from the kit at $commit." }
            else { Write-Host "tools/gauge/$file is byte-identical to the kit at $commit" }
        }
        finally { Remove-Item $kitFile.FullName -ErrorAction SilentlyContinue }
    }
}
else { Write-Host 'GAUGE_KIT not set: checked hashes only.' }

# --- Contrast ---------------------------------------------------------------------------------
Write-Section 'Contrast'
# The first interpreter that really runs (on Windows, python3 can be the Microsoft Store stub).
$python = @('python3', 'python', 'py') | Where-Object {
    if (-not (Get-Command $_ -ErrorAction SilentlyContinue)) { return $false }
    & $_ -c 'import sys; sys.exit(0 if sys.version_info >= (3, 8) else 1)' 2>$null | Out-Null
    $LASTEXITCODE -eq 0
} | Select-Object -First 1
if (-not $python) { Add-Failure 'Python is needed for tools/gauge/check-contrast.py.' }
else {
    & $python (Join-Path $gauge 'check-contrast.py')
    if ($LASTEXITCODE -ne 0) { Add-Failure 'check-contrast.py found pairings below WCAG 2.2 AA in tools/gauge/tokens.json.' }
}
$testOutput = & dotnet test (Join-Path $repo 'tests/SqlLense.Core.Tests') -c Release --filter 'FullyQualifiedName~PresetContrastTests' 2>&1
$testExit = $LASTEXITCODE
$testOutput | Where-Object { $_ -match 'Passed!|Failed!|\[FAIL\]|needs 4.5|preset has|error ' } | ForEach-Object { Write-Host $_ }
if ($testExit -ne 0) { Add-Failure 'PresetContrastTests failed: a preset color is under 4.5:1, or the Gauge preset no longer matches tokens.json.' }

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
