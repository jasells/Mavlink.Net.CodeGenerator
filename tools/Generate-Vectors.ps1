<#
.SYNOPSIS
    Regenerates the golden test vectors in vectors/ from the pinned pymavlink and mavlink submodules.

.DESCRIPTION
    Runs pymavlink's tools/mavgen_vectors.py (external/pymavlink) over the dialect XML files below,
    writing vectors/<dialect>.v2.json. The vectors are committed, and are to ship in the package so
    consumers test against vectors made from exactly the XML the package bundles. Run this when the XML
    pin or the generator changes: each vector file records the XML hash, and a consumer's test fails
    while it no longer matches the hash in its generated code's MavlinkBuildInfo.

    Projects that use the package should set MavlinkGenerateVectors instead: the task then generates
    vectors with their code, from the same bundled XML. This script remains for generating vectors
    straight from the submodules (e.g. to inspect a submodule bump before packing).

    Needs Python 3 (no packages). Finds it the same way MavLink.Net.CodeGen does, or pass -Python.
#>
[CmdletBinding()]
param(
    [string] $Python
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$definitions = Join-Path $repo 'external\mavlink\message_definitions\v1.0'
$output = Join-Path $repo 'vectors'
New-Item -ItemType Directory -Force $output | Out-Null

# The dialects MavLink.Net's packages generate: core (minimal, standard, common), Development, ArduPilot.
$dialects = 'minimal', 'standard', 'common', 'development',
            'ardupilotmega', 'uAvionix', 'icarous', 'loweheiser', 'cubepilot', 'csAirLink'

if (-not $Python) {
    $candidates = @('py', 'python3', 'python') + @(
        Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Programs\Python') -Directory -Filter 'Python3*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'python.exe' })
    foreach ($c in $candidates) {
        $exe = $c; $pre = @(); if ($c -eq 'py') { $pre = @('-3') }
        if (-not (Get-Command $exe -ErrorAction SilentlyContinue)) { continue }
        # try/catch: Windows PowerShell turns a native stderr line into a terminating error under
        # 'Stop', and the Windows Store 'python3' alias writes one instead of running.
        try { $v = & $exe @pre -c 'import sys; print(sys.version_info[0])' 2>$null } catch { continue }
        if ($LASTEXITCODE -eq 0 -and "$v".Trim() -eq '3') { $Python = $exe; $prefix = $pre; break }
    }
    if (-not $Python) { throw 'Python 3 not found. Install it or pass -Python.' }
}

$env:PYTHONPATH = Join-Path $repo 'external'
$xml = $dialects | ForEach-Object { Join-Path $definitions "$_.xml" }
& $Python @prefix -m pymavlink.tools.mavgen_vectors --output $output @xml 2>&1 |
    Where-Object { "$_" -match '^Wrote ' -or "$_" -match 'rror' } | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE) { throw 'mavgen_vectors failed' }
