param([Parameter(Mandatory)][string]$Probe, [string]$SampleDirectory)

$ErrorActionPreference = 'Stop'
$communicationTests = Join-Path $PSScriptRoot '../CrossModule/GameCommunication'
. (Join-Path $communicationTests 'Test-GameState.ps1')
. (Join-Path $communicationTests 'Test-GameProtocolV3.ps1')
$schema = Read-V3Schema
Write-Host "Verified $($schema.Channels.Count) telemetry channels against the SDK."

$info = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Probe).Path)
if ($SampleDirectory) {
    $info.Arguments = '"' + (Resolve-Path -LiteralPath $SampleDirectory).Path + '"'
}
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$process = [Diagnostics.Process]::Start($info)
try {
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(45000)) {
        throw 'Game input acceptance timed out.'
    }
    Write-Host $output.GetAwaiter().GetResult().TrimEnd()
    $errorText = $errors.GetAwaiter().GetResult().TrimEnd()
    if ($errorText) { Write-Host $errorText }
    if ($process.ExitCode -ne 0) {
        throw "Game input acceptance failed with exit code $($process.ExitCode)."
    }
} finally {
    if (-not $process.HasExited) {
        $process.Kill()
        $process.WaitForExit(5000) | Out-Null
    }
    $process.Dispose()
}
