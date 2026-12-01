[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [string]$GameLog,
    [string]$CacheDirectory,
    [ValidateSet('All', 'Candidates', 'Projection', 'Cache')][string]$Mode = 'All',
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'tools/LinkEts2Nav.Probe/LinkEts2Nav.Probe.csproj'
$probe = Join-Path $root 'tools/LinkEts2Nav.Probe/bin/Release/net10.0/LinkEts2Nav.Probe.dll'
if (-not $CacheDirectory) {
    $CacheDirectory = Join-Path $root 'artifacts/sign-association-audit-cache'
}
if (-not $NoBuild) {
    & dotnet build $project --configuration Release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$mount = @($GamePath)
if ($GameLog) { $mount += $GameLog }

if ($Mode -in 'All', 'Candidates') {
    & dotnet $probe audit-sign-associations @mount
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if ($Mode -in 'All', 'Cache') {
    & dotnet $probe audit-sign-associations --cache $CacheDirectory @mount
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & dotnet $probe audit-sign-associations --cache $CacheDirectory @mount
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if ($Mode -in 'All', 'Projection') {
    & dotnet $probe audit-sign-associations --projection $CacheDirectory @mount
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
