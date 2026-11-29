<#
.SYNOPSIS
Audits installed ETS2 official map archives against an independent native approach and outlet inventory.
.DESCRIPTION
Compares original and masked controls and verifies bypass samples and complete passage planning.
Writes the JSON report even when validation fails. The probe exits with code 1 when the report contains failures.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [Parameter(Mandatory = $true)][string]$Output,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$probe = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/LinkEts2Nav.Probe'
$project = Join-Path $probe 'LinkEts2Nav.Probe.csproj'
$reviewCases = Join-Path $probe 'fixtures/junction-v21-1.62.3.3.tsv'
$arguments = @('run', '--no-restore', '--project', $project)
if ($NoBuild) { $arguments += '--no-build' }
$arguments += @('--', 'audit-junction-lanes', '--game-path', $GamePath, '--output', $Output, '--review-cases', $reviewCases)
& dotnet @arguments
exit $LASTEXITCODE
