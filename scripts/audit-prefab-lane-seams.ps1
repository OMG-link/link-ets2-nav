[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [Parameter(Mandatory = $true)][string]$Output,
    [string]$GameLog,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/LinkEts2Nav.Probe/LinkEts2Nav.Probe.csproj'
$arguments = @('run', '--project', $project)
if ($NoBuild) { $arguments += '--no-build' }
$arguments += @('--', 'audit-prefab-lane-seams', $GamePath, $Output)
if ($GameLog) { $arguments += $GameLog }
& dotnet @arguments
exit $LASTEXITCODE
