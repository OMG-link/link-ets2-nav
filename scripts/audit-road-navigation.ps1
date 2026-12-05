<#
.SYNOPSIS
Checks road lane geometry for every road in the installed official map.
.DESCRIPTION
For ETS2 1.62.3.3, also compares 15 known road interfaces with the mounted PPD
lane slots and checks the standalone look27 estimate.
.EXAMPLE
./scripts/audit-road-navigation.ps1 -GamePath '<ETS2 install>'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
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
& dotnet $probe audit-road-navigation $GamePath
exit $LASTEXITCODE
