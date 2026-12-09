#Requires -Version 7
[CmdletBinding()]
param([long]$RunId, [string]$Repository = $env:GITHUB_REPOSITORY)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'rerun-known-flakes.ps1') -RunId $RunId -Repository $Repository
$script:CatalogPath = Join-Path $PSScriptRoot 'catalog.yml'
# The S3b generator (PR 3078), called by path only: until it is on main a request is just recorded.
$script:QuarantineScript = Join-Path $PSScriptRoot 'quarantine-pr.ps1'

# Tiered gating (#3210): the post-merge tier is the tier_jobs flow list of each tier: post-merge
# suite in catalog.yml. Anything this minimal read misses stays blocking, so a miss only alerts louder.
function Get-PostMergeJobs([string]$Path) {
    $jobs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return , $jobs }
    try { $lines = @(Get-Content -LiteralPath $Path -ErrorAction Stop) }
    catch [IO.IOException], [UnauthorizedAccessException] {
        Write-Warning 'Cannot read the tier catalog; every failed job stays blocking.'
        return , $jobs
    }
    $tier = $null; $names = @()
    foreach ($line in $lines + 'end:') {
        if ($line -match '^(\S|  - )') {
            if ($tier -eq 'post-merge') { foreach ($name in $names) { [void]$jobs.Add($name) } }
            $tier = $null; $names = @()
        }
        if ($line -match '^    tier:\s*([\w-]+)\s*(#.*)?$') { $tier = $Matches[1] }
        elseif ($line -match '^    tier_jobs:\s*\[([^\]]*)\]\s*(#.*)?$') {
            # Quoted names may hold commas; splitting them would invent names that match blocking jobs.
            $names = @(foreach ($m in [regex]::Matches($Matches[1], '''([^'']*)''|"([^"]*)"|([^,''"]+)')) {
                    foreach ($g in 1..3) { if ($m.Groups[$g].Success -and $m.Groups[$g].Value.Trim()) { $m.Groups[$g].Value.Trim() } }
                })
        }
    }
    , $jobs
}

function Get-RedVerdict([string]$Conclusion) {
    if ($Conclusion -in @('failure', 'timed_out', 'startup_failure')) { return 'red' }
    if ($Conclusion -eq 'success') { return 'green' }
    'none'
}

function Get-FailedJobs([long]$RunId, [string]$Repository, [Collections.Generic.HashSet[string]]$PostMergeJobs, [int]$Attempt) {
    $pages = Invoke-Gh api "repos/$Repository/actions/runs/$RunId/attempts/$Attempt/jobs?per_page=100" --paginate --slurp | ConvertFrom-Json
    foreach ($page in $pages) {
        foreach ($job in $page.jobs | Where-Object { $_.conclusion -in @('failure', 'timed_out') }) {
            $readable = $true; $tests = @()
            try {
                $log = (Invoke-Gh api "repos/$Repository/actions/jobs/$($job.id)/logs" --allow-escape-sequences) -join "`n"
            } catch {
                # Only a log read is best-effort; do not publish error text or raw log content.
                $readable = $false
                $global:LASTEXITCODE = 0
            }
            if ($readable) { $tests = Get-FailedTests $log }
            [pscustomobject]@{ Name = $job.name; Tests = $tests; LogReadable = $readable
                PostMerge = $null -ne $PostMergeJobs -and $PostMergeJobs.Contains([string]$job.name) }
        }
    }
}

function Get-MainRedIssue([string]$Repository, [switch]$IncludeClosed) {
    $state = if ($IncludeClosed) { 'all' } else { 'open' }
    $fields = if ($IncludeClosed) { 'number,body,author,state,title' } else { 'number,body,author,title' }
    Invoke-Gh issue list --repo $Repository --state $state --label main-red --limit 100 --json $fields |
        ConvertFrom-Json | Where-Object { $_.author.login -in @('github-actions[bot]', 'app/github-actions', 'github-actions') } |
        Sort-Object -Stable { if ($IncludeClosed) { $_.state -eq 'CLOSED' } else { $false } } |
        Select-Object -First 1
}

function Format-MainRedBody($Run, [string]$Repository, $Jobs, [bool]$PostMergeOnly) {
    function Safe-Text([string]$Text) {
        $clean = $Text.Replace('@', '[at]').Replace('`', "'") -replace '\p{C}', ''
        # B3b compares names across entries: a changed name must not read as another, real one.
        if (-not [string]::Equals($clean, $Text, [StringComparison]::Ordinal)) { $clean += ' [sanitized]' }
        if ($clean.Length -gt 300) { return $clean.Substring(0, 300) + ' [truncated]' }
        $clean
    }
    $sha = $Run.head_sha.Substring(0, 8)
    $lines = @("main-red: run=$($Run.id) attempt=$($Run.run_attempt) sha=$sha",
        "CI on main: https://github.com/$Repository/actions/runs/$($Run.id)")
    if ($PostMergeOnly) {
        $lines += "post-merge tier only: an alert; a pull request's merge verdict never counts these jobs."
    }
    $lines += '', '```'
    foreach ($job in $Jobs) {
        $tier = if ($job.PSObject.Properties['PostMerge'] -and $job.PostMerge) { ' (post-merge-tier)' } else { '' }
        $lines += "Job$($tier): $(Safe-Text $job.Name)"
        if (-not $job.LogReadable) { $lines += '  log was unreadable' }
        elseif ($job.Tests.Count -eq 0) { $lines += '  no test name was found' }
        else { foreach ($test in $job.Tests) { $lines += "  $(Safe-Text $test)" } }
    }
    if (@($Jobs).Count -eq 0) { $lines += 'No failed jobs were reported (workflow startup failure or unavailable job evidence).' }
    $text = $lines -join "`n"
    if ($text.Length -gt 11500) { $text = $text.Substring(0, 11500) + "`n[evidence truncated]" }
    $text + "`n" + '```'
}

function Get-FlakyIssues([string]$Repository) {
    try {
        $items = @(Invoke-Gh api "repos/$Repository/issues?labels=flaky&state=open&per_page=100" | ConvertFrom-Json)
        if ($items.Count -ge 100) { Write-Warning 'Flaky issue page is full; classification is UNKNOWN.'; return $null }
        # Keep an empty list distinct from an unreadable one.
        , @(foreach ($i in $items) {
                if ($i.PSObject.Properties['pull_request'] -and $i.pull_request) { continue }
                [pscustomobject]@{ number = $i.number; title = [string]$i.title; body = [string]$i.body; author = @{ login = [string]$i.user.login } }
            })
    } catch { $global:LASTEXITCODE = 0; $null }
}
function Get-TestFamily([string]$Test) {
    if ($Test -cmatch '^(?:[\w.-]+/)*([\w-]+\.spec\.mjs):\d+$') { return $Matches[1] }
    if ($Test.Contains(':')) { return $null }
    $parts = @($Test -split '\.')
    if ($parts.Count -ge 2 -and $parts[-2] -cmatch '^[A-Za-z_]\w*$') { return $parts[-2] }
}
function Find-FlakyFamily([string]$Family, $Issues) {
    if (-not $Family) { return $null }
    $pattern = '(?<![\w-])' + [regex]::Escape($Family) + '(?![\w-])'
    foreach ($issue in $Issues) {
        if ($issue.author.login -notin $script:TrustedAuthors) { continue }
        if ("$($issue.title)`n$($issue.body)" -cmatch $pattern) { return $issue }
    }
}
function Get-EntryTests([string]$Entry) {
    $tests = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $inJob = $false
    foreach ($line in $Entry -split '\r?\n') {
        if ($line -ceq '```') { if ($inJob) { break }; continue }
        if ($line -cmatch '^Job( \(post-merge-tier\))?: ') { $inJob = $true; continue }
        if ($inJob -and $line -cmatch '^  (\S.*)$' -and $Matches[1] -cnotin @('no test name was found', 'log was unreadable')) { [void]$tests.Add($Matches[1]) }
    }
    , $tests
}
function Get-EntryBodies($Issue, $Comments) {
    foreach ($o in @($Issue) + @($Comments)) { if ($o -and $o.PSObject.Properties['body'] -and $o.body) { [string]$o.body } }
}
function Get-CiGateEchoes([string[]]$Names) {
    $gates = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$gates.Add('quality-gate')
    if (@($Names | Where-Object { $_ -cmatch '^(?:app|app-installer)(?: \(|$)' }).Count) { [void]$gates.Add('app-gate') }
    return ,$gates
}
function Get-RedClassification($Jobs, $Issues, [Collections.Generic.HashSet[string]]$Previous, [hashtable]$Earlier = @{}) {
    $gateJobs = Get-CiGateEchoes @($Jobs | ForEach-Object { $_.Name })
    if (@($Jobs | Where-Object { $_.Name -match '^product(?: \(|$)' }).Count) { [void]$gateJobs.Add('product-complete') }
    foreach ($job in @($Jobs)) {
        if ($gateJobs.Contains($job.Name)) { [pscustomobject]@{ Job = $job.Name; Test = ''; Verdict = 'AGGREGATE'; Evidence = 'sums the other jobs' }; continue }
        if (-not $job.LogReadable) { [pscustomobject]@{ Job = $job.Name; Test = ''; Verdict = 'INFRA'; Evidence = 'log unreadable' }; continue }
        if (@($job.Tests).Count -eq 0) { [pscustomobject]@{ Job = $job.Name; Test = ''; Verdict = 'INFRA'; Evidence = 'no test failed in its log (build, timeout or runner)' }; continue }
        foreach ($test in @($job.Tests)) {
            $verdict = 'NEW'; $evidence = 'no open flaky issue names it'
            if ($null -eq $Issues) { $verdict = 'UNKNOWN'; $evidence = 'flaky issues unreadable' }
            elseif ($exact = Find-FlakyIssue $test $Issues) { $verdict = 'FLAKE'; $evidence = "#$($exact.number) exact" }
            elseif ($family = Find-FlakyFamily (Get-TestFamily $test) $Issues) { $verdict = 'FLAKE'; $evidence = "#$($family.number) class-only ($(Get-TestFamily $test))" }
            if ($Previous -and $Previous.Contains($test)) { $verdict += '-REPEATED'; $evidence += '; failed again on retry' }
            if ($Earlier.ContainsKey($test)) { $evidence += "; also in $($Earlier[$test]) earlier entr$(if ($Earlier[$test] -eq 1) { 'y' } else { 'ies' }) of this incident" }
            [pscustomobject]@{ Job = $job.Name; Test = $test; Verdict = $verdict; Evidence = $evidence }
        }
    }
}
function Get-SuspectCommits([string]$Repository, [string]$Base, [string]$Head, [string[]]$Tests) {
    if (-not $Base) { return @('suspects: no green main in the last 100 runs to compare with') }
    if ($Base -cnotmatch '^[0-9a-f]{7,40}$' -or $Head -cnotmatch '^[0-9a-f]{7,40}$') { return @('suspects: unavailable (commit ids unreadable)') }
    try {
        $cmp = Invoke-Gh api "repos/$Repository/compare/$Base...$Head" | ConvertFrom-Json
        $commits = @($cmp.commits)
        if ($cmp.total_commits -ne $commits.Count -or $commits.Count -gt 20) { return @('suspects: unavailable (comparison coverage incomplete or over 20 commits)') }
        if (-not $commits.Count) { return @("suspects: none (no commits since green $($Base.Substring(0, 8)))") }
        $owner, $name = $Repository -split '/', 2; $i = 0; $alias = @{}
        $fields = ($commits | ForEach-Object { $alias[$_.sha] = "c$i"; $i++; "$($alias[$_.sha]): object(oid: `"$($_.sha)`") { ... on Commit { associatedPullRequests(first: 1) { nodes { number files(first: 100) { nodes { path } pageInfo { hasNextPage } } } } } }" }) -join ' '
        try { $repo = ((Invoke-Gh api graphql -f "query=query { repository(owner: `"$owner`", name: `"$name`") { $fields } }") -join "`n" | ConvertFrom-Json).data.repository }
        catch { $global:LASTEXITCODE = 0; return @('suspects: unavailable (pull request files unreadable)') }
        if (-not $repo) { return @('suspects: unavailable (pull request files unreadable)') }
        $prs = @{}
        foreach ($c in $commits) {
            $node = $repo.PSObject.Properties[$alias[$c.sha]]
            if (-not $node -or -not $node.Value) { return @('suspects: unavailable (pull request files unreadable)') }
            $pr = $node.Value.associatedPullRequests.nodes | Select-Object -First 1
            if ($pr -and $pr.files.pageInfo.hasNextPage) { return @('suspects: unavailable (pull request files incomplete)') }
            $prs[$c.sha] = $pr
        }
        $families = @($Tests | ForEach-Object { Get-TestFamily $_ } | Where-Object { $_ } | Sort-Object -Unique)
        $ranked = for ($k = 0; $k -lt $commits.Count; $k++) {
            $c = $commits[$k]; $pr = $prs[$c.sha]
            $paths = @(if ($pr) { $pr.files.nodes | ForEach-Object { [string]$_.path } })
            $score = 0; $why = ''
            foreach ($f in $families) {
                $stem = $f -replace '\.spec\.mjs$', '' -replace 'Tests$', ''
                if (@($paths | Where-Object { $_ -match [regex]::Escape($f) }).Count) { if ($score -lt 3) { $score = 3; $why = "touches $f" } }
                elseif ($stem.Length -ge 4 -and @($paths | Where-Object { $_ -match [regex]::Escape($stem) }).Count) { if ($score -lt 2) { $score = 2; $why = "touches $stem" } }
            }
            [pscustomobject]@{ Commit = $c; Pr = $pr; Score = $score; Why = $why; Order = $k }
        }
        $top = @($ranked | Sort-Object @{ e = 'Score'; Descending = $true }, @{ e = 'Order'; Descending = $true } | Select-Object -First 3)
        @("suspects since green $($Base.Substring(0, 8)) ($($commits.Count) commit(s)):") + @($top | ForEach-Object {
                $headline = (([string]$_.Commit.commit.message) -split '\r?\n')[0]
                $pr = if ($_.Pr) { " #$($_.Pr.number)" } else { '' }
                "- $($_.Commit.sha.Substring(0, 8))$pr $(Get-SafeText $headline 100)$(if ($_.Why) { " ($($_.Why))" })"
            })
    } catch { $global:LASTEXITCODE = 0; @('suspects: unavailable (the compare read failed)') }
}
function Get-SafeText([string]$Text, [int]$Max = 300) {
    $clean = $Text.Replace('@', '[at]').Replace('`', "'").Replace('|', '/') -replace '\p{C}', ''
    $clean = [regex]::Replace($clean, '[&\\\[\]()*_!<>~]', { param($m) "&#$([int][char]$m.Value);" })
    if ($clean.Length -gt $Max) { return $clean.Substring(0, $Max) + ' [truncated]' }
    $clean
}
function Format-RedClassification($Rows, [string[]]$Suspects) {
    $count = ($Rows | Group-Object Verdict | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Count)" }) -join ', '
    $lines = @('', "classification (#2558): $count", '', '| job | test | verdict | evidence |', '|---|---|---|---|')
    $lines += @($Rows | ForEach-Object {
            "| $(Get-SafeText $_.Job 80) | $(if ($_.Test) { Get-SafeText $_.Test 160 } else { '-' }) | $($_.Verdict) | $(Get-SafeText $_.Evidence 120) |"
        })
    if (@($Suspects).Count) { $lines += '' ; $lines += @($Suspects) }
    $lines -join "`n"
}
function Write-MainRedEntry($Issue, $Comments, [string]$Repository, [string]$Title, [string]$Body, [long]$RunId, [int]$Attempt) {
    $parts = [Collections.Generic.List[string]]::new()
    $part = ''; $bytes = 0
    foreach ($line in $Body -split "`n") {
        $size = [Text.Encoding]::UTF8.GetByteCount($line) + 1
        if ($bytes + $size -gt 60000) {
            $parts.Add($part)
            $part = "classification continuation: run=$RunId attempt=$Attempt part=$($parts.Count + 1)`n`n| job | test | verdict | evidence |`n|---|---|---|---|"
            $bytes = [Text.Encoding]::UTF8.GetByteCount($part)
        }
        $part += $(if ($part) { "`n" }) + $line; $bytes += $size
    }
    $parts.Add($part)
    # Clear changed partial payloads before writing any replacement; identical continuations remain reusable.
    $partial = @(@($Issue) + @($Comments) | Where-Object { $_ -and $_.body -cmatch "^classification continuation: run=$RunId attempt=$Attempt part=\d+`n" -and $_.body -cnotin $parts })
    foreach ($saved in $partial) {
        if ($saved.PSObject.Properties['number']) { $Issue.body = "classification pending: run=$RunId attempt=$Attempt"; Invoke-Gh issue edit $saved.number --repo $Repository --body $Issue.body | Out-Null }
        else { Invoke-Gh api graphql -f 'query=mutation($id:ID!){deleteIssueComment(input:{id:$id}){clientMutationId}}' -f "id=$($saved.id)" | Out-Null }
    }
    $Comments = @($Comments | Where-Object { $_ -notin $partial })
    foreach ($entry in @($parts | Select-Object -Skip 1) + @($parts[0])) {
        if (@(Get-EntryBodies $Issue $Comments | Where-Object { [string]::Equals($_, $entry, [StringComparison]::Ordinal) }).Count) { continue }
        if ($Issue) { Invoke-Gh issue comment $Issue.number --repo $Repository --body $entry | Out-Null }
        else {
            Invoke-Gh label create main-red --repo $Repository --color B60205 --description 'CI is red on main' --force | Out-Null
            $url = (Invoke-Gh issue create --repo $Repository --title $Title --label main-red --body $entry) -join "`n"
            if ($url -cnotmatch ('^https://github\.com/' + [regex]::Escape($Repository) + '/issues/(\d+)$')) { throw 'Created main-red issue URL is unreadable; publication is incomplete.' }
            $Issue = [pscustomobject]@{ number = [long]$Matches[1]; body = $entry }
        }
    }
}
# B3b (#3210): the one test an entry names when every failed job but aggregate echoes is post-merge tier and
# names only that test; otherwise $null. Entries are parsed, not jobs, so the previous run reads the same way.
function Get-QuarantineTest([string]$Entry) {
    if ($Entry.Contains('[evidence truncated]')) { return $null }
    $gateJobs = Get-CiGateEchoes @([regex]::Matches($Entry, '(?m)^Job(?: \(post-merge-tier\))?: (.*)$') |
        ForEach-Object { $_.Groups[1].Value.TrimEnd("`r") })
    $perJob = @(); $kind = $null
    foreach ($line in $Entry -split '\r?\n') {
        if ($line -cmatch '^Job( \(post-merge-tier\))?: (.*)$') {
            $kind = if ($gateJobs.Contains($Matches[2])) { 'gate' } elseif ($Matches[1]) { 'post' } else { return $null }
            if ($kind -eq 'post') { $perJob += , [Collections.Generic.List[string]]::new() }
        } elseif ($kind -eq 'post' -and $line -cmatch '^  (\S.*)$') { $perJob[-1].Add($Matches[1]) }
    }
    # Ordinal throughout: PowerShell's -ceq and -Unique compare culture-aware and ignore zero-width characters.
    $tests = [Collections.Generic.HashSet[string]]::new([string[]]@(foreach ($list in $perJob) { if ($list.Count -eq 1) { $list[0] } else { '' } }),
        [StringComparer]::Ordinal)
    if ($tests.Count -ne 1) { return $null }
    $test = @($tests)[0]
    # The generator's own supported-name shape, so a sanitized, truncated or sentinel line never matches.
    if ($test -cnotmatch '^(?:[A-Za-z_]\w*(?:\.[A-Za-z_]\w*){2,}|(?:[\w-]+/)*[\w-]+\.spec\.mjs:[1-9]\d*)$') { return $null }
    $test
}

function Request-Quarantine([long]$RunId, [string]$Test, [string]$Repository) {
    # Default off: the generator writes a branch and a draft PR, so it runs only while Quality has
    # turned MAIN_RED_QUARANTINE on (it rechecks the repository variable before each write).
    if (-not [string]::Equals($env:MAIN_RED_QUARANTINE, 'on', [StringComparison]::Ordinal)) { Write-Warning "Quarantine of $Test recorded only: MAIN_RED_QUARANTINE is not on."; return $false }
    if (-not (Test-Path -LiteralPath $script:QuarantineScript -PathType Leaf)) { Write-Warning "Quarantine of $Test recorded only: no generator."; return $false }
    try {
        $global:LASTEXITCODE = 0
        & $script:QuarantineScript -RunId $RunId -TestName $Test -Repository $Repository -Hours 24 | ForEach-Object { Write-Host "quarantine-pr: $_" }
        if ($LASTEXITCODE -ne 0) { throw "generator exited $LASTEXITCODE" }
        return $true
    }
    catch { Write-Warning "Quarantine generator refused $($Test): $($_.Exception.Message)"; return $false }
    finally { $global:LASTEXITCODE = 0 }
}

function Invoke-MainRed([long]$RunId, [string]$Repository) {
    if ($RunId -le 0 -or $Repository -notmatch '^[\w.-]+/[\w.-]+$') { throw 'Give a positive RunId and owner/repository.' }
    # A rerun can mutate the run API before this detector starts; the completed event cannot.
    $run = if ($env:GITHUB_EVENT_NAME -eq 'workflow_run') {
        (Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json).workflow_run
    } else { Invoke-Gh api "repos/$Repository/actions/runs/$RunId" | ConvertFrom-Json }
    if ($run.id -ne $RunId) { throw 'The completed event does not match RunId.' }
    if (-not (Test-MainPush $run $Repository)) { return }
    # Pending detectors replace each other, so every detector applies the newest decisive verdict, whichever
    # event (stale, delayed or redelivered) started it, and every order converges on the same incident state.
    $recent = @((Invoke-Gh api "repos/$Repository/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100" |
            ConvertFrom-Json).workflow_runs | Where-Object { Test-MainPush $_ $Repository })
    $known = @{}
    foreach ($r in $recent + @($run)) { $known["$($r.id)/$($r.run_attempt)"] = $r }
    function Get-Attempt($Id, [int]$N) {
        if (-not $known.ContainsKey("$Id/$N")) {
            $a = Invoke-Gh api "repos/$Repository/actions/runs/$Id/attempts/$N" | ConvertFrom-Json
            if ($a.id -ne $Id -or $a.run_attempt -ne $N) { throw 'CI attempt does not match the requested run and attempt.' }
            $known["$Id/$N"] = $a
        }
        $known["$Id/$N"]
    }
    # Newest run, then newest attempt, first. Cancelled, skipped and running attempts are not verdicts. A running
    # attempt never holds back a finished one: its own completed event reconciles again when it ends.
    $verdict = $null
    $ordered = @($recent + @($run) | Group-Object id | ForEach-Object { $_.Group | Sort-Object run_attempt | Select-Object -Last 1 } |
            Sort-Object run_number -Descending)
    :search foreach ($r in $ordered) {
        for ($n = $r.run_attempt; $n -ge 1; $n--) {
            $a = Get-Attempt $r.id $n
            if ($a.status -eq 'completed' -and (Get-RedVerdict $a.conclusion) -ne 'none') { $verdict = $a; break search }
        }
    }
    if (-not $verdict) { return }
    # A success event may arrive after the next failure. Recover its boundary for quarantine counting,
    # without closing the incident over a newer red verdict.
    function Get-GreenBefore($Before) {
        foreach ($r in @($ordered | Where-Object { $_.run_number -le $Before.run_number })) {
            $start = if ($r.id -eq $Before.id) { $Before.run_attempt - 1 } else { $r.run_attempt }
            for ($n = $start; $n -ge 1; $n--) {
                $a = Get-Attempt $r.id $n
                if ($a.status -eq 'completed' -and $a.conclusion -eq 'success') { return $a }
            }
        }
        $null
    }
    $recovery = if ($verdict.conclusion -eq 'success') { $verdict } else { Get-GreenBefore $verdict }
    # The completed event's own failure stays evidence when a retry of the same run already decided main's state.
    if ($run.id -eq $verdict.id -and $run.run_attempt -lt $verdict.run_attempt -and (Get-RedVerdict $run.conclusion) -eq 'red') {
        Publish-MainRed $run $Repository -Recovery $recovery -SuspectBaseline { Get-GreenBefore $run }
    } elseif ($run.id -ne $verdict.id -and (Get-RedVerdict $run.conclusion) -eq 'red') {
        Write-Host "Red evidence for run=$($run.id) attempt=$($run.run_attempt) is not backfilled: newer decisive run=$($verdict.id) attempt=$($verdict.run_attempt) determines main. A missing old-run entry keeps auto-revert fail-safe."
    }
    Publish-MainRed $verdict $Repository -Recovery $recovery -SuspectBaseline $recovery
}

function Test-MainPush($Run, [string]$Repository) {
    $Run.path -eq '.github/workflows/ci.yml' -and $Run.event -eq 'push' -and $Run.head_branch -eq 'main' -and
    $Run.head_repository.full_name -eq $Repository -and $Run.run_attempt -ge 1
}

# The unrecovered streak is every attempt after the newest successful one (#3347); none means the whole issue.
function Test-AfterRecovery([long]$Id, [long]$N, $Recovery) {
    -not $Recovery -or $Id -gt $Recovery.id -or ($Id -eq $Recovery.id -and $N -gt $Recovery.run_attempt)
}

function Get-CommentTime($Comment) {
    $at = if ($Comment.PSObject.Properties['createdAt']) { $Comment.createdAt }
    if ($at -is [datetime] -and $at.Kind -eq 'Utc') { return $at }
    $t = [datetime]::MinValue
    if ($at -is [string] -and [datetime]::TryParseExact($at, "yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]'AssumeUniversal,AdjustToUniversal', [ref]$t)) { return $t }
    throw 'Refusing quarantine: a main-red comment has no valid createdAt to place a run-less quarantine-completed line.'
}

# A legacy completion names no run, so it applies to the streak open when GitHub recorded it, ending at the next
# recovery: the entry (or green-again record) just before it decides. Entries only move forward, and the issue
# body is older than every comment. A tie across a recovery is ambiguous, so it refuses rather than guess.
function Test-LegacyInStreak($Issue, $Comments, [datetime]$At, $Recovery) {
    $marks = @(foreach ($c in $Comments) {
            if ($c.body -cmatch '^main-red: (green again, )?run=(\d+) attempt=(\d+),? sha=') {
                $open = -not $Matches[1] -and (Test-AfterRecovery $Matches[2] $Matches[3] $Recovery)
                [pscustomobject]@{ At = Get-CommentTime $c; Open = $open }
            }
        })
    $earlier = @($marks | Where-Object { $_.At -lt $At })
    $last = if ($earlier.Count) { ($earlier | Measure-Object -Property At -Maximum).Maximum }
    $open = @(@($marks | Where-Object { $_.At -eq $At -or ($earlier.Count -and $_.At -eq $last) }) | ForEach-Object Open)
    if (-not $earlier.Count) {
        if ($Issue.body -cnotmatch '^main-red: run=(\d+) attempt=(\d+) sha=') { throw 'Refusing quarantine: the main-red issue body cannot place a run-less quarantine-completed line.' }
        $open += Test-AfterRecovery $Matches[1] $Matches[2] $Recovery
    }
    if (@($open | Sort-Object -Unique).Count -ne 1) { throw "Refusing quarantine: a run-less quarantine-completed line recorded at $($At.ToString('o')) shares its time with another streak." }
    $open[0]
}

# Standalone completion comments for $Test in the current streak. New ones name the requesting run and attempt;
# anything else unplaceable refuses this entry before its write or any generator call, never a global answer.
function Test-QuarantineCompleted($Issue, $Comments, [string]$Test, $Recovery) {
    $done = $false
    foreach ($c in @($Comments | Where-Object { $_.body -cnotlike 'main-red: *' })) {
        foreach ($line in @($c.body -split '\r?\n' | Where-Object { $_ -clike 'quarantine-completed:*' })) {
            if ($line -cmatch '^quarantine-completed: test=(\S+) run=(\d+) attempt=(\d+)$') {
                $name = $Matches[1]; $inStreak = Test-AfterRecovery $Matches[2] $Matches[3] $Recovery
            } elseif ($line -cmatch '^quarantine-completed: test=(\S+)$') {
                $name = $Matches[1]
                $inStreak = [string]::Equals($name, $Test, [StringComparison]::Ordinal) -and
                    (Test-LegacyInStreak $Issue $Comments (Get-CommentTime $c) $Recovery)
            } else { throw "Refusing quarantine: malformed quarantine-completed line '$line'." }
            if ($inStreak -and [string]::Equals($name, $Test, [StringComparison]::Ordinal)) { $done = $true }
        }
    }
    $done
}

function Publish-MainRed($run, [string]$Repository, $Recovery, $SuspectBaseline) {
    $RunId = $run.id
    $verdict = Get-RedVerdict $run.conclusion
    if ($verdict -eq 'none') { return }
    $issue = Get-MainRedIssue $Repository -IncludeClosed:($verdict -eq 'red')
    $sha = $run.head_sha.Substring(0, 8)
    $comments = @(); $greenRecorded = $false
    if ($issue) {
        $comments = @((Invoke-Gh issue view $issue.number --repo $Repository --json comments | ConvertFrom-Json).comments |
                Where-Object { $_.author.login -in @('github-actions[bot]', 'app/github-actions', 'github-actions') })
        # Writes only move forward: nothing at or before the newest recorded red or green attempt is written again.
        # Run ids grow with run numbers, so they order runs the same way.
        $recorded = (@($issue.body) + @($comments | ForEach-Object { $_.body })) -join "`n"
        foreach ($m in [regex]::Matches($recorded, '(?m)^main-red: (green again, )?run=(\d+) attempt=(\d+),? sha=')) {
            $id = [long]$m.Groups[2].Value; $n = [long]$m.Groups[3].Value
            # Only the comment is a duplicate: if the close after this attempt's own recovery comment failed,
            # the issue is still open and a redelivery must finish closing it, or main stays reported red.
            if ($verdict -eq 'green' -and $m.Groups[1].Success -and $id -eq $RunId -and $n -eq $run.run_attempt) { $greenRecorded = $true }
            elseif ($id -gt $RunId -or ($id -eq $RunId -and $n -ge $run.run_attempt)) { return }
        }
    }
    $previousEntry = if ($issue -and $run.run_attempt -gt 1) {
        @(Get-EntryBodies $issue $comments | Where-Object { $_ -cmatch "^main-red: run=$RunId attempt=$($run.run_attempt - 1) sha=" }) | Select-Object -Last 1
    }
    $previousTests = if ($previousEntry) { Get-EntryTests $previousEntry } else { $null }
    if ($verdict -eq 'green') {
        if ($issue) {
            if (-not $greenRecorded) {
                $retry = if ($previousTests -and $previousTests.Count) {
                    "`nclassification (#2558): flake confirmed, passed on retry: $((@($previousTests) | ForEach-Object { Get-SafeText $_ 160 }) -join ', ')"
                } else { '' }
                Invoke-Gh issue comment $issue.number --repo $Repository --body "main-red: green again, run=$RunId attempt=$($run.run_attempt), sha=$sha$retry" | Out-Null
            }
            Invoke-Gh issue close $issue.number --repo $Repository | Out-Null
        }
        return
    }
    if ($issue -and $issue.state -eq 'CLOSED') { $issue = $null; $comments = @() }
    $jobs = @(Get-FailedJobs $RunId $Repository (Get-PostMergeJobs $script:CatalogPath) $run.run_attempt)
    # The PR verdict's main-green skips post-merge tier jobs (#3219); say so, so this isn't read as a hold.
    # Ignore app-gate only beside one of its failed packaging inputs; alone it is a blocking failure.
    $gateJobs = Get-CiGateEchoes @($jobs | ForEach-Object { $_.Name })
    $own = @($jobs | Where-Object { -not $gateJobs.Contains($_.Name) })
    $postMergeOnly = $own.Count -gt 0 -and @($own | Where-Object { -not $_.PostMerge }).Count -eq 0
    $body = Format-MainRedBody $run $Repository $jobs $postMergeOnly
    # B3b: the same single post-merge test failing in two entries in a row proposes one quarantine, once
    # per unrecovered streak. It is a line in this alert and a generator call, never a status, check or label.
    $test = Get-QuarantineTest $body
    $generate = $false
    if ($test -and $issue) {
        $entries = @(@($issue.body) + @($comments | ForEach-Object { $_.body }) | Where-Object { $_ -clike 'main-red: *' })
        if ($Recovery) {
            $entries = @($entries | Where-Object {
                    $_ -cmatch '^main-red: run=(\d+) attempt=(\d+) sha=' -and (Test-AfterRecovery $Matches[1] $Matches[2] $Recovery)
                })
        }
        $lines = @($entries -split '\r?\n')
        $intent = @($lines | Where-Object { $_ -clike 'quarantine-request: test=*' } | Select-Object -First 1)
        $eligible = $entries.Count -gt 0 -and [string]::Equals((Get-QuarantineTest $entries[-1]), $test, [StringComparison]::Ordinal)
        $flag = if ($intent.Count) { $intent[0] } else { "quarantine-request: test=$test" }
        if ($eligible -and -not $intent.Count) {
            $body += "`n$flag`nSecond failure in a row: one draft fixes-main quarantine, 24 h expiry, refused unless " +
                "MAIN_RED_QUARANTINE is on: ``pwsh -NoProfile -File quality/quarantine-pr.ps1 -RunId $RunId -TestName $test -Repository $Repository -Hours 24``"
        }
        $completed = "quarantine-completed: test=$test"
        # A refusal leaves the streak's one intent pending for a later eligible attempt. A completion line inside
        # an entry belongs to that entry's streak; a standalone completion comment is placed by its own metadata.
        $generate = $eligible -and [string]::Equals($flag, "quarantine-request: test=$test", [StringComparison]::Ordinal) -and
            [Array]::IndexOf([string[]]$lines, $completed) -lt 0 -and -not (Test-QuarantineCompleted $issue $comments $test $Recovery)
    }
    $earlier = @{}
    foreach ($e in @(Get-EntryBodies $issue $comments | Where-Object {
                $_ -cmatch '^main-red: run=(\d+) attempt=(\d+) sha=' -and (Test-AfterRecovery $Matches[1] $Matches[2] $Recovery)
            })) {
        foreach ($x in (Get-EntryTests $e)) { $earlier[$x] = 1 + $(if ($earlier.ContainsKey($x)) { $earlier[$x] } else { 0 }) }
    }
    $rows = @(Get-RedClassification $jobs (Get-FlakyIssues $Repository) $previousTests $earlier)
    $newTests = [string[]]@($rows | Where-Object { $_.Verdict -like 'NEW*' } | ForEach-Object { $_.Test })
    $suspects = if ($newTests.Count) {
        try {
            $baseline = if ($SuspectBaseline -is [scriptblock]) { & $SuspectBaseline } else { $SuspectBaseline }
            @(Get-SuspectCommits $Repository $(if ($baseline) { [string]$baseline.head_sha }) ([string]$run.head_sha) $newTests)
        }
        catch [Management.Automation.RuntimeException] { $global:LASTEXITCODE = 0; Write-Warning 'Suspect baseline could not be read; incident publication continues.'; @('suspects: unavailable (green baseline unreadable)') }
    } else { @() }
    $table = Format-RedClassification $rows $suspects
    $body += "`n" + $table
    if ($env:GITHUB_STEP_SUMMARY) {
        try { "### Main red: run $RunId attempt $($run.run_attempt)`n$table" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8 }
        catch [IO.IOException], [UnauthorizedAccessException] { Write-Warning 'Step summary could not be written; incident publication continues.' }
    }
    $title = if ($postMergeOnly) { "Main red, post-merge tier only ($sha)" } else { "Main red: CI failing on main ($sha)" }
    if ($issue) {
        # A blocking failure must not stay filed under a title that says it never blocks.
        if (-not $postMergeOnly -and $issue.title -clike 'Main red, post-merge tier only (*)') {
            Invoke-Gh issue edit $issue.number --repo $Repository --title $title | Out-Null
        }
    }
    Write-MainRedEntry $issue $comments $Repository $title $body $RunId $run.run_attempt
    # The intent is stored first: a failed write must not leave a generator run that no later tick can see.
    # Completion is its own write, so a failure there only retries the generator on a later attempt. It names
    # the requesting run and attempt so it never suppresses a later streak after a recovery (#3268).
    if ($generate -and (Request-Quarantine $RunId $test $Repository)) {
        Invoke-Gh issue comment $issue.number --repo $Repository --body "$completed run=$RunId attempt=$($run.run_attempt)" | Out-Null
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
Invoke-MainRed -RunId $RunId -Repository $Repository
