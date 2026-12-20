[CmdletBinding(SupportsShouldProcess)]
param([string]$GameExe)

$ErrorActionPreference = 'Stop'
$app = Join-Path (Split-Path -Parent $PSScriptRoot) 'src/Main/bin/Release/net10.0/LinkEts2Nav.exe'
if (!(Test-Path -LiteralPath $app -PathType Leaf)) {
    throw '请先运行 dotnet build src/Main -c Release'
}
& "$PSScriptRoot/Install-GamePlugin.ps1" -GameExe $GameExe -VerifyOnly
if ($PSCmdlet.ShouldProcess($app, '启动导航程序并录制游戏输入')) {
    $folder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'LinkEts2Nav/Replay'
    Write-Host '请自行启动欧卡 2。行驶结束后，在此窗口按 Ctrl+C 停止录制。'
    Write-Host "请及时复制本次录制的 part-*.lnr 分片，旧分片会滚动删除。目录为 $folder"
    & $app
    if ($LASTEXITCODE -ne 0) { throw "导航程序已退出，退出码为 $LASTEXITCODE。" }
}
