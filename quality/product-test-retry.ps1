#Requires -Version 5.1
. (Join-Path $PSScriptRoot 'watchdog.ps1')

function Read-ProductTrx([string]$Directory, [switch]$AllowEmpty) {
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter *.trx -File)
    if (-not $files.Count) { throw "No TRX evidence in $Directory." }
    foreach ($file in $files) {
        $xml = [xml](Get-Content -LiteralPath $file.FullName -Raw)
        $run = $xml.TestRun
        $summary = $run.ResultSummary
        $rows = @($run.Results.UnitTestResult | Where-Object { $_ })
        $c = $summary.Counters
        if (-not $c -or @('total', 'executed', 'passed', 'failed', 'error', 'aborted', 'timeout' |
            Where-Object { $c.$_ -cnotmatch '^\d+$' }).Count) { throw 'TRX counters are missing or malformed.' }
        $failedNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($row in $rows) {
            if ($row.outcome -eq 'Failed' -and $row.Output.ErrorInfo.Message) {
                [void]$failedNames.Add([string]$row.testName)
            }
        }
        foreach ($info in $summary.RunInfos.RunInfo) {
            if ($info.outcome -ne 'Error') { continue }
            # xUnit also logs assertion failures as run-level errors. Only the exact
            # adapter diagnostic backed by a failed result is a retryable test error.
            $text = ([string]$info.Text).Trim()
            if ($text -cnotmatch '\A\[xUnit\.net \d+:\d{2}:\d{2}\.\d+\][ \t]+(?<name>[^\r\n]+) \[FAIL\]\z' -or
                -not $failedNames.Contains($Matches['name'])) {
                throw "Non-test run error in $($file.Name); refusing recovery."
            }
        }
        if ($summary.outcome -notin @('Completed', 'Passed', 'Failed') -or
            @($rows | Where-Object outcome -NotIn @('Passed', 'Failed', 'NotExecuted')).Count -or
            [int]$c.total -ne $rows.Count -or [int]$c.failed -ne @($rows | Where-Object outcome -EQ 'Failed').Count -or
            [int]$c.passed -ne @($rows | Where-Object outcome -EQ 'Passed').Count -or
            [int]$c.executed -ne ([int]$c.passed + [int]$c.failed) -or
            [int]$c.error -or [int]$c.aborted -or [int]$c.timeout) {
            throw "Incomplete or non-test failure in $($file.Name); refusing recovery."
        }
        $definitionsById = @{}
        foreach ($definition in $run.TestDefinitions.UnitTest) {
            $id = [string]$definition.id
            if (-not $id) { throw 'TRX definition is missing its test ID.' }
            # A duplicate stays ambiguous, including when a third definition exists.
            if ($definitionsById.ContainsKey($id)) { $definitionsById[$id] = $null }
            else { $definitionsById[$id] = $definition }
        }
        if ($AllowEmpty -and -not $rows.Count) {
            if ($definitionsById.Count -or $summary.outcome -notin @('Completed', 'Passed') -or
                @($c.Attributes | Where-Object { $_.Value -cnotmatch '^\d+$' -or [long]$_.Value -ne 0 }).Count) { throw 'Invalid empty TRX.' }
            [pscustomobject]@{ Assembly = ''; Empty = $true }
        }
        foreach ($row in $rows) {
            $id = [string]$row.testId
            $definition = if ($id) { $definitionsById[$id] } else { $null }
            if (-not $definition) { throw "Missing or ambiguous TRX definition for $($row.testName)." }
            $method = $definition.TestMethod
            if (-not $method.className -or -not $method.name -or -not $row.testName -or -not $definition.storage) {
                throw 'TRX does not identify a test case and its assembly.'
            }
            $methodName = ([string]$method.name -split '\(', 2)[0]
            [pscustomobject]@{
                Assembly = [IO.Path]::GetFileNameWithoutExtension($definition.storage)
                FullyQualifiedName = "$($method.className).$methodName"
                Name = [string]$row.testName
                Outcome = [string]$row.outcome
            }
        }
    }
}

# The ab-ci runners on this machine. The fleet's installer (slipgates-fleet setup/install-ab-runners.ps1) puts each in
# <root>\<n> and writes .ab-ci-ready there only once it is verified; this job's temp folder is <root>\<n>\_work\_temp.
# 0 when this job's own folder isn't one of them: then the folders beside it can't be taken for the machine's runners.
function Get-MachineRunnerCount {
    try {
        $own = Split-Path -Parent (Split-Path -Parent $env:RUNNER_TEMP)
        if (-not (Test-Path -LiteralPath (Join-Path $own '.ab-ci-ready'))) { return 0 }
        return @(Get-ChildItem -LiteralPath (Split-Path -Parent $own) -Directory -ErrorAction Stop |
                Where-Object { $_.Name -match '\A[0-9]+\z' -and (Test-Path -LiteralPath (Join-Path $_.FullName '.ab-ci-ready')) }).Count
    }
    catch { return 0 }
}

function Get-PhysicalCoreCount {
    try { return [int](Get-CimInstance Win32_Processor -ErrorAction Stop | Measure-Object -Property NumberOfCores -Sum).Sum }
    catch { return 0 }
}

# Several self-hosted runners share one machine's cores, and nothing limited a job: dotnet test ran its test projects
# side by side and xunit used every core in each, so short real-clock deadlines failed under load (#4104). On a
# self-hosted runner only, a job gets its physical cores per runner, from 3 to 4; 0 means no limit, as on a hosted
# runner. Not under 3: at 2 the whole solution's test step comes too close to its 20 minute limit. AB_TEST_THREADS
# overrides, and nothing needs it set.
function Get-ProductTestCap {
    if ($env:RUNNER_ENVIRONMENT -ne 'self-hosted') { return 0 }
    if ($env:AB_TEST_THREADS) {
        if ($env:AB_TEST_THREADS -notmatch '\A[1-9][0-9]{0,2}\z') {
            throw "AB_TEST_THREADS must be a whole number from 1 to 999, not '$env:AB_TEST_THREADS'."
        }
        return [int]$env:AB_TEST_THREADS
    }
    $cores = Get-PhysicalCoreCount
    $runners = Get-MachineRunnerCount
    $cap = 3
    if ($cores -and $runners) { $cap = [int][math]::Min(4, [math]::Max(3, [math]::Floor($cores / $runners))) }
    # In the job's log, so a run shows what was read; 0 is "could not be read".
    Write-Host "Self-hosted share: $cores physical cores, $runners runners on this machine, cap $cap."
    return $cap
}

# A fault in the check must not let a failed run fall through to a retry or to green: red, and said.
function Find-WatchdogKill([string]$ResultsDirectory, [object[]]$Output) {
    try { Get-WatchdogKill $ResultsDirectory $Output }
    catch { throw "The watchdog kill check failed, so the job stays red: $($_.Exception.Message)" }
}

function Invoke-ProductTestRetry {
    param(
        [Parameter(Mandatory)][string]$Target,
        [string]$Filter = '',
        [string]$ResultsDirectory = 'TestResults'
    )
    $cap = Get-ProductTestCap
    $processors = $env:DOTNET_PROCESSOR_COUNT
    try {
        if ($cap) {
            # xunit's default thread count and each .NET child's thread pool follow this variable.
            $env:DOTNET_PROCESSOR_COUNT = "$cap"
            Write-Host "Self-hosted test cap: DOTNET_PROCESSOR_COUNT=$cap and dotnet test -m:$cap."
        }
        Invoke-ProductTestAttempts $Target $Filter $ResultsDirectory $cap
    }
    finally { $env:DOTNET_PROCESSOR_COUNT = $processors }
}

function Get-ProductTestSelection([string]$Target) {
    $projects = @{}
    $solution = $Target
    if ([IO.Path]::GetExtension($Target) -eq '.slnf') {
        $selection = (Get-Content -LiteralPath $Target -Raw | ConvertFrom-Json).solution
        $solution = if ([IO.Path]::IsPathRooted($selection.path)) {
            $selection.path
        } else {
            Join-Path (Split-Path (Resolve-Path $Target)) $selection.path
        }
        $paths = @($selection.projects)
    } else {
        $paths = @(([xml](Get-Content -LiteralPath $solution -Raw)).SelectNodes('//Project') | ForEach-Object { $_.Path })
    }
    foreach ($path in $paths) {
        $project = Join-Path (Split-Path (Resolve-Path $solution)) $path
        $xml = [xml](Get-Content -LiteralPath $project -Raw)
        if (-not $xml.SelectSingleNode('//PackageReference[@Include="Microsoft.NET.Test.Sdk"]')) { continue }
        $assembly = $xml.SelectSingleNode('//AssemblyName')
        $name = if ($assembly) { $assembly.InnerText } else { [IO.Path]::GetFileNameWithoutExtension($project) }
        $projects[$name] = $project
    }
    if (-not $projects.Count) { throw 'No expected test projects; refusing an unbounded retry.' }
    [pscustomobject]@{ Solution = (Resolve-Path $solution).Path; Projects = $projects }
}

function Invoke-ProductTestAttempts([string]$Target, [string]$Filter, [string]$ResultsDirectory, [int]$Cap) {
    $ErrorActionPreference = 'Stop'
    # A nonzero test exit is evidence to classify, not a PowerShell terminating error.
    $PSNativeCommandUseErrorActionPreference = $false
    $projects = (Get-ProductTestSelection $Target).Projects
    if (Test-Path -LiteralPath $ResultsDirectory) { throw 'Retry requires a fresh results directory.' }
    $filterArgument = if ($Filter) { " --filter `"$Filter`"" } else { '' }
    # Said outright: how many projects run side by side must not rest on MSBuild reading the variable.
    $parallel = @(if ($Cap) { "-m:$Cap" })
    $tool = [IO.Path]::Combine((Split-Path $PSScriptRoot), 'tools', 'AgentBridge.Quality', 'bin', 'Release', 'net10.0', 'agent-bridge-quality.dll')
    $command = dotnet $tool dotnet-test-command "dotnet test `"$Target`" -c Release --no-build --nologo$(if ($Cap) { " -m:$Cap" }) --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory `"$ResultsDirectory`" --logger trx$filterArgument"
    if ($LASTEXITCODE) { throw 'Building the crash-diagnostic test command failed.' }
    $command = $command | ConvertFrom-Json
    dotnet tool run dotnet-coverage collect --nologo -s build/coverage.settings.xml -f cobertura -o "$ResultsDirectory/coverage.cobertura.xml" $command 2>&1 | Tee-Object -Variable firstOutput | Out-Host
    $firstExit = $LASTEXITCODE
    if ($firstExit -eq 0) { return 0 }
    # Before any other reading of the failure: a watchdog kill otherwise passes for a crash.
    $kill = @(Find-WatchdogKill $ResultsDirectory $firstOutput)
    if ($kill.Count) {
        Write-WatchdogAnnotation $kill
        throw "$($kill -join "`n")`nNot retried."
    }
    if ($firstExit -ne 1) { throw "Test/coverage command failed with exit $firstExit; not a retryable test exit." }
    # Build diagnostics separate "error" from their code/colon; quoted "error:" and "::error::" do not.
    if (($firstOutput -join "`n") -match '(?im)^\s*(Error:|.*:[ \t]+error[ \t]+(?:[a-z0-9]+[ \t]*)?:|Test Run Aborted)') {
        throw 'Test/coverage command reported a non-test error; refusing recovery.'
    }
    $rows = @(Read-ProductTrx $ResultsDirectory)
    foreach ($name in $projects.Keys) {
        if ($name -notin $rows.Assembly) { throw "No complete TRX for $name; refusing recovery." }
    }
    if (@($rows | Where-Object { -not $projects.ContainsKey($_.Assembly) }).Count) { throw 'Unexpected test assembly in TRX.' }
    $failed = @($rows | Where-Object Outcome -EQ 'Failed')
    if (-not $failed.Count) { throw 'Command failed without failed test cases; refusing recovery.' }
    foreach ($test in $failed) {
        $same = @($rows | Where-Object {
            $_.Assembly -eq $test.Assembly -and $_.FullyQualifiedName -eq $test.FullyQualifiedName -and $_.Name -eq $test.Name
        })
        if ($same.Count -ne 1) { throw 'A failed case has an ambiguous filter identity; refusing a broader retry.' }
    }
    # The typed-delivery contract is never retried: its failure is a lost or untyped delivery, not a flake (owner Q1 Dec 6, #4791).
    $neverRetried = @('TypedDeliveryContractTests', 'TypedDeliveryContractGuardTests')
    $contract = @($failed | Where-Object { ($_.FullyQualifiedName -split '\.')[-2] -cin $neverRetried })
    if ($contract.Count) { throw "$($contract[0].FullyQualifiedName) is a never-retried contract test; the job stays red." }
    if (-not $env:GITHUB_STEP_SUMMARY) { throw 'GITHUB_STEP_SUMMARY is required to record retries.' }
    @(
        '### Windows product: failed tests retried once'
        'Flake ledger: https://github.com/danswett/agent-bridge/issues/3191'
    ) | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
    $retryExit = 0
    foreach ($group in $failed | Group-Object Assembly) {
        $group.Group | ForEach-Object { '- <code>' + [Net.WebUtility]::HtmlEncode("$($_.Assembly): $($_.Name)") + '</code>' } |
            Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
        # Display names can break MSBuild property parsing; retry whole methods.
        $methods = @($group.Group.FullyQualifiedName | Sort-Object -Unique -CaseSensitive)
        $clauses = foreach ($method in $methods) {
            $fqn = $method -replace '([\\()&|=!~])', '\$1'
            "FullyQualifiedName=$fqn"
        }
        $retryDirectory = Join-Path $ResultsDirectory "retry-$($group.Name)"
        # Cleared each time: a retry that prints nothing must not keep the earlier project's output.
        $retryOutput = $null
        dotnet test $projects[$group.Name] -c Release --no-build --nologo @parallel --blame-crash --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory $retryDirectory --logger trx --filter ($clauses -join '|') 2>&1 | Tee-Object -Variable retryOutput | Out-Host
        $code = $LASTEXITCODE
        if ($code -ne 0) {
            Write-WatchdogAnnotation @(Find-WatchdogKill $retryDirectory $retryOutput)
            $retryExit = 1
            continue
        }
        $retried = @(Read-ProductTrx $retryDirectory)
        if (@($retried | Where-Object {
            $_.Assembly -ne $group.Name -or $_.FullyQualifiedName -cnotin $methods
        }).Count) { $retryExit = 1 }
        foreach ($test in $group.Group) {
            $matches = @($retried | Where-Object {
                $_.Assembly -eq $test.Assembly -and $_.FullyQualifiedName -ceq $test.FullyQualifiedName -and $_.Name -ceq $test.Name
            })
            if ($matches.Count -ne 1 -or $matches[0].Outcome -ne 'Passed') { $retryExit = 1 }
        }
        if (@($retried | Where-Object Outcome -NE 'Passed').Count) { $retryExit = 1 }
    }
    $outcome = if ($retryExit) { '**Retry failed; job remains failed.**' } else { '**Retry passed; original failed TRX retained.**' }
    $outcome | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
    return $retryExit
}
