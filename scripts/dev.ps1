[CmdletBinding()]
param(
    [ValidateSet('Check', 'Restore', 'Build', 'Run', 'Test', 'BuildNative', 'TestGameCommunication')]
    [string]$Action = 'Check',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$TestFilter,
    [switch]$NoRestore,
    [switch]$NoBuild,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
if ($Action -ne 'Test' -and ($TestFilter -or $NoBuild -or $NoRestore)) {
    throw 'TestFilter, NoRestore and NoBuild only apply to Test.'
}
if ($SelfTest -and $Action -ne 'Run') { throw 'SelfTest only applies to Run.' }

function Invoke-NavDotNet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Assert-NavDependency([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Missing $Path. Run git submodule update --init --recursive."
    }
}

function Build-NavGamePlugin([string]$Target = 'ets2la_plugin') {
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
    if ($Target -eq 'ets2la_plugin') {
        Write-Host (Resolve-Path -LiteralPath "$output/$Configuration/ets2la_plugin.dll").Path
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
        Build-NavGamePlugin -Target game_pipe_sender_test
        $probe = 'tests/CrossModule/GameCommunication'
        Invoke-NavDotNet @('build', "$probe/ReceiverProbe.csproj", '-c', $Configuration)
        & "$probe/Test-GameCommunication.ps1" `
            -Sender (Resolve-Path "artifacts/native/$Configuration/game_pipe_sender_test.exe").Path `
            -Receiver (Resolve-Path "$probe/bin/$Configuration/net10.0-windows/ReceiverProbe.exe").Path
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
            $options = @('test', 'tests/Tests.slnx', '-c', $Configuration)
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
