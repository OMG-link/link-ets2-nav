[CmdletBinding()]
param(
    [ValidateSet('Check', 'Restore', 'Build', 'Run', 'Test')]
    [string]$Action = 'Check',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$TestFilter,
    [switch]$NoRestore,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
if ($Action -ne 'Test' -and ($TestFilter -or $NoBuild -or $NoRestore)) {
    throw 'TestFilter, NoRestore and NoBuild only apply to Test.'
}

function Invoke-NavDotNet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $solution = 'LinkEts2Nav.slnx'
    $hostProject = 'ETS2LA/ETS2LA/ETS2LA.csproj'
    foreach ($tool in 'git', 'dotnet', 'bun') {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Missing development tool: $tool" }
    }
    if ((& dotnet --version) -notmatch '^10\.') { throw 'Install the .NET 10 SDK.' }
    foreach ($project in @($hostProject, 'ETS2LA/TruckLib/TruckLib/TruckLib.csproj',
        'dev-host/TruckLib.Sii/TruckLib.Sii/TruckLib.Sii.csproj',
        'dev-host/TruckLib.HashFs/TruckLib.HashFs/TruckLib.HashFs.csproj')) {
        if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
            throw "Missing $project. Run git submodule update --init --recursive."
        }
    }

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
            Invoke-NavDotNet @('build', $solution, '-c', $Configuration)
            $runner = (Resolve-Path "scripts/ProbeRunner/bin/$Configuration/net10.0/ProbeRunner.dll").Path
            Push-Location "ETS2LA/ETS2LA/bin/$Configuration/net10.0"
            try { Invoke-NavDotNet @($runner, 'dotnet', 'ETS2LA.dll') }
            finally { Pop-Location }
        }
    }
}
finally { Pop-Location }
