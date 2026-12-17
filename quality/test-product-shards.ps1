#Requires -Version 7
# Offline: child processes and dotnet are stand-ins; no product test or network runs.
$ErrorActionPreference = 'Stop'
$helper = Join-Path $PSScriptRoot 'product-test-shards.ps1'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "ab shard checks $([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $scratch | Out-Null
$originalRunner = $env:RUNNER_ENVIRONMENT
$originalThreads = $env:AB_TEST_THREADS
$originalSummary = $env:GITHUB_STEP_SUMMARY
$env:RUNNER_ENVIRONMENT = 'github-hosted'
$env:GITHUB_STEP_SUMMARY = Join-Path $scratch 'job-summary.md'
$state = $global:AbProductShardChecks = @{ Failures = 0 }
function Check([bool]$Ok, [string]$Name) {
    if ($Ok) { Write-Host "PASS $Name" } else { Write-Host "FAIL $Name"; $global:AbProductShardChecks.Failures++ }
}
# Linux PATH entries can expose multiple native dotnet applications.
function Get-Command([string]$Name, [string]$CommandType) {
    $applications = @(Microsoft.PowerShell.Core\Get-Command $Name -CommandType $CommandType)
    $applications
    $applications[0]
}
function dotnet {
    if ($args -contains 'dotnet-test-command') {
        if ($global:AbProductShardChecks.scenario -eq 'command-error') { $global:LASTEXITCODE = 2; return }
        & (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source @args
        return
    }
    $state = $global:AbProductShardChecks
    $global:LASTEXITCODE = 0
    if ($args -contains 'shard-filter') {
        $state.queries.Add(@($args))
        if ($args[[array]::IndexOf($args, '--of') + 1] -ne 4 -or $state.scenario -eq 'plan-error') {
            $global:LASTEXITCODE = 1; return
        }
        if ($args -contains '--check') { return 'ok: 4 shards' }
        $assembly = $args[[array]::IndexOf($args, '--project') + 1]
        if ($state.scenario -eq 'invalid-choice') { return '' }
        if ($state.scenario -eq 'empty' -or $assembly -eq 'Empty.Tests') { return 'none' }
        if ($assembly -eq 'Example.Tests') { return 'FullyQualifiedName~Example.Tests.Cases.' }
        return 'all'
    }
    if ($args -contains 'merge') {
        $state.merges.Add(@($args))
        if ($state.scenario -eq 'merge-error') { $global:LASTEXITCODE = 2 }
        elseif ($state.scenario -ne 'no-merged-coverage') { Set-Content -LiteralPath $args[-1] '<coverage />' }
        return
    }
    $state.commands.Add([string]$args[-1])
    $directory = $state.worker.Results
    New-Item -ItemType Directory -Force $directory | Out-Null
    if ($state.scenario -eq 'summary') {
        Check ($env:GITHUB_STEP_SUMMARY -ceq (Join-Path $directory 'summary.md')) 'parallel workers never append to the same summary file'
        $state.worker.Assembly | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
    }
    if ($state.scenario -ne 'no-coverage') { Set-Content -LiteralPath (Join-Path $directory 'coverage.cobertura.xml') '<coverage />' }
    if ($state.scenario -ne 'no-trx') {
        $assembly = if ($state.scenario -eq 'wrong-assembly') { 'Foreign.Tests' } else { $state.worker.Assembly }
        if ($state.scenario -in 'empty-intersection', 'bad-empty', 'bad-empty-count') {
            $counters = if ($state.scenario -eq 'bad-empty') { '' } else { '<Counters total="0" executed="0" passed="0" failed="0" error="0" aborted="0" timeout="0" />' }
            if ($state.scenario -eq 'bad-empty-count') { $counters = $counters.Replace('total="0"', 'notRunnable="1" total="0"') }
            "<TestRun><ResultSummary outcome='Completed'>$counters</ResultSummary></TestRun>" |
                Set-Content -LiteralPath (Join-Path $directory 'tests.trx')
            return
        }
        @"
<TestRun><Results><UnitTestResult testId="one" testName="Example.Tests.Cases.Works" outcome="Passed" /></Results>
<TestDefinitions><UnitTest id="one" storage="$($assembly.ToLowerInvariant()).dll"><TestMethod className="Example.Tests.Cases" name="Works" /></UnitTest></TestDefinitions>
<ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" error="0" aborted="0" timeout="0" /></ResultSummary></TestRun>
"@ | Set-Content -LiteralPath (Join-Path $directory 'tests.trx')
    }
    if ($state.scenario -eq 'child-error' -and $state.worker.Assembly -eq 'Example.Tests') { $global:LASTEXITCODE = 2 }
}
function Start-Process {
    param($FilePath, $ArgumentList, $WorkingDirectory, $RedirectStandardOutput, $RedirectStandardError, [switch]$PassThru)
    $state = $global:AbProductShardChecks
    if ($state.scenario -eq 'start-error' -and $state.processes.Count) { throw 'Stand-in child start failed.' }
    Check ($ArgumentList -contains '-NonInteractive' -and $ArgumentList -contains '-JobFile') 'a child receives a data file, never a filter command line'
    Check ($WorkingDirectory -ceq $PWD.Path) 'each child retains the workspace tool manifest and coverage settings'
    $file = $ArgumentList[-1].Trim('"')
    $state.worker = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    $state.specs.Add($state.worker)
    $selection = (Get-Content -LiteralPath $state.worker.Target -Raw | ConvertFrom-Json).solution
    Check ([IO.Path]::IsPathRooted($selection.path) -and @($selection.projects).Count -eq 1) 'each child uses one selected project and the original absolute solution'
    # Exercise each platform-specific worker path independently of the fixture host.
    if ($state.scenario -in 'linux', 'summary', 'command-error') {
        $state.worker.Windows = $state.scenario -eq 'summary'
        $state.worker | ConvertTo-Json | Set-Content -LiteralPath $file
    }
    $code = 0
    try {
        & $helper -JobFile $file *> $RedirectStandardOutput
        $code = $LASTEXITCODE
        Set-Content -LiteralPath $RedirectStandardError ''
    } catch {
        $code = 1
        Set-Content -LiteralPath $RedirectStandardError $_.Exception.Message
        Set-Content -LiteralPath $RedirectStandardOutput ''
    }
    $process = [pscustomobject]@{ HasExited = $false; ExitCode = $code; Id = (123456 + $state.processes.Count); Handle = 0 }
    $process | Add-Member ScriptMethod WaitForExit { param([int]$Timeout) $this.HasExited = $true; if ($Timeout) { return $true } }
    $process | Add-Member ScriptMethod Dispose {}
    $process | Add-Member ScriptMethod Kill {
        param([bool]$EntireProcessTree)
        if (-not $EntireProcessTree) { throw 'Worker descendants were not stopped.' }
        $this.HasExited = $true
        $global:AbProductShardChecks.stopped++
    }
    $state.processes.Add($process)
    $state.maxRunning = [math]::Max($state.maxRunning, @($state.processes | Where-Object { -not $_.HasExited }).Count)
    return $process
}
function Run-Case([string]$Name, [string]$Target = 'selected.slnf', [int]$Of = 4) {
    $state = $global:AbProductShardChecks
    $state.scenario = $Name
    $state.queries = [Collections.Generic.List[object]]::new()
    $state.merges = [Collections.Generic.List[object]]::new()
    $state.commands = [Collections.Generic.List[string]]::new()
    $state.specs = [Collections.Generic.List[object]]::new()
    $state.processes = [Collections.Generic.List[object]]::new()
    $state.maxRunning = 0
    $state.stopped = 0
    $directory = Join-Path $scratch "$Name-results"
    $message = ''
    try { & $helper -Target $Target -Shard 1 -Of $Of -Filter 'Category!=Process' -ResultsDirectory $directory -QualityDll 'stand-in.dll' }
    catch { $message = $_.Exception.Message; Write-Host "CASE $Name refused: $message" }
    [pscustomobject]@{ Message = $message; Results = $directory }
}
Push-Location $scratch
try {
    $names = 'Empty.Tests', 'Example.Tests', 'New.Tests', 'Whole.Tests', 'More1.Tests', 'More2.Tests', 'More3.Tests'
    foreach ($name in $names) {
        "<Project><ItemGroup><PackageReference Include='Microsoft.NET.Test.Sdk' /></ItemGroup></Project>" | Set-Content "$name.csproj"
    }
    $projects = ($names | ForEach-Object { "<Project Path='$_.csproj' />" }) -join ''
    "<Solution>$projects</Solution>" | Set-Content 'all.slnx'
    @{ solution = @{ path = 'all.slnx'; projects = @('Empty.Tests.csproj', 'Example.Tests.csproj', 'New.Tests.csproj', 'Whole.Tests.csproj') } } |
        ConvertTo-Json -Depth 3 | Set-Content 'selected.slnf'

    $r = Run-Case 'selected'
    Check (-not $r.Message -and $state.specs.Count -eq 3) 'none is never run and unselected projects stay unselected'
    $filtered = $state.specs | Where-Object Assembly -EQ 'Example.Tests'
    Check ($filtered.Filter -ceq '(Category!=Process)&(FullyQualifiedName~Example.Tests.Cases.)') 'the ring filter intersects the class shard rather than broadening it'
    Check (@($state.specs | Where-Object { $_.Assembly -ne 'Example.Tests' -and $_.Filter -ceq 'Category!=Process' }).Count -eq 2) 'whole and new-project choices retain the existing filter'
    Check (@($state.queries | Where-Object { $_[[array]::IndexOf($_, '--of') + 1] -ne 4 }).Count -eq 0) 'every filter request pins the matrix count including the remainder'
    Check ($state.commands.Count -eq 3 -and @($state.commands | Where-Object { $_ -notmatch '--no-build' -or $_ -notmatch '--blame-crash' }).Count -eq 0) 'all selected projects retain no-build and crash diagnostics'
    Check ($state.merges.Count -eq 1 -and @($state.merges[0] | Where-Object { $_ -like '*project-*/coverage.cobertura.xml' -or $_ -like '*project-*\coverage.cobertura.xml' }).Count -eq 3) 'all project coverage inputs are merged once into the shard report'
    $r = Run-Case 'whole' 'all.slnx'
    Check (-not $r.Message -and $state.specs.Count -eq 6 -and $state.maxRunning -eq 4) 'whole-solution execution bounds hosted child processes to four'
    $env:RUNNER_ENVIRONMENT = 'self-hosted'
    $env:AB_TEST_THREADS = '3'
    $r = Run-Case 'capped' 'all.slnx'
    Check (-not $r.Message -and $state.maxRunning -eq 3) 'a self-hosted share also bounds the project workers'
    $env:RUNNER_ENVIRONMENT = 'github-hosted'
    $env:AB_TEST_THREADS = $null
    $r = Run-Case 'linux'
    Check (-not $r.Message -and $state.commands.Count -eq 3) 'Linux keeps its one coverage attempt per selected project'
    $r = Run-Case 'command-error'
    Check ([bool]$r.Message -and -not $state.commands.Count) 'a failed native command builder never starts shard coverage or tests'
    $r = Run-Case 'summary'
    Check (-not $r.Message -and @($state.specs | Where-Object { -not $_.Windows }).Count -eq 0 -and
        @(Get-Content -LiteralPath $env:GITHUB_STEP_SUMMARY).Count -eq 3) 'the parent serially retains every Windows worker summary on either fixture host'
    $r = Run-Case 'empty-intersection'
    Check (-not $r.Message -and $state.specs.Count -eq 3) 'complete zero-result TRX validates an empty ring/shard intersection'
    $r = Run-Case 'empty'
    $manifest = Get-Content -LiteralPath (Join-Path $r.Results 'shard.json') -Raw | ConvertFrom-Json
    Check (-not $r.Message -and -not $state.specs.Count -and -not $state.merges.Count -and $manifest.runningProjects -eq 0) 'an explicitly empty shard records no work without an unfiltered test run'
    foreach ($name in 'plan-error', 'invalid-choice') {
        $r = Run-Case $name
        Check ([bool]$r.Message -and -not $state.specs.Count) "$name fails before a child starts"
    }
    $r = Run-Case 'wrong-count' 'selected.slnf' 3
    Check ([bool]$r.Message -and -not $state.specs.Count) 'a mismatched matrix cannot silently lose the remainder'
    foreach ($name in 'child-error', 'no-trx', 'bad-empty', 'bad-empty-count', 'wrong-assembly', 'no-coverage', 'merge-error', 'no-merged-coverage') {
        $r = Run-Case $name
        Check ([bool]$r.Message -and $state.specs.Count -eq 3) "$name stays failed while the other selected projects finish"
    }
    $r = Run-Case 'start-error'
    Check ([bool]$r.Message -and $state.stopped -eq 1) 'a failed child start kills the complete owned worker tree'
    $r = Run-Case 'selected'
    Check ($r.Message -like '*fresh results directory*' -and -not $state.specs.Count) 'previous results cannot satisfy a new shard run'

    # A job timeout ends the shard script with no cleanup. Worker output held until exit never reached the
    # log, so main's timeout rerun could not see an already-failed contract and reran it green (#4791).
    $failLine = '[xUnit.net 00:00:01.23]     AgentBridge.Host.Tests.TypedDeliveryContractTests.Delivers(lane: 1) [FAIL]'
    $worker, $wrapper, $ready, $stop, $log = 'worker.ps1', 'shard.ps1', 'ready', 'stop', 'job.log' | ForEach-Object { Join-Path $scratch "timeout-$_" }
    @"
param([string]`$Ready, [string]`$Stop)
'$failLine'
Set-Content -LiteralPath `$Ready `$PID
`$deadline = (Get-Date).AddSeconds(60)
while (-not (Test-Path -LiteralPath `$Stop) -and (Get-Date) -lt `$deadline) { Start-Sleep -Milliseconds 100 }
"@ | Set-Content -LiteralPath $worker
    @'
param([string]$Helper, [string]$Worker, [string]$Ready, [string]$Stop)
$ErrorActionPreference = 'Stop'
function dotnet { $global:LASTEXITCODE = 0; if ($args -contains '--check') { 'ok: 4 shards' } elseif ($args -contains 'shard-filter') { 'all' } }
function Start-Process {
    param($FilePath, $ArgumentList, $WorkingDirectory, $RedirectStandardOutput, $RedirectStandardError, [switch]$PassThru)
    $real = Microsoft.PowerShell.Management\Start-Process $FilePath -ArgumentList @('-NoProfile', '-NonInteractive', '-File', "`"$Worker`"", "`"$Ready`"", "`"$Stop`"") `
        -WorkingDirectory $WorkingDirectory -RedirectStandardOutput $RedirectStandardOutput -RedirectStandardError $RedirectStandardError -PassThru
    $process = [pscustomobject]@{ Real = $real; Ready = $Ready; Ticks = 0 }
    $process | Add-Member ScriptProperty HasExited { $this.Real.HasExited }
    $process | Add-Member ScriptProperty Handle { $this.Real.Handle }
    # The job timeout: a few polls after the worker printed its failure, end abruptly, running no finally block.
    $process | Add-Member ScriptMethod WaitForExit {
        param([int]$Timeout)
        if ((Test-Path -LiteralPath $this.Ready) -and ++$this.Ticks -ge 3) { [Environment]::Exit(124) }
        $this.Real.WaitForExit([math]::Max($Timeout, 100))
    }
    $process
}
& $Helper -Target timeout.slnf -Shard 1 -Of 4 -ResultsDirectory (Join-Path $PWD 'timeout-results') -QualityDll stand-in.dll
'@ | Set-Content -LiteralPath $wrapper
    @{ solution = @{ path = 'all.slnx'; projects = @('Whole.Tests.csproj') } } | ConvertTo-Json -Depth 3 | Set-Content 'timeout.slnf'
    $temp = $env:TEMP, $env:TMP, $env:TMPDIR
    $env:TEMP = $env:TMP = $env:TMPDIR = $scratch
    try {
        $shell = Microsoft.PowerShell.Management\Start-Process (Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })) -ArgumentList @(
            '-NoProfile', '-NonInteractive', '-File', "`"$wrapper`"", "`"$helper`"", "`"$worker`"", "`"$ready`"", "`"$stop`""
        ) -WorkingDirectory $scratch -RedirectStandardOutput $log -RedirectStandardError "$log.err" -PassThru
    }
    finally { $env:TEMP, $env:TMP, $env:TMPDIR = $temp }
    $ended = $shell.WaitForExit(60000)
    if (-not $ended) { $shell.Kill() }
    New-Item -ItemType File $stop | Out-Null
    if (Test-Path -LiteralPath $ready) { Get-Process -Id ([int](Get-Content -LiteralPath $ready)) -ErrorAction SilentlyContinue | ForEach-Object { $null = $_.WaitForExit(10000) } }
    $text = Get-Content -LiteralPath $log -Raw
    Check ($ended -and $shell.ExitCode -eq 124 -and "$text".Contains($failLine)) 'a running worker failure line is in the job log before a job timeout ends the shard'
    $held = & { . (Join-Path $PSScriptRoot 'rerun-known-flakes.ps1'); Get-ContractHold "$text" 'product (windows-latest, 4/4)' }
    Check ("$held" -like '*typed-delivery contract failure*') 'that timed-out job log then keeps the contract failure red with no rerun'
}
finally {
    Pop-Location
    $env:RUNNER_ENVIRONMENT = $originalRunner
    $env:AB_TEST_THREADS = $originalThreads
    $env:GITHUB_STEP_SUMMARY = $originalSummary
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
if ($state.Failures) { throw "$($state.Failures) product shard checks failed." }
