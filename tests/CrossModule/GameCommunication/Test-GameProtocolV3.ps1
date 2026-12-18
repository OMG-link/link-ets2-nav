function Get-V3SdkFields([string]$Header, [string]$MacroPattern) {
    $pattern = '(?m)(?:(?<doc>/\*\*(?:(?!\*/)[\s\S])*?\*/)\s*)?^#define\s+SCS_TELEMETRY_(?<macro>' +
        $MacroPattern + ')\s+"(?<name>[^"]+)"'
    foreach ($match in [regex]::Matches($Header, $pattern)) {
        $declaration = [regex]::Match($match.Groups['doc'].Value, 'Type:\s+(?:(?<indexed>indexed)\s+)?(?<type>\w+)')
        [pscustomobject]@{ Name = $match.Groups['name'].Value; Macro = $match.Groups['macro'].Value
            Type = $declaration.Groups['type'].Value; Indexed = $declaration.Groups['indexed'].Success }
    }
}

function Read-V3Schema([string[]]$FieldTable) {
    $fork = Join-Path $PSScriptRoot '../../../dependencies/ets2la-plugin'
    $channelRows = @{}
    $attributeRows = @{}
    $events = @{}
    $limits = @{}
    if (-not $FieldTable) {
        $FieldTable = Get-Content -LiteralPath (Join-Path $fork 'src/navigation_game_fields.inc')
    }
    foreach ($line in $FieldTable) {
        if ($line -match '^CHANNEL\(0x([0-9A-F]+), (\w+), "([^"]+)", (\w+), (\w+)\)$') {
            $channelRows.Add($Matches[3], [pscustomobject]@{ Id = [Convert]::ToInt32($Matches[1], 16)
                Scope = $Matches[2]; Type = $Matches[4]; Indices = $Matches[5] })
        } elseif ($line -match '^ATTRIBUTE\(0x([0-9A-F]+), (\w+), "([^"]+)", (\w+), (\w+)\)$') {
            $attributeRows.Add($Matches[3], [pscustomobject]@{ Id = [Convert]::ToInt32($Matches[1], 16)
                Scope = $Matches[2]; Type = $Matches[4]; Indices = $Matches[5] })
        } elseif ($line -match '^EVENT_FIELD\(0x([0-9A-F]+), "([^"]+)", "([^"]+)", (\w+)\)$') {
            $events[$Matches[2]] += @([pscustomobject]@{ Name = $Matches[3]; Type = $Matches[4] })
        } elseif ($line -match '^LIMIT\((\w+), (\d+)\)$') {
            $limits.Add($Matches[1], [int]$Matches[2])
        }
    }
    $sdk = Join-Path $fork 'vendor/scs_sdk/include'
    $types = @{ bool = 'Bool'; s32 = 'S32'; u32 = 'U32'; s64 = 'S64'; u64 = 'U64'; float = 'Float'
        fvector = 'FVector'; fplacement = 'FPlacement'; dplacement = 'DPlacement'; string = 'Text' }
    $sdkTypeIds = @{}
    $valueHeader = Get-Content -Raw -LiteralPath (Join-Path $sdk 'scssdk_value.h')
    foreach ($match in [regex]::Matches($valueHeader, 'SCS_VALUE_TYPE_(\w+)\s*=\s*(\d+);')) {
        $sdkTypeIds.Add($match.Groups[1].Value, [int]$match.Groups[2].Value)
    }

    $expectedChannels = @{}
    $channelsByMacro = @{}
    foreach ($file in 'common_channels', 'truck_common_channels', 'trailer_common_channels', 'job_common_channels') {
        $header = Get-Content -Raw -LiteralPath (Join-Path $sdk "common/scssdk_telemetry_$file.h")
        foreach ($field in Get-V3SdkFields $header '\w*CHANNEL_\w+') {
            if ($field.Name -ceq 'truck.adblue.consumption.average') { continue }
            if (-not $field.Type -and $field.Macro.StartsWith('TRAILER_CHANNEL_')) {
                # The trailer header groups shared channels by their truck counterparts.
                $truck = $channelsByMacro[$field.Macro.Replace('TRAILER_CHANNEL_', 'TRUCK_CHANNEL_')]
                if ($truck) {
                    $field.Type = $truck.Type
                    $field.Indexed = $truck.Indexed
                } elseif ($field.Name -ceq 'trailer.wear.body') {
                    # The SDK gives the name only. Keep the established float scalar contract explicit.
                    $field.Type = 'float'
                }
            }
            $channelsByMacro.Add($field.Macro, $field)
            $expectedChannels.Add($field.Name, $field)
        }
    }
    $configHeader = Get-Content -Raw -LiteralPath (Join-Path $sdk 'common/scssdk_telemetry_common_configs.h')
    $expectedAttributes = @(Get-V3SdkFields $configHeader 'CONFIG_ATTRIBUTE_\w+')
    $eventHeader = Get-Content -Raw -LiteralPath (Join-Path $sdk 'common/scssdk_telemetry_common_gameplay_events.h')
    $eventTypes = @{}
    foreach ($field in Get-V3SdkFields $eventHeader 'GAMEPLAY_EVENT_ATTRIBUTE_\w+') {
        $eventTypes.Add($field.Name, $types[$field.Type])
    }

    $gameHeader = Get-Content -Raw -LiteralPath (Join-Path $sdk 'eurotrucks2/scssdk_telemetry_eut2.h')
    $wheelLimit = [regex]::Match($gameHeader, 'maximum number of supported wheel channels to (\d+)')
    $trailerLimit = [regex]::Match($configHeader, '#define\s+SCS_TELEMETRY_trailers_count\s+(\d+)')
    Assert-State ($wheelLimit.Success -and $trailerLimit.Success) 'Missing SDK wheel channel or trailer limit.'
    $wheelSlots = [int]$wheelLimit.Groups[1].Value
    $trailerSlots = [int]$trailerLimit.Groups[1].Value
    # The SDK represents the H-shifter selector mask in slot.selectors as an indexed u32.
    Assert-State (@($expectedAttributes | Where-Object {
        $_.Name -ceq 'slot.selectors' -and $_.Type -ceq 'u32' -and $_.Indexed
    }).Count -eq 1) 'Missing SDK H-shifter selector bitmask.'
    Assert-State ($limits.Wheels -eq $wheelSlots -and $limits.Trailers -eq $trailerSlots -and $limits.Selectors -eq 32) 'Incorrect SDK index limits.'
    Assert-State ($channelRows.Count -eq 106 -and $expectedChannels.Count -eq 106 -and
        @($channelRows.Values.Id | Sort-Object -Unique).Count -eq 106) 'The shared SDK channel table is incomplete or has duplicate IDs.'
    Assert-State ($attributeRows.Count -eq 60 -and $expectedAttributes.Count -eq 60 -and
        @($attributeRows.Values.Id | Sort-Object -Unique).Count -eq 60) 'The shared SDK configuration table is incomplete or has duplicate IDs.'

    foreach ($expected in $expectedChannels.Values) {
        $field = $channelRows[$expected.Name]
        Assert-State ($expected.Type -and $types.ContainsKey($expected.Type) -and $null -ne $field -and
            $field.Type -ceq $types[$expected.Type]) "Incorrect SDK channel type for $($expected.Name). SDK type: $($expected.Type)."
        $indices = '0'
        if ($expected.Indexed) {
            $indices = switch -Regex ($expected.Name) {
                '^(truck|trailer)\.wheel\.' { 'Wheels' }
                '^truck\.hshifter\.select$' { 'Selectors' }
                default { throw "Unknown SDK channel index rule for $($expected.Name)." }
            }
        }
        Assert-State ($field.Indices -ceq $indices) "Incorrect SDK channel index rule for $($expected.Name). Expected $indices."
        $expected | Add-Member -NotePropertyName Indices -NotePropertyValue $indices
    }
    foreach ($expected in $expectedAttributes) {
        $field = $attributeRows[$expected.Name]
        Assert-State ($expected.Type -and $types.ContainsKey($expected.Type) -and $null -ne $field -and
            $field.Type -ceq $types[$expected.Type]) "Incorrect SDK configuration type for $($expected.Name). SDK type: $($expected.Type)."
        $indices = if (-not $expected.Indexed) { '0' } elseif ($expected.Name.StartsWith('wheel.')) {
            'ConfiguredWheels'
        } else { 'SdkIndex' }
        Assert-State ($field.Indices -ceq $indices) "Incorrect SDK configuration index rule for $($expected.Name). Expected $indices."
    }
    Assert-State ($events.Count -eq 6) 'The game event table must have six native event types.'
    foreach ($event in $events.Keys) {
        Assert-State ($eventHeader.Contains('"' + $event + '"')) "Unknown SDK event $event."
        foreach ($property in $events[$event]) {
            Assert-State ($eventTypes[$property.Name] -ceq $property.Type) "Incorrect SDK event attribute type for $event/$($property.Name)."
        }
    }
    return [pscustomobject]@{ Channels = $channelRows; Attributes = $attributeRows; SdkChannels = $expectedChannels
        SdkTypes = $sdkTypeIds; WheelSlots = $wheelSlots; TrailerSlots = $trailerSlots }
}

function Assert-V3Value($Value, [string]$Type, [int]$Seed, [string]$Name) {
    $valid = switch ($Type) {
        'Bool' { $Value -eq ($Seed % 2 -ne 0) }
        'U32' { $Value -eq $Seed }
        'S32' { $Value -eq -$Seed }
        'U64' { $Value -eq (6000000000 + $Seed) }
        'S64' { $Value -eq (-5000000000 - $Seed) }
        'Float' { $Value -eq ($Seed + 0.25) }
        'Text' { $Value -ceq "$Name-$Seed" }
        'FVector' { $Value.X -eq ($Seed + 0.25) -and $Value.Y -eq (-$Seed - 0.5) -and $Value.Z -eq ($Seed + 0.75) }
        { $_ -in 'FPlacement', 'DPlacement' } {
            $Value.X -eq ($Seed + 0.25) -and $Value.Y -eq (-$Seed - 0.5) -and $Value.Z -eq ($Seed + 0.75) -and
                $Value.Heading -eq 0.25 -and $Value.Pitch -eq -0.125 -and $Value.Roll -eq 0.375
        }
        default { $false }
    }
    Assert-State $valid "Wrong $Type value for $Name at fixture seed $Seed."
}

function Channel-Key([int]$Id, [int]$Trailer, [uint32]$Index) {
    return "$Id/$Trailer/$Index"
}

function Index-Channels($Message) {
    $values = @{}
    foreach ($entry in $Message.State.Telemetry.Channels) {
        $values.Add((Channel-Key $entry.Id $entry.Trailer $entry.Index), $entry)
    }
    return $values
}

function Verify-V3Config($Actual, $Schema, [string]$Scope, [int]$Seed, [int]$Wheels) {
    Assert-State $Actual.Available "The $Scope configuration is unavailable."
    $values = @{}
    foreach ($entry in $Actual.Attributes) { $values.Add("$($entry.Id)/$($entry.Index)", $entry.Value) }
    $expected = @($Schema.Attributes.GetEnumerator() | Where-Object {
        $_.Value.Scope -eq $Scope -or ($Scope -in 'Truck', 'Trailer' -and $_.Value.Scope -eq 'Vehicle')
    })
    $count = 0
    foreach ($field in $expected) {
        $name = $field.Key
        $schemaField = $field.Value
        $indices = switch ($schemaField.Indices) {
            'ConfiguredWheels' { if ($Wheels) { 0..($Wheels - 1) } }
            'SdkIndex' { 0, 1 }
            default { [uint32]::MaxValue }
        }
        foreach ($i in $indices) {
            ++$count
            $key = "$($schemaField.Id)/$i"
            Assert-State $values.ContainsKey($key) "Missing $Scope attribute $name at index $i."
            if ($name -eq 'wheels.count' -or $name -eq 'selector.count') {
                $value = if ($name -eq 'wheels.count') { $Wheels } else { 2 }
                Assert-State ($values[$key] -eq $value) "Wrong configured $name."
            } else {
                $position = if ($i -eq [uint32]::MaxValue) { 0 } else { $i }
                Assert-V3Value $values[$key] $schemaField.Type ($Seed + $schemaField.Id + $position) $name
            }
        }
    }
    Assert-State ($values.Count -eq $count) "$Scope contains unexpected or duplicate attributes."
}

function Assert-SameDynamicStorage($Message) {
    $profile = $Message.Profile
    Assert-State ($profile.SameState -and $profile.SameChannels -and $profile.SameRoute -and $profile.SameLights) 'A partial update replaced storage in the dynamic copy.'
}

function Write-DecoderProfile([string]$Name, $Samples) {
    $time = $Samples | Measure-Object -Property Nanoseconds -Average -Maximum
    $memory = $Samples | Measure-Object -Property Bytes -Average -Maximum
    Write-Host ('Receiver {0} ({1} messages): decode + commit average {2:F0} ns and {3:F0} bytes; max {4:F0} ns and {5:F0} bytes.' -f
        $Name, $time.Count, $time.Average, $memory.Average, $time.Maximum, $memory.Maximum)
}

function Test-V3CapacityAndIndices {
    Write-Host 'Checking all SDK channels, indexed configurations, and the full-pressure snapshot.'
    $schema = Read-V3Schema
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name 'game-info'
    Invoke-StateCommand $writer 'config truck complete 3 14'
    for ($i = 0; $i -lt 10; ++$i) { Invoke-StateCommand $writer "config trailer.$i complete $($i + 5) 14" }
    Invoke-StateCommand $writer 'config trailer empty'
    Invoke-StateCommand $writer 'config controls complete 31'
    Invoke-StateCommand $writer 'config hshifter complete 32'
    Invoke-StateCommand $writer 'config job complete 33'
    Invoke-StateCommand $writer 'route size 6001'
    Invoke-StateCommand $writer 'lights-owned 41 8'
    Invoke-StateCommand $writer 'start'
    Send-Command $writer 'registrations'
    $expectedRegistrations = @{}
    foreach ($sdkField in $schema.SdkChannels.Values) {
        $indices = switch ($sdkField.Indices) {
            'Wheels' { 0..($schema.WheelSlots - 1) }
            'Selectors' { 0, 1 } # This H-shifter configuration reports two selectors.
            default { [uint32]::MaxValue }
        }
        $names = if ($sdkField.Name.StartsWith('trailer.')) {
            for ($i = 0; $i -lt $schema.TrailerSlots; ++$i) { $sdkField.Name.Insert(8, "$i.") }
        } else { $sdkField.Name }
        foreach ($sdkName in $names) {
            foreach ($index in $indices) { $expectedRegistrations.Add("$sdkName/$index", $schema.SdkTypes[$sdkField.Type]) }
        }
    }
    $registered = @()
    while (($line = Read-Line $writer) -cne 'ok') {
        $parts = $line.Split(' ')
        Assert-State ($parts.Count -eq 3) "Invalid SDK registration record: $line"
        $registration = "$($parts[0])/$($parts[1])"
        Assert-State ($expectedRegistrations.ContainsKey($registration) -and
            $expectedRegistrations[$registration] -eq [int]$parts[2]) "Unexpected SDK channel registration: $line"
        $expectedRegistrations.Remove($registration)
        $nameInSdk = $parts[0]
        $slot = 0
        if ($nameInSdk -match '^trailer\.(\d+)\.(.*)$') {
            $slot = [int]$Matches[1]
            $nameInSdk = 'trailer.' + $Matches[2]
        }
        $field = $schema.Channels[$nameInSdk]
        $registered += [pscustomobject]@{ Id = $field.Id; Name = $nameInSdk; Trailer = $slot
            Index = [uint32]$parts[1]; Type = $field.Type }
    }
    Assert-State ($expectedRegistrations.Count -eq 0) 'The SDK did not register all expanded channels.'
    Invoke-StateCommand $writer 'sample-all'
    Invoke-StateCommand $writer 'frame 50 skip placement-first 0 skip 40 60'
    $offline = Get-ProbeProfile $writer 'v3 pressure offline'
    Assert-State ($offline.Full -eq 0 -and $offline.Bytes -eq 0 -and $offline.Channels -eq $registered.Count) 'Offline pressure must collect all channels without encoding.'
    $reader = Start-StateReader $name 'state-profile' 'v3-capacity-and-indices'
    Invoke-StateCommand $writer 'frame 50 skip placement-first 0 skip 40 60'
    $full = Read-StateMessage $reader 0x10
    $profile = Get-ProbeProfile $writer 'v3 pressure first connection'
    Assert-State ($profile.Full -eq 1 -and $profile.Bytes -eq $full.Size -and $full.Size -lt 131072) 'The complete pressure state did not fit one message.'
    Assert-State ($full.State.Route.Value.Count -eq 6001 -and $full.State.Lights.Value.Count -eq 41 -and
        @($full.State.Lights.Value | Where-Object { $null -ne $_.Identity }).Count -eq 41) 'Pressure must retain all route nodes and owned lights.'
    $game = $full.State.Game
    $pathPart = [string][char]0x6E38 + [char]0x620F
    $savePart = [string][char]0x5B58 + [char]0x6863
    Assert-State ($game.Id -ceq 'eut2' -and $game.Version -ceq '1.62.4.3' -and
        $game.Executable -ceq "C:/$pathPart/bin/win_x64/eurotrucks2.exe" -and $game.Installation -ceq "C:/$pathPart" -and
        $game.UserDirectory -ceq "D:/$savePart/Euro Truck Simulator 2" -and $game.PluginVersion -ceq '1.62.0' -and
        $game.SdkVersion -eq 0x10001 -and $game.GameTelemetryVersion -eq 0x10012) 'Game metadata must preserve UTF-8 paths and separate all three versions.'
    $values = Index-Channels $full
    Assert-State ($values.Count -eq $registered.Count) 'The receiver did not decode all reported channel slots.'
    for ($i = 0; $i -lt $registered.Count; ++$i) {
        $field = $registered[$i]
        $key = Channel-Key $field.Id $field.Trailer $field.Index
        Assert-State $values.ContainsKey($key) "Missing channel $key."
        Assert-V3Value $values[$key].Value $field.Type ($i + 1) $field.Name
    }
    $distance = $schema.Channels['truck.navigation.distance'].Id
    Assert-State ($values[(Channel-Key $distance 0 ([uint32]::MaxValue))].Value -ne $full.State.Route.Value[0].RemainingMeters) 'Panel distance must stay independent of the SDK route node.'
    $configs = @{}
    foreach ($config in $full.State.Vehicles) { $configs[[int]$config.Id] = $config }
    Assert-State ($configs.Count -eq 13) 'The vehicle and control configuration group was incomplete.'
    Verify-V3Config $configs[0] $schema 'Truck' 3 14
    for ($i = 0; $i -lt 10; ++$i) { Verify-V3Config $configs[$i + 1] $schema 'Trailer' ($i + 5) 14 }
    Verify-V3Config $configs[11] $schema 'Controls' 31 14
    Verify-V3Config $configs[12] $schema 'Shifter' 32 14
    Verify-V3Config $full.State.Job $schema 'Job' 33 14

    Invoke-StateCommand $writer 'reset-profile'
    for ($time = 51; $time -le 54; ++$time) {
        Invoke-StateCommand $writer "frame $time skip placement-first 0 skip 40 60"
        $change = Read-StateMessage $reader 0x11 1 0 16
        Assert-State ($change.State.Telemetry.SimulationTime -eq $time) 'The pressure frame time did not advance.'
    }
    $profile = Get-ProbeProfile $writer 'v3 pressure increments'
    Assert-State ($profile.Full -eq 0 -and $profile.Updates -eq 4 -and $profile.Bytes -eq 64) 'Pressure deltas must fit 16 bytes and avoid full encoding.'

    $speedProfiles = foreach ($speed in 201..230) {
        Invoke-StateCommand $writer "frame 54 $speed speed-first 0 skip 40 60"
        $update = Read-StateMessage $reader 0x11 1 0 12
        Assert-SameDynamicStorage $update
        Assert-State ($update.State.Telemetry.Speed.Value -eq $speed -and $update.State.Telemetry.SimulationTime -eq 54 -and
            $update.State.Telemetry.Channels.Count -eq $registered.Count -and
            $update.State.Route.Value.Count -eq 6001 -and $update.State.Lights.Value.Count -eq 41) 'The dynamic copy did not retain the pressure snapshot while updating speed.'
        $update.Profile
    }
    Write-DecoderProfile 'single speed update' $speedProfiles

    Invoke-StateCommand $writer 'route trim 1'
    Invoke-StateCommand $writer 'frame 54 skip placement-first 0 skip 40 60'
    $trim = Read-StateMessage $reader 0x11 4 4 6
    Assert-SameDynamicStorage $trim
    Assert-State ($trim.State.Route.Value.Count -eq 6000 -and $trim.State.Telemetry.Speed.Value -eq 230) 'The route trim changed speed or produced the wrong route size.'
    for ($i = 0; $i -lt $trim.State.Route.Value.Count; ++$i) {
        $actual = $trim.State.Route.Value[$i]
        $original = $full.State.Route.Value[$i + 1]
        Assert-State ($actual.Uid -eq $original.Uid -and $actual.RemainingMeters -eq $original.RemainingMeters -and
            $actual.RemainingSeconds -eq $original.RemainingSeconds) "Route node $i changed after the prefix was removed."
    }
    Write-DecoderProfile 'route prefix removal' @($trim.Profile)

    Invoke-StateCommand $writer 'light-value 1 2 6.25'
    Invoke-StateCommand $writer 'frame 54 skip placement-first 0 skip 40 60'
    $patched = Read-StateMessage $reader 0x11 8 8 16
    Assert-SameDynamicStorage $patched
    Assert-State ($patched.State.Lights.Value.Count -eq 41 -and $patched.State.Route.Value.Count -eq 6000 -and
        $patched.State.Telemetry.Speed.Value -eq 230) 'The lamp patch changed the route or speed.'
    $expectedLights = $full.State.Lights.Value
    $expectedLights[1].State = 2
    $expectedLights[1].TimeRemaining = 6.25
    Assert-State ((ConvertTo-Json -InputObject $patched.State.Lights.Value -Depth 4 -Compress) -ceq
        (ConvertTo-Json -InputObject $expectedLights -Depth 4 -Compress)) 'The lamp patch changed fields outside the reported state and time.'
    Write-DecoderProfile 'single lamp patch' @($patched.Profile)

    $wheelId = $schema.Channels['trailer.wheel.steering'].Id
    $firstWheel = Channel-Key $wheelId 0 1
    $secondWheel = Channel-Key $wheelId 0 2
    $otherTrailer = Channel-Key $wheelId 1 1
    $retainedWheel = Channel-Key $wheelId 0 13
    Invoke-StateCommand $writer 'channel trailer.1.wheel.steering 1 601'
    Invoke-StateCommand $writer 'channel trailer.0.wheel.steering 2 missing'
    Invoke-StateCommand $writer 'channel trailer.0.wheel.steering 1 602'
    Invoke-StateCommand $writer 'frame 54 skip speed-first 0 skip 40 60'
    $indexed = Index-Channels (Read-StateMessage $reader 0x11 1)
    Assert-State ($indexed[$otherTrailer].Value -eq 601.25 -and $indexed[$firstWheel].Value -eq 602.25 -and
        $indexed.ContainsKey($secondWheel) -and $null -eq $indexed[$secondWheel].Value -and
        $indexed[$retainedWheel].Value -eq $values[$retainedWheel].Value) 'The SDK context must identify trailer and wheel indices independently.'
    Invoke-StateCommand $writer 'config trailer.0 complete 21 20'
    Invoke-StateCommand $writer 'frame 54 skip placement-first 0 skip 40 60'
    $heavy = Read-StateMessage $reader 0x11 2
    Verify-V3Config (@($heavy.State.Vehicles | Where-Object Id -eq 1)[0]) $schema 'Trailer' 21 20

    Invoke-StateCommand $writer 'config trailer.0 empty'
    Invoke-StateCommand $writer 'frame 54 skip placement-first 0 skip 40 60'
    $unhooked = Read-StateMessage $reader 0x11 2
    $unhookedTrailer = @($unhooked.State.Vehicles | Where-Object Id -eq 1)[0]
    Assert-State ($unhookedTrailer.Available -and $unhookedTrailer.Attributes.Count -eq 0) 'Unhooking must clear all 20 wheel configurations without disconnecting.'

    Invoke-StateCommand $writer 'config trailer.0 complete 22 6'
    Invoke-StateCommand $writer 'config trailer.1 empty'
    Invoke-StateCommand $writer 'config trailer.2 unavailable'
    Invoke-StateCommand $writer 'frame 54 skip placement-first 0 skip 40 60'
    $light = Read-StateMessage $reader 0x11 2
    Verify-V3Config (@($light.State.Vehicles | Where-Object Id -eq 1)[0]) $schema 'Trailer' 22 6
    Stop-StateReader $reader
    Invoke-StateCommand $writer 'reset-profile'
    Invoke-StateCommand $writer 'frame 55 skip placement-first 0 skip 40 60'
    $offline = Get-ProbeProfile $writer 'v3 pressure disconnected'
    Assert-State ($offline.Full -eq 0 -and $offline.Bytes -eq 0) 'Disconnected state must not be encoded.'
    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'frame 55 skip placement-first 0 skip 40 60'
    $reconnect = Read-StateMessage $reader 0x10
    $profile = Get-ProbeProfile $writer 'v3 pressure reconnect'
    $afterReconnect = Index-Channels $reconnect
    Assert-State ($profile.Full -eq 1 -and $afterReconnect[$retainedWheel].Value -eq $values[$retainedWheel].Value) 'A shorter wheel configuration must retain reported high wheel indices across reconnect.'
    $configs = @{}
    foreach ($config in $reconnect.State.Vehicles) { $configs[[int]$config.Id] = $config }
    Verify-V3Config $configs[1] $schema 'Trailer' 22 6
    Assert-State ($configs[2].Available -and $configs[2].Attributes.Count -eq 0 -and
        -not $configs[3].Available -and $afterReconnect[$otherTrailer].Value -eq 601.25) 'Empty and unavailable trailer configurations must remain distinct and preserve telemetry.'
    Invoke-StateCommand $writer 'channel trailer.0.wheel.steering 13 missing'
    Invoke-StateCommand $writer 'frame 55 skip placement-first 0 skip 40 60'
    $afterMissing = Index-Channels (Read-StateMessage $reader 0x11 1)
    Assert-State ($afterMissing.ContainsKey($retainedWheel) -and $null -eq $afterMissing[$retainedWheel].Value -and
        $afterMissing[$firstWheel].Value -eq 602.25) 'Only an explicit report may clear a retained wheel index.'
    Stop-StateReader $reader
    Stop-StateWriter $writer
}

function Test-V3EventsAndAvailability {
    Write-Host 'Checking all six game events, full frame timestamps, and independent cargo damage.'
    $name = New-PipeName
    $writer = Start-Probe $StateSender $name
    Invoke-StateCommand $writer 'start'
    Invoke-StateCommand $writer 'config job complete 1'
    Invoke-StateCommand $writer 'channel job.cargo.damage - 0'
    Invoke-StateCommand $writer 'frame 100 10 placement-first 0 100.25 90 110'
    $reader = Start-StateReader $name 'state' 'v3-events-and-availability'
    Invoke-StateCommand $writer 'frame 100 10 placement-first 0 100.25 90 110'
    $full = Read-StateMessage $reader 0x10
    $jobKey = Channel-Key 0x6E 0 ([uint32]::MaxValue)
    Assert-State ((Index-Channels $full)[$jobKey].Value -eq 0 -and $null -eq $full.State.Vehicles) 'The first state must contain valid zero cargo damage and omit unreported configurations.'

    Invoke-StateCommand $writer 'truck Latest'
    Invoke-StateCommand $writer 'config job complete 2'
    Invoke-StateCommand $writer 'config controls complete 3'
    foreach ($type in 32, 33, 34, 35, 36, 37, 32) { Invoke-StateCommand $writer "event $type" }
    Invoke-StateCommand $writer 'frame 101 11 speed-first 0 skip 91 111'
    foreach ($type in 32, 33, 34, 35, 36, 37, 32) {
        $message = Read-StateMessage $reader $type
        $event = $message.Event
        Assert-State ($event.SimulationTime -eq 101 -and $event.Telemetry.SimulationTime -eq 100 -and
            $event.Telemetry.PausedSimulationTime -eq 90 -and $event.Telemetry.RenderTime -eq 110 -and
            $event.Telemetry.Speed.Value -eq 10 -and $null -eq $message.State.Vehicles) 'Events must use the prior committed telemetry and leave state unchanged.'
        switch ($type) {
            32 { Assert-State ($event.Amount -eq -5000000015 -and $event.Offence -ceq 'fine.offence-16') 'Wrong fine attributes.' }
            33 { Assert-State ($event.Amount -eq -5000000015) 'Wrong toll amount.' }
            { $_ -in 34, 35 } {
                Assert-State ($event.Amount -eq -5000000015 -and $event.SourceId -ceq 'source.id-16' -and
                    $event.TargetId -ceq 'target.id-17' -and $event.SourceName -ceq 'source.name-18' -and
                    $event.TargetName -ceq 'target.name-19') 'Wrong ferry or train attributes.'
            }
            36 { Assert-State ($event.Penalty -eq -5000000015) 'Wrong job cancellation penalty.' }
            37 {
                Assert-State ($event.Revenue -eq -5000000015 -and $event.Experience -eq -16 -and $event.CargoDamage -eq 17.25 -and
                    $event.DistanceKm -eq 18.25 -and $event.DeliveryTime -eq 19 -and -not $event.AutoParkUsed -and
                    $event.AutoLoadUsed) 'Wrong job delivery attributes.'
            }
        }
    }
    $frame = Read-StateMessage $reader 0x11 35
    Assert-State ($frame.State.Telemetry.Speed.Value -eq 11 -and $frame.State.Truck.Value -ceq 'Latest' -and
        $frame.State.Job.Available -and (Index-Channels $frame)[$jobKey].Value -eq 0) 'Job changes and one frame update must preserve the previous zero cargo damage.'
    Invoke-StateCommand $writer 'channel job.cargo.damage - missing'
    Invoke-StateCommand $writer 'frame 101 skip placement-first 0 skip 91 111'
    $missing = Index-Channels (Read-StateMessage $reader 0x11 1)
    Assert-State ($missing.ContainsKey($jobKey) -and $null -eq $missing[$jobKey].Value) 'Explicitly unavailable cargo damage must stay distinguishable from unreported damage.'
    Invoke-StateCommand $writer 'channel job.cargo.damage - 0'
    Invoke-StateCommand $writer 'frame 101 skip placement-first 0 skip 91 111'
    $zero = Index-Channels (Read-StateMessage $reader 0x11 1)
    Assert-State ($zero[$jobKey].Value -eq 0) 'Cargo damage must recover to a valid zero.'
    Invoke-StateCommand $writer 'frame 102 skip placement-first 0 skip 92 112'
    $null = Read-StateMessage $reader 0x11 1 0 36
    Invoke-StateCommand $writer 'frame 103 12 speed-first 0 skip 93 113'
    $null = Read-StateMessage $reader 0x11 1 0 42
    Stop-StateReader $reader

    Invoke-StateCommand $writer 'frame 104 12 speed-first 0 skip 94 114'
    $reader = Start-StateReader $name
    Invoke-StateCommand $writer 'truck Pending'
    Invoke-StateCommand $writer 'event 33'
    Invoke-StateCommand $writer 'frame 105 13 placement-first 0 skip 95 115'
    $before = Read-StateMessage $reader 0x10
    $toll = Read-StateMessage $reader 0x21
    $after = Read-StateMessage $reader 0x11 3
    Assert-State ($before.State.Truck.Value -ceq 'Latest' -and $before.State.Telemetry.SimulationTime -eq 104 -and
        $toll.Event.SimulationTime -eq 105 -and $toll.Event.Telemetry.SimulationTime -eq 104 -and
        $toll.Event.Telemetry.PausedSimulationTime -eq 94 -and $toll.Event.Telemetry.RenderTime -eq 114 -and
        $after.State.Truck.Value -ceq 'Pending' -and $after.State.Telemetry.Speed.Value -eq 13) 'A non-fine event discovering the connection must send prior full state, event, and then frame update.'
    Stop-StateReader $reader
    Stop-StateWriter $writer
}