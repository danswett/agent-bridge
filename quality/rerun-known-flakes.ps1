# Re-runs the failed jobs of a red push run of ci.yml on main, once, when every test that failed
# is already filed as a flake (owner decision, 2026-11-08; quality/README.md §5). A real failure
# stays red: one failed test with no open `flaky` issue, a failed job with no test failure in
# its log (a build error, a hang), a re-run already made (attempt 2 or later) or a
# newer push run on main all leave the run as it is. #2018 also permits a first Windows
# timeout alongside recognized flakes on any OS; a Linux timeout is still refused.
#
# Each re-run is logged as a comment on every flake issue it concerned, one line per test in a
# fixed shape, so the flips of a test are countable from its issue:
#   rerun-known-flakes: test=<name> run=<id> attempt=1 job=<job>
#
#   pwsh quality/rerun-known-flakes.ps1 -RunId <id> -Repository danswett/agent-bridge [-DryRun]
#
# Run by .github/workflows/rerun-known-flakes.yml from main's copy, with GH_TOKEN the workflow's
# token (actions: write, issues: write). Nothing here checks out or runs the code of a run.
#Requires -Version 7
[CmdletBinding()]
param(
    [long]$RunId,
    [string]$Repository = $env:GITHUB_REPOSITORY,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Whose issues count as a test's flake record, as in the nightly hunt (#542): the repository's
# owner and the hunt's own bot. The `flaky` label alone is not enough.
$script:TrustedAuthors = @('danswett', 'app/github-actions', 'github-actions', 'github-actions[bot]')
$script:GhCommand = 'gh'
function Invoke-Gh {
    $global:LASTEXITCODE = 0
    $out = & $script:GhCommand @args
    if ($LASTEXITCODE -ne 0) { throw "gh $($args -join ' ') failed with exit code $LASTEXITCODE" }
    $out
}

# The tests a job's log says failed: dotnet's `  Failed Class.Method(args) [n ms]` lines
# (Class.Method, without the arguments) and Playwright's `  1) [webkit] › file.spec.mjs:43:1 › title`
# (file:line). A log line may start with the runner's timestamp.
function Get-FailedTests([string]$Log) {
    $Log = $Log -replace '\x1b\[[0-9;]*[A-Za-z]', ''
    if ($Log.Contains([char]27)) {
        Write-Warning 'Unrecognized terminal escape in job log; refusing a partial failure list.'
        return , [string[]]@()
    }
    $names = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($m in [regex]::Matches($Log, '(?m)^(?:\S+Z)?[ \t]*Failed[ \t]+(?<n>[A-Za-z_][\w+]*(?:\.[\w+]+)+)')) { [void]$names.Add($m.Groups['n'].Value) }
    foreach ($m in [regex]::Matches($Log, '(?m)^(?:\S+Z)?[ \t]*\d+\) \[[^\]\r\n]+\] › (?<f>[^\s:]+):(?<l>\d+)')) { [void]$names.Add("$($m.Groups['f'].Value):$($m.Groups['l'].Value)") }
    , [string[]]@($names)
}

# Why a failed or timed-out job's log keeps the run red, or $null. A never-retried contract failure must be
# ruled out, so an unreadable log, or a contract line the parser cannot read, refuses (#4791).
function Get-ContractHold([string]$Log, [string]$Job) {
    $plain = $Log -replace '\x1b\[[0-9;]*[A-Za-z]', ''
    if ($plain.Contains([char]27)) { return "job '$Job' ended with an unreadable log; a never-retried contract failure cannot be ruled out" }
    $held = @(Get-FailedTests $plain | Where-Object { $_ -match $script:NeverRerun }) | Select-Object -First 1
    if ($held) { return "'$held' (job '$Job') is a never-retried contract test" }
    if ($plain -match '(?im)^(?=.*TypedDeliveryContract)(?=.*\bfail).*$') { return "job '$Job' has an unparsed typed-delivery contract failure line" }
    $null
}

# The open flake issue that names the test, or $null. The name must stand alone in the issue's
# title or body: Class.Method.Other and file:430 are not Class.Method and file:43.
function Find-FlakyIssue([string]$Test, $Issues) {
    $pattern = '(?<![\w.:/])(?<!\w-)' + [regex]::Escape($Test) + '(?!\w|[-/]\w|\.\w)'
    foreach ($issue in $Issues) {
        if ($issue.author.login -notin $script:TrustedAuthors) { continue }
        if ("$($issue.title)`n$($issue.body)" -match $pattern) { return $issue }
    }
    $null
}

# $FailedByJob maps a failed job's name to the tests its log shows failed. Re-run only when
# there is at least one failed job, every one has at least one failed test, and every failed
# test has a flake issue. The typed-delivery contract stays red even with one (#4791).
$script:NeverRerun = '(^|[.+])TypedDeliveryContract(Guard)?Tests\.[^.]+$'
function Get-RerunDecision($FailedByJob, $Issues) {
    $matched = [System.Collections.Generic.List[object]]::new()
    $why = $null
    if ($FailedByJob.Count -eq 0) { $why = 'no failed job' }
    foreach ($job in $FailedByJob.Keys) {
        $tests = @($FailedByJob[$job])
        if ($tests.Count -eq 0) { $why = "job '$job' failed with no failed test in its log"; continue }
        foreach ($test in $tests) {
            # The typed-delivery contract stays red even with a flake issue (#4791).
            if ($test -match $script:NeverRerun) { $why = "'$test' (job '$job') is a never-retried contract test"; continue }
            $issue = Find-FlakyIssue $test $Issues
            if ($null -eq $issue) { $why = "'$test' (job '$job') has no open flake issue"; continue }
            $matched.Add([pscustomobject]@{ Job = $job; Test = $test; Issue = [int]$issue.number })
        }
    }
    [pscustomobject]@{ Rerun = ($null -eq $why); Reason = $why; Matched = @($matched) }
}

function Get-Pacific([datetime]$Utc) {
    try { [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId($Utc, 'America/Los_Angeles').ToString('yyyy-MM-dd HH:mm') + ' PT' }
    catch { $Utc.ToString('yyyy-MM-dd HH:mm') + ' UTC' }
}

function Get-CiGateEchoes([string[]]$Names, [StringComparer]$Comparer = [StringComparer]::Ordinal) {
    $gates = [Collections.Generic.HashSet[string]]::new($Comparer)
    $qualityInputs = [Collections.Generic.HashSet[string]]::new([string[]]@('plan', 'runner-pool', 'product', 'product-complete', 'ha-integration', 'light'), $Comparer)
    $appInputs = [Collections.Generic.HashSet[string]]::new([string[]]@('plan', 'app-pack', 'app', 'app-installer'), $Comparer)
    foreach ($name in $Names) {
        $family = ($name -split ' \(', 2)[0]
        if ($qualityInputs.Contains($family)) { [void]$gates.Add('quality-gate') }
        if ($appInputs.Contains($family)) { [void]$gates.Add('app-gate') }
    }
    return ,$gates
}

function Invoke-RerunKnownFlakes([long]$RunId, [string]$Repository, [switch]$DryRun) {
    $run = Invoke-Gh api "repos/$Repository/actions/runs/$RunId" | ConvertFrom-Json
    if ($run.path -ne '.github/workflows/ci.yml' -or $run.event -ne 'push' -or $run.head_branch -ne 'main' -or $run.head_repository.full_name -ne $Repository) {
        return [pscustomobject]@{ Rerun = $false; Reason = 'not a push run of ci.yml on main'; Matched = @() }
    }
    if ($run.conclusion -notin @('failure', 'timed_out')) { return [pscustomobject]@{ Rerun = $false; Reason = "the run ended $($run.conclusion), not failure or timed_out"; Matched = @() } }
    if ($run.run_attempt -ne 1) { return [pscustomobject]@{ Rerun = $false; Reason = "attempt $($run.run_attempt): a run is re-run once"; Matched = @() } }

    $newer = (Invoke-Gh api "repos/$Repository/actions/runs?branch=main&event=push&per_page=10" | ConvertFrom-Json).workflow_runs |
        Where-Object { $_.path -eq '.github/workflows/ci.yml' -and $_.id -ne $RunId -and [datetime]$_.created_at -gt [datetime]$run.created_at }
    if (@($newer).Count -gt 0) { return [pscustomobject]@{ Rerun = $false; Reason = 'a newer push run of ci.yml exists on main'; Matched = @() } }

    $jobs = (Invoke-Gh api "repos/$Repository/actions/runs/$RunId/jobs?per_page=100" | ConvertFrom-Json).jobs
    if (@($jobs | Where-Object { $_.conclusion -eq 'cancelled' }).Count -gt 0) {
        return [pscustomobject]@{ Rerun = $false; Reason = 'a job was cancelled'; Matched = @() }
    }
    $timeouts = @($jobs | Where-Object { $_.conclusion -eq 'timed_out' })
    if (@($timeouts | Where-Object { 'windows-latest' -notin $_.labels -and 'windows-11-arm' -notin $_.labels }).Count -gt 0) {
        return [pscustomobject]@{ Rerun = $false; Reason = 'a non-Windows job timed out'; Matched = @() }
    }
    $gateJobs = Get-CiGateEchoes @($jobs | Where-Object { $_.conclusion -in @('failure', 'timed_out') } |
        ForEach-Object { $_.name }) ([StringComparer]::OrdinalIgnoreCase)
    # Completeness can fail independently: ignore it only beside a red product leg, still checked below.
    if (@($jobs | Where-Object { $_.name -match '^product(?: \(|$)' -and $_.conclusion -in @('failure', 'timed_out') }).Count) {
        [void]$gateJobs.Add('product-complete')
    }
    $failedByJob = [ordered]@{}
    foreach ($job in @($jobs | Where-Object { $_.conclusion -eq 'failure' -and $_.name -notin $gateJobs })) {
        $log = (Invoke-Gh api "repos/$Repository/actions/jobs/$($job.id)/logs" --allow-escape-sequences) -join "`n"
        $held = Get-ContractHold $log $job.name
        if ($held) { return [pscustomobject]@{ Rerun = $false; Reason = $held; Matched = @() } }
        $failedByJob[$job.name] = Get-FailedTests $log
    }
    foreach ($job in $timeouts) {
        $log = (Invoke-Gh api "repos/$Repository/actions/jobs/$($job.id)/logs" --allow-escape-sequences) -join "`n"
        $held = Get-ContractHold $log $job.name
        if ($held) { return [pscustomobject]@{ Rerun = $false; Reason = $held; Matched = @() } }
    }
    $issues = Invoke-Gh issue list --repo $Repository --label flaky --state open --limit 200 --json 'number,title,body,author' | ConvertFrom-Json
    $decision = if ($timeouts.Count -gt 0 -and $failedByJob.Count -eq 0) {
        [pscustomobject]@{ Rerun = $true; Reason = $null; Matched = @() }
    } else { Get-RerunDecision $failedByJob $issues }
    if (-not $decision.Rerun -or $DryRun) { return $decision }

    Invoke-Gh run rerun $RunId --repo $Repository --failed | Out-Null
    $evidence = @("Re-ran failed jobs of run $RunId once from attempt=1; GitHub records the next attempt. A repeated failure stays red.")
    foreach ($job in @($jobs | Where-Object { $_.conclusion -in @('failure', 'timed_out') -and $_.name -notin $gateJobs })) {
        $reason = if ($job.conclusion -eq 'timed_out') { 'Windows timeout' }
            else { 'known flake: ' + (($decision.Matched | Where-Object Job -eq $job.name | ForEach-Object { "$($_.Test) (issue #$($_.Issue))" }) -join '; ') }
        $evidence += "job=$($job.id) name=$($job.name) attempt=1 reason=$reason"
    }
    $record = $evidence -join "`n"
    Write-Host $record
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $record }
    $when = Get-Pacific ([datetime]::UtcNow)
    foreach ($group in $decision.Matched | Group-Object Issue) {
        $lines = $group.Group | ForEach-Object { "rerun-known-flakes: test=$($_.Test) run=$RunId attempt=1 job=$($_.Job)" }
        $body = "Main's CI run $($run.html_url) (``$($run.head_sha.Substring(0, 8))``) failed on this known flake at $when. Its failed jobs were re-run once, automatically (quality/rerun-known-flakes.ps1). A real failure would have stayed red.`n`n" + ($lines -join "`n")
        Invoke-Gh issue comment $group.Name --repo $Repository --body $body | Out-Null
    }
    $decision
}

# Dot-sourced by the test, which calls the functions above.
if ($MyInvocation.InvocationName -eq '.') { return }

if (-not $RunId -or -not $Repository) { throw 'Give -RunId and -Repository (or run in Actions, where GITHUB_REPOSITORY is set).' }
$result = Invoke-RerunKnownFlakes -RunId $RunId -Repository $Repository -DryRun:$DryRun
$summary = if ($result.Rerun) {
    "Covered failures: re-run the failed jobs of run $RunId once. " + (($result.Matched | ForEach-Object { "$($_.Test) (issue #$($_.Issue))" }) -join '; ') + $(if ($DryRun) { ' (dry run: nothing re-run)' } else { '' })
} else { "Left as it is: $($result.Reason)." }
Write-Host $summary
if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $summary }
