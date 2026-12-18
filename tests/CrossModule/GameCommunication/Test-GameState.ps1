function Invoke-StateCommand([Diagnostics.Process]$Writer, [string]$Command) {
    Send-Command $Writer $Command
    Expect-Line $Writer 'ok'
}

function Assert-State([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Read-StateMessage([Diagnostics.Process]$Reader, [int]$Type, [int]$Mask = 0, [int]$Partial = 0, [int]$Size = 0) {
    $line = Read-Line $Reader
    if (-not $line.StartsWith('{')) { throw "Expected a game state message, got $line." }
    $message = ConvertFrom-Json $line
    Assert-State ($message.Type -eq $Type -and $message.Mask -eq $Mask -and $message.Partial -eq $Partial) `
        "Unexpected type or masks: $($message.Type), $($message.Mask), $($message.Partial)."
    if ($Size -ne 0) {
        Assert-State ($message.Size -eq $Size) "Expected $Size wire bytes, got $($message.Size)."
    }
    return $message
}

function Expect-Wire($Message, [string]$Hex) {
    $actual = '03{0:X2}{1}' -f [int]$Message.Type, $Message.Wire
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

function Start-StateReader([string]$Name, [string]$Mode = 'state', [string]$Sample) {
    $reader = Start-Probe $Receiver $Name $Mode $Sample
    Expect-Line $reader 'connected'
    return $reader
}

function Get-ProbeProfile([Diagnostics.Process]$Writer, [string]$Phase) {
    Send-Command $Writer 'profile'
    $line = Read-Line $Writer
    Expect-Line $Writer 'ok'
    if ($line -notmatch '^profile (\d+) (\d+) (\d+) (\d+) (\d+) (\d+) (\d+)$') {
        throw "Unexpected profiling output: $line"
    }
    $profile = [pscustomobject]@{
        Events = [long]$Matches[1]; Channels = [long]$Matches[2]
        Full = [long]$Matches[3]; Updates = [long]$Matches[4]; Bytes = [long]$Matches[5]
        CollectNs = [long]$Matches[6]; EncodeNs = [long]$Matches[7]
    }
    Write-Host "$Phase - event callbacks $($profile.Events), channel callbacks $($profile.Channels), full encodes $($profile.Full), update encodes $($profile.Updates), collection ns $($profile.CollectNs), encoding ns $($profile.EncodeNs), sent bytes $($profile.Bytes)"
    return $profile
}

function Assert-RouteNode($Actual, $Expected) {
    Assert-State ([string]$Actual.Uid -ceq [string]$Expected.uid -and
        [single]$Actual.RemainingMeters -eq [single]$Expected.distanceToEndMeters -and
        [single]$Actual.RemainingSeconds -eq [single]$Expected.timeToEndSeconds) "Route node $($Expected.uid) changed."
}

function Format-RouteCommand($Nodes) {
    $culture = [Globalization.CultureInfo]::InvariantCulture
    return 'route nodes ' + (($Nodes | ForEach-Object {
        [string]::Format($culture, '{0} {1} {2}', $_.uid, $_.distanceToEndMeters, $_.timeToEndSeconds)
    }) -join ' ')
}

function Test-FrameCommit {
    Write-Host 'Checking first-frame gating, reported fields, and frame commits.'
    $name = New-PipeName
    $reader = Start-Probe $Receiver $name 'state'
    $writer = Start-Probe $StateSender $name
    Invoke-StateCommand $writer 'check-closed'
    Invoke-StateCommand $writer 'frame 1 skip placement-first 1 skip'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 1 skip placement-first 0 skip'
    $full = Read-StateMessage $reader 0x10
    Expect-Wire $full '0310010400010001000000000000000200010500000000000000000006000000000000000000'
    $state = $full.State
    Assert-State ($state.Telemetry.Paused -and -not $state.Truck.Known -and
        -not $state.Route.Known -and -not $state.Lights.Known -and
        -not $state.Telemetry.Speed.Known -and -not $state.Telemetry.Placement.Known) 'The initial paused snapshot must omit unreported values.'

    Invoke-StateCommand $writer 'truck Old'
    Invoke-StateCommand $writer 'truck unicode'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'route empty'
    Invoke-StateCommand $writer 'frame 2 missing placement-first 0'
    $update = Read-StateMessage $reader 0x11 15
    $state = $update.State
    Assert-State (-not $state.Telemetry.Paused -and $state.Telemetry.SimulationTime -eq 2 -and
        $state.Truck.Value -ceq [string][char]0x8F66 -and $state.Route.Known -and
        $null -ne $state.Route.Value -and $state.Route.Value.Count -eq 0 -and
        $state.Lights.Known -and $null -eq $state.Lights.Value -and
        $state.Telemetry.Speed.Known -and $null -eq $state.Telemetry.Speed.Value -and
        $state.Telemetry.Placement.Value.X -eq 100.25 -and $state.Telemetry.Placement.Value.Y -eq -12.5 -and
        $state.Telemetry.Placement.Value.Z -eq 7.125 -and $state.Telemetry.Placement.Value.Heading -eq 0.25) 'First reports must preserve empty lists, unavailable fields, and copied placement.'

    Invoke-StateCommand $writer 'frame 2 0 speed-first 0 skip'
    $zero = Read-StateMessage $reader 0x11 1
    Assert-State ($zero.State.Telemetry.Speed.Known -and $zero.State.Telemetry.Speed.Value -eq 0) 'Zero speed must recover a missing channel.'

    Invoke-StateCommand $writer 'truck absent'
    Invoke-StateCommand $writer 'frame 2 skip speed-first 0 skip'
    $absent = Read-StateMessage $reader 0x11 2
    Assert-State ($absent.State.Truck.Known -and $absent.State.Truck.Value -ceq '' -and $absent.State.Telemetry.Speed.Value -eq 0) 'Truck removal must preserve zero speed.'
    Invoke-StateCommand $writer 'truck missing'
    Invoke-StateCommand $writer 'pause'
    Invoke-StateCommand $writer 'frame 2 skip speed-first 0 skip'
    $paused = Read-StateMessage $reader 0x11 3
    Assert-State ($paused.State.Telemetry.Paused -and $paused.State.Telemetry.Speed.Value -eq 0 -and
        $paused.State.Truck.Known -and $null -eq $paused.State.Truck.Value -and
        $paused.State.Route.Value.Count -eq 0) 'Pause and a missing truck name must preserve previous channels and lists.'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'frame 2 skip speed-first 0 skip'
    $resumed = Read-StateMessage $reader 0x11 1
    Assert-State (-not $resumed.State.Telemetry.Paused -and $resumed.State.Telemetry.Speed.Value -eq 0) 'Resume must preserve zero speed.'

    Invoke-StateCommand $writer 'frame 2 missing speed-first 0 skip'
    $missing = Read-StateMessage $reader 0x11 1 0 8
    Expect-Wire $missing '0311010001000480'
    Assert-State ($null -eq $missing.State.Telemetry.Speed.Value -and $missing.State.Telemetry.Placement.Value.X -eq 100.25 -and
        $missing.State.Route.Value.Count -eq 0) 'A missing speed must preserve placement and route.'

    Invoke-StateCommand $writer 'truck Intermediate'
    Invoke-StateCommand $writer 'truck Latest'
    Invoke-StateCommand $writer 'route size 2'
    Invoke-StateCommand $writer 'frame 3 -4 placement-first 2 105.5'
    foreach ($i in 1, 2) {
        $fine = Read-StateMessage $reader 0x20
        Assert-State ($fine.Fine.SimulationTime -eq 3 -and $fine.Fine.Amount -eq -5000000000 -and
            $fine.Fine.Offence -ceq 'speeding' -and $fine.Fine.Telemetry.SimulationTime -eq 2 -and
            $fine.Fine.Telemetry.Placement.Value.X -eq 100.25 -and $null -eq $fine.Fine.Telemetry.Speed.Value -and
            $null -eq $fine.State.Truck.Value -and $fine.State.Route.Value.Count -eq 0) "Fine $i used uncommitted state."
    }
    $merged = Read-StateMessage $reader 0x11 7
    Assert-State ($merged.State.Truck.Value -ceq 'Latest' -and $merged.State.Telemetry.Speed.Value -eq -4 -and
        $merged.State.Telemetry.Placement.Value.X -eq 105.5 -and $merged.State.Route.Value.Count -eq 2) 'The game frame did not merge both channel changes with the latest configuration and route.'
    Invoke-StateCommand $writer 'frame 4 -5 speed-first 0 107.5'
    $reverse = Read-StateMessage $reader 0x11 1
    Assert-State ($reverse.State.Telemetry.Speed.Value -eq -5 -and $reverse.State.Telemetry.Placement.Value.X -eq 107.5) 'Speed-first callbacks did not produce the same fields.'
    Invoke-StateCommand $writer 'truck Intermediate'
    Invoke-StateCommand $writer 'truck Latest'
    Invoke-StateCommand $writer 'pause'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'frame 4 -5 placement-first 0 107.5'
    Invoke-StateCommand $writer 'frame 5 -5 speed-first 0 107.5'
    $afterUnchanged = Read-StateMessage $reader 0x11 1 0 16
    Assert-State ($afterUnchanged.State.Telemetry.SimulationTime -eq 5) 'A frame that changed back to the same state must not send an update.'
    Invoke-StateCommand $writer 'frame 5 skip placement-first 0 missing'
    $missingPosition = Read-StateMessage $reader 0x11 1 0 8
    Assert-State ($missingPosition.State.Telemetry.Placement.Known -and $null -eq $missingPosition.State.Telemetry.Placement.Value -and
        $missingPosition.State.Telemetry.Speed.Value -eq -5) 'A missing placement must preserve the last speed.'
    Stop-StateReader $reader
    Stop-StateWriter $writer
}

function Test-IndependentRouteStartup {
    Write-Host 'Checking SDK route startup when the nearby prefab scan fails.'
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name 'missing-nearby-prefabs'
    Expect-SourceLog $writer 'Failed to find base_ctrl::some_nearby_kdop_items pattern'
    Invoke-StateCommand $writer 'route nodes 91 250 12 92 0 0'
    Invoke-StateCommand $writer 'lights 3 8'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'frame 1 missing placement-first 0 skip'
    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'frame 2 skip placement-first 0 skip'
    $full = Read-StateMessage $reader 0x10
    $route = $full.State.Route.Value
    Assert-State ($route.Count -eq 2 -and $route[0].Uid -eq 91 -and $route[0].RemainingMeters -eq 250 -and
        $route[0].RemainingSeconds -eq 12 -and $route[1].Uid -eq 92 -and
        $full.State.Lights.Known -and $null -eq $full.State.Lights.Value) 'A nearby prefab scan failure must preserve the SDK route and mark lights unavailable.'
    Assert-State ($full.State.Telemetry.Speed.Known -and $null -eq $full.State.Telemetry.Speed.Value -and
        -not $full.State.Telemetry.Placement.Known -and -not $full.State.Truck.Known) 'The full state must distinguish unreported items from explicitly unavailable ones.'
    Stop-StateReader $reader
    Stop-StateWriter $writer
}

function Test-ListUpdates {
    Write-Host 'Checking offline state, exact route suffixes, and light position patches.'
    $fixturePath = Join-Path $PSScriptRoot '../../LinkEts2Nav.UnitTests/Fixtures/Replay/duplicate-sdk-node.json'
    $nodes = @((Get-Content -Raw -LiteralPath $fixturePath | ConvertFrom-Json).nodeLists[0])
    Assert-State (@($nodes[1..($nodes.Count - 1)] | Group-Object uid | Where-Object Count -gt 1).Count -gt 0) 'The retained route fixture must contain a repeated UID.'
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    Invoke-StateCommand $writer 'truck Old'
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'route size 3'
    Invoke-StateCommand $writer 'lights 3 2'
    Invoke-StateCommand $writer 'frame 10 1 placement-first 0'
    Invoke-StateCommand $writer 'truck Latest'
    Invoke-StateCommand $writer (Format-RouteCommand $nodes)
    Invoke-StateCommand $writer 'lights 3 8'
    Invoke-StateCommand $writer 'frame 20 2 placement-first 1'
    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'truck Pending'
    Invoke-StateCommand $writer 'frame 30 3 speed-first 1'
    $full = Read-StateMessage $reader 0x10
    Assert-State ($full.State.Truck.Value -ceq 'Latest' -and $full.State.Telemetry.SimulationTime -eq 20 -and
        $full.State.Telemetry.Speed.Value -eq 2 -and $full.State.Route.Value.Count -eq $nodes.Count) 'The first fine must send the previous frame full state before the event.'
    for ($i = 0; $i -lt $nodes.Count; ++$i) { Assert-RouteNode $full.State.Route.Value[$i] $nodes[$i] }
    $lights = $full.State.Lights.Value
    Assert-State ($lights.Count -eq 3 -and $lights[0].X -eq 1024 -and $lights[1].X -eq 1025 -and
        $lights[0].Y -eq 5 -and $lights[0].Z -eq -1529 -and
        $lights[0].Qx -eq 0.25 -and $lights[0].Qy -eq 0.5 -and $lights[0].Qz -eq 0.75 -and $lights[0].Qw -eq 1 -and
        [string]$lights[0].Identity.PrefabUid -ceq '17293822569102704641' -and
        $lights[0].Identity.Id -eq 4026531847 -and $lights[1].Identity.Id -eq 4026531847 -and
        $null -eq $lights[2].Identity -and $lights[0].State -eq 8 -and $lights[0].TimeRemaining -eq 12.5) 'Signal light identity, placement, deduplication, state, or gate filtering changed.'
    $fine = Read-StateMessage $reader 0x20
    Assert-State ($fine.Fine.SimulationTime -eq 30 -and $fine.Fine.Telemetry.SimulationTime -eq 20 -and
        $fine.State.Truck.Value -ceq 'Latest') 'The reconnect fine must use the old full state.'
    $update = Read-StateMessage $reader 0x11 3
    Assert-State ($update.State.Truck.Value -ceq 'Pending' -and $update.State.Telemetry.SimulationTime -eq 30) 'The pending truck must first appear in the frame update.'

    Invoke-StateCommand $writer 'route trim 1'
    Invoke-StateCommand $writer 'frame 30 3 placement-first 0'
    $suffix = Read-StateMessage $reader 0x11 4 4 6
    Expect-Wire $suffix '031104040100'
    Assert-State ($suffix.State.Route.Value.Count -eq $nodes.Count - 1) 'Route trim used an incorrect length.'
    for ($i = 1; $i -lt $nodes.Count; ++$i) { Assert-RouteNode $suffix.State.Route.Value[$i - 1] $nodes[$i] }
    Invoke-StateCommand $writer "route size $($nodes.Count - 1)"
    Invoke-StateCommand $writer 'frame 31 3 placement-first 0'
    $reroute = Read-StateMessage $reader 0x11 5
    Assert-State ([string]$reroute.State.Route.Value[0].Uid -ceq '17293822569102704640') 'The equal-length reroute must replace the route and preserve the high UID bit.'
    $newTimes = foreach ($node in $reroute.State.Route.Value) {
        [pscustomobject]@{ uid = $node.Uid; distanceToEndMeters = $node.RemainingMeters; timeToEndSeconds = $node.RemainingSeconds + 1 }
    }
    Invoke-StateCommand $writer (Format-RouteCommand $newTimes)
    Invoke-StateCommand $writer 'frame 31 3 speed-first 0'
    $timeChange = Read-StateMessage $reader 0x11 4
    Assert-State ($timeChange.State.Route.Value[0].RemainingSeconds -eq 1) 'A change to remaining route time alone was lost.'

    Invoke-StateCommand $writer 'light-value 1 2 6.25'
    Invoke-StateCommand $writer 'frame 31 3 speed-first 0'
    $patch = Read-StateMessage $reader 0x11 8 8 16
    Assert-State ($patch.State.Lights.Value[0].State -eq 8 -and $patch.State.Lights.Value[1].State -eq 2 -and
        $patch.State.Lights.Value[1].TimeRemaining -eq 6.25 -and $patch.State.Lights.Value[1].X -eq 1025) 'The lamp patch must affect only the indexed light.'
    Invoke-StateCommand $writer 'swap-prefab-lights'
    Invoke-StateCommand $writer 'frame 31 3 speed-first 0'
    $reordered = Read-StateMessage $reader 0x11 8
    Assert-State ($reordered.State.Lights.Value[0].X -eq 1025 -and $reordered.State.Lights.Value[1].X -eq 1024) 'Light position order must trigger a full replacement.'
    Invoke-StateCommand $writer 'route unavailable'
    Invoke-StateCommand $writer 'lights-unavailable'
    Invoke-StateCommand $writer 'frame 31 3 placement-first 0'
    $unavailable = Read-StateMessage $reader 0x11 12
    Assert-State ($unavailable.State.Route.Known -and $null -eq $unavailable.State.Route.Value -and
        $unavailable.State.Lights.Known -and $null -eq $unavailable.State.Lights.Value) 'Unavailable sources retained previous values.'
    Invoke-StateCommand $writer 'route empty'
    Invoke-StateCommand $writer 'lights 0 2'
    Invoke-StateCommand $writer 'frame 31 3 placement-first 0'
    $empty = Read-StateMessage $reader 0x11 12
    Assert-State ($null -ne $empty.State.Route.Value -and $empty.State.Route.Value.Count -eq 0 -and
        $null -ne $empty.State.Lights.Value -and $empty.State.Lights.Value.Count -eq 0) 'Explicitly empty lists must recover from unavailable sources.'
    Stop-StateReader $reader
    Stop-StateWriter $writer
}

function Test-ConnectionAndTraffic {
    Write-Host 'Checking traffic volume, independent reconnects, and oversized state recovery.'
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'route size 6001'
    Invoke-StateCommand $writer 'lights 41 2'
    Invoke-StateCommand $writer 'frame 1 10 placement-first 0'
    $offline = Get-ProbeProfile $writer 'Offline'
    Assert-State ($offline.Full -eq 0 -and $offline.Updates -eq 0 -and $offline.Bytes -eq 0) 'Offline frames must not encode or send messages.'

    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'frame 2 10 speed-first 0'
    $large = Read-StateMessage $reader 0x10
    Assert-State ($large.State.Route.Value.Count -eq 6001 -and $large.State.Lights.Value.Count -eq 41 -and
        $large.State.Route.Value[6000].RemainingMeters -eq 6000 -and
        $large.State.Lights.Value[40].State -eq 2) 'The large full state was incomplete.'
    $first = Get-ProbeProfile $writer 'First connection'
    Assert-State ($first.Full -eq 1 -and $first.Updates -eq 0 -and $first.Bytes -eq $large.Size) 'A connection must encode exactly one full snapshot.'
    Invoke-StateCommand $writer 'reset-profile'
    for ($time = 3; $time -le 12; ++$time) {
        Invoke-StateCommand $writer "frame $time 10 placement-first 0"
        $tick = Read-StateMessage $reader 0x11 1 0 16
        Assert-State ($tick.State.Telemetry.SimulationTime -eq $time -and $tick.State.Telemetry.Speed.Value -eq 10) "Wrong telemetry at tick $time."
    }
    Invoke-StateCommand $writer 'frame 13 11 speed-first 0'
    $speed = Read-StateMessage $reader 0x11 1 0 22
    Assert-State ($speed.State.Telemetry.Speed.Value -eq 11) 'The changed speed was not applied.'
    Invoke-StateCommand $writer 'frame 14 10 speed-first 0'
    $null = Read-StateMessage $reader 0x11 1 0 22
    $steady = Get-ProbeProfile $writer 'Connected deltas'
    Assert-State ($steady.Full -eq 0 -and $steady.Updates -eq 12 -and $steady.Bytes -eq 204 -and
        $steady.Events -eq 24 -and $steady.Channels -eq 2) 'Time and speed deltas must remain small and callbacks must follow SDK change-only registration.'
    Stop-StateReader $reader

    Invoke-StateCommand $writer 'reset-profile'
    Invoke-StateCommand $writer 'frame 15 15 speed-first 0'
    Invoke-StateCommand $writer 'frame 16 15 placement-first 1'
    $offline = Get-ProbeProfile $writer 'Disconnected'
    Assert-State ($offline.Full -eq 0 -and $offline.Updates -eq 0 -and $offline.Bytes -eq 0) 'Disconnected frames and fines must not encode messages.'
    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'frame 17 15 placement-first 0'
    $reconnected = Read-StateMessage $reader 0x10
    Assert-State ($reconnected.State.Telemetry.Speed.Value -eq 15) 'The reconnect must include the latest offline value.'
    Invoke-StateCommand $writer 'frame 17 10 speed-first 0'
    $restored = Read-StateMessage $reader 0x11 1
    Assert-State ($restored.State.Telemetry.Speed.Value -eq 10) 'Deltas must compare with the new connection baseline.'
    $second = Get-ProbeProfile $writer 'Reconnect'
    Assert-State ($second.Full -eq 1 -and $second.Updates -eq 1) 'The reconnect must encode exactly one full snapshot.'
    Stop-StateReader $reader

    Invoke-StateCommand $writer 'frame 32 4 placement-first 0'
    $reader = Start-StateReader $name 'state-partial'
    Invoke-StateCommand $writer 'frame 33 4 speed-first 0'
    Expect-Line $reader 'partial 16384'
    Invoke-StateCommand $writer 'fill'
    Invoke-StateCommand $writer 'truck Reconnected'
    Invoke-StateCommand $writer 'route size 2'
    Invoke-StateCommand $writer 'lights 3 32'
    Invoke-StateCommand $writer 'frame 940 7 placement-first 1'
    Send-Command $reader 'resume'
    Expect-Line $reader 'disconnected'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 941 6 speed-first 0'
    $afterPartial = Read-StateMessage $reader 0x10
    Assert-State ($afterPartial.State.Truck.Value -ceq 'Reconnected' -and $afterPartial.State.Route.Value.Count -eq 2 -and
        $afterPartial.State.Lights.Value[0].State -eq 32 -and $afterPartial.State.Telemetry.SimulationTime -eq 941) 'The reconnect mixed in data from a partially read full state.'

    Invoke-StateCommand $writer 'route size 9000'
    Invoke-StateCommand $writer 'frame 942 6 speed-first 0'
    Expect-Line $reader 'disconnected'
    Expect-SourceLog $writer 'Game pipe message exceeds 128 KiB'
    Invoke-StateCommand $writer 'check-closed'
    Invoke-StateCommand $writer 'route size 1'
    Invoke-StateCommand $writer 'frame 943 6 placement-first 0'
    Expect-Line $reader 'connected'
    Invoke-StateCommand $writer 'frame 944 6 placement-first 0'
    $recovered = Read-StateMessage $reader 0x10
    Assert-State ($recovered.State.Route.Value.Count -eq 1) 'The pipe did not recover from an oversized full state.'
    Invoke-StateCommand $writer 'throw'
    Expect-Line $reader 'disconnected'
    Expect-SourceLog $writer 'Simulated game source failure'
    Invoke-StateCommand $writer 'frame 945 6 placement-first 0'
    Invoke-StateCommand $writer 'check-closed'
    Stop-Receiver $reader
    Stop-StateWriter $writer
}

function Test-SdkFailures {
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name 'registration-failure'
    Expect-SourceLog $writer 'Could not register a navigation telemetry channel'
    Invoke-StateCommand $writer 'check-closed'
    Stop-StateWriter $writer

    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    Invoke-StateCommand $writer 'frame 1 skip placement-first 0 skip'
    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'frame 1 skip placement-first 0 skip'
    $null = Read-StateMessage $reader 0x10
    Invoke-StateCommand $writer 'frame 2 skip placement-first 3 skip'
    Expect-Line $reader 'disconnected'
    Expect-SourceLog $writer 'A player.fined event is missing fine.amount'
    Invoke-StateCommand $writer 'check-closed'
    Stop-Receiver $reader
    Stop-StateWriter $writer
}

function Test-GameStateProtocolErrors {
    Write-Host 'Checking malformed state messages are rejected before delivery.'
    & $Receiver --check-decoder-atomicity
    if ($LASTEXITCODE -ne 0) { throw 'The game state decoder did not apply changes atomically.' }
    $telemetry = '0400010001000000000000000200010500000000000000000006000000000000000000'
    $full = "031001$telemetry"
    $routeAndLights = "03100D${telemetry}0200$('00' * 32)0200$('00' * 74)"
    $validLightPatch = '0000080000000000803F'
    $badLightPatch = '02000200000000000000'
    $cases = @(
        @('03110100', 'The first game message must be a full state.'),
        @('0320', 'The first game message must be a full state.'),
        @('0300', 'The first game message must be a full state.'),
        @('031000', 'Invalid full game state group mask.'),
        @('0310010100020001', 'Full game telemetry is missing required fields.'),
        @("${full}_$full", 'A full game state was already received on this connection.'),
        @("${full}_03110000", 'Invalid game state update group mask.'),
        @("${full}_03114000", 'Invalid game state update group mask.'),
        @("${full}_03110104", 'Invalid game state list update mask.'),
        @("${full}_03110101", 'Invalid game state list update mask.'),
        @("${full}_031101000000", 'Invalid game telemetry field count.'),
        @("${full}_031101000100FE7F", 'Invalid game telemetry field identifier.'),
        @("${full}_0311010001000580", 'Invalid game telemetry field identifier.'),
        @("${full}_0311010001000180", 'Invalid game telemetry field identifier.'),
        @("${full}_0311010002000400040000000480", 'Duplicate game telemetry field.'),
        @("${full}_0311010001006A800A01000000", 'Invalid game telemetry trailer index.'),
        @("${full}_0311010001006A80000E000000", 'Invalid SDK field index.'),
        @("${full}_0311010002006A8000010000006A800001000000", 'Duplicate game telemetry field.'),
        @("${full}_031101000100020003", 'Invalid game telemetry pause flag.'),
        @("${full}_03110200010001000A0100FF", 'Invalid UTF-8 in a game message.'),
        @("${full}_03110200010001000A0200FF", 'Game message ended before its fields were complete.'),
        @("${full}_03110200010002000A0100410A010042", 'Duplicate game configuration attribute.'),
        @("${full}_0311020002000000000000", 'Duplicate game vehicle configuration.'),
        @("${full}_03110200010001003C01", 'Game configuration attribute has the wrong scope.'),
        @("${full}_03110200010002001F0E000000$('00' * 12)1E0E000000", 'Game wheel configuration index is outside its reported wheel count.'),
        @("${full}_03110200010001001F00000000$('00' * 12)", 'Game wheel configuration index is outside its reported wheel count.'),
        @("${full}_031102000100000000", 'Unexpected trailing bytes in a game message.'),
        @("${full}_03110800010002$('00' * 36)", 'Invalid game light identity flag.'),
        @("${full}_031104040100", 'Invalid game route prefix removal.'),
        @("${full}_031108080100$validLightPatch", 'Invalid game light patch count.'),
        @("${routeAndLights}_031104040200", 'Invalid game route prefix removal.'),
        @("${routeAndLights}_031108080200$validLightPatch$badLightPatch", 'Invalid or duplicate game light patch index.'),
        @("${routeAndLights}_031108080200$validLightPatch$validLightPatch", 'Invalid or duplicate game light patch index.'),
        @("${full}_0326", 'Unsupported game pipe message type: 38.')
    )
    foreach ($case in $cases) {
        $name = New-PipeName
        $writer = Start-Probe $Sender $name "raw-$($case[0])"
        $reader = Start-StateReader $name
        Expect-Line $writer 'written'
        if ($case[0].Contains('_')) {
            $valid = Read-StateMessage $reader 0x10
            if ($case[0].StartsWith($full + '_')) { Expect-Wire $valid $full }
        }
        Expect-Line $reader 'disconnected'
        Expect-Line $reader "error InvalidDataException $($case[1])"
        Expect-Line $reader 'stopped'
        Wait-Exit $reader 1
        Stop-StateWriter $writer
    }
}

function Test-GameStateCommunication {
    Test-FrameCommit
    Test-IndependentRouteStartup
    Test-ListUpdates
    Test-ConnectionAndTraffic
    Test-SdkFailures
    . "$PSScriptRoot/Test-GameProtocolV3.ps1"
    Test-V3CapacityAndIndices
    Test-V3EventsAndAvailability
    Test-GameStateProtocolErrors
}
