[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [Parameter(Mandatory = $true)][string]$Output,
    [string]$GameLog,
    [string]$Reference,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/LinkEts2Nav.Probe/LinkEts2Nav.Probe.csproj'
$arguments = @('run', '--project', $project)
if ($NoBuild) { $arguments += '--no-build' }
$arguments += @('--', 'audit-border-stations', $GamePath, $Output)
if ($GameLog) { $arguments += @('--game-log', $GameLog) }
if ($Reference) { $arguments += @('--reference', $Reference) }
& dotnet @arguments
exit $LASTEXITCODE
