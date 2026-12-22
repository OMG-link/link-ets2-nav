[CmdletBinding(SupportsShouldProcess)]
param([string]$GameExe, [switch]$VerifyOnly)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $root 'artifacts/native/Release/LinkEts2Nav.Game.dll'
$header = Join-Path $root 'dependencies/ets2la-plugin/src/version.hpp'
if (!(Test-Path -LiteralPath $dll -PathType Leaf) -or !(Test-Path -LiteralPath $header -PathType Leaf)) {
    throw '请先运行 .\scripts\dev.ps1 -Action BuildNative -Configuration Release'
}

if (!$GameExe) {
    $log = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Euro Truck Simulator 2/game.log.txt'
    if (Test-Path -LiteralPath $log) {
        $command = Get-Content -LiteralPath $log -Encoding UTF8 -TotalCount 30 |
            Where-Object { $_ -match '\[sys\] Command line:' } | Select-Object -First 1
        if ($command -match 'Command line:\s*"?([A-Za-z]:[\\/].*?[\\/]bin[\\/]win_x64[\\/]eurotrucks2\.exe)"?(?:\s|$)') {
            $GameExe = $Matches[1]
        }
    }
}
if (!$GameExe -or $GameExe -notmatch '[\\/]bin[\\/]win_x64[\\/]eurotrucks2\.exe$' -or
    !(Test-Path -LiteralPath $GameExe -PathType Leaf)) {
    throw '找不到 64 位欧卡 2。请用 -GameExe 指定 bin\win_x64\eurotrucks2.exe 的完整路径。'
}

$game = Get-Item -LiteralPath $GameExe
$version = $game.VersionInfo
if ((Get-Content -LiteralPath $header -Raw) -notmatch 'GAME_VERSION\s*=\s*"(\d+\.\d+)\.x"') {
    throw '无法读取游戏侧插件支持的游戏版本，请重新构建。'
}
$supported = $Matches[1]
if ("$($version.FileMajorPart).$($version.FileMinorPart)" -ne $supported) {
    throw "当前游戏版本为 $($version.ProductVersion)，插件仅支持 $supported.x。"
}

$plugins = Join-Path $game.DirectoryName 'plugins'
$target = Join-Path $plugins 'LinkEts2Nav.Game.dll'
$hash = (Get-FileHash -LiteralPath $dll).Hash
if ((Test-Path -LiteralPath $target -PathType Leaf) -and (Get-FileHash -LiteralPath $target).Hash -eq $hash) {
    Write-Host "游戏侧插件已就绪（欧卡 2 $($version.ProductVersion)）  $target"
    return
}
if ($VerifyOnly) { throw '游戏侧插件缺失或版本不一致。请先退出游戏并运行 Install-GamePlugin.ps1。' }
if (Get-Process -Name eurotrucks2 -ErrorAction SilentlyContinue) { throw '请先退出欧卡 2，再安装游戏侧插件。' }
if ($PSCmdlet.ShouldProcess($target, '安装或更新游戏侧插件')) {
    [IO.Directory]::CreateDirectory($plugins) | Out-Null
    [IO.File]::Copy($dll, $target, $true)
    if ((Get-FileHash -LiteralPath $target).Hash -ne $hash) { throw '安装后校验失败，请重新安装。' }
    Write-Host "游戏侧插件已安装  $target"
}
