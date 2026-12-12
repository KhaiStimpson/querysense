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
              every color preset meets 4.5:1 on the VS editors and the Gauge preset equals the syn-* tokens;
              and GaugeMotionParityTests: the loading-delay/loading-min copies equal tokens.json.
    names     No old product name (SqlLense, sqllense, SQLLENSE) where users see it: .vsct button text, the
              manifest's DisplayName/Publisher/Description, C# string literals under src, the CLI usage
              text, package metadata and README.md. tools/gauge/old-names-allow.txt lists the allowed
              internal ids and deprecated aliases. "sql-lense" is not allowed anywhere in src or README.md.
    version   Directory.Build.props <Version>, the VSIX manifest Identity/@Version and
              ProductInfo.Version (shown in Help > About) are equal.
#>
[CmdletBinding()]
param([switch]$CoreTestsAlreadyPassed)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$failures = [System.Collections.Generic.List[string]]::new()

function Write-Section([string]$name) { Write-Host "`n== $name ==" }
function Add-Failure([string]$message) { $failures.Add($message); Write-Host "FAIL: $message" }

$gauge = Join-Path $repo 'tools/gauge'
$vendored = 'tokens.json', 'check-contrast.py'
[xml]$manifest = Get-Content -Raw (Join-Path $repo 'src/SqlLense.Vsix/source.extension.vsixmanifest')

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
if (-not $CoreTestsAlreadyPassed) {
    $testOutput = & dotnet test (Join-Path $repo 'tests/SqlLense.Core.Tests') -c Release --filter 'FullyQualifiedName~PresetContrastTests|FullyQualifiedName~GaugeMotionParityTests' 2>&1
    $testExit = $LASTEXITCODE
    $testOutput | Where-Object { $_ -match 'Passed!|Failed!|\[FAIL\]|needs 4.5|preset has|error ' } | ForEach-Object { Write-Host $_ }
    if ($testExit -ne 0) { Add-Failure 'Token tests failed: a preset color is under 4.5:1, the Gauge preset no longer matches tokens.json, or GaugeMotion differs from motion.* in tokens.json.' }
}

# --- Old names --------------------------------------------------------------------------------
Write-Section 'Old names'
$oldName = '(?i)sqllense'
$allow = foreach ($line in Get-Content (Join-Path $gauge 'old-names-allow.txt')) {
    $rule = ($line -split '  # ', 2)[0].Trim()
    if ($rule -and -not $rule.StartsWith('#')) { $rule }
}
$hits = [System.Collections.Generic.List[string]]::new()
function Test-OldName([string]$path, [string]$text, [int]$lineNumber) {
    if ($text -notmatch $oldName) { return }
    # Rules match against "<path>: <text>". Blank out the parts of <text> an allowed match covers, then
    # look again, so an allowed id next to an old name still fails.
    $prefix = "${path}: "
    $subject = $prefix + $text
    $chars = $text.ToCharArray()
    foreach ($rule in $allow) {
        foreach ($m in [regex]::Matches($subject, $rule)) {
            for ($i = [Math]::Max($m.Index, $prefix.Length); $i -lt $m.Index + $m.Length; $i++) { $chars[$i - $prefix.Length] = ' ' }
        }
    }
    if ((-join $chars) -match $oldName) { $hits.Add("${path}:${lineNumber}: $text") }
}
function Get-RelativePath([string]$full) { [IO.Path]::GetRelativePath($repo, $full).Replace('\', '/') }

# .vsct button text and manifest display fields.
foreach ($vsct in Get-ChildItem (Join-Path $repo 'src') -Recurse -Filter *.vsct) {
    $rel = Get-RelativePath $vsct.FullName
    $n = 0
    foreach ($line in Get-Content $vsct.FullName) {
        $n++
        foreach ($m in [regex]::Matches($line, '<ButtonText>(.*?)</ButtonText>')) { Test-OldName $rel $m.Groups[1].Value $n }
    }
}
$manifestPath = 'src/SqlLense.Vsix/source.extension.vsixmanifest'
$meta = $manifest.PackageManifest.Metadata
Test-OldName $manifestPath $meta.DisplayName 0
Test-OldName $manifestPath $meta.Identity.Publisher 0
Test-OldName $manifestPath $meta.Description.'#text' 0

# C# string literals under src (and the raw-string CLI usage text).
foreach ($cs in Get-ChildItem (Join-Path $repo 'src') -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '[\\/](obj|bin)[\\/]' }) {
    $rel = Get-RelativePath $cs.FullName
    $n = 0
    $inRaw = $false
    foreach ($line in Get-Content $cs.FullName) {
        $n++
        $code = ($line -replace '^\s*///?.*$', '')
        if ($code -match '"""') { $inRaw = -not $inRaw; continue }
        if ($inRaw) { Test-OldName $rel ('"' + $line.Trim() + '"') $n; continue }
        foreach ($m in [regex]::Matches($code, '"(?:[^"\\]|\\.)*"')) { Test-OldName $rel $m.Value $n }
    }
}

# Package metadata.
foreach ($proj in 'src/SqlLense.Cli/SqlLense.Cli.csproj', 'src/SqlLense.Package/SqlLense.Package.csproj', 'Directory.Build.props') {
    [xml]$xml = Get-Content -Raw (Join-Path $repo $proj)
    foreach ($group in $xml.Project.PropertyGroup) {
        foreach ($field in 'PackageId', 'Title', 'Description', 'Product', 'Company', 'ToolCommandName', 'AssemblyName', 'PackageProjectUrl', 'RepositoryUrl') {
            if ($group.$field) { Test-OldName $proj ('"' + $group.$field + '"') 0 }
        }
    }
}

# README, outside the allowlisted "Renamed" section.
$n = 0
$skip = $false
foreach ($line in Get-Content (Join-Path $repo 'README.md')) {
    $n++
    if ($line -match 'old-names:allow-start') { $skip = $true; continue }
    if ($line -match 'old-names:allow-end') { $skip = $false; continue }
    if (-not $skip) { Test-OldName 'README.md' $line $n }
}

# The old repository name, anywhere in src or the README.
$repoNameHits = Get-ChildItem (Join-Path $repo 'src'), (Join-Path $repo 'README.md') -Recurse -File |
    Where-Object { $_.FullName -notmatch '[\\/](obj|bin)[\\/]' } |
    Select-String -Pattern 'sql-lense' -SimpleMatch
foreach ($hit in $repoNameHits) { $hits.Add("$(Get-RelativePath $hit.Path):$($hit.LineNumber): $($hit.Line.Trim()) (old repository name)") }

if ($hits.Count -gt 0) {
    $hits | ForEach-Object { Write-Host "  $_" }
    Add-Failure "$($hits.Count) user-visible old name(s). Rename them to QuerySense, or add an allow rule with a reason to tools/gauge/old-names-allow.txt."
}
else { Write-Host 'No user-visible old names.' }

# --- Version consistency ----------------------------------------------------------------------
Write-Section 'Version consistency'
[xml]$props = Get-Content -Raw (Join-Path $repo 'Directory.Build.props')
$propsVersion = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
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
