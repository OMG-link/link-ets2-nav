[CmdletBinding()]
param(
    [ValidateSet('Check', 'Restore', 'Build', 'Run', 'Test', 'BuildNative', 'TestGameCommunication')]
    [string]$Action = 'Check',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$TestFilter,
    [switch]$NoRestore,
    [switch]$NoBuild,
    [switch]$SelfTest,
    [switch]$ManagedOnly
)
$ErrorActionPreference = 'Stop'
if ($Action -ne 'Test' -and ($TestFilter -or $NoBuild -or $NoRestore)) {
    throw 'TestFilter, NoRestore and NoBuild only apply to Test.'
}
if ($SelfTest -and $Action -ne 'Run') { throw 'SelfTest only applies to Run.' }
if ($ManagedOnly -and $Action -ne 'TestGameCommunication') { throw 'ManagedOnly only applies to TestGameCommunication.' }

function Invoke-NavDotNet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Assert-NavDependency([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Missing $Path. Run git submodule update --init --recursive."
    }
}

function Build-NavGamePlugin([string]$Target = 'navigation_game') {
    $source = 'dependencies/ets2la-plugin'
    $output = 'artifacts/native'
    Assert-NavDependency "$source/CMakeLists.txt"
    Assert-NavDependency "$source/vendor/fmt/CMakeLists.txt"

    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (-not (Test-Path -LiteralPath $installer)) { throw 'Install Visual Studio with Desktop development with C++.' }
    $vs = & $installer -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { throw 'Install the Visual C++ x64 tools.' }
    $cmake = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
    if (-not (Test-Path -LiteralPath $cmake)) { $cmake = (Get-Command cmake.exe).Source }

    & $cmake -S $source -B $output -A x64
    if ($LASTEXITCODE -ne 0) { throw 'CMake configuration failed.' }
    & $cmake --build $output --config $Configuration --target $Target --parallel 4
    if ($LASTEXITCODE -ne 0) { throw "Native build of $Target failed." }
    if ($Target -eq 'navigation_game') {
        $dll = (Resolve-Path -LiteralPath "$output/$Configuration/LinkEts2Nav.Game.dll").Path
        $dumpbin = (& $installer -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
            -find 'VC/Tools/MSVC/**/bin/Hostx64/x64/dumpbin.exe' | Select-Object -First 1)
        if (-not $dumpbin) { throw 'Could not locate the Visual C++ dumpbin tool.' }
        $headers = & $dumpbin /headers /exports $dll
        if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the game DLL.' }
        $exports = @($headers | ForEach-Object {
            if ($_ -match '^\s+\d+\s+[\dA-F]+\s+[\dA-F]+\s+(\w+)(?:\s+=.*)?\s*$') { $Matches[1] }
        })
        if (-not ($headers -match '^\s+8664 machine') -or -not ($headers -match '^\s+2 number of functions\s*$') -or
            ($exports -join ' ') -cne 'scs_telemetry_init scs_telemetry_shutdown') {
            throw 'The game DLL must be x64 and export exactly the two SCS telemetry entry points.'
        }
        Write-Host $dll
    }
}

Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    if ($Action -eq 'BuildNative') {
        Build-NavGamePlugin
        return
    }

    if ((& dotnet --version) -notmatch '^10\.') { throw 'Install the .NET 10 SDK.' }
    if ($Action -eq 'TestGameCommunication') {
        $inputTests = 'tests/GameInput'
        if (-not $ManagedOnly) {
            Build-NavGamePlugin -Target game_communication_tests
            $probe = 'tests/CrossModule/GameCommunication'
            Invoke-NavDotNet @('build', "$probe/ReceiverProbe.csproj", '-c', $Configuration)
        }
        Invoke-NavDotNet @('build', "$inputTests/GameInputAcceptance.csproj", '-c', $Configuration)
        $inputProbe = (Resolve-Path "$inputTests/bin/$Configuration/net10.0-windows/GameInputAcceptance.exe").Path
        if ($ManagedOnly) {
            Write-Host 'Game communication integration: Skipped (ManagedOnly).'
            & "$inputTests/Test-GameInput.ps1" -Probe $inputProbe -ManagedOnly
            return
        }

        $sampleDirectory = (New-Item -ItemType Directory -Path "artifacts/game-input-samples-$([guid]::NewGuid().ToString('N'))").FullName
        try {
            & "$probe/Test-GameCommunication.ps1" `
                -Sender (Resolve-Path "artifacts/native/$Configuration/game_pipe_sender_test.exe").Path `
                -StateSender (Resolve-Path "artifacts/native/$Configuration/navigation_game_sender_test.exe").Path `
                -Receiver (Resolve-Path "$probe/bin/$Configuration/net10.0-windows/ReceiverProbe.exe").Path `
                -SampleDirectory $sampleDirectory
            & "$inputTests/Test-GameInput.ps1" -Probe $inputProbe -SampleDirectory $sampleDirectory
        }
        finally {
            foreach ($sample in 'v3-capacity-and-indices.bin', 'v3-events-and-availability.bin') {
                [IO.File]::Delete((Join-Path $sampleDirectory $sample))
            }
            [IO.Directory]::Delete($sampleDirectory)
        }
        Write-Host 'Game communication and game input acceptance passed.'
        return
    }
    if ($Action -ne 'Run') {
        if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'Install Git.' }
        foreach ($name in 'TruckLib', 'TruckLib.Sii', 'TruckLib.HashFs') {
            Assert-NavDependency "dependencies/$name/$name/$name.csproj"
        }
    }

    $solution = 'LinkEts2Nav.slnx'
    switch ($Action) {
        'Check' { Write-Host 'Development prerequisites found.' }
        'Restore' { Invoke-NavDotNet @('restore', $solution) }
        'Build' { Invoke-NavDotNet @('build', $solution, '-c', $Configuration) }
        'Test' {
            # Build and test the same graph. A test-only solution can default referenced projects to Debug.
            $options = @('test', $solution, '-c', $Configuration)
            if ($TestFilter) { $options += @('--filter', $TestFilter) }
            if ($NoBuild) { $options += '--no-build' }
            elseif ($NoRestore) { $options += '--no-restore' }
            Invoke-NavDotNet $options
        }
        'Run' {
            $options = @('run', '--project', 'src/Main/LinkEts2Nav.csproj', '-c', $Configuration)
            if ($SelfTest) { $options += @('--', '--check') }
            Invoke-NavDotNet $options
        }
    }
}
finally { Pop-Location }
