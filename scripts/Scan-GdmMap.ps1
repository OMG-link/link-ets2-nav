param(
    [Parameter(Mandatory)][string]$OfficialArchiveList,
    [Parameter(Mandatory)][string]$MapPath,
    [string[]]$ExtraSectorSources = @()
)

$ErrorActionPreference = 'Stop'
$archiveList = (Resolve-Path -LiteralPath $OfficialArchiveList).Path
$probe = Join-Path $PSScriptRoot 'MapScan/GameDataManager.MapScan.csproj'
& dotnet run --project $probe -- $archiveList $MapPath @ExtraSectorSources
exit $LASTEXITCODE
