[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [Parameter(Mandatory = $true)][string]$Output,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/LinkEts2Nav.Probe/LinkEts2Nav.Probe.csproj'
$arguments = @('run', '--project', $project)
if ($NoBuild) { $arguments += '--no-build' }
$arguments += @('--', 'audit-transport-stations', $GamePath, $Output)
& dotnet @arguments
exit $LASTEXITCODE
