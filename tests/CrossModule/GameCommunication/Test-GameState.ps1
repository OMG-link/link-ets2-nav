function Invoke-StateCommand([Diagnostics.Process]$Writer, [string]$Command) {
    Send-Command $Writer $Command
    Expect-Line $Writer 'ok'
}

function Assert-State([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Read-StateMessage([Diagnostics.Process]$Reader, [int]$Type, [int]$Mask = 0) {
    $line = Read-Line $Reader
    if (-not $line.StartsWith('{')) { throw "Expected a game state message, got $line." }
    $message = ConvertFrom-Json $line
    Assert-State ($message.Type -eq $Type -and $message.Mask -eq $Mask) "Unexpected type or mask: $($message.Type), $($message.Mask)."
    return $message
}

function Expect-Wire($Message, [string]$Hex) {
    $actual = '01{0:X2}{1}' -f [int]$Message.Type, $Message.Wire
    Assert-State ($actual -ceq $Hex) "Expected $Hex, got $actual."
}

function Stop-StateReader([Diagnostics.Process]$Reader) {
    Send-Command $Reader 'stop'
    Expect-Line $Reader 'disconnected'
    Expect-Line $Reader 'stopped'
    Wait-Exit $Reader
}

function Stop-StateWriter([Diagnostics.Process]$Writer) {
    Send-Command $Writer 'stop'
    Wait-Exit $Writer
}

function Expect-SourceLog([Diagnostics.Process]$Writer, [string]$Reason) {
    Send-Command $Writer 'logs'
    Expect-Line $Writer "log $Reason"
    Expect-Line $Writer 'ok'
}

function Test-GameStateCommunication {
    Write-Host 'Checking game state framing, pause, and channel updates.'
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    $reader = Start-Probe $Receiver $name 'state'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 1 0 placement-first 0'
    $full = Read-StateMessage $reader 0x10
    Expect-Wire $full '011000FFFFFFFFFFFF'
    Assert-State ($full.State.Telemetry.Status -eq 0 -and $null -eq $full.State.Truck -and $null -eq $full.State.Route -and $null -eq $full.State.Lights) 'The paused full state did not preserve unavailable items.'

    Invoke-StateCommand $writer 'truck unicode'
    $truck = Read-StateMessage $reader 0x11 2
    Expect-Wire $truck '0111020300E8BDA6'
    Assert-State ($truck.State.Truck -ceq [string][char]0x8F66) 'UTF-8 vehicle name was not decoded.'
    Invoke-StateCommand $writer 'start'
    $started = Read-StateMessage $reader 0x11 1
    Assert-State ($started.State.Telemetry.Status -eq 1) 'Resuming must wait for samples.'
    Invoke-StateCommand $writer 'route size 2'
    Invoke-StateCommand $writer 'frame 2 8 placement-first 0'
    $sample = Read-StateMessage $reader 0x11 5
    Assert-State ($sample.State.Telemetry.X -eq 100.25 -and $sample.State.Telemetry.Y -eq -12.5 -and $sample.State.Telemetry.Z -eq 7.125 -and $sample.State.Telemetry.Heading -eq 0.25 -and $sample.State.Telemetry.Speed -eq 8) 'Placement or speed was not copied from the callbacks.'
    Invoke-StateCommand $writer 'route empty'
    Invoke-StateCommand $writer 'frame 2 8 speed-first 0'
    $clear = Read-StateMessage $reader 0x11 4
    Expect-Wire $clear '0111040000'
    Assert-State ($null -ne $clear.State.Route -and $clear.State.Route.Count -eq 0) 'Canceled navigation must produce an empty route.'
    Invoke-StateCommand $writer 'frame 3 missing speed-first 0'
    $missing = Read-StateMessage $reader 0x11 1
    Assert-State ($missing.State.Telemetry.Status -eq 1) 'A missing channel must invalidate telemetry.'
    Invoke-StateCommand $writer 'frame 4 -4 speed-first 0'
    $reverse = Read-StateMessage $reader 0x11 1
    Assert-State ($reverse.State.Telemetry.Status -eq 2 -and $reverse.State.Telemetry.Speed -eq -4) 'Reverse speed was not preserved.'
    Invoke-StateCommand $writer 'frame 4 -4 placement-first 0'
    Invoke-StateCommand $writer 'pause'
    $paused = Read-StateMessage $reader 0x11 5
    Assert-State ($paused.State.Telemetry.Status -eq 0 -and $null -eq $paused.State.Route) 'Pause must invalidate the route and telemetry sample.'
    Invoke-StateCommand $writer 'truck absent'
    $noTruck = Read-StateMessage $reader 0x11 2
    Assert-State ($noTruck.State.Truck -ceq '') 'An empty attribute table must clear the vehicle to an empty name.'
    Invoke-StateCommand $writer 'truck missing'
    $noName = Read-StateMessage $reader 0x11 2
    Assert-State ($null -eq $noName.State.Truck) 'A missing configured name must be unavailable.'
    Stop-StateReader $reader
    Stop-StateWriter $writer

    Write-Host 'Checking SDK route startup when the nearby prefab scan fails.'
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name 'missing-nearby-prefabs'
    Expect-SourceLog $writer 'Failed to find base_ctrl::some_nearby_kdop_items pattern'
    Invoke-StateCommand $writer 'route nodes 91 250 12 92 0 0'
    Invoke-StateCommand $writer 'lights 3 8'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'frame 1 2 placement-first 0'
    $reader = Start-Probe $Receiver $name 'state'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 2 2 placement-first 0'
    $full = Read-StateMessage $reader 0x10
    Assert-State ($full.State.Route.Count -eq 2 -and $full.State.Route[0].Uid -eq 91 -and
        $full.State.Route[0].RemainingMeters -eq 250 -and $full.State.Route[0].RemainingSeconds -eq 12 -and
        $full.State.Route[1].Uid -eq 92 -and $null -eq $full.State.Lights) 'The nearby prefab scan failure blocked the SDK route or left lights available.'
    Stop-StateReader $reader
    Stop-StateWriter $writer

    Write-Host 'Checking offline state, duplicate nodes, lights, and fine ordering.'
    $fixturePath = Join-Path $PSScriptRoot '../../LinkEts2Nav.UnitTests/Fixtures/Replay/duplicate-sdk-node.json'
    $fixture = Get-Content -Raw -LiteralPath $fixturePath | ConvertFrom-Json
    $nodes = @($fixture.nodeLists[0])
    Assert-State (@($nodes | Group-Object uid | Where-Object Count -gt 1).Count -gt 0) 'The route fixture must contain a repeated UID.'
    $numberCulture = [Globalization.CultureInfo]::InvariantCulture
    $routeCommand = 'route nodes ' + (($nodes | ForEach-Object {
        [string]::Format($numberCulture, '{0} {1} {2}', $_.uid, $_.distanceToEndMeters, $_.timeToEndSeconds)
    }) -join ' ')
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    Invoke-StateCommand $writer 'truck Old'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'route size 3'
    Invoke-StateCommand $writer 'lights 3 2'
    Invoke-StateCommand $writer 'frame 10 1 placement-first 0'
    Invoke-StateCommand $writer 'truck Latest'
    Invoke-StateCommand $writer $routeCommand
    Invoke-StateCommand $writer 'lights 3 8'
    Invoke-StateCommand $writer 'frame 20 2 placement-first 1'
    $reader = Start-Probe $Receiver $name 'state'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 30 3 speed-first 2'
    $full = Read-StateMessage $reader 0x10
    Assert-State ($full.State.Truck -ceq 'Latest' -and $full.State.Telemetry.SimulationTime -eq 20 -and $full.State.Telemetry.Speed -eq 2) 'The first fine must send the latest offline state first.'
    Assert-State ($full.State.Route.Count -eq $nodes.Count) 'The duplicate-node route length changed.'
    for ($i = 0; $i -lt $nodes.Count; ++$i) {
        $node = $full.State.Route[$i]
        Assert-State ([string]$node.Uid -ceq [string]$nodes[$i].uid -and
            [single]$node.RemainingMeters -eq [single]$nodes[$i].distanceToEndMeters -and
            [single]$node.RemainingSeconds -eq [single]$nodes[$i].timeToEndSeconds) "Route node $i changed."
    }
    $lights = $full.State.Lights
    Assert-State ($lights.Count -eq 3 -and $lights[0].X -eq 1024 -and $lights[1].X -eq 1025 -and
        $lights[0].Y -eq 5 -and $lights[0].Z -eq -1529 -and
        $lights[0].Qx -eq 0.25 -and $lights[0].Qy -eq 0.5 -and $lights[0].Qz -eq 0.75 -and $lights[0].Qw -eq 1 -and
        [string]$lights[0].Identity.PrefabUid -ceq '17293822569102704641' -and
        $lights[0].Identity.Id -eq 4026531847 -and $lights[1].Identity.Id -eq 4026531847 -and
        $null -eq $lights[2].Identity -and $lights[0].State -eq 8 -and $lights[0].TimeRemaining -eq 12.5) 'Signal light identity, placement, deduplication, state, or gate filtering changed.'
    foreach ($i in 1, 2) {
        $event = Read-StateMessage $reader 0x20
        Assert-State ($event.Fine.SimulationTime -eq 30 -and $event.Fine.Amount -eq -5000000000 -and
            $event.Fine.Offence -ceq 'speeding' -and $event.Fine.Telemetry.SimulationTime -eq 20 -and
            $event.Fine.Telemetry.Speed -eq 2 -and $event.State.Telemetry.SimulationTime -eq 20) "Fine $i lost its pre-frame telemetry."
    }
    $null = Read-StateMessage $reader 0x11 1
    Invoke-StateCommand $writer "route size $($nodes.Count)"
    Invoke-StateCommand $writer 'frame 31 3 placement-first 0'
    $reroute = Read-StateMessage $reader 0x11 5
    Assert-State ([string]$reroute.State.Route[0].Uid -ceq '17293822569102704640') 'The equal-length reroute did not preserve the high UID bit.'
    $same = for ($i = 0; $i -lt $nodes.Count; ++$i) {
        [string]::Format($numberCulture, '{0} {1} {2}', ([uint64]17293822569102704640 + [uint64]$i), $i, ($i + 1))
    }
    Invoke-StateCommand $writer ('route nodes ' + ($same -join ' '))
    Invoke-StateCommand $writer 'frame 31 3 speed-first 0'
    $timeChange = Read-StateMessage $reader 0x11 4
    Assert-State ($timeChange.State.Route[0].RemainingSeconds -eq 1) 'A change to remaining time alone was lost.'
    Invoke-StateCommand $writer 'route unavailable'
    Invoke-StateCommand $writer 'lights-unavailable'
    Invoke-StateCommand $writer 'frame 31 3 placement-first 0'
    $unavailable = Read-StateMessage $reader 0x11 12
    Assert-State ($null -eq $unavailable.State.Route -and $null -eq $unavailable.State.Lights) 'Unavailable sources retained previous values.'
    Invoke-StateCommand $writer 'route size 6001'
    Invoke-StateCommand $writer 'lights 41 2'
    Invoke-StateCommand $writer 'frame 31 3 placement-first 0'
    $large = Read-StateMessage $reader 0x11 12
    Assert-State ($large.State.Route.Count -eq 6001 -and $large.State.Lights.Count -eq 41 -and
        $large.State.Route[6000].RemainingMeters -eq 6000 -and $large.State.Lights[40].State -eq 2) 'The recovering large sources did not arrive completely.'
    Stop-StateReader $reader

    Write-Host 'Checking partial full-state disconnect and isolated reconnection.'
    Invoke-StateCommand $writer 'frame 32 4 placement-first 0'
    $reader = Start-Probe $Receiver $name 'state-partial'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 33 4 speed-first 0'
    Expect-Line $reader 'partial 16384'
    Invoke-StateCommand $writer 'fill'
    Invoke-StateCommand $writer 'truck Reconnected'
    Invoke-StateCommand $writer 'route size 2'
    Invoke-StateCommand $writer 'lights 3 32'
    Invoke-StateCommand $writer 'frame 40 7 placement-first 1'
    Send-Command $reader 'resume'
    Expect-Line $reader 'disconnected'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 41 6 speed-first 0'
    $reconnected = Read-StateMessage $reader 0x10
    Assert-State ($reconnected.State.Truck -ceq 'Reconnected' -and $reconnected.State.Route.Count -eq 2 -and
        $reconnected.State.Lights[0].State -eq 32 -and $reconnected.State.Telemetry.SimulationTime -eq 41) 'The reconnect did not deliver an independent full state.'

    Write-Host 'Checking size limit, recovery, and SDK callback failure.'
    Invoke-StateCommand $writer 'route size 9000'
    Invoke-StateCommand $writer 'frame 42 6 speed-first 0'
    Expect-Line $reader 'disconnected'
    Expect-SourceLog $writer 'Game pipe message exceeds 128 KiB'
    Invoke-StateCommand $writer 'check-closed'
    Invoke-StateCommand $writer 'route size 1'
    Invoke-StateCommand $writer 'frame 43 6 placement-first 0'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 44 6 placement-first 0'
    $recovered = Read-StateMessage $reader 0x10
    Assert-State ($recovered.State.Route.Count -eq 1) 'The pipe did not recover from an oversized full state.'
    Invoke-StateCommand $writer 'throw'
    Expect-Line $reader 'disconnected'
    Expect-SourceLog $writer 'Simulated game source failure'
    Invoke-StateCommand $writer 'frame 501 6 placement-first 0'
    Invoke-StateCommand $writer 'check-closed'
    Stop-Receiver $reader
    Stop-StateWriter $writer

    $name = New-PipeName
    $writer = Start-Probe $StateSender $name 'registration-failure'
    Expect-SourceLog $writer 'Could not register a navigation telemetry channel'
    Invoke-StateCommand $writer 'check-closed'
    Stop-StateWriter $writer

    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    $reader = Start-Probe $Receiver $name 'state'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 1 0 placement-first 0'
    $null = Read-StateMessage $reader 0x10
    Invoke-StateCommand $writer 'frame 2 0 placement-first 3'
    Expect-Line $reader 'disconnected'
    Expect-SourceLog $writer 'A player.fined event is missing fine.amount or fine.offence'
    Invoke-StateCommand $writer 'check-closed'
    Stop-Receiver $reader
    Stop-StateWriter $writer

    Test-GameStateProtocolErrors
}

function Test-GameStateProtocolErrors {
    Write-Host 'Checking malformed state messages are rejected before delivery.'
    $prefix = '011000FFFFFFFFFFFF'
    $cases = @(
        @('01110100', 'The first game message must be a full state.'),
        @('0120', 'The first game message must be a full state.'),
        @('0100', 'The first game message must be a full state.'),
        @("${prefix}_$prefix", 'A full game state was already received on this connection.'),
        @("${prefix}_011100", 'Invalid game state update mask.'),
        @("${prefix}_011110", 'Invalid game state update mask.'),
        @("${prefix}_01110103", 'Invalid game telemetry status.'),
        @("${prefix}_011103000100FF", 'Invalid UTF-8 in a game message.'),
        @("${prefix}_011103000200FF", 'Game message ended before its fields were complete.'),
        @("${prefix}_0111010000", 'Unexpected trailing bytes in a game message.'),
        @("${prefix}_011108010002$('00' * 36)", 'Invalid game light identity flag.'),
        @("${prefix}_0121", 'Unsupported game pipe message type: 33.')
    )
    foreach ($case in $cases) {
        $name = New-PipeName
        $writer = Start-Probe $Sender $name "raw-$($case[0])"
        $reader = Start-Probe $Receiver $name 'state'
        Expect-Line $reader 'connected'
        Expect-Line $writer 'written'
        if ($case[0].Contains('_')) {
            $valid = Read-StateMessage $reader 0x10
            Expect-Wire $valid $prefix
        }
        Expect-Line $reader 'disconnected'
        Expect-Line $reader "error InvalidDataException $($case[1])"
        Expect-Line $reader 'stopped'
        Wait-Exit $reader 1
        Stop-StateWriter $writer
    }
}
