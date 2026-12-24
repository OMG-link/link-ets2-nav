param(
    [Parameter(Mandatory)][string]$Sender,
    [Parameter(Mandatory)][string]$StateSender,
    [Parameter(Mandatory)][string]$Receiver,
    [string]$SampleDirectory
)

$ErrorActionPreference = 'Stop'
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
$clock = [Diagnostics.Stopwatch]::StartNew()
# Waiting for one reply and running the entire suite are different deadlines.
# The latter also includes process startup, JSON decoding and all assertions.
$replyTimeoutMs = 45000
$suiteTimeoutMs = 180000
if ($SampleDirectory) {
    $SampleDirectory = (New-Item -ItemType Directory -Force -Path $SampleDirectory).FullName
}

function Get-ProbeWait {
    $remaining = $suiteTimeoutMs - $clock.ElapsedMilliseconds
    if ($remaining -le 0) { throw "Game communication exceeded the suite limit of $suiteTimeoutMs ms." }
    return [Math]::Min($replyTimeoutMs, [int]$remaining)
}

function Report-ProbeTimeout([Diagnostics.Process]$Process, [string]$Operation) {
    $elapsed = $clock.ElapsedMilliseconds
    $reason = if ($elapsed -ge $suiteTimeoutMs) { 'suite limit' } else { 'single wait limit' }
    throw "Timed out $Operation $($Process.StartInfo.FileName) ($reason, suite elapsed: $elapsed ms)."
}

function Start-Probe([string]$Executable, [string]$Name, [string]$Mode, [string]$Sample) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable, "$Name $Mode".Trim())
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    if ($SampleDirectory -and $Sample) {
        $info.EnvironmentVariables['LINK_ETS2_NAV_GAME_SAMPLE'] = Join-Path $SampleDirectory "$Sample.bin"
    }
    $process = [Diagnostics.Process]::Start($info)
    $processes.Add($process)
    Expect-Line $process 'ready'
    return $process
}

function Read-Line([Diagnostics.Process]$Process) {
    $read = $Process.StandardOutput.ReadLineAsync()
    if (-not $read.Wait((Get-ProbeWait))) {
        Report-ProbeTimeout $Process 'reading from'
    }
    $line = $read.GetAwaiter().GetResult()
    if ($null -eq $line) { throw "Unexpected end of output from $($Process.StartInfo.FileName)." }
    return $line
}

function Expect-Line([Diagnostics.Process]$Process, [string]$Expected) {
    $actual = Read-Line $Process
    if ($actual -cne $Expected) {
        throw "Expected '$($Expected.Substring(0, [Math]::Min(100, $Expected.Length)))', got '$($actual.Substring(0, [Math]::Min(100, $actual.Length)))'."
    }
}

function Send-Command([Diagnostics.Process]$Process, [string]$Command) {
    $Process.StandardInput.WriteLine($Command)
    $Process.StandardInput.Flush()
}

function Wait-Exit([Diagnostics.Process]$Process, [int]$ExpectedCode = 0) {
    if (-not $Process.WaitForExit((Get-ProbeWait))) {
        Report-ProbeTimeout $Process 'stopping'
    }
    if ($Process.ExitCode -ne $ExpectedCode) {
        throw "Expected exit code $ExpectedCode from $($Process.StartInfo.FileName), got $($Process.ExitCode)."
    }
}

function Stop-Receiver([Diagnostics.Process]$Process) {
    Send-Command $Process 'stop'
    Expect-Line $Process 'stopped'
    Wait-Exit $Process
}

function Connect-Probes([Diagnostics.Process]$Writer, [Diagnostics.Process]$Reader) {
    Send-Command $Writer 'connect'
    Expect-Line $Reader 'connected'
    Expect-Line $Writer 'connected'
}

function New-PipeName { return "LinkEts2Nav.Game.Test.$([guid]::NewGuid().ToString('N'))" }

function Expect-Pattern([Diagnostics.Process]$Process, [int]$Size, [int]$Seed) {
    $payload = [byte[]]::new($Size)
    for ($i = 0; $i -lt $Size; ++$i) { $payload[$i] = ($Seed + $i) -band 255 }
    Expect-Line $Process ('message ' + [BitConverter]::ToString($payload).Replace('-', ''))
}

try {
    foreach ($senderFirst in $true, $false) {
        Write-Host "Checking startup and framing (sender first: $senderFirst)."
        $name = New-PipeName
        if ($senderFirst) {
            $writer = Start-Probe $Sender $name
            Send-Command $writer 'fixed'
            Expect-Line $writer 'offline'
            $reader = Start-Probe $Receiver $name
        } else {
            $reader = Start-Probe $Receiver $name
            $writer = Start-Probe $Sender $name
        }

        Connect-Probes $writer $reader
        Send-Command $writer 'fixed'
        Expect-Line $writer 'written'
        Expect-Line $reader 'message 00FF'
        Send-Command $writer 'business'
        Expect-Line $writer 'written'
        Expect-Line $reader 'business 031104040100'
        for ($i = 1; $i -le 12; ++$i) {
            Send-Command $writer "pattern $($i * 11) $i"
            Expect-Line $writer 'written'
        }
        for ($i = 1; $i -le 12; ++$i) { Expect-Pattern $reader ($i * 11) $i }
        foreach ($size in 0, 96000, 131070) {
            Send-Command $writer "pattern $size 81"
            Expect-Line $writer 'written'
            Expect-Pattern $reader $size 81
        }
        Send-Command $writer 'pattern 131071 0'
        Expect-Line $writer 'too-large'

        Stop-Receiver $reader
        Send-Command $writer 'stop'
        Wait-Exit $writer
    }

    $name = New-PipeName
    Write-Host 'Checking backpressure and process restarts.'
    $writer = Start-Probe $Sender $name
    $reader = Start-Probe $Receiver $name 'paused'
    Connect-Probes $writer $reader
    Send-Command $writer 'fill'
    if ((Read-Line $writer) -notmatch '^full [1-9][0-9]*$') { throw 'Expected pipe backpressure after a successful write.' }
    Send-Command $writer 'fixed'
    Expect-Line $writer 'offline'
    Send-Command $reader 'resume'
    Connect-Probes $writer $reader
    Send-Command $writer 'pattern 1 41'
    Expect-Line $writer 'written'
    Expect-Pattern $reader 1 41

    Send-Command $writer 'stop'
    Wait-Exit $writer
    $writer = Start-Probe $Sender $name
    Connect-Probes $writer $reader
    Send-Command $writer 'pattern 1 42'
    Expect-Line $writer 'written'
    Expect-Pattern $reader 1 42

    Stop-Receiver $reader
    $reader = Start-Probe $Receiver $name
    Connect-Probes $writer $reader
    Send-Command $writer 'pattern 1 43'
    Expect-Line $writer 'written'
    Expect-Pattern $reader 1 43
    Stop-Receiver $reader
    Send-Command $writer 'stop'
    Wait-Exit $writer

    Write-Host 'Checking reconnect after a partial message read.'
    $name = New-PipeName
    $writer = Start-Probe $Sender $name
    $reader = Start-Probe $Receiver $name 'pause-partial'
    Connect-Probes $writer $reader
    Send-Command $writer 'pattern 131070 81'
    Expect-Line $writer 'written'
    Expect-Line $reader 'partial 16384'
    Send-Command $writer 'fill'
    if ((Read-Line $writer) -notmatch '^full [0-9]+$') { throw 'Expected backpressure to break the partially read connection.' }
    Send-Command $reader 'resume'
    Connect-Probes $writer $reader
    Send-Command $writer 'pattern 1 44'
    Expect-Line $writer 'written'
    Expect-Line $reader 'message 2C'
    Stop-Receiver $reader
    Send-Command $writer 'stop'
    Wait-Exit $writer

    Write-Host 'Checking cancellation and error reporting.'
    $reader = Start-Probe $Receiver (New-PipeName)
    Stop-Receiver $reader

    $name = New-PipeName
    $writer = Start-Probe $Sender $name
    $reader = Start-Probe $Receiver $name 'fail-on-stop'
    Connect-Probes $writer $reader
    Send-Command $reader 'stop'
    Expect-Line $reader 'error IOException Receiver probe failure during shutdown.'
    Expect-Line $reader 'stopped'
    Wait-Exit $reader 1
    Send-Command $writer 'stop'
    Wait-Exit $writer

    $errors = [ordered]@{
        empty = 'The game pipe message header is incomplete.'
        short = 'The game pipe message header is incomplete.'
        version = 'Unsupported game pipe protocol version: 2.'
        type = 'Unsupported game pipe message type: 1.'
        oversize = 'The game pipe message exceeds 128 KiB.'
    }
    foreach ($kind in $errors.Keys) {
        $name = New-PipeName
        $writer = Start-Probe $Sender $name $kind
        $reader = Start-Probe $Receiver $name
        Expect-Line $reader 'connected'
        Expect-Line $writer 'written'
        Expect-Line $reader "error InvalidDataException $($errors[$kind])"
        Expect-Line $reader 'stopped'
        Wait-Exit $reader 1
        Send-Command $writer 'stop'
        Wait-Exit $writer
    }

    . "$PSScriptRoot/Test-GameState.ps1"
    Test-GameStateCommunication
    Write-Host "Game pipe and game state integration passed. Elapsed: $($clock.ElapsedMilliseconds) ms."
}
finally {
    foreach ($process in $processes) {
        try {
            if (-not $process.HasExited) {
                $process.Kill()
                [void]$process.WaitForExit(2000)
            }
        }
        finally { $process.Dispose() }
    }
}
