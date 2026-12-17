#Requires -Version 5.1
# Offline: dotnet is a stand-in; no product tests, network or live services run.
$ErrorActionPreference = 'Stop'
$script:failures = 0
function Assert([bool]$Ok, [string]$Name) {
    if ($Ok) { Write-Host "PASS $Name" } else { Write-Host "FAIL $Name"; $script:failures++ }
}
$helper = Join-Path $PSScriptRoot 'product-test-retry.ps1'
if (-not (Test-Path $helper)) { throw 'Windows product failed-test retry helper is missing.' }
. $helper
. (Join-Path $PSScriptRoot 'fixtures\product-retry-trx.ps1')
. (Join-Path $PSScriptRoot 'fixtures\watchdog-logs.ps1')
$scratch = Join-Path ([IO.Path]::GetTempPath()) "ab-product-retry-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $scratch | Out-Null
$originalSummary = $env:GITHUB_STEP_SUMMARY
# The machine's own values must not decide a case: each starts hosted and uncapped unless it says otherwise.
$capNames = 'RUNNER_ENVIRONMENT', 'AB_TEST_THREADS', 'DOTNET_PROCESSOR_COUNT', 'RUNNER_TEMP'
$originalCap = @{}
foreach ($name in $capNames) { $originalCap[$name] = [Environment]::GetEnvironmentVariable($name) }
$env:RUNNER_ENVIRONMENT = 'github-hosted'
$env:AB_TEST_THREADS = $null
$env:DOTNET_PROCESSOR_COUNT = $null
$env:RUNNER_TEMP = $null
# Stand-in for the machine's processors: one entry per socket, $null when they can't be read.
$script:cores = $null
function Get-CimInstance {
    if ($args -notcontains 'Win32_Processor' -or $null -eq $script:cores) { throw 'No processor information.' }
    $script:cores | ForEach-Object { [pscustomobject]@{ NumberOfCores = $_ } }
}
# A runner root as the fleet installer lays it out: <root>\<n>, with .ab-ci-ready in each verified runner. This job is 1.
function New-Machine([int[]]$Cores, [string[]]$Ready, [string[]]$Unready = @()) {
    $script:cores = $Cores
    $root = Join-Path $scratch "runners-$([guid]::NewGuid().ToString('N'))"
    foreach ($name in @($Ready) + @($Unready)) { New-Item -ItemType Directory -Force (Join-Path $root $name) | Out-Null }
    foreach ($name in $Ready) {
        $marker = Join-Path (Join-Path $root $name) '.ab-ci-ready'
        Set-Content $marker 'ready'
        # A dot file is hidden on Linux, where CI runs this: hidden on Windows too, so both clean up the same files.
        if ($IsWindows -ne $false) { (Get-Item -LiteralPath $marker).Attributes = 'Hidden' }
    }
    $env:RUNNER_TEMP = Join-Path $root '1/_work/_temp'
}
$script:cases = @(
    @{ Id = 'one'; Class = 'Example.Tests'; Method = 'Theory'; Name = 'Example.Tests.Theory(value: "  unfinished (draft)|a&b  ")' }
    @{ Id = 'two'; Class = 'Example.Tests'; Method = 'Theory'; Name = 'Example.Tests.Theory(value: "passed")' }
)
function Write-Trx([string]$Directory, [string]$Assembly, [string[]]$Outcomes, [string]$State = 'Failed') {
    New-Item -ItemType Directory -Force $Directory | Out-Null
    $results = for ($i = 0; $i -lt $Outcomes.Count; $i++) {
        $c = $script:cases[$i]
        $name = [Security.SecurityElement]::Escape($c.Name)
        "<UnitTestResult testId='$($c.Id)' testName='$name' outcome='$($Outcomes[$i])' />"
    }
    $definitions = foreach ($c in $script:cases) {
        $method = [Security.SecurityElement]::Escape($c.Method)
        "<UnitTest id='$($c.Id)' storage='$Assembly.dll'><TestMethod className='$($c.Class)' name='$method' /></UnitTest>"
    }
    $failed = @($Outcomes | Where-Object { $_ -eq 'Failed' }).Count
    $passed = @($Outcomes | Where-Object { $_ -eq 'Passed' }).Count
    @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results>$($results -join '')</Results><TestDefinitions>$($definitions -join '')</TestDefinitions>
<ResultSummary outcome="$State"><Counters total="$($Outcomes.Count)" executed="$($Outcomes.Count)" passed="$passed" failed="$failed" error="0" aborted="0" timeout="0" /></ResultSummary>
</TestRun>
"@ | Set-Content (Join-Path $Directory "$Assembly.trx")
}
# Linux PATH entries can expose multiple native dotnet applications.
function Get-Command([string]$Name, [string]$CommandType) {
    $applications = @(Microsoft.PowerShell.Core\Get-Command $Name -CommandType $CommandType)
    $applications
    $applications[0]
}
# Tee-Object still captures stand-in output; do not emit its fake workflow commands in CI.
function Out-Host { process {} }
function dotnet {
    if ($args -contains 'dotnet-test-command') {
        if ($script:scenario -eq 'command-error') { $global:LASTEXITCODE = 2; return }
        & (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source @args
        return
    }
    $script:calls.Add(@($args))
    $script:processors.Add([string]$env:DOTNET_PROCESSOR_COUNT)
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'tool') {
        if ($script:scenario -ne 'no-trx') {
            $outcomes = if ($script:scenario -eq 'theory-method') { @('Failed', 'Failed') } else { @('Failed', 'Passed') }
            Write-Trx $script:first 'Example.Tests' $outcomes
            if ($script:scenario -ne 'missing-project') {
                $otherOutcome = if ($script:scenario -in 'multiple', 'retry-hung-then-silent') { 'Failed' } else { 'Passed' }
                Write-Trx $script:first 'Other.Tests' @($otherOutcome) 'Completed'
            }
        }
        switch ($script:scenario) {
            { $_ -in 'hung', 'crashed' } {
                [void](Write-BlameSequence (Join-Path $script:first 'blame') @(@{ Name = 'Example.Tests.Stuck' }))
                Get-HostLogOutput -Watchdog:($script:scenario -eq 'hung') | Write-Output
            }
            'green' { $global:LASTEXITCODE = 0; return }
            'bad-exit' { $global:LASTEXITCODE = 2; return }
            'no-failed-tests' { Write-Trx $script:first 'Example.Tests' @('Passed', 'Passed') 'Completed' }
            'ambiguous-case' {
                $path = Join-Path $script:first 'Example.Tests.trx'
                $old = [Security.SecurityElement]::Escape($script:cases[1].Name)
                $new = [Security.SecurityElement]::Escape($script:cases[0].Name)
                (Get-Content $path -Raw).Replace($old, $new) | Set-Content $path
            }
            'coverage-error' { Write-Output 'Error: Failed to collect coverage.' }
            'assertion-annotation' { Write-Output '  Not found: "::error::"' }
            'assertion-error-label' { Write-Output '  Expected: error: x' }
            'github-annotation' { Write-Output '::error::A failed test emitted an annotation.' }
            'compiler-error' { Write-Output 'x.cs(1,2): error CS0001: y' }
            'msbuild-error' { Write-Output 'MSBUILD : error MSB1009: Project file does not exist.' }
            'alphanumeric-build-error' { Write-Output 'project.csproj : error A1B2: A custom target failed.' }
            'uncoded-build-error' { Write-Output 'project.csproj : error : A custom target failed.' }
            'malformed' { Set-Content (Join-Path $script:first 'Other.Tests.trx') '<broken>' }
            'aborted' { Write-Trx $script:first 'Other.Tests' @('Passed') 'Aborted' }
            'run-error' {
                $path = Join-Path $script:first 'Other.Tests.trx'
                (Get-Content $path -Raw).Replace('</ResultSummary>', '<RunInfos><RunInfo outcome="Error" /></RunInfos></ResultSummary>') | Set-Content $path
            }
            { $_ -in 'adapter-failed', 'adapter-host', 'adapter-twice-red' } {
                Remove-Item -LiteralPath (Join-Path $script:first 'Example.Tests.trx')
                if ($script:scenario -eq 'adapter-host') {
                    Write-AdapterTrx $script:first $script:cases[0].Name -Passed 3450 -Skipped 0
                } else {
                    Write-AdapterTrx $script:first $script:cases[0].Name
                }
            }
        }
        $global:LASTEXITCODE = 1
        return
    }
    $directory = $args[[array]::IndexOf($args, '--results-directory') + 1]
    if ($script:scenario -eq 'retry-no-trx') { return }
    $outcome = if ($script:scenario -in 'twice-red', 'adapter-twice-red') { 'Failed' } elseif ($script:scenario -eq 'retry-skipped') { 'NotExecuted' } else { 'Passed' }
    $assembly = [IO.Path]::GetFileNameWithoutExtension($args[1])
    Write-Trx $directory $assembly @($outcome) 'Completed'
    if ($script:scenario -in 'broadened-retry', 'theory-rows', 'theory-method', 'theory-sibling-fails') {
        $siblingOutcome = if ($script:scenario -eq 'theory-sibling-fails') { 'Failed' } else { 'Passed' }
        Write-Trx $directory $assembly @('Passed', $siblingOutcome) 'Completed'
        if ($script:scenario -eq 'broadened-retry') {
            $path = Join-Path $directory "$assembly.trx"
            $xml = [xml](Get-Content $path -Raw)
            $xml.TestRun.TestDefinitions.UnitTest[1].TestMethod.name = 'Unrelated'
            $xml.Save($path)
        }
    }
    if ($script:scenario -eq 'wrong-case') {
        $path = Join-Path $directory 'Example.Tests.trx'
        $old = [Security.SecurityElement]::Escape($script:cases[0].Name)
        $new = [Security.SecurityElement]::Escape($script:cases[1].Name)
        (Get-Content $path -Raw).Replace($old, $new) | Set-Content $path
    }
    # The second project's retry of the last of these prints nothing.
    if ($script:scenario -eq 'retry-hung' -or ($script:scenario -eq 'retry-hung-then-silent' -and $script:calls.Count -eq 2)) {
        [void](Write-BlameSequence (Join-Path $directory 'blame') @(@{ Name = 'Example.Tests.StuckAgain' }))
        Get-HostLogOutput -Watchdog | Write-Output
    }
    if ($script:scenario -in @('twice-red', 'retry-crash', 'retry-hung', 'retry-hung-then-silent', 'broken-retry-check')) { $global:LASTEXITCODE = 1 }
}
function Run-Case([string]$Name, [string]$Target = 'selected.slnf') {
    $script:scenario = $Name
    $script:calls = [Collections.Generic.List[object]]::new()
    $script:processors = [Collections.Generic.List[string]]::new()
    $script:first =Join-Path $scratch "$Name-results"
    $env:GITHUB_STEP_SUMMARY = Join-Path $scratch "$Name-summary.md"
    $message = ''
    try { $code = Invoke-ProductTestRetry -Target $Target -ResultsDirectory $script:first -Filter 'Category!=Process' }
    catch { $code = 1; $message = $_.Exception.Message }
    [pscustomobject]@{
        Code = $code; Calls = $script:calls.ToArray(); Message = $message; Processors = $script:processors.ToArray()
        Summary = if (Test-Path $env:GITHUB_STEP_SUMMARY) { Get-Content $env:GITHUB_STEP_SUMMARY -Raw } else { '' }
    }
}
Push-Location $scratch
try {
    foreach ($project in 'Example.Tests', 'Other.Tests') {
        "<Project><ItemGroup><PackageReference Include='Microsoft.NET.Test.Sdk' /></ItemGroup></Project>" | Set-Content "$project.csproj"
    }
    '<Solution><Project Path="Example.Tests.csproj" /><Project Path="Other.Tests.csproj" /></Solution>' | Set-Content 'all.slnx'
    '{"solution":{"path":"all.slnx","projects":["Example.Tests.csproj","Other.Tests.csproj"]}}' | Set-Content 'selected.slnf'
    $r = Run-Case 'command-error'
    Assert ($r.Code -ne 0 -and -not $r.Calls.Count -and $r.Message -like '*crash-diagnostic test command failed*') 'a failed native command builder never starts coverage or tests'
    $r = Run-Case 'green'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 1 -and -not $r.Summary) 'a successful first attempt never retries'
    $r = Run-Case 'recovered'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2) 'one failed case gets exactly one retry'
    $firstCommand = $r.Calls[0][-1]
    Assert ($firstCommand.Contains('--filter "Category!=Process"') -and $firstCommand.Contains('--blame-crash')) 'coverage preserves selection and crash diagnostics'
    $retry = $r.Calls[1]
    $filter = $retry[[array]::IndexOf($retry, '--filter') + 1]
    Assert ([IO.Path]::GetFileName($retry[1]) -eq 'Example.Tests.csproj' -and '--no-build' -in $retry) 'only the failed project runs again without a build'
    Assert ($filter -ceq 'FullyQualifiedName=Example.Tests.Theory') 'spaces, quotes and parentheses in theory arguments never enter the retry filter'
    Assert ($r.Summary.Contains([Net.WebUtility]::HtmlEncode($script:cases[0].Name)) -and $r.Summary.Contains('https://github.com/danswett/agent-bridge/issues/3191')) 'the summary names every retry and links its flake ledger'
    Assert (Test-Path (Join-Path $script:first 'Example.Tests.trx')) 'original failure evidence is retained'
    foreach ($name in 'assertion-annotation', 'assertion-error-label', 'github-annotation') {
        $r = Run-Case $name
        Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2) "$name does not prevent a single failed test from recovering on its one retry"
    }
    foreach ($name in 'compiler-error', 'msbuild-error', 'alphanumeric-build-error', 'uncoded-build-error') {
        $r = Run-Case $name
        Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 1 -and $r.Message -ceq 'Test/coverage command reported a non-test error; refusing recovery.') "$name refuses recovery even with complete failed-test TRX"
    }
    $script:cases[0].Method = 'Theory(value: "  unfinished (draft)|a&b  ")'
    $r = Run-Case 'theory-rows'
    $retry = $r.Calls[1]
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2 -and $retry[[array]::IndexOf($retry, '--filter') + 1] -ceq 'FullyQualifiedName=Example.Tests.Theory') 'theory suffixes in TRX methods are stripped and passing sibling rows are accepted'
    $script:cases[0].Method = 'Theory'
    $r = Run-Case 'theory-method'
    $retry = $r.Calls[1]
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2 -and $retry[[array]::IndexOf($retry, '--filter') + 1] -ceq 'FullyQualifiedName=Example.Tests.Theory') 'two failed rows of one theory produce one method clause and one retry'
    $theoryCase = $script:cases[0]
    $script:cases[0] = @{ Id = 'one'; Class = 'Example.Tests'; Method = 'Plain'; Name = 'Example.Tests.Plain' }
    $r = Run-Case 'plain'
    $retry = $r.Calls[1]
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2 -and $retry[[array]::IndexOf($retry, '--filter') + 1] -ceq 'FullyQualifiedName=Example.Tests.Plain') 'a plain failed case still retries once by its fully qualified method'
    $script:cases[0] = @{ Id = 'one'; Class = 'TypedDeliveryContractTests'; Method = 'Contract'; Name = 'TypedDeliveryContractTests.Contract' }
    $r = Run-Case 'contract'
    Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 1 -and $r.Message -ceq 'TypedDeliveryContractTests.Contract is a never-retried contract test; the job stays red.') 'a failed typed-delivery contract test is never retried'
    $script:cases[0] = $theoryCase
    $r = Run-Case 'solution' 'all.slnx'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2) 'whole-solution and selected-solution targets both retry'
    $runnerTemp = New-Item -ItemType Directory (Join-Path $scratch 'runner-temp')
    $absoluteTarget = Join-Path $runnerTemp.FullName 'selected.slnf'
    @{ solution = @{ path = (Resolve-Path 'all.slnx').Path; projects = @('Example.Tests.csproj', 'Other.Tests.csproj') } } |
        ConvertTo-Json -Depth 3 | Set-Content $absoluteTarget
    $r = Run-Case 'absolute-solution' $absoluteTarget
    Assert ($r.Calls.Count -ge 1 -and $r.Calls[0][-1].Contains("dotnet test `"$absoluteTarget`"")) 'a workflow-shaped filter with an absolute solution path reaches dotnet'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2 -and $r.Calls[1][1] -eq (Join-Path $scratch 'Example.Tests.csproj')) 'an absolute solution path resolves retry projects beside the solution, not the filter'
    $r = Run-Case 'multiple'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 3 -and $r.Summary.Contains('Other.Tests:')) 'failures in two projects each get one serial retry and a ledger entry'
    foreach ($name in 'no-trx', 'bad-exit', 'no-failed-tests', 'ambiguous-case', 'coverage-error', 'malformed', 'aborted', 'run-error', 'missing-project') {
        $r = Run-Case $name
        Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 1) "$name fails closed without a retry"
    }
    foreach ($name in 'twice-red', 'retry-no-trx', 'retry-crash', 'retry-skipped', 'wrong-case', 'broadened-retry', 'theory-sibling-fails') {
        $r = Run-Case $name
        Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 2) "$name remains red without a third attempt"
    }
    $r = Run-Case 'adapter-failed'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2) 'a complete xUnit TRX with a failed-case Error diagnostic and skipped rows retries once'
    $r = Run-Case 'adapter-host'
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2) 'the earlier Host-shaped TRX with one failure and 3450 passes retries once'
    $r = Run-Case 'adapter-twice-red'
    Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 2) 'a second failure after an adapter diagnostic stays red'
    $fixtureDirectory = Join-Path $scratch 'adapter-fixture'
    Write-AdapterTrx $fixtureDirectory $script:cases[0].Name
    $fixturePath = Join-Path $fixtureDirectory 'runner_net10.0[2].trx'
    $fixture = [xml](Get-Content -LiteralPath $fixturePath -Raw)
    foreach ($mutation in 'unchanged', 'foreign-error', 'unbacked-fail', 'passed-fail', 'missing-error-detail', 'extra-error', 'multiline-error', 'truncated', 'aborted', 'missing-definition', 'duplicate-definition', 'triple-definition', 'missing-id') {
        $document = $fixture.Clone()
        $run = $document.TestRun
        $diagnostic = $run.ResultSummary.RunInfos.RunInfo[0]
        switch ($mutation) {
            'foreign-error' { $diagnostic.Text = "Data collector 'Blame' error: test host crashed." }
            'unbacked-fail' { $diagnostic.Text = '[xUnit.net 00:03:16.68]     Example.Tests.Other [FAIL]' }
            'passed-fail' { $diagnostic.Text = '[xUnit.net 00:03:16.68]     Example.Tests.Case1 [FAIL]' }
            'missing-error-detail' { [void]$run.Results.UnitTestResult[0].RemoveChild($run.Results.UnitTestResult[0].Output) }
            'extra-error' {
                $extra = $diagnostic.Clone()
                $extra.Text = 'Coverage collection failed.'
                [void]$diagnostic.ParentNode.AppendChild($extra)
            }
            'multiline-error' { $diagnostic.Text += "`nTest host crashed." }
            'truncated' { $run.ResultSummary.Counters.total = '1343' }
            'aborted' { $run.ResultSummary.outcome = 'Aborted' }
            'missing-definition' { [void]$run.TestDefinitions.RemoveChild($run.TestDefinitions.UnitTest[0]) }
            'duplicate-definition' { [void]$run.TestDefinitions.AppendChild($run.TestDefinitions.UnitTest[0].Clone()) }
            'triple-definition' {
                [void]$run.TestDefinitions.AppendChild($run.TestDefinitions.UnitTest[0].Clone())
                [void]$run.TestDefinitions.AppendChild($run.TestDefinitions.UnitTest[0].Clone())
            }
            'missing-id' { $run.Results.UnitTestResult[0].RemoveAttribute('testId') }
        }
        $document.Save($fixturePath)
        $message = ''
        try { $parsed = @(Read-ProductTrx $fixtureDirectory) } catch { $message = $_.Exception.Message }
        if ($mutation -eq 'unchanged') {
            Assert (-not $message -and $parsed.Count -eq 1342 -and @($parsed | Where-Object Outcome -EQ Failed).Count -eq 1) 'real-shaped TRX counters, warning, skipped rows and bracket-suffixed filename are accepted'
        } elseif ($mutation -in 'missing-definition', 'duplicate-definition', 'triple-definition', 'missing-id') {
            Assert ($message -like 'Missing or ambiguous TRX definition*') "real-shaped $mutation evidence is refused by the identity check"
        } else {
            Assert ([bool]$message) "real-shaped $mutation evidence is refused"
        }
    }
    # The cap on a self-hosted runner (#4104): both dotnet test calls, and nowhere else.
    function Run-Capped([string]$Runner, [string]$Threads, [string]$Processors = '') {
        $env:RUNNER_ENVIRONMENT = $Runner
        $env:AB_TEST_THREADS = $Threads
        $env:DOTNET_PROCESSOR_COUNT = $Processors
        Remove-Item -LiteralPath (Join-Path $scratch 'recovered-results') -Recurse -ErrorAction SilentlyContinue
        $result = Run-Case 'recovered'
        $result | Add-Member After ([string]$env:DOTNET_PROCESSOR_COUNT) -PassThru
    }
    foreach ($runner in 'github-hosted', '') {
        $r = Run-Capped $runner '2'
        $label = if ($runner) { $runner } else { 'an unnamed' }
        Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2 -and $r.Calls[0][-1] -cnotmatch '\s-m:' -and -not @($r.Calls[1] -cmatch '^-m:').Count) "$label runner passes no project limit to either dotnet test"
        Assert (($r.Processors -join ',') -eq ',') "$label runner leaves the processor count alone"
    }
    New-Machine -Cores 16 -Ready (1..8)
    $r = Run-Capped 'self-hosted' ''
    Assert ($r.Code -eq 0 -and $r.Calls.Count -eq 2 -and $r.Calls[0][-1] -cmatch '\s-m:3(\s|\z)') 'a self-hosted first attempt carries the project limit derived from the machine'
    Assert (@($r.Calls[1] -ceq '-m:3').Count -eq 1 -and [IO.Path]::GetFileName($r.Calls[1][1]) -eq 'Example.Tests.csproj') 'a self-hosted retry carries the same project limit'
    Assert (($r.Processors -join ',') -eq '3,3') 'both self-hosted attempts and their test hosts see that many processors'
    Assert ($r.After -eq '') 'the processor count is removed again after the run'
    $r = Run-Capped 'self-hosted' '6' '12'
    Assert ($r.Calls[0][-1] -cmatch '\s-m:6(\s|\z)' -and @($r.Calls[1] -ceq '-m:6').Count -eq 1 -and ($r.Processors -join ',') -eq '6,6') 'AB_TEST_THREADS sets both limits on a self-hosted runner'
    Assert ($r.After -eq '12') 'a processor count the job already had comes back after the run'
    foreach ($bad in '0', '-1', '4.5', 'four', '1000', ' 4') {
        $r = Run-Capped 'self-hosted' $bad
        Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 0 -and $r.Message -like 'AB_TEST_THREADS must be*') "AB_TEST_THREADS '$bad' is refused before any test runs"
    }
    # Physical cores over the runners on this machine, never under 3 or over 4; AB_TEST_THREADS only overrides.
    $env:RUNNER_ENVIRONMENT = 'self-hosted'
    $env:AB_TEST_THREADS = $null
    foreach ($case in @(
            @{ Cores = @(16); Runners = 8; Cap = 3; Why = '16 cores for 8 runners is 2, raised to the floor of 3' }
            @{ Cores = @(16); Runners = 6; Cap = 3; Why = '16 cores for 6 runners is 2, raised to the floor of 3' }
            @{ Cores = @(16); Runners = 5; Cap = 3; Why = '16 cores for 5 runners is 3, rounded down' }
            @{ Cores = @(16); Runners = 4; Cap = 4; Why = '16 cores for 4 runners is 4' }
            @{ Cores = @(32); Runners = 6; Cap = 4; Why = '32 cores for 6 runners is 5, held at the cap of 4' }
            @{ Cores = @(16, 16); Runners = 8; Cap = 4; Why = 'the cores of every processor are added up' }
        )) {
        New-Machine -Cores $case.Cores -Ready (1..$case.Runners)
        Assert ((Get-ProductTestCap) -eq $case.Cap) $case.Why
    }
    New-Machine -Cores 32 -Ready (1..8) -Unready '9', '10', '11'
    New-Item -ItemType Directory (Join-Path $env:RUNNER_TEMP '../../../cache') | Out-Null
    Set-Content (Join-Path $env:RUNNER_TEMP '../../../cache/.ab-ci-ready') 'ready'
    Assert ((Get-ProductTestCap) -eq 4) 'only numbered folders with the ready marker count as runners'
    New-Machine -Cores 32 -Ready '2', '3' -Unready '1'
    Assert ((Get-ProductTestCap) -eq 3) 'a job whose own folder is not a verified runner cannot count them, and takes 3'
    New-Machine -Cores 32 -Ready '1'
    $env:RUNNER_TEMP = $null
    Assert ((Get-ProductTestCap) -eq 3) 'no runner temp folder means no runner count, and 3'
    New-Machine -Cores 32 -Ready '1'
    $script:cores = $null
    Assert ((Get-ProductTestCap) -eq 3) 'unreadable processors take 3'
    New-Machine -Cores 0 -Ready '1'
    Assert ((Get-ProductTestCap) -eq 3) 'a core count of zero takes 3'
    $env:AB_TEST_THREADS = '2'
    New-Machine -Cores 32 -Ready '1'
    Assert ((Get-ProductTestCap) -eq 2) 'AB_TEST_THREADS overrides what the machine gives'
    $env:RUNNER_ENVIRONMENT = 'github-hosted'
    $env:AB_TEST_THREADS = $null
    Assert ((Get-ProductTestCap) -eq 0) 'a hosted runner has no cap, whatever its folders say'
    $env:DOTNET_PROCESSOR_COUNT = $null
    $env:RUNNER_TEMP = $null
    # A test host the inactivity watchdog killed says so, with the test in progress; a crash does not (#4693).
    $env:RUNNER_ENVIRONMENT = 'github-hosted'
    $says = 'killed by the inactivity watchdog after 5 minutes: last test running: '
    $logs = Join-Path $scratch 'watchdog-logs'
    $file = Write-BlameSequence (Join-Path $logs 'a') @(@{ Name = 'Example.Tests.Done'; Done = $true }, @{ Name = 'Example.Tests.Stuck' })
    $unpaired = ' (not paired: no results file shows which host the watchdog killed)'
    $kill = @(Get-WatchdogKill $logs (Get-HostLogOutput -Watchdog))
    Assert ($kill.Count -eq 1 -and $kill[0] -ceq "${says}Example.Tests.Stuck [Example.Tests]$unpaired") 'a watchdog kill names the watchdog and the test that never finished'
    Assert (-not @(Get-WatchdogKill $logs (Get-HostLogOutput)).Count) 'a crash with an unfinished test is not called a watchdog kill'
    Assert (-not @(Get-WatchdogKill $logs 'Assert failed: The specified inactivity time of 5 minutes has elapsed').Count) 'words quoted by a test, without the collector, are not a kill'
    Assert (-not @(Get-WatchdogKill $logs "   Expected: $script:KilledText").Count) 'the whole message quoted inside a failure''s line is not a kill'
    [void](Write-BlameSequence (Join-Path $logs 'run/In/runner') @(@{ Name = 'Example.Tests.Stuck' }) -File $file)
    Assert (@(Get-WatchdogKill $logs (Get-HostLogOutput -Watchdog)).Count -eq 1) 'a sequence log the TRX logger copied is counted once'
    [void](Write-BlameSequence (Join-Path $logs 'b') @(@{ Name = 'Other.Tests.First' }, @{ Name = 'Other.Tests.Row'; Display = "Other.Tests.Row(text: `"50%`nnext`")" }) 'Other.Tests')
    $kill = @(Get-WatchdogKill $logs (Get-HostLogOutput -Watchdog)) | Sort-Object
    Assert ($kill.Count -eq 2 -and @($kill | Where-Object { $_.EndsWith($unpaired) }).Count -eq 2) 'with the console alone every stopped host is listed, and none is claimed to be the killed one'
    Assert (@($kill | Where-Object { $_.StartsWith("${says}Other.Tests.Row(text: `"50% next`") [Other.Tests]; also unfinished: Other.Tests.First") }).Count -eq 1) 'the last test started is named first, its theory case on one line, the others after it'
    $annotation = @(Write-WatchdogAnnotation @($kill | Where-Object { $_ -like '*Other.Tests.Row*' }) 6>&1) -join ''
    Assert ($annotation.StartsWith('::error title=Inactivity watchdog::killed by') -and $annotation.Contains('50%25 next')) 'the annotation escapes what GitHub would read as its own syntax'
    $messy = Join-Path $scratch 'watchdog-messy'
    $rows = @(1..7 | ForEach-Object { @{ Name = 'Example.Tests.Row'; Display = "Example.Tests.Row($_$('x' * 400))" } })
    [void](Write-BlameSequence (Join-Path $messy 'many') $rows)
    [void](Write-BlameSequence (Join-Path $messy 'clean') @(@{ Name = 'Clean.Tests.Done'; Done = $true }) 'Clean.Tests')
    Set-Content (Join-Path $messy 'broken.trx') '<broken>'
    Set-Content (Join-Path $messy 'Sequence_broken.xml') '<TestSequence><Test'
    $kill = @(Get-WatchdogKill $messy (Get-HostLogOutput -Watchdog))
    Assert ($kill.Count -eq 1 -and $kill[0].StartsWith("${says}Example.Tests.Row(7")) 'damaged logs and a host with every test finished add nothing and hide nothing'
    Assert ($kill[0].Length -lt 2200 -and $kill[0].Contains('x... [Example.Tests]') -and $kill[0].Contains(' and 1 more (not paired')) 'long case names are cut and a long list is counted, not printed'
    $copies = Join-Path $scratch 'watchdog-copies'
    $file = Write-BlameSequence (Join-Path $copies 'b-good') @(@{ Name = 'Example.Tests.Stuck' })
    New-Item -ItemType Directory (Join-Path $copies 'a-damaged') | Out-Null
    Set-Content (Join-Path $copies "a-damaged/$file") '<TestSequence><Test'
    $kill = @(Get-WatchdogKill $copies (Get-HostLogOutput -Watchdog))
    Assert ($kill.Count -eq 1 -and $kill[0].StartsWith("${says}Example.Tests.Stuck")) 'a damaged copy of a sequence log does not hide the good one'
    # The killed host's own results file lists its sequence log: only that pairs a kill with a test.
    $paired = Join-Path $scratch 'watchdog-paired'
    $hung = Write-BlameSequence (Join-Path $paired 'hung') @(@{ Name = 'Hung.Tests.Stuck' }) 'Hung.Tests'
    [void](Write-BlameSequence (Join-Path $paired 'crashed') @(@{ Name = 'Other.Tests.CrashedHere' }) 'Other.Tests')
    Write-StoppedTrx $paired -Watchdog -Logs $hung -Name 'hung'
    Write-StoppedTrx $paired -Name 'crashed'
    $kill = @(Get-WatchdogKill $paired (Get-HostLogOutput -Watchdog))
    Assert ($kill.Count -eq 1 -and $kill[0] -ceq "${says}Hung.Tests.Stuck [Hung.Tests]") 'a crash in another host is not named as the watchdog kill'
    Write-StoppedTrx $paired -Watchdog -Name 'hung'
    $kill = @(Get-WatchdogKill $paired (Get-HostLogOutput -Watchdog))
    $none = "${says}unknown (the killed host's results file lists no readable sequence log with an unfinished test)"
    Assert ($kill.Count -eq 1 -and $kill[0] -ceq $none) 'a host killed with no test in progress is unknown, never another host''s test'
    Write-StoppedTrx $paired -Watchdog -Name 'hung' -Assembly 'Hung.Tests'
    Assert (@(Get-WatchdogKill $paired)[0].StartsWith("${says}unknown [Hung.Tests] (")) 'the project of a killed host is said when its results file shows it'
    Write-StoppedTrx $paired -Watchdog -Logs $hung -Name 'hung'
    $second = Write-BlameSequence (Join-Path $paired 'second') @(@{ Name = 'Second.Tests.Stuck' }) 'Second.Tests'
    Write-StoppedTrx $paired -Watchdog -Logs $second -Name 'second'
    $kill = @(Get-WatchdogKill $paired) | Sort-Object
    Assert (($kill -join '|') -ceq "${says}Hung.Tests.Stuck [Hung.Tests]|${says}Second.Tests.Stuck [Second.Tests]") 'two killed hosts are each paired with their own test'
    $kill = @(Get-WatchdogKill $paired @($script:KilledText, $script:KilledText, $script:KilledText))
    Assert ($kill.Count -eq 3 -and @($kill | Where-Object { $_ -ceq "${says}unknown (1 more in the console log than in readable results files)" }).Count -eq 1) 'a kill only the console shows is still said'
    $bare = Join-Path $scratch 'watchdog-bare'
    Write-StoppedTrx $bare -Watchdog
    $kill = @(Get-WatchdogKill $bare)
    Assert ($kill.Count -eq 1 -and $kill[0] -ceq $none) 'the TRX alone proves the kill, and a missing sequence log is said, not guessed'
    $consoleOnly = @(Get-WatchdogKill (Join-Path $scratch 'watchdog-none') (Get-HostLogOutput -Watchdog))
    Assert ($consoleOnly.Count -eq 1 -and $consoleOnly[0] -ceq "${says}unknown (no blame sequence log names an unfinished test)") 'a kill with no logs at all is unknown'
    $file = Write-BlameSequence (Join-Path $bare 'blame') @(@{ Name = 'Example.Tests.Stuck' })
    Write-StoppedTrx $bare -Watchdog -Logs $file
    $script:annotated = [Collections.Generic.List[string]]::new()
    function Write-WatchdogAnnotation([string[]]$Lines) { foreach ($line in $Lines) { $script:annotated.Add($line) } }
    $r = Run-Case 'hung'
    Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 1 -and $r.Message.StartsWith("${says}Example.Tests.Stuck")) 'a hung first attempt fails naming the watchdog and the test, with no retry'
    Assert ($script:annotated.Count -eq 1) 'a hung first attempt is annotated on the job'
    $script:annotated.Clear()
    $r = Run-Case 'crashed'
    Assert ($r.Message -ceq 'Test/coverage command reported a non-test error; refusing recovery.' -and -not $script:annotated.Count) 'a crashed first attempt is refused as before'
    $r = Run-Case 'retry-hung'
    Assert ($r.Code -ne 0 -and $script:annotated.Count -eq 1 -and $script:annotated[0].StartsWith("${says}Example.Tests.StuckAgain")) 'a hung retry is annotated with the watchdog and the test'
    $script:annotated.Clear()
    $r = Run-Case 'retry-hung-then-silent'
    Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 3 -and $script:annotated.Count -eq 1) 'a silent failed retry is not given the earlier project''s kill'
    # A fault in the check itself must not let the failure fall through to a retry or to green.
    function Get-WatchdogKill { throw 'check broke' }
    $r = Run-Case 'broken-check'
    Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 1 -and $r.Message -ceq 'The watchdog kill check failed, so the job stays red: check broke') 'a broken kill check on the first attempt stays red, retries nothing and says so'
    function Get-WatchdogKill([string]$ResultsDirectory) { if ((Split-Path -Leaf $ResultsDirectory) -like 'retry-*') { throw 'check broke' } }
    $r = Run-Case 'broken-retry-check'
    Assert ($r.Code -ne 0 -and $r.Calls.Count -eq 2 -and $r.Message -ceq 'The watchdog kill check failed, so the job stays red: check broke') 'a broken kill check on the retry stays red and says so'
    . (Join-Path $PSScriptRoot 'watchdog.ps1')
    $workflow = Get-Content -Raw (Join-Path $PSScriptRoot '..\.github\workflows\ci.yml')
    Assert ($workflow.Contains("if: env.DOTNET_TARGET != '' && (matrix.os == 'windows-latest' || matrix.os == 'windows-11-arm')")) 'both Windows product legs enter the same retry step'
    Assert ($workflow.Contains("if: env.DOTNET_TARGET != '' && matrix.os == 'ubuntu-latest'")) 'Linux retains the original coverage step'
    Assert ($workflow -match 'product-test-retry --target[^\r\n]+\r?\n\s*exit \$LASTEXITCODE' -and -not $workflow.Contains('. ./quality/product-test-retry.ps1')) 'the native Windows step propagates its retry exit without dot-sourcing the script'
}
finally {
    Pop-Location
    $env:GITHUB_STEP_SUMMARY = $originalSummary
    foreach ($name in $capNames) { [Environment]::SetEnvironmentVariable($name, $originalCap[$name]) }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
if ($script:failures) { throw "$script:failures retry assertions failed." }
& (Join-Path $PSScriptRoot 'test-product-shards.ps1')
