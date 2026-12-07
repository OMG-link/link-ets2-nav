[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [Parameter(Mandatory = $true)][string]$Output,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'tools/LinkEts2Nav.Probe/LinkEts2Nav.Probe.csproj'
$probe = Join-Path $root 'tools/LinkEts2Nav.Probe/bin/Release/net10.0/LinkEts2Nav.Probe.dll'
if (-not $NoBuild) {
    & dotnet build $project --configuration Release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
& dotnet $probe audit-camera-associations $GamePath $Output
exit $LASTEXITCODE
