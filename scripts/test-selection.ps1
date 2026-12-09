function Read-NavGitPaths {
    param([string]$Arguments, [string]$Directory)

    # Read Git's UTF-8, NUL-delimited output without PowerShell 5.1's native-output decoding.
    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = (Get-Command git -CommandType Application -ErrorAction Stop).Source
    $startInfo.Arguments = $Arguments
    $startInfo.WorkingDirectory = $Directory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $gitProcess = [Diagnostics.Process]::Start($startInfo)
    try {
        $errorOutput = $gitProcess.StandardError.ReadToEndAsync()
        $output = $gitProcess.StandardOutput.ReadToEnd()
        $gitProcess.WaitForExit()
        if ($gitProcess.ExitCode -ne 0) { throw "git $Arguments failed. $($errorOutput.GetAwaiter().GetResult())" }
        $output.Split([char[]]@([char]0), [StringSplitOptions]::RemoveEmptyEntries)
    }
    finally { $gitProcess.Dispose() }
}

function Get-NavChangedPath {
    param([string]$Directory, [string]$Commit)

    $ranges = @('--cached HEAD', '')
    if ($Commit) { $ranges = @("$Commit HEAD") + $ranges }
    foreach ($range in $ranges) {
        $changes = @(Read-NavGitPaths "diff --name-status -z --find-renames --no-ext-diff --ignore-submodules=dirty $range --" $Directory)
        for ($index = 0; $index -lt $changes.Count;) {
            $status = $changes[$index++]
            $path = $changes[$index++]
            if ($status.StartsWith('R')) {
                $destination = $changes[$index++]
                [pscustomobject]@{ Path = $path; MovedTo = $destination }
                [pscustomobject]@{ Path = $destination }
            }
            else { [pscustomobject]@{ Path = $path } }
        }
    }
    foreach ($path in @(Read-NavGitPaths 'ls-files --others --exclude-standard -z' $Directory)) {
        [pscustomobject]@{ Path = $path }
    }
}

function Get-NavSubmoduleChangedPath {
    param([string]$Root, [string]$Path)

    $directory = Join-Path $Root $Path
    if (-not (Test-Path -LiteralPath (Join-Path $directory '.git'))) { return }

    # Each submodule's worktree supplies local edits. The parent diff tracks commit changes.
    foreach ($change in Get-NavChangedPath $directory) {
        $entry = @{ Path = "$Path/$($change.Path)" }
        if ($change.MovedTo) { $entry.MovedTo = "$Path/$($change.MovedTo)" }
        [pscustomobject]$entry
    }
    foreach ($entry in Read-NavGitPaths 'ls-files --stage -z' $directory) {
        if ($entry -match '^160000 [a-f0-9]+ 0\t(.+)$') {
            Get-NavSubmoduleChangedPath $Root "$Path/$($Matches[1])"
        }
    }
}

function Find-NavTestRule {
    param([string]$Path, [object[]]$Rules)

    foreach ($rule in $Rules) {
        if ($rule.path.EndsWith('/')) {
            if ($Path.StartsWith($rule.path, [StringComparison]::OrdinalIgnoreCase)) { return $rule }
        }
        elseif ($Path -ieq $rule.path -or ($rule.sourceSubmodule -and
            $Path.StartsWith("$($rule.path)/", [StringComparison]::OrdinalIgnoreCase))) { return $rule }
    }
}

function Get-NavTestPlan {
    param([string]$Scope, [string]$Base, [string[]]$Groups, [string]$Filter)

    $map = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'test-selection.json') -Raw | ConvertFrom-Json
    $groupNames = @($map.groups.PSObject.Properties.Name)
    $interfaceNames = @($map.interfaces.PSObject.Properties.Name)
    $requested = @()
    if ($null -ne $Groups) {
        $requested = @($Groups | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Sort-Object -Unique)
    }
    $selected = @{}
    $interfaces = @{}
    $paths = @()
    $commit = $null
    $manual = $requested.Count -gt 0 -or $Scope -ne 'Changed' -or ($Filter -and -not $Base)
    if ($manual -and $Base) { throw 'TestBase requires selection by changed paths.' }
    foreach ($name in $requested) {
        if ($name -notin $groupNames) { throw "Unknown test group '$name'. Available groups: $($groupNames -join ', ')." }
        $selected[$name] = @($map.groups.$name)
    }

    if (-not $manual) {
        if (-not $Base) { $Base = 'HEAD' }
        $commit = & git rev-parse --verify --quiet --end-of-options "$Base^{commit}"
        if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$') {
            throw "Cannot resolve test comparison base '$Base' to a Git commit."
        }
        Write-Host "Comparison base: $Base ($commit)"
        $rules = @($map.paths | Sort-Object { $_.path.Length } -Descending)
        $unknown = @()
        $shared = @()
        # Retain a rename destination when the same path also appears in another Git layer.
        $root = (Get-Location).ProviderPath
        $changes = & {
            Get-NavChangedPath $root $commit
            foreach ($rule in $rules | Where-Object sourceSubmodule) {
                Get-NavSubmoduleChangedPath $root $rule.path
            }
        } | Group-Object Path
        foreach ($change in $changes) {
            $path = $change.Name
            if ($path -in $map.generatedSubmodulePaths -or $path -match '\.(md|mdx|rst)$') { continue }
            $rule = Find-NavTestRule $path $rules
            if (-not $rule) {
                if ($path -in @('LICENSE', '.gitignore', '.gitattributes') -or
                    ($path -like 'docs/*' -and $path -match '\.(json|tsv|csv|txt|png|svg|pdf)$')) { continue }
                $move = $change.Group | Where-Object MovedTo | Select-Object -First 1
                if ($move -and (Find-NavTestRule $move.MovedTo $rules)) {
                    $paths += [pscustomobject]@{ Path = $path; Selection = "moved to $($move.MovedTo)" }
                    continue
                }
                $unknown += $path
                continue
            }
            if ($rule.requiresAll) { $shared += $path; continue }
            foreach ($name in $rule.groups) {
                if ($name -notin $groupNames) { throw "Unknown test group '$name' in the mapping for '$path'." }
                $affectedProjects = switch -Wildcard ($path) {
                    'tests/LinkEts2Nav.UnitTests/*' { 'Unit' }
                    'tests/DevHost.IntegrationTests/*' { 'Integration' }
                    default { $map.groups.$name }
                }
                $selected[$name] = @($selected[$name] | Where-Object { $_ }) + @($affectedProjects)
            }
            foreach ($name in $rule.interfaces) {
                if ($name -notin $interfaceNames) { throw "Unknown test interface '$name' in the mapping for '$path'." }
                $interfaces[$name] = $true
            }
            $labels = @($rule.groups | Where-Object { $_ })
            $labels += @($rule.interfaces | Where-Object { $_ } | ForEach-Object { "CrossModule ($_)" })
            $paths += [pscustomobject]@{ Path = $path; Selection = $labels -join ', ' }
        }
        if ($unknown.Count -gt 0) {
            throw "Unmapped changed paths. Add a mapping or use -TestGroup to select the relevant groups:`n$($unknown -join "`n")"
        }
        if ($shared.Count -gt 0) {
            throw "Shared build or test infrastructure changed. Review the paths and use -TestScope All:`n$($shared -join "`n")"
        }
    }

    $allowedProjects = if ($Scope -in @('Unit', 'Integration')) { @($Scope) } else { @('Unit', 'Integration') }
    $projects = @()
    $projectFilters = @{ Unit = @(); Integration = @() }
    $labels = @()
    foreach ($name in $groupNames) {
        if (-not $selected.ContainsKey($name)) { continue }
        $groupProjects = @($allowedProjects | Where-Object { $_ -in $selected[$name] })
        if ($groupProjects.Count -eq 0) { throw "Test group '$name' does not run in scope '$Scope'." }
        $projects += $groupProjects
        foreach ($project in $groupProjects) { $projectFilters[$project] += "Group=$name" }
        $labels += $name
    }
    foreach ($name in $interfaceNames) {
        if (-not $interfaces.ContainsKey($name)) { continue }
        $additionalProjects = @($map.interfaces.$name | Where-Object { $_ -notin $selected['CrossModule'] })
        if ($additionalProjects.Count -eq 0) { continue }
        $projects += $additionalProjects
        foreach ($project in $additionalProjects) {
            $projectFilters[$project] += "(Group=CrossModule&Interface=$name)"
        }
        $labels += "CrossModule ($name)"
    }
    if ($manual -and $requested.Count -eq 0) {
        $projects = $allowedProjects
        $labels = @('All groups in scope')
    }
    $projects = @('Unit', 'Integration' | Where-Object { $_ -in $projects })
    $unitFilter = $projectFilters.Unit -join '|'
    $integrationFilter = $projectFilters.Integration -join '|'
    $groupFilter = if ($projects.Count -eq 2 -and $unitFilter -ne $integrationFilter) {
        "(TestProject=Unit&($unitFilter))|(TestProject=Integration&($integrationFilter))"
    }
    elseif ('Unit' -in $projects) { $unitFilter }
    else { $integrationFilter }
    $combinedFilter = if ($groupFilter -and $Filter) { "($groupFilter)&($Filter)" } elseif ($groupFilter) { $groupFilter } else { $Filter }
    [pscustomobject]@{
        Manual = $manual
        Paths = $paths
        Projects = $projects
        Groups = $labels
        Filter = $combinedFilter
    }
}

function Write-NavTestPlan {
    param($Plan)

    if ($Plan.Manual) { Write-Host 'Comparison base: manual selection' }
    foreach ($path in $Plan.Paths) { Write-Host ("  {0} -> {1}" -f $path.Path, $path.Selection) }
    if ($Plan.Projects.Count -eq 0) {
        Write-Host 'No tests run. The change set is empty or contains only documentation.'
        return
    }
    $projectPaths = @{
        Unit = 'tests/LinkEts2Nav.UnitTests/LinkEts2Nav.UnitTests.csproj'
        Integration = 'tests/DevHost.IntegrationTests/DevHost.IntegrationTests.csproj'
    }
    Write-Host "Test projects: $(($Plan.Projects | ForEach-Object { $projectPaths[$_] }) -join ', ')"
    Write-Host "Test groups: $($Plan.Groups -join ', ')"
    if ($Plan.Filter) { Write-Host "Test filter: $($Plan.Filter)" }
}

function Invoke-NavTestRun {
    param([string[]]$Arguments)

    $resultRoot = (Resolve-Path ([IO.Path]::GetTempPath())).ProviderPath
    $resultDirectory = Join-Path $resultRoot ("nav-tests-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $resultDirectory | Out-Null
    try {
        # The solution can have one assembly with zero matches and another with matches.
        # Check their combined count instead of turning a per-assembly warning into an error.
        $Arguments += @('--logger', 'trx', '--results-directory', $resultDirectory)
        Invoke-Checked dotnet $Arguments | Out-Host
        $total = 0
        foreach ($file in Get-ChildItem -LiteralPath $resultDirectory -Filter '*.trx' -File) {
            [xml]$result = Get-Content -LiteralPath $file.FullName -Raw
            $total += [int]$result.TestRun.ResultSummary.Counters.total
        }
        if ($total -eq 0) { throw 'No tests matched the selection.' }
        return $total
    }
    finally {
        $resolved = (Resolve-Path -LiteralPath $resultDirectory).ProviderPath
        if ((Split-Path -Parent $resolved) -eq $resultRoot.TrimEnd('\', '/')) {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
