#Requires -Version 7
# Offline only: every GitHub request must match this stand-in.
$ErrorActionPreference = 'Stop'
$savedSummary = $env:GITHUB_STEP_SUMMARY; $env:GITHUB_STEP_SUMMARY = $null
try {
. (Join-Path $PSScriptRoot 'main-red.ps1')
$script:GhCommand = 'Fake-Gh'
# A fake catalog: header comments and non-post-merge suites' tier_jobs must not count.
$tierPath = [IO.Path]::GetTempFileName()
Set-Content -LiteralPath $tierPath -Value @'
#   tier_jobs: [product]
suites:
  - id: pwa-ui
    where: ci.yml pwa-ui
    tier: post-merge  # WebKit after merge
    tier_jobs: ['pwa-ui (webkit 1/3)', pwa-e2e, "probe, light", 'app-installer (win-x64)']
  - id: product
    tier_jobs: [product]
  - id: lab
    tier: blocking
    tier_jobs: [spikes]
'@
$script:CatalogPath = $tierPath
$script:failures = 0
$script:checks = 0
function Assert([bool]$Ok, [string]$Name) {
    $script:checks++
    if ($Ok) { "ok   $Name" } else { "FAIL $Name"; $script:failures++ }
}
function Reset-Scenario {
    $script:s = @{ conclusion = 'failure'; run = 100; attempt = 1; newest = 100; status = 'completed'; event = 'push'
        branch = 'main'; repo = 'o/r'; path = '.github/workflows/ci.yml'; open = $false
        log = '  Failed A.B.C.Method [1 s]'; unreadable = $false; jobName = 'product'; jobConclusion = 'failure'
        body = ''; comments = @(); writes = @(); calls = @(); foreign = $false; extraJobs = @(); title = ''; failComment = ''; created = $false
        closeFails = 0; closeAttempts = 0; clock = 0
        flaky = @(); flakyFails = $false; commits = @(); prFiles = @{}; compareFails = $false; graphqlFails = $false; nullRepo = $false
        totalCommits = $null; runShas = @{} }
}
# $s.runs maps run number to its attempts' conclusions, oldest first; 'running' is an unfinished attempt.
function Get-FakeTime([int]$Second) { [DateTime]::new(2026, 11, 20, 12, 0, 0, [DateTimeKind]::Utc).AddSeconds($Second).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") }
function New-FakeAttempt([int]$Id, [int]$N) {
    $c = $s.runs[$Id][$N - 1]
    @{ id = $Id; run_number = $Id; run_attempt = $N; status = $(if ($c -eq 'running') { 'in_progress' } else { 'completed' })
        conclusion = $(if ($c -ne 'running') { $c }); head_sha = $(if ($s.runShas.ContainsKey($Id)) { $s.runShas[$Id] } else { 'abcdef0123456789' }); head_branch = 'main'; event = 'push'
        path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'o/r' } }
}
function Fake-Gh {
    $a = $args -join ' '
    $s.calls += ,@($args)
    $run = @{ id = $s.run; run_number = $s.run; conclusion = $s.conclusion; status = $s.status; run_attempt = $s.attempt
        head_sha = 'abcdef0123456789'; head_branch = $s.branch; event = $s.event; path = $s.path
        head_repository = @{ full_name = $s.repo } }
    if ($args[0] -eq 'issue' -and $args[1] -in @('list', 'view')) {
        $fields = if ($args[1] -eq 'view') { 'comments' } elseif ($args -contains 'all') { 'number,body,author,state,title' } else { 'number,body,author,title' }
        $json = [array]::IndexOf($args, '--json')
        if ($json -lt 0 -or $args.Count -ne $json + 2 -or $args[$json + 1] -isnot [string] -or
            $args[$json + 1] -cne $fields) {
            throw "Expected --json '$fields' as one final string argument"
        }
    }
    switch -Regex ($a) {
        '^api repos/o/r/actions/runs/\d+$' {
            if ($s.ContainsKey('triggerConclusion')) { $run.conclusion = $s.triggerConclusion }
            $run | ConvertTo-Json; return
        }
        '^api repos/o/r/actions/workflows/ci.yml/runs\?' {
            if ($a -notmatch 'per_page=100' -or $a -match 'status=completed') { throw 'Require one bounded page including in-flight retries' }
            $run.id = $s.newest; $run.run_number = $s.newest
            $runs = if ($s.ContainsKey('runs')) { @(foreach ($k in $s.runs.Keys) { New-FakeAttempt $k $s.runs[$k].Count }) }
            elseif ($s.ContainsKey('latest')) { @($s.latest) } else { @($run) }
            @{ workflow_runs = @($runs) } | ConvertTo-Json -Depth 5; return
        }
        '^api repos/o/r/actions/runs/(\d+)/attempts/(\d+)$' {
            if ($s.ContainsKey('attemptReadFails')) { throw 'Attempt read failed' }
            if ($s.ContainsKey('runs')) { New-FakeAttempt $Matches[1] $Matches[2] | ConvertTo-Json -Depth 5; return }
            $run.id = [long]$Matches[1]; $run.run_number = $run.id; $run.run_attempt = [int]$Matches[2]
            $run.status = 'completed'
            $run.conclusion = if ($s.ContainsKey('attempts')) { $s.attempts[$run.run_attempt] } else { 'failure' }
            $run | ConvertTo-Json; return
        }
        '^api repos/o/r/actions/runs/\d+/(attempts/\d+/)?jobs' {
            @{ jobs = @(@{ id = 7; name = $s.jobName; conclusion = $s.jobConclusion }) + $s.extraJobs } | ConvertTo-Json; return
        }
        '^api repos/o/r/actions/jobs/\d+/logs --allow-escape-sequences$' {
            if ($s.unreadable) { $global:LASTEXITCODE = 1; return }
            $s.log; return
        }
        '^api repos/o/r/issues\?labels=flaky&state=open&per_page=100$' {
            if ($s.flakyFails) { $global:LASTEXITCODE = 1; return }
            ConvertTo-Json -InputObject @($s.flaky) -Depth 5; return
        }
        '^api repos/o/r/compare/([0-9a-f]+)\.\.\.([0-9a-f]+)$' {
            if ($s.compareFails) { $global:LASTEXITCODE = 1; return }
            @{ total_commits = $(if ($null -ne $s.totalCommits) { $s.totalCommits } else { $s.commits.Count })
                commits = @($s.commits | ForEach-Object { @{ sha = $_.sha; commit = @{ message = $_.message } } }) } | ConvertTo-Json -Depth 5; return
        }
        '^api graphql -f query=mutation' {
            $id = $args[-1].Substring(3)
            if (-not @($s.comments | Where-Object { $_.id -ceq $id }).Count -or $args[3] -cne 'query=mutation($id:ID!){deleteIssueComment(input:{id:$id}){clientMutationId}}') { throw 'Unexpected comment deletion' }
            $s.comments = @($s.comments | Where-Object { $_.id -cne $id })
            $s.writes += 'delete'; return
        }
        '^api graphql -f query=' {
            if ($s.graphqlFails) { $global:LASTEXITCODE = 1; return }
            if ($s.nullRepo) { '{"data":{"repository":null}}'; return }
            $repo = [ordered]@{}
            foreach ($m in [regex]::Matches($a, '(c\d+): object\(oid: "([0-9a-f]+)"\)')) {
                $pr = $s.prFiles[$m.Groups[2].Value]
                $repo[$m.Groups[1].Value] = @{ associatedPullRequests = @{ nodes = @(if ($pr) { @{ number = $pr.number; files = @{
                    pageInfo = @{ hasNextPage = $pr.ContainsKey('moreFiles') -and $pr.moreFiles }
                    nodes = @($pr.files | ForEach-Object { @{ path = $_ } }) } } }) } }
            }
            @{ data = @{ repository = $repo } } | ConvertTo-Json -Depth 9; return
        }
        '^issue list ' {
            $found = @()
            if ($s.foreign) { $found += @{ number = 5; body = ''; title = ''; author = @{ login = 'stranger' } } }
            if ($s.open -or ($args -contains 'all' -and $s.created)) {
                $found += @{ number = 9; body = $s.body; title = $s.title; author = @{ login = 'app/github-actions' }; state = $(if ($s.open) { 'OPEN' } else { 'CLOSED' }) }
            }
            ConvertTo-Json -InputObject $found -Depth 5; return
        }
        '^issue view 9 ' { @{ comments = $s.comments } | ConvertTo-Json -Depth 5; return }
        '^label create main-red ' { $s.writes += 'label'; return }
        '^issue create ' {
            $s.writes += 'create'; $s.open = $true; $s.created = $true; $s.body = $args[([array]::IndexOf($args, '--body') + 1)]
            $s.title = $args[([array]::IndexOf($args, '--title') + 1)]; $s.comments = @(); 'https://github.com/o/r/issues/9'; return
        }
        '^issue comment 9 ' {
            $text = $args[([array]::IndexOf($args, '--body') + 1)]
            if ($s.failComment -and $text -match $s.failComment) { $global:LASTEXITCODE = 1; return }
            $s.writes += 'comment'
            # GitHub's comment createdAt, one second apart, so legacy completions can be placed in time.
            $s.comments += @{ id = "comment-$($s.clock + 1)"; body = $text; author = @{ login = 'github-actions' }; createdAt = Get-FakeTime (++$s.clock) }
            return
        }
        '^issue edit 9 ' { $s.writes += 'edit'; if ($args -contains '--body') { $s.body = $args[-1] } else { $s.title = $args[-1] }; return }
        '^issue close 9 ' {
            $s.closeAttempts++
            if ($s.closeFails -gt 0) { $s.closeFails--; $global:LASTEXITCODE = 1; return }
            $s.writes += 'close'; $s.open = $false; return
        }
        default { throw "Unexpected fake gh request: $a" }
    }
}
function Detect { Invoke-MainRed -RunId $s.run -Repository 'o/r' | Out-Null }
foreach ($fields in @(@('number', 'body', 'author'), @('number body author'))) {
    Reset-Scenario; $rejected = $false
    try { Fake-Gh issue list --repo o/r --state open --label main-red --limit 100 --json @fields | Out-Null }
    catch {
        if ($_.Exception.Message -notlike 'Expected --json *') { throw }
        $rejected = $true
    }
    Assert $rejected "fake refuses malformed JSON fields: $($fields -join ' ')"
}
Reset-Scenario; $lookupError = $null
try { Get-MainRedIssue 'o/r' | Out-Null } catch { $lookupError = $_.Exception.Message }
Assert ($null -eq $lookupError) "issue lookup sends one comma-joined JSON field argument ($lookupError)"
Reset-Scenario; Detect
Assert (($s.writes -join ',') -eq 'label,create') 'red creates one labelled issue'
foreach ($existing in $false, $true) {
    Reset-Scenario; $s.open = $existing
    $env:GITHUB_STEP_SUMMARY = $tierPath
    $summaryLock = [IO.File]::Open($tierPath, 'Open', 'ReadWrite', 'None')
    $summaryError = $null; $summaryWarnings = @()
    try { $summaryWarnings = @(Invoke-MainRed -RunId 100 -Repository 'o/r' 3>&1) }
    catch { $summaryError = $_.Exception }
    finally { $summaryLock.Dispose(); $env:GITHUB_STEP_SUMMARY = $null }
    Assert ($null -eq $summaryError -and $s.writes -contains $(if ($existing) { 'comment' } else { 'create' }) -and
        ($summaryWarnings -join "`n") -match 'summary') "an unwritable advisory summary warns without suppressing the incident (existing=$existing)"
}
Reset-Scenario; Detect
Assert ($s.body -match 'product' -and $s.body -match 'A.B.C.Method' -and $s.body -match 'https://github.com/o/r/actions/runs/100') 'issue names failed jobs, tests and run'
Assert (-not (($s.calls | ForEach-Object { $_ -join ' ' }) -join "`n").Contains('--assignee') -and -not $s.body.Contains('@')) 'no assignee or mention'
Detect
Assert (($s.writes -join ',') -eq 'label,create') 'duplicate creation event makes no changes'
Reset-Scenario; $s.open = $true; $s.body = 'previous sha'; $s.attempt = 2; Detect
Assert (($s.writes -join ',') -eq 'comment' -and $s.comments[0].body -match 'attempt=2') 'another attempt updates the existing issue'
Detect
Assert (($s.writes -join ',') -eq 'comment') 'duplicate comment event makes no changes'
Reset-Scenario; $s.open = $true; $s.conclusion = 'success'; $s.attempt = 2; Detect
Assert (($s.writes -join ',') -eq 'comment,close' -and $s.comments[0].body -eq 'main-red: green again, run=100 attempt=2, sha=abcdef01') 'green attempt two comments before closing'
Reset-Scenario; $s.open = $true; $s.body = 'main-red: run=100 attempt=1 sha=abcdef01'; $s.conclusion = 'success'; $s.attempt = 2
$s.closeFails = 1; $closeFailed = $false
try { Detect } catch { $closeFailed = $_.Exception.Message -like 'gh issue close *' }
Detect
Assert ($closeFailed -and -not $s.open -and $s.closeAttempts -eq 2 -and $s.comments.Count -eq 1) "a redelivered recovery retries a failed close without repeating its comment (open=$($s.open); closeAttempts=$($s.closeAttempts); comments=$($s.comments.Count))"
$s.open = $true; $s.comments += @{ body = 'main-red: run=100 attempt=3 sha=abcdef01'; author = @{ login = 'github-actions' } }; Detect
Assert ($s.open -and $s.closeAttempts -eq 2) 'its own recorded recovery cannot close over a newer recorded failure'
Reset-Scenario; $s.conclusion = 'success'; Detect
Assert ($s.writes.Count -eq 0) 'green without an issue does nothing'
foreach ($c in 'cancelled', 'skipped') {
    Reset-Scenario; $s.open = $true; $s.conclusion = $c; Detect
    Assert ($s.writes.Count -eq 0) "$c neither opens nor closes"
}
foreach ($c in 'startup_failure', 'timed_out') {
    Reset-Scenario; $s.conclusion = $c; $s.jobConclusion = 'timed_out'; Detect
    Assert ($s.writes -contains 'create' -and $s.body -match 'product') "$c is red"
}
foreach ($c in 'failure', 'success') {
    Reset-Scenario; $s.open = $c -eq 'success'; $s.newest = 101; $s.conclusion = $c
    $s.triggerConclusion = if ($c -eq 'failure') { 'success' } else { 'failure' }; Detect
    $evidence = (@($s.body) + @($s.comments | ForEach-Object { $_.body })) -join "`n"
    Assert ($evidence -match 'run=101' -and
        (($c -eq 'failure' -and $s.open) -or ($c -eq 'success' -and -not $s.open))) "a replacement stale event reconciles the newest $c verdict"
}
foreach ($c in 'failure', 'success') {
    Reset-Scenario; $s.runs = @{ 100 = @('failure'); 101 = @($c) }
    $output = (Invoke-MainRed -RunId 100 -Repository 'o/r' 6>&1) -join "`n"
    Assert ($output -match 'run=100 attempt=1.*not backfilled.*newer decisive run=101 attempt=1' -and
        $output -match 'missing old-run entry.*auto-revert.*fail-safe') "missing old-run red evidence is explained while reconciling newer $c"
}
$eventPath = [IO.Path]::GetTempFileName()
$savedEventName = $env:GITHUB_EVENT_NAME; $savedEventPath = $env:GITHUB_EVENT_PATH
try {
    Reset-Scenario
    $completed = Fake-Gh api repos/o/r/actions/runs/100 | ConvertFrom-Json
    $env:GITHUB_EVENT_NAME = 'workflow_run'; $env:GITHUB_EVENT_PATH = $eventPath
    @{ workflow_run = $completed } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
    $s.status = 'in_progress'; $s.attempt = 2
    Detect
    Assert ($s.body -match 'attempt=1' -and $s.body -match 'A.B.C.Method' -and
        @($s.calls | Where-Object { ($_ -join ' ') -match '/runs/100/attempts/1/jobs' }).Count -eq 1) 'a retry started before detection still records the completed red attempt with its own jobs'
    $completed.run_attempt = 2; $completed.conclusion = 'success'
    @{ workflow_run = $completed } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
    $s.latest = @($completed); Detect
    Assert (($s.writes -join ',') -eq 'label,create,comment,close' -and $s.body -match 'attempt=1' -and $s.comments.Count -eq 1 -and
        $s.comments[0].body -match 'green again, run=100 attempt=2') 'the successful retry closes the incident without losing attempt-one failure evidence'
    Reset-Scenario; $completed.run_attempt = 1; $completed.conclusion = 'failure'
    @{ workflow_run = $completed } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
    $s.conclusion = 'success'; $s.attempt = 2; Detect
    Assert (($s.writes -join ',') -eq 'label,create,comment,close') 'a retry already green when detection starts records red before reconciling green'
    Detect
    Assert (($s.writes -join ',') -eq 'label,create,comment,close') 'redelivery after recovery cannot reopen the recorded incident'
    $s.conclusion = 'failure'; $s.attempt = 3; Detect
    Assert (@($s.writes | Where-Object { $_ -eq 'create' }).Count -eq 2 -and $s.open -and
        $s.body -match 'attempt=3') 'a new failure after recovery opens a new incident instead of extending the closed one'
    Detect
    Assert (($s.writes -join ',') -eq 'label,create,comment,close,label,create') 'a late earlier attempt cannot add out-of-order evidence to the newer incident'
    $completed.run_attempt = 2; $completed.conclusion = 'success'
    @{ workflow_run = $completed } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
    foreach ($newer in 'body', 'comment', 'running') {
        Reset-Scenario; $s.open = $true; $s.created = $true
        $s.body = 'main-red: run=100 attempt=1 sha=abcdef01'
        $s.attempt = 3
        if ($newer -eq 'body') { $s.body = 'main-red: run=100 attempt=3 sha=abcdef01' }
        elseif ($newer -eq 'comment') {
            $s.comments = @(@{ body = 'main-red: run=100 attempt=3 sha=abcdef01'; author = @{ login = 'github-actions' } })
        } else { $s.attempt = 4; $s.status = 'in_progress' }
        Detect
        Assert ($s.writes -notcontains 'close' -and $s.open) "a delayed successful attempt two never closes over newer $newer evidence (writes=$($s.writes -join ','); open=$($s.open))"
    }
    foreach ($neutral in 'cancelled', 'skipped') {
        Reset-Scenario; $s.attempt = 2; $s.conclusion = 'success'
        $s.attempts = @{ 1 = 'failure'; 2 = 'success'; 3 = $neutral }
        $completed.run_attempt = 2; $completed.conclusion = 'success'
        @{ workflow_run = $completed } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
        Detect
        $quietRecovery = -not $s.open -and $s.writes.Count -eq 0
        $s.attempt = 3; $s.conclusion = $neutral
        $completed.run_attempt = 1; $completed.conclusion = 'failure'
        @{ workflow_run = $completed } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
        Detect
        # Neutral attempts are ignored, so the late attempt-one failure is recorded exactly as it is without them.
        Assert ($quietRecovery -and -not $s.open -and ($s.writes -join ',') -eq 'label,create,comment,close') "a retained failure is recorded but cannot stay open after a quiet successful retry and a $neutral third attempt (writes=$($s.writes -join ','); open=$($s.open))"
    }
    function Send-Event([int]$Id, [int]$N) {
        @{ workflow_run = New-FakeAttempt $Id $N } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $eventPath
        Invoke-MainRed -RunId $Id -Repository 'o/r' | Out-Null
    }
    Reset-Scenario; $s.runs = @{ 100 = @('failure', 'success', 'running') }; $s.open = $true; $s.created = $true
    $s.body = 'main-red: run=100 attempt=1 sha=abcdef01'; Send-Event 100 2
    Assert (-not $s.open -and ($s.writes -join ',') -eq 'comment,close') 'a running third attempt cannot keep an incident open after attempt two recovered'
    foreach ($neutral in 'cancelled', 'skipped') {
        foreach ($c in 'failure', 'success') {
            Reset-Scenario; $s.runs = @{ 100 = @('failure'); 101 = @($c); 102 = @($neutral) }
            if ($c -eq 'success') { $s.open = $true; $s.created = $true; $s.body = 'main-red: run=100 attempt=1 sha=abcdef01' }
            Send-Event 100 1
            $evidence = (@($s.body) + @($s.comments | ForEach-Object { $_.body })) -join "`n"
            Assert ($(if ($c -eq 'failure') { $s.open -and $evidence -match '(?m)^main-red: run=101 attempt=1 ' }
                    else { -not $s.open -and $evidence -match 'green again, run=101 attempt=1' })) "a stale event behind a newer $neutral push still applies the $c verdict before it"
        }
    }
    # Every delivery order of the same finished attempts must leave the same incident state.
    $events = @(@(100, 1), @(101, 1), @(101, 3), @(101, 4))
    $states = @(foreach ($k in 0..23) {
            Reset-Scenario; $s.runs = @{ 100 = @('failure'); 101 = @('failure', 'failure', 'success', 'cancelled'); 102 = @('skipped') }
            $rest = [Collections.Generic.List[object]]::new($events); $j = $k
            foreach ($n in $events.Count..1) { $e = $rest[$j % $n]; $rest.RemoveAt($j % $n); $j = [math]::Floor($j / $n); Send-Event $e[0] $e[1] }
            $marks = [regex]::Matches((@($s.body) + @($s.comments | ForEach-Object { $_.body })) -join "`n", '(?m)^main-red: (green again, )?run=\d+ attempt=\d+')
            "open=$($s.open) creates=$(@($s.writes | Where-Object { $_ -eq 'create' }).Count) newest=$(@($marks | Select-Object -Last 1 | ForEach-Object Value) -join '')"
        })
    Assert (@($states | Sort-Object -Unique).Count -eq 1 -and $states[0] -eq 'open=False creates=1 newest=main-red: green again, run=101 attempt=3') "every delivery order converges on one closed incident ($(@($states | Sort-Object -Unique) -join ' / '))"
} finally {
    $env:GITHUB_EVENT_NAME = $savedEventName; $env:GITHUB_EVENT_PATH = $savedEventPath
    Remove-Item -LiteralPath $eventPath
}
Reset-Scenario; $s.newest = 101; $s.status = 'in_progress'; $s.attempt = 2; $s.triggerConclusion = 'success'; Detect
Assert ($s.open -and $s.body -match 'run=101 attempt=1' -and
    @($s.calls | Where-Object { ($_ -join ' ') -match '/runs/101/attempts/1/jobs' }).Count -eq 1) 'an older replacement event recovers the latest red verdict even while its retry is running'
Reset-Scenario; $s.log = 'Build FAILED: error CS1002'; Detect
Assert ($s.body -match 'product' -and $s.body -match 'no test name was found') 'build failure still lists its job'
Reset-Scenario; $s.jobName = "@someone `````n# injected"
$s.log = "  1) [webkit] $([char]0x203a) @someone``````.spec.mjs:43:1 $([char]0x203a) title"
Detect
Assert (-not $s.body.Contains('@') -and $s.body.Contains('[at]someone') -and ([regex]::Matches($s.body, '(?m)^```$')).Count -eq 2) 'mentions and backticks cannot escape the test code block'
$huge = [pscustomobject]@{ id = 100; run_attempt = 1; head_sha = 'abcdef0123456789' }
$body = Format-MainRedBody $huge 'o/r' @([pscustomobject]@{ Name = 'x' * 20000; Tests = @('A.B.' + ('x' * 20000)) * 100; LogReadable = $true })
Assert ($body.Length -le 12000 -and $body.EndsWith('```')) 'long evidence is capped without breaking its fence'
Reset-Scenario; $s.unreadable = $true; Detect
Assert ($s.writes -contains 'create' -and $s.body -match 'log was unreadable' -and $LASTEXITCODE -eq 0) 'unreadable log still opens an issue successfully'
Reset-Scenario; $s.foreign = $true; Detect
Assert ($s.writes -contains 'create') 'a foreign authored label does not become the guardian issue'
foreach ($over in @(@{ event = 'pull_request' }, @{ branch = 'topic' }, @{ repo = 'fork/r' }, @{ path = 'other.yml' }, @{ status = 'in_progress' })) {
    Reset-Scenario; foreach ($k in $over.Keys) { $s[$k] = $over[$k] }; Detect
    Assert ($s.writes.Count -eq 0) 'only finished same-repository CI pushes on main can act'
}
# Tiered gating B3a (#3210): a post-merge tier failure alerts, labelled, and never feeds a PR verdict.
Reset-Scenario; $s.conclusion = 'success'; $s.jobConclusion = 'success'; $s.jobName = 'pwa-ui (webkit 1/3)'; Detect
Assert ($s.writes.Count -eq 0) 'a passing post-merge tier job raises no alert'
Reset-Scenario; $s.jobName = 'pwa-ui (webkit 1/3)'; Detect
Assert (($s.writes -join ',') -eq 'label,create' -and $s.title -match 'post-merge tier only' -and
    $s.body -match '(?m)^Job \(post-merge-tier\): pwa-ui \(webkit 1/3\)$') 'one post-merge tier flake writes a main-red entry labelled post-merge-tier'
Assert ($s.body -match 'post-merge tier only' -and $s.body -match 'merge verdict' -and
    -not (($s.calls | ForEach-Object { $_ -join ' ' }) -match 'statuses|check-runs|--add-label|fixes-main')) 'that entry says it never feeds a pull request merge verdict and sets no status or label'
$s.attempt = 2; Detect
Assert (($s.writes -join ',') -eq 'label,create,comment' -and $s.open -and
    $s.comments[0].body -match '(?m)^Job \(post-merge-tier\): pwa-ui') 'a second post-merge tier flake adds another labelled entry and leaves the issue open'
Assert ($s.writes -notcontains 'edit' -and $s.title -match 'post-merge tier only') 'a repeated post-merge-only entry keeps its title'
$s.attempt = 3; $s.jobName = 'product'; Detect
Assert (($s.writes -join ',') -eq 'label,create,comment,edit,comment' -and $s.title -match '^Main red: CI failing' -and
    $s.comments[-1].body -match '(?m)^Job: product$') 'a later blocking failure promotes an existing post-merge-only issue title before commenting'
Detect
Assert (($s.writes -join ',') -eq 'label,create,comment,edit,comment') 'a duplicate blocking event neither re-edits the title nor repeats evidence'
Reset-Scenario; $s.extraJobs = @(@{ id = 8; name = 'pwa-e2e'; conclusion = 'failure' }); Detect
Assert ($s.title -match '^Main red: CI failing' -and $s.body -match '(?m)^Job: product$' -and
    $s.body -match '(?m)^Job \(post-merge-tier\): pwa-e2e$' -and $s.body -notmatch 'post-merge tier only') 'a blocking failure beside a post-merge one stays an ordinary main-red entry'
Reset-Scenario; $s.jobName = 'pwa-e2e'; $s.extraJobs = @(@{ id = 8; name = 'quality-gate'; conclusion = 'failure' }); Detect
Assert ($s.title -match '^Main red: CI failing' -and $s.body -notmatch '\| quality-gate \| - \| AGGREGATE \|') 'a PWA failure cannot explain quality-gate after the split'
Reset-Scenario; $s.jobName = 'light'; Detect
Assert ($s.body -match '(?m)^Job: light$' -and $s.body -notmatch 'post-merge tier only') 'a comma inside a quoted tier job name invents no post-merge job'
Reset-Scenario; $s.jobName = 'pwa-ui (webkit 1/3)'; $script:CatalogPath = "$tierPath.missing"; Detect; $script:CatalogPath = $tierPath
Assert ($s.title -match '^Main red: CI failing' -and $s.body -match '(?m)^Job: pwa-ui') 'without catalog tier data every failed job stays blocking'
Reset-Scenario; $s.jobName = 'pwa-ui (webkit 1/3)'; $catalogError = $null
$lock = [IO.File]::Open($tierPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try { Detect } catch { $catalogError = $_.Exception } finally { $lock.Dispose() }
Assert ($null -eq $catalogError -and $s.writes -contains 'create' -and
    $s.title -match '^Main red: CI failing' -and $s.body -match '(?m)^Job: pwa-ui') 'a locked catalog still writes an issue with every failure blocking'
$names = @((Get-PostMergeJobs $tierPath) | Sort-Object)
$expected = @('pwa-ui (webkit 1/3)', 'pwa-e2e', 'probe, light', 'app-installer (win-x64)') | Sort-Object
Assert (($names -join '|') -eq ($expected -join '|')) "only post-merge suites' tier_jobs are post-merge ($($names -join '|'))"
# Tiered gating B3b (#3210): the same post-merge test failing twice in a row proposes one quarantine.
$genDir = Join-Path ([IO.Path]::GetTempPath()) "main-red-gen-$PID"
New-Item -ItemType Directory -Path $genDir -Force | Out-Null
$genLog = Join-Path $genDir 'calls.txt'
Set-Content -LiteralPath (Join-Path $genDir 'quarantine-pr.ps1') -Value @'
param([long]$RunId, [string]$TestName, [string]$Repository, [double]$Hours)
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'calls.txt') -Value "$RunId|$TestName|$Repository|$Hours"
'@
Set-Content -LiteralPath (Join-Path $genDir 'refusing.ps1') -Value "throw 'MAIN_RED_QUARANTINE is not on'"
function Reset-Quarantine([string]$Script = 'quarantine-pr.ps1', [string]$Switch = 'on') {
    Reset-Scenario; $s.jobName = 'pwa-e2e'; Remove-Item -LiteralPath $genLog -ErrorAction SilentlyContinue
    $script:QuarantineScript = Join-Path $genDir $Script; $env:MAIN_RED_QUARANTINE = $Switch
}
function Get-Requests { @((@($s.body) + @($s.comments | ForEach-Object { $_.body })) -split '\r?\n' | Where-Object { $_ -clike 'quarantine-request: *' }) }
function Get-GeneratorCalls { if (Test-Path -LiteralPath $genLog) { @(Get-Content -LiteralPath $genLog) } else { @() } }
Reset-Quarantine; $s.jobName = 'app-installer (win-x64)'
$s.extraJobs = @(@{ id = 8; name = 'app-gate'; conclusion = 'failure' }); Detect
Assert ($s.title -match 'post-merge tier only' -and $s.body -match '\| app-gate \| - \| AGGREGATE \|') 'the active detector treats app-gate as the failed installer echo'
$s.attempt = 2; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1) 'an installer test repeated beside app-gate still reaches the quarantine generator'
Reset-Quarantine; $s.jobName = 'app-installer (win-x64)'
$s.extraJobs = @(@{ id = 8; name = 'app-gate'; conclusion = 'failure' }, @{ id = 9; name = 'quality-gate'; conclusion = 'failure' })
Detect; $s.attempt = 2; Detect
Assert ($s.title -match '^Main red: CI failing' -and @(Get-Requests).Count -eq 0 -and
    @(Get-GeneratorCalls).Count -eq 0 -and $s.body -notmatch '\| quality-gate \| - \| AGGREGATE \|') 'an unexplained quality-gate failure beside packaging blocks classification and quarantine'
foreach ($other in @('', 'light', 'app-other', 'App')) {
    Reset-Quarantine; $s.jobName = 'app-gate'
    if ($other) {     $s.extraJobs = @(@{ id = 8; name = $other; conclusion = 'failure' }) }
    Detect; $s.attempt = 2; Detect
    Assert ($s.title -match '^Main red: CI failing' -and @(Get-Requests).Count -eq 0 -and
        @(Get-GeneratorCalls).Count -eq 0 -and $s.body -notmatch '\| app-gate \| - \| AGGREGATE \|') "app-gate without a failed packaging input stays blocking (other=$other)"
}
Reset-Quarantine; $s.jobName = 'app-installer (win-x64)'
$s.extraJobs = @(@{ id = 8; name = 'app-gate'; conclusion = 'failure' }, @{ id = 9; name = 'light'; conclusion = 'failure' })
Detect; $s.attempt = 2; Detect
Assert ($s.title -match '^Main red: CI failing' -and @(Get-Requests).Count -eq 0) 'a blocking failure beside installer and app-gate still prevents quarantine'
Reset-Quarantine; Detect
Assert (@(Get-Requests).Count -eq 0 -and @(Get-GeneratorCalls).Count -eq 0) 'one post-merge tier flake proposes no quarantine'
$s.attempt = 2; Detect
Assert ((@(Get-Requests) -join '|') -ceq 'quarantine-request: test=A.B.C.Method' -and $s.comments[0].body -match 'quarantine-pr\.ps1 -RunId 100 -TestName A\.B\.C\.Method -Repository o/r -Hours 24') 'two post-merge tier flakes of one test propose exactly one quarantine request'
Assert ((@(Get-GeneratorCalls) -join '|') -ceq '100|A.B.C.Method|o/r|24') 'that request goes once through the quarantine generator with a 24 hour expiry'
Assert (-not (($s.calls | ForEach-Object { $_ -join ' ' }) -match 'statuses|check-runs|--add-label|pr create')) 'the request writes no status, check, label or pull request itself, so no merge verdict reads it'
Detect; $s.attempt = 3; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1 -and $s.comments.Count -eq 3) 'a second tick and a third failure make no duplicate request'
Reset-Quarantine; $s.runs = @{ 100 = @('failure') }; Detect
$s.runs[100] = @('failure', 'failure', 'success', 'failure'); $s.attempt = 2; Detect
Assert ($s.open -and $s.comments[-1].body -match 'attempt=4' -and $s.writes -notcontains 'close' -and
    @(Get-Requests).Count -eq 0 -and @(Get-GeneratorCalls).Count -eq 0) 'a delayed failure cannot count across an intervening successful retry'
$s.runs[100] += 'failure'; $s.attempt = 5; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1) 'only the second failure after recovery reaches the unchanged threshold'
Reset-Quarantine; $s.runs = @{ 100 = @('failure') }; Detect
$s.runs[100] += 'failure'; $s.attempt = 2; Detect
$s.runs[100] += @('success', 'failure'); $s.attempt = 1; Detect
Assert ($s.comments[-1].body -match 'attempt=4' -and @(Get-Requests).Count -eq 1 -and
    @(Get-GeneratorCalls).Count -eq 1) 'the first failure after recovery makes no request even when an earlier streak already requested one'
$s.runs[100] += 'failure'; $s.attempt = 5; Detect
Assert (@(Get-Requests).Count -eq 2 -and @(Get-GeneratorCalls).Count -eq 2) 'a fresh pair after recovery can request quarantine again'
Reset-Quarantine -Switch ''; Detect; $s.attempt = 2; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 0) 'with MAIN_RED_QUARANTINE unset the request is recorded but the generator never runs'
Reset-Quarantine -Switch "o$([char]0x200b)n"; Detect; $s.attempt = 2; Detect
Assert (@(Get-GeneratorCalls).Count -eq 0) 'only the exact value on runs the generator'
Reset-Quarantine -Script 'absent.ps1'; Detect; $s.attempt = 2; Detect
Assert (@(Get-Requests).Count -eq 1 -and $LASTEXITCODE -eq 0) 'without the generator script the request is still recorded and detection succeeds'
Reset-Quarantine -Script 'refusing.ps1'; Detect; $s.attempt = 2; $refused = $null
try { Detect } catch { $refused = $_.Exception.Message }
Assert ($null -eq $refused -and $s.comments.Count -eq 1 -and $LASTEXITCODE -eq 0) "a generator refusal never fails detection ($refused)"
Reset-Quarantine; $s.jobName = 'product'; Detect; $s.attempt = 2; Detect
Assert (@(Get-Requests).Count -eq 0 -and @(Get-GeneratorCalls).Count -eq 0) 'a blocking job failing twice proposes no quarantine'
Reset-Quarantine; Detect; $s.attempt = 2; $s.log = '  Failed A.B.C.Other [1 s]'; Detect
Assert (@(Get-Requests).Count -eq 0) 'two different post-merge tests in a row propose no quarantine'
Reset-Quarantine; $s.log = "  Failed A.B.C.Method [1 s]`n  Failed A.B.C.Other [1 s]"; Detect; $s.attempt = 2; Detect
Assert (@(Get-Requests).Count -eq 0) 'an entry naming more than one test proposes no quarantine'
Reset-Quarantine; $s.log = "  1) [webkit] $([char]0x203a) login$([char]0x200b).spec.mjs:43:1 $([char]0x203a) t"; Detect
$s.attempt = 2; $s.log = "  1) [webkit] $([char]0x203a) login.spec.mjs:43:1 $([char]0x203a) t"; Detect
Assert (@(Get-Requests).Count -eq 0 -and $s.body.Contains('[sanitized]')) 'a name sanitized into another test name proposes no quarantine'
Reset-Quarantine; Detect; $s.attempt = 2; Detect
$s.log = '  Failed A.B.C.Other [1 s]'; $s.attempt = 3; Detect; $s.attempt = 4; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1) 'A/A then B/B under one open issue makes only one request and generator call'
Set-Content -LiteralPath (Join-Path $genDir 'attempt-two.ps1') -Value @'
param([long]$RunId, [string]$TestName, [string]$Repository, [double]$Hours)
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'calls.txt') -Value "$RunId|$TestName|$Repository|$Hours"
if ($env:MAIN_RED_FAKE_ATTEMPT -ne '2') { throw 'Only attempt 2 is eligible' }
'created draft'
'@
function Get-Completions { @((@($s.body) + @($s.comments | ForEach-Object { $_.body })) -split '\r?\n' | Where-Object { $_ -clike 'quarantine-completed: *' }) }
Reset-Quarantine -Script 'attempt-two.ps1'; $s.run = 99; $s.newest = 99; Detect
$s.run = 100; $s.newest = 100; $env:MAIN_RED_FAKE_ATTEMPT = '1'; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1 -and @(Get-Completions).Count -eq 0) 'a refused attempt records intent but not generator completion'
$s.attempt = 2; $env:MAIN_RED_FAKE_ATTEMPT = '2'; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 2 -and @(Get-Completions).Count -eq 1) 'attempt 2 retries the refused generator without another request'
Detect; $s.attempt = 3; Detect
Assert (@(Get-GeneratorCalls).Count -eq 2) 'confirmed generator completion suppresses later calls'
Set-Content -LiteralPath (Join-Path $genDir 'nonzero.ps1') -Value 'exit 4'
Reset-Quarantine -Script 'nonzero.ps1'; Detect; $s.attempt = 2; Detect
Assert (@(Get-Completions).Count -eq 0 -and $LASTEXITCODE -eq 0) 'a nonzero generator exit is not confirmed completion and never fails detection'
$script:QuarantineScript = Join-Path $genDir 'quarantine-pr.ps1'; $s.attempt = 3; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-Completions).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1) 'a generator refusal by exit code leaves the existing request available'
Remove-Item Env:MAIN_RED_FAKE_ATTEMPT
# #3243 follow-up: the streak's intent is stored before the generator runs; completion is its own later write.
Reset-Quarantine; Detect; $s.attempt = 2; $s.failComment = 'quarantine-request:'; $failed = $null
try { Detect } catch { $failed = $_.Exception.Message }
Assert ($null -ne $failed -and @(Get-Requests).Count -eq 0 -and @(Get-GeneratorCalls).Count -eq 0) "a failed intent write never invokes the generator ($failed)"
$s.failComment = ''; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1 -and @(Get-Completions).Count -eq 1) 'the retried event then stores the intent once and invokes the generator once'
Assert ($s.comments[0].body -clike '*quarantine-request: test=A.B.C.Method*' -and
    $s.comments[1].body -ceq 'quarantine-completed: test=A.B.C.Method run=100 attempt=2') "intent and completion are separate comments in that order, the completion naming its run and attempt ($($s.comments[1].body))"
Reset-Quarantine; Detect; $s.attempt = 2; $s.failComment = '^quarantine-completed:'; $failed = $null
try { Detect } catch { $failed = $_.Exception.Message }
Assert ($null -ne $failed -and @(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 1 -and @(Get-Completions).Count -eq 0) "a failed completion write keeps the stored intent pending ($failed)"
$s.failComment = ''; $s.attempt = 3; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 2 -and @(Get-Completions).Count -eq 1) 'the next attempt retries the generator and records completion without a second request'
# Legacy completions carry no run: one applies only to the streak open when GitHub recorded it (#3268).
function Add-LegacyCompletion($At, [string]$Line = 'quarantine-completed: test=A.B.C.Method') {
    $c = @{ body = $Line; author = @{ login = 'github-actions' } }
    if ($null -ne $At) { $c.createdAt = $At }
    $s.comments += $c
}
function Start-LegacyStreak {
    Reset-Quarantine -Switch ''; $s.runs = @{ 100 = @('failure') }; Detect
    $s.runs[100] += 'failure'; $s.attempt = 2; Detect
}
Start-LegacyStreak; Add-LegacyCompletion (Get-FakeTime (++$s.clock)); $env:MAIN_RED_QUARANTINE = 'on'
$s.runs[100] += @('success', 'failure'); $s.attempt = 4; Detect
$s.runs[100] += 'failure'; $s.attempt = 5; Detect
Assert (@(Get-Requests).Count -eq 2 -and @(Get-GeneratorCalls).Count -eq 1) 'a legacy completion from before a recovery never suppresses the fresh streak after it'
Reset-Quarantine -Switch ''; Detect; $s.attempt = 2; Detect; Add-LegacyCompletion (Get-FakeTime (++$s.clock)); $env:MAIN_RED_QUARANTINE = 'on'
$s.attempt = 3; Detect
$s.log = '  Failed A.B.C.Other [1 s]'; $s.attempt = 4; Detect; $s.attempt = 5; Detect
$s.log = '  Failed A.B.C.Method [1 s]'; $s.attempt = 6; Detect; $s.attempt = 7; Detect
Assert (@(Get-Requests).Count -eq 1 -and @(Get-GeneratorCalls).Count -eq 0) 'a legacy completion inside the open streak suppresses it even after the latest failure pair changes'
foreach ($case in @(@{ name = 'shares its second with entries on both sides of a recovery'; at = 'tie' },
        @{ name = 'has no createdAt'; at = $null }, @{ name = 'is malformed'; at = 'now'; line = 'quarantine-completed: test=A.B.C.Method run=100' })) {
    Start-LegacyStreak; $env:MAIN_RED_QUARANTINE = 'on'
    $s.runs[100] += @('success', 'failure'); $s.attempt = 4; Detect
    $at = switch ($case.at) { 'tie' { $s.comments[-1].createdAt } 'now' { Get-FakeTime (++$s.clock) } default { $null } }
    if ($case.ContainsKey('line')) { Add-LegacyCompletion $at $case.line } else { Add-LegacyCompletion $at }
    $before = $s.writes.Count; $s.runs[100] += 'failure'; $s.attempt = 5; $refused = $null
    try { Detect } catch { $refused = $_.Exception.Message }
    Assert ($refused -match 'quarantine-completed' -and @(Get-GeneratorCalls).Count -eq 0 -and $s.writes.Count -eq $before) "a completion that $($case.name) refuses that entry before its write or any generator call ($refused)"
}
Remove-Item -LiteralPath $genDir -Recurse; $env:MAIN_RED_QUARANTINE = $null
function Flaky([int]$Number, [string]$Title, [string]$Body = '', [string]$Login = 'danswett') { @{ number = $Number; title = $Title; body = $Body; user = @{ login = $Login } } }
function Job([string]$Name, [string[]]$Tests = @(), [bool]$Readable = $true) { [pscustomobject]@{ Name = $Name; Tests = $Tests; LogReadable = $Readable; PostMerge = $false } }
function Issue([int]$Number, [string]$Text, [string]$Login = 'danswett') { [pscustomobject]@{ number = $Number; title = $Text; body = ''; author = @{ login = $Login } } }
Assert ((Get-TestFamily 'FakeHostTests.Method') -ceq 'FakeHostTests' -and (Get-TestFamily 'AgentBridge.Quality.Tests.EfficiencyActiveSessionTests.Viewer') -ceq 'EfficiencyActiveSessionTests' -and
    (Get-TestFamily 'test/sign-in.spec.mjs:80') -ceq 'sign-in.spec.mjs' -and $null -eq (Get-TestFamily 'NoDots')) 'a test''s family is its class, or its spec file''s name'
Assert ((Get-RedClassification @((Job 'pwa' @('test/x.spec.ts:5'))) @((Issue 1 'answer.spec is flaky')) $null).Verdict -ceq 'NEW') 'an unsupported spec suffix cannot become an unrelated class-only flake'
Reset-Scenario; $s.flaky = @(1..99 | ForEach-Object { Flaky $_ 'Other.Test' }) + @(@{ pull_request = @{ url = 'https://github.com/o/r/pull/100' } })
$rows = @(Get-RedClassification @((Job 'product' @('A.B.C.Method'))) (Get-FlakyIssues 'o/r') $null)
Assert ($rows[0].Verdict -ceq 'UNKNOWN' -and @($s.calls).Count -eq 1) 'a full raw page including pull requests is UNKNOWN without another read'
$issues = @((Issue 1 'Flaky: FakeHostTestsX.Other'), (Issue 2 'Flaky: FakeHostTests.Another_method' 'stranger'), (Issue 3 'Flaky: sign-in.spec.mjs:423 on chromium'))
Assert ($null -eq (Find-FlakyFamily 'FakeHostTests' $issues) -and (Find-FlakyFamily 'sign-in.spec.mjs' $issues).number -eq 3) 'a family matches standing alone, from a trusted author only'
$issues = @((Issue 10 'Flaky: A.B.C.Method'), (Issue 11 'Flaky: DTests.Other'))
$aggregate = @(Get-RedClassification @((Job 'quality-gate' @() $false)) $null $null)
Assert ($aggregate.Count -eq 1 -and $aggregate[0].Verdict -ceq 'INFRA') 'an unexplained quality-gate with an unreadable log stays blocking'
foreach ($inputJob in @('plan', 'runner-pool', 'product', 'product (windows-latest, 2/4)', 'product-complete', 'ha-integration', 'light')) {
    $rows = @(Get-RedClassification @((Job 'quality-gate' @() $false), (Job $inputJob @('A.B.C.Method'))) $issues $null)
    Assert ($rows[0].Verdict -ceq 'AGGREGATE') "quality-gate echoes a failed own input ($inputJob)"
}
foreach ($inputJob in @('app-pack', 'app-pack (win-x64)', 'app', 'app (win-x64)', 'app-installer', 'app-installer (win-x64)')) {
    $rows = @(Get-RedClassification @((Job 'app-gate' @() $false), (Job $inputJob @('A.B.C.Method'))) $issues $null)
    Assert ($rows.Count -eq 2 -and $rows[0].Verdict -ceq 'AGGREGATE' -and $rows[1].Verdict -ceq 'FLAKE') "app-gate echoes the failed $inputJob input even with an unreadable aggregate log"
}
foreach ($product in @('product', 'product (windows-latest, 2/4)')) {
    $rows = @(Get-RedClassification @((Job 'product-complete' @() $false), (Job $product @('A.B.C.Method'))) $issues $null)
    Assert ($rows.Count -eq 2 -and $rows[0].Verdict -ceq 'AGGREGATE' -and $rows[1].Verdict -ceq 'FLAKE') "product-complete echoes the failed $product leg without inventing an infrastructure failure"
}
foreach ($other in @('', 'product-other')) {
    $jobs = @((Job 'product-complete'))
    if ($other) { $jobs += Job $other @('A.B.C.Method') }
    $rows = @(Get-RedClassification $jobs $issues $null)
    Assert ($rows[0].Verdict -ceq 'INFRA') "product-complete failing independently is not hidden as an aggregate (other=$other)"
}
$rows = @(Get-RedClassification @((Job 'product' @('A.B.C.Method', 'B.DTests.Third', 'X.Y.Z')), (Job 'app' @()), (Job 'lab' @() $false), (Job 'quality-gate' @())) $issues $null)
Assert (($rows | ForEach-Object { "$($_.Verdict):$($_.Evidence)" }) -join '|' -ceq
    'FLAKE:#10 exact|FLAKE:#11 class-only (DTests)|NEW:no open flaky issue names it|INFRA:no test failed in its log (build, timeout or runner)|INFRA:log unreadable|AGGREGATE:sums the other jobs') 'exact first, then class-only (marked), else NEW; a job with no test, or no log, is INFRA; quality-gate is AGGREGATE'
$prev = [Collections.Generic.HashSet[string]]::new([string[]]@('A.B.C.Method', 'X.Y.Z'), [StringComparer]::Ordinal)
$rows = @(Get-RedClassification @((Job 'product' @('A.B.C.Method', 'X.Y.Z'))) $issues $prev @{ 'X.Y.Z' = 3 })
Assert ($rows[0].Verdict -ceq 'FLAKE-REPEATED' -and $rows[1].Verdict -ceq 'NEW-REPEATED' -and $rows[1].Evidence -match 'failed again on retry; also in 3 earlier entries') 'a test that failed in the previous attempt is REPEATED, and its recurrence in this incident is counted'
$fence = '```'; $entry = "main-red: run=5 attempt=1 sha=abcdef01`nCI on main: x`n`n$fence`nJob: product (windows-latest)`n  A.B.C.Method`nJob: quality-gate`n  no test name was found`n$fence"
$withTable = $entry + "`n" + (Format-RedClassification @([pscustomobject]@{ Job = 'p|x'; Test = 'a@b'; Verdict = 'NEW'; Evidence = 'e' }) @('- abc'))
Assert (((Get-EntryTests $withTable) -join ',') -ceq 'A.B.C.Method' -and -not @($withTable -split "`n" | Where-Object { $_ -match '^  ' -and $_ -notmatch '^  (A\.B\.C\.Method|no test name was found)$' }).Count) 'an entry''s tests read the same with its table: no table line starts with two spaces'
Assert ($withTable -match '\| p/x \| a&#91;at&#93;b \| NEW \| e \|') 'table cells are sanitized: no mention, no pipe'
$markup = Get-SafeText '![x](https://example.test/a_b)<img>*x*~x~\&'
Assert ($markup -notmatch '[\\\[\]()*_!<>~]' -and $markup.Contains('&#38;') -and $markup.Contains('&#91;')) 'report text renders Markdown and HTML as literal text'
foreach ($existing in $false, $true) {
    Reset-Scenario; $s.open = $existing; $s.jobName = 'p' * 80
    $s.log = (1..240 | ForEach-Object { "  Failed A.B.C.Test$($_.ToString('D3'))$([string][char]0x754c * 160) [1 s]" }) -join "`n"
    $s.failComment = '^classification continuation: .*part=3'; $publicationFailed = $false
    try { Detect } catch { $publicationFailed = $_.Exception.Message -like 'gh issue comment *' }
    $partial = @($s.body) + @($s.comments | ForEach-Object { $_.body })
    Assert ($publicationFailed -and -not @($partial | Where-Object { $_ -clike 'main-red: *' }).Count) "an incomplete table cannot mark its attempt published (existing=$existing)"
    $before = $s.writes.Count; $retryError = $null; try { Detect } catch { $retryError = $_.Exception.Message }
    Assert ($s.writes.Count -eq $before -and $retryError -like 'gh issue comment *') "an unchanged partial retry reuses its accepted continuation (existing=$existing)"
    $s.comments += @{ id = 'obsolete'; body = "classification continuation: run=100 attempt=1 part=99`n| p | A.B.C.Test999 | NEW | obsolete |"; author = @{ login = 'github-actions' }; createdAt = Get-FakeTime (++$s.clock) }
    $s.flaky = @(Flaky 70 'Flaky: A.B.C.Other'); $s.failComment = ''; Detect
    $published = @($s.body) + @($s.comments | ForEach-Object { $_.body })
    Assert (@($published | Where-Object { [Text.Encoding]::UTF8.GetByteCount($_) -gt 60000 }).Count -eq 0 -and
        [regex]::Matches(($published -join "`n"), '(?m)^\| p+ \| A\.B\.C\.Test\d+').Count -eq 240 -and
        ($published -join "`n") -notmatch '\| NEW \|' -and
        @($published | Where-Object { $_ -clike 'main-red: *' }).Count -eq 1 -and $s.comments[-1].body -clike 'main-red: *') "retry preserves every Unicode row once in bounded continuations before committing the entry (existing=$existing)"
}
Reset-Scenario; $s.commits = @(@{ sha = 'a1a1a1a1a1'; message = "Docs only`nbody" }, @{ sha = 'b2b2b2b2b2'; message = 'Host shutdown rework' }, @{ sha = 'c3c3c3c3c3'; message = 'Tweak' })
$s.prFiles = @{ 'a1a1a1a1a1' = @{ number = 41; files = @('docs/readme.md') }; 'b2b2b2b2b2' = @{ number = 42; files = @('src/Host/FakeHost.cs') }; 'c3c3c3c3c3' = @{ number = 43; files = @('tests/X/FakeHostTests.cs') } }
$lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('FakeHostTests.A_host_that_stops'))
Assert ($lines[1] -match '^- c3c3c3c3 #43 Tweak \(touches FakeHostTests\)$' -and $lines[2] -match '^- b2b2b2b2 #42 Host shutdown rework \(touches FakeHost\)$' -and $lines[3] -match '^- a1a1a1a1 #41 Docs only$' -and
    @($s.calls | Where-Object { $_[0] -eq 'api' }).Count -eq 2) 'suspects: the commit touching the test ranks first, then its product; two reads'
$s.prFiles['c3c3c3c3c3'].files = @('tests/X/FakeHostTests.cs') + @(1..99 | ForEach-Object { "docs/$_.md" })
$lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('FakeHostTests.A_host_that_stops'))
Assert ($lines[1] -match 'touches FakeHostTests') 'a complete 100-file PR remains rankable'
$s.prFiles['c3c3c3c3c3'].moreFiles = $true
$lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('FakeHostTests.A_host_that_stops'))
Assert ($lines.Count -eq 1 -and $lines[0] -match 'unavailable') 'an incomplete PR-file page cannot produce a successful suspect ranking'
$s.prFiles['c3c3c3c3c3'].moreFiles = $false
foreach ($failure in 'graphqlFails', 'nullRepo') {
    $s[$failure] = $true
    $lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('FakeHostTests.A_host_that_stops'))
    Assert ($lines.Count -eq 1 -and $lines[0] -ceq 'suspects: unavailable (pull request files unreadable)' -and $LASTEXITCODE -eq 0) "suspects disclose unreadable PR-file evidence ($failure)"
    $s[$failure] = $false
}
$s.prFiles = @{}; $lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('FakeHostTests.A_host_that_stops'))
Assert ($lines.Count -eq 4 -and $lines[1] -match '^- c3c3c3c3 Tweak$') 'commits with no associated PR remain valid unranked suspects'
foreach ($count in 20, 21) {
    Reset-Scenario; $s.totalCommits = 21
    $s.commits = @(1..$count | ForEach-Object { @{ sha = $_.ToString('x40'); message = "Commit $_" } })
    $lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('FakeHostTests.A_host_that_stops'))
    Assert ($lines.Count -eq 1 -and $lines[0] -match 'unavailable' -and $s.calls.Count -eq 1) "an incomplete or over-budget comparison is disclosed before GraphQL ($count of 21 commits)"
}
Reset-Scenario; $s.compareFails = $true; $lines = @(Get-SuspectCommits 'o/r' 'abcdef0123' 'fedcba9876' @('A.B.C'))
Assert ($lines[0] -match 'unavailable' -and (@(Get-SuspectCommits 'o/r' '' 'fedcba9876' @('A.B.C')))[0] -match 'no green main') 'suspects never throw: a failed read or no green baseline says so'
Reset-Scenario; $s.flaky = @((Flaky 70 'Flaky: A.B.C.Method')); Detect
Assert ($s.body -match '(?m)^\| product \| A\.B\.C\.Method \| FLAKE \| #70 exact \|$' -and -not @($s.calls | Where-Object { $_[0] -eq 'api' -and $_[1] -match 'compare|graphql' }).Count) 'a red entry labels a known flake, and reads no suspects for it'
Reset-Scenario; $s.runs = @{ 100 = @('success'); 101 = @('failure') }; $s.run = 101; $s.newest = 101
$s.commits = @(@{ sha = 'd4d4d4d4d4'; message = 'Change C' }); $s.prFiles = @{ 'd4d4d4d4d4' = @{ number = 44; files = @('src/C.cs') } }
Detect
Assert ($s.body -match 'NEW \| no open flaky issue names it' -and $s.body -match '(?m)^suspects since green abcdef01 \(1 commit\(s\)\):$' -and $s.body -match '(?m)^- d4d4d4d4 #44 Change C \(touches C\)$') 'a NEW failure lists the commits since the last green main'
Reset-Scenario; $s.runs = @{ 99 = @('success'); 100 = @('failure', 'success') }; $s.attempt = 1
$s.runShas[99] = '9999999999999999'; $s.commits = @(@{ sha = 'd4d4d4d4d4'; message = 'Change C' })
Detect
Assert ($s.body -match 'suspects since green 99999999' -and
    @($s.calls | Where-Object { ($_ -join ' ') -match 'compare/9999999999999999\.\.\.abcdef0123456789' }).Count -eq 1) 'a delayed red attempt ranks from the preceding green, not its successful retry'
$s.attempt = 2; Detect
Assert ($s.comments[-1].body -match '(?m)^classification \(#2558\): flake confirmed, passed on retry: A\.B\.C\.Method$' -and -not $s.open) 'a retry that goes green records which tests passed on retry'
Reset-Scenario; $s.runs = @{ 100 = @('failure') }; Detect
$s.runs[100] += @('success', 'failure'); $s.attempt = 3; Detect
Assert ($s.comments[-1].body -notmatch 'earlier entr') 'a delayed recovery resets classifier recurrence'
$s.runs[100] += 'failure'; $s.attempt = 4; Detect
Assert ($s.comments[-1].body -match 'also in 1 earlier entry') 'recurrence counts only failures after recovery'
Assert ((Get-Content -Raw (Join-Path $PSScriptRoot '..\.github\workflows\main-red.yml')) -match '(?ms)^    permissions:\s*\n(?:(?:      [^\n]+)\n)*      pull-requests: read\s*$') 'the detector grants PR-file reads to the suspect query'
foreach ($knownFlake in $false, $true) {
    Reset-Scenario; $s.runs = @{ 99 = @('failure', 'failure'); 100 = @('failure', 'success') }; $s.attempt = 1; $s.attemptReadFails = $true
    if ($knownFlake) { $s.flaky = @(Flaky 41 'Flaky: A.B.C.Method') }
    $baselineError = $null
    try { Detect } catch { $baselineError = $_.Exception }
    Assert ($null -eq $baselineError -and -not $s.open -and
        $s.body -match $(if ($knownFlake) { 'FLAKE' } else { 'suspects: unavailable' })) "advisory baseline reads cannot suppress delayed evidence or recovery (flake=$knownFlake)"
}
$fx = Get-Content -Raw (Join-Path $PSScriptRoot 'fixtures' 'main-red-2026-11-23.json') | ConvertFrom-Json
$tally = @{}; $earlier = @{}; $fakeHost = $null
foreach ($e in @($fx.entries)) {
    $jobs = @(); $cur = $null
    foreach ($l in $e -split '\r?\n') {
        if ($l -cmatch '^Job( \(post-merge-tier\))?: (.*)$') { $cur = Job $Matches[2]; $cur.Tests = [Collections.Generic.List[string]]::new(); $jobs += $cur }
        elseif ($cur -and $l -cmatch '^  (\S.*)$' -and $Matches[1] -cne 'no test name was found') { $cur.Tests.Add($Matches[1]) }
    }
    foreach ($r in @(Get-RedClassification $jobs @($fx.flaky) $null $earlier)) {
        $k = $r.Verdict + $(if ($r.Evidence -match 'class-only') { ' class-only' } elseif ($r.Verdict -eq 'FLAKE') { ' exact' }); $tally[$k] = 1 + $(if ($tally.ContainsKey($k)) { $tally[$k] } else { 0 })
        if ($r.Test -like 'FakeHostTests.*') { $fakeHost = $r }
    }
    foreach ($x in (Get-EntryTests $e)) { $earlier[$x] = 1 + $(if ($earlier.ContainsKey($x)) { $earlier[$x] } else { 0 }) }
}
$got = ($tally.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ' '
Assert ($got -ceq 'AGGREGATE=5 FLAKE class-only=5 FLAKE exact=3 INFRA=8 NEW=7') "historical reds under split-gate dependencies: $got"
Assert ($fakeHost.Verdict -ceq 'NEW' -and $fakeHost.Evidence -match 'also in 4 earlier entries') 'tonight''s FakeHost failure, in 5 of 8 entries with no flaky issue, reads as a recurring NEW'
Remove-Item -LiteralPath $tierPath
if ($script:failures) { "$script:failures of $script:checks checks failed"; exit 1 }
"main-red: $script:checks checks passed"
} finally { $env:GITHUB_STEP_SUMMARY = $savedSummary }
