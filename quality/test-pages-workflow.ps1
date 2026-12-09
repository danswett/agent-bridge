#Requires -Version 7
# The Pages deploy waits for green main CI (#1313, #582). Offline: reads .github/workflows/pages.yml
# as text and fails when the deploy could run before, or without, a green CI run of the same commit.
$ErrorActionPreference = 'Stop'
$text = Get-Content -Raw (Join-Path $PSScriptRoot '..' '.github' 'workflows' 'pages.yml')
$failures = [System.Collections.Generic.List[string]]::new()
function Require([bool]$ok, [string]$what) { if (-not $ok) { $failures.Add($what) } }
Require (-not (Test-Path (Join-Path $PSScriptRoot 'pages-gate.ps1'))) 'the legacy Pages gate must be retired'
Require (-not (Test-Path (Join-Path $PSScriptRoot 'test-pages-gate.ps1'))) 'the combined Pages suite must replace the legacy test entry point'

$on = [regex]::Match($text, '(?ms)^on:\r?\n(.*?)^\S').Groups[1].Value
Require ($on -notmatch '(?m)^  push:') 'pages.yml still triggers on push; it must deploy only from workflow_run'
Require ($on -match '(?m)^  workflow_run:') 'pages.yml has no workflow_run trigger'
Require ($on -match '(?m)^\s+workflows: \[CI, Full\]') 'workflow_run must watch the CI and Full workflows (the PWA jobs are in full.yml, and Pages waits for them)'
Require ($on -match '(?m)^\s+types: \[completed\]') 'workflow_run must fire on completed'
Require ($on -match '(?m)^\s+branches: \[main\]') 'workflow_run must be limited to main'
Require ($on -match '(?ms)^  workflow_dispatch:.*?^\s+ref:') 'workflow_dispatch needs a ref input, for rollback'
Require ($on -match "cron: '\*/5 \* \* \* \*'") 'Pages needs a five-minute named-job check'
Require ($text -match '(?m)^run-name: .*Pages rollback.*Pages resume' -and $text -match 'event=workflow_dispatch&per_page=100' -and $text -match 'dotnet \$quality pages-rollback --history \$historyFile\.FullName' -and $text -match '--rollback-status \$rollbackStatus') 'manual rollback must fence automatic deployment until a newer head or successful explicit resume'

$gate = [regex]::Match($text, '(?ms)^  gate:\r?\n(.*?)^  build:').Groups[1].Value
$gateOutputs = [regex]::Match($gate, '(?ms)^    outputs:\r?\n(.*?)(?=^    \S)').Groups[1].Value
Require ($gateOutputs -cmatch '(?m)^      deploy: \$\{\{ steps\.decide\.outputs\.deploy \}\}\r?$' -and $gateOutputs -cmatch '(?m)^      sha: \$\{\{ steps\.decide\.outputs\.sha \}\}\r?$') 'the gate must export the deciding step deploy and SHA outputs'
$permissions = [regex]::Match($gate, '(?ms)^    permissions:\r?\n(.*?)(?=^    \S)').Groups[1].Value
$scopes = @($permissions -split '\r?\n' | ForEach-Object { ($_ -replace '\s+#.*$', '').Trim() } | Where-Object { $_ -and $_ -notmatch '^#' } | Sort-Object)
Require ($text -match '(?m)^permissions: \{\}\r?$' -and $scopes.Count -eq 3 -and ($scopes -join ',') -ceq 'actions: read,contents: read,pages: read') 'the gate must have exactly actions:read, contents:read and pages:read with no inherited or added writes'
$build = [regex]::Match($text, '(?ms)^  build:\r?\n(.*?)^  deploy:').Groups[1].Value
Require ($gate -match 'release-full-run --repository \$env:GITHUB_REPOSITORY --sha \$sha' -and $gate -match 'release-full-run --sha \$sha --rows' -and $gate -match '-GetFull') 'Pages must use the native release FULL lookup and selection boundary for the exact commit'
Require ($gate -match 'dotnet build tools/AgentBridge.Quality -c Release' -and $gate -match 'actions/cache@' -and $gate -notmatch '\. ./build/select-release-commit\.ps1') 'Pages must build the native boundary with a restore cache, not load its retired PowerShell helpers'
Require ($build -cmatch "(?m)^    if: needs\.gate\.outputs\.deploy == 'true'\r?$") 'the build must wait for the gate deploy output'
$deploy = [regex]::Match($text, '(?ms)^  deploy:\r?\n(.*)').Groups[1].Value
$guard = [regex]::Match($deploy, '(?m)^\s+run: (if \(\$env:GITHUB_EVENT_NAME[^\r\n]+)').Groups[1].Value
Require ($guard -ne '' -and $deploy.IndexOf($guard) -lt $deploy.IndexOf('configure-pages')) 'a rollback rerun after a later resume must be refused before publishing, including failed-job reruns'
foreach ($case in @(@('workflow_dispatch', '1', $false), @('workflow_dispatch', '2', $true), @('schedule', '2', $false))) {
    $env:GITHUB_EVENT_NAME = $case[0]; $env:GITHUB_RUN_ATTEMPT = $case[1]; $refused = $false
    try { & ([scriptblock]::Create($guard)) } catch { $refused = $_.Exception.Message -eq 'manual-rerun-refused-dispatch-again' }
    Require ($refused -eq $case[2]) 'the publishing guard must refuse only a repeated manual deployment'
}
Require ($gate -match '& dotnet \$quality pages-gate --head \$head --live \$live --status "\$status" --main-status \$mainStatus --rollback-status \$rollbackStatus --files @files' -and $text -notmatch 'quality/pages-gate\.ps1|commits/main') 'the native gate must retain every ancestry, rollback and changed-path input'
Require ($gate -match "if \(\`$LASTEXITCODE -ne 0\) \{ throw 'pages-gate-evaluation-failed' \}") 'a native gate refusal must fail the workflow before emitting a decision'
Require ($text -match 'quality/pages-candidate\.ps1' -and $text -match 'per_page=20' -and $text -notmatch 'workflow_run\.conclusion') 'Pages must select bounded same-SHA named-job evidence, not the whole CI conclusion'
Require ($build -cmatch '(?m)^          TARGET_SHA: \$\{\{ needs\.gate\.outputs\.sha \|\| inputs\.ref \|\| github\.sha \}\}\r?$') 'the build must prefer the tested SHA, then the manual rollback ref, then the current SHA'
Require ($build -match 'merge-base --is-ancestor \"\$TARGET_SHA\" origin/main') 'the build job must prove the commit is on main before building it'
Require ($build -notmatch '(?m)^\s+ref: ') 'the build job must not check out an event-supplied ref (CodeQL cache-poisoning)'
Require ($build -notmatch '(?m)^\s+(pages|id-token): write') 'the build job must hold no publishing token'
Require ($deploy -match '(?m)^\s+pages: write' -and $deploy -match '(?m)^\s+id-token: write') 'the deploy job must keep pages: write and id-token: write'
$at = $deploy.IndexOf('deploy-pages')
Require ($at -ge 0 -and $deploy.IndexOf('sha256', [Math]::Max($at, 0)) -gt $at) 'no sha256 check of the live files after deploy-pages'
Require ($deploy -match 'config\.js' -and $deploy -match 'sw\.js') 'the live check must cover config.js and sw.js'

$ci = Get-Content -Raw (Join-Path $PSScriptRoot '..' '.github' 'workflows' 'ci.yml')
$ciBlock = [regex]::Match($ci, '(?ms)^      - name: The Pages deploy waits for green main CI and checks the live site\r?\n.*?^        run: \|\r?\n(.*?)(?=^      - )')
Require $ciBlock.Success 'the CI Pages test step must be executable offline'
$ciStep = Join-Path ([IO.Path]::GetTempPath()) "pages-ci-$([guid]::NewGuid().ToString('N')).ps1"
$savedExit = $global:LASTEXITCODE
function Test-PagesCi([int[]]$exits) {
    $state = @{ Index = 0; Files = @() }
    function pwsh {
        if ($args.Count -ne 3 -or $args[0] -ne '-NoProfile' -or $args[1] -ne '-File' -or $state.Index -ge 1) { throw 'unexpected CI test command' }
        $state.Files += "$($args[2])"
        $global:LASTEXITCODE = $exits[$state.Index]; $state.Index++
    }
    $global:LASTEXITCODE = 0
    & $ciStep
    $code = $LASTEXITCODE
    Require (($state.Files -join ',') -ceq 'quality/test-pages-workflow.ps1') 'CI must execute the combined Pages suite'
    Require (($code -ne 0) -eq ($exits[0] -ne 0)) "CI must preserve the Pages suite failure ($($exits -join '/'))"
    Write-Host "CI Pages suite exits $($exits -join '/') => $code"
}
try {
    Set-Content -LiteralPath $ciStep -Value ($ciBlock.Groups[1].Value -replace '(?m)^          ', '')
    foreach ($code in @(0, 1)) { Test-PagesCi @($code) }
} finally {
    Remove-Item -LiteralPath $ciStep
    $global:LASTEXITCODE = $savedExit
}
if ($failures.Count) { $failures | ForEach-Object { Write-Host "FAIL: $_" }; exit 1 }
$candidate = Join-Path $PSScriptRoot 'pages-candidate.ps1'
$head = 'a' * 40
$live = 'b' * 40
function Run([int]$number, [string]$sha) {
    @{ run_number = $number; head_sha = $sha; event = 'push'; head_branch = 'main'; jobs = @(
        Get-Content -Raw (Join-Path $PSScriptRoot 'pages-jobs.json') | ConvertFrom-Json | ForEach-Object {
            @{ name = $_; head_sha = $sha; status = 'completed'; conclusion = 'success' }
        }) }
}
foreach ($fault in @('none', 'installer-red', 'failure', 'cancelled', 'skipped', 'missing', 'running', 'wrong-sha', 'docs-only', 'extra-shard')) {
    $run = Run 2 $head
    switch ($fault) {
        'installer-red' { $run.jobs += @{ name = 'product (windows-11-arm)'; conclusion = 'failure' }; $run.jobs += @{ name = 'app-installer'; conclusion = 'failure' } }
        'missing' { $run.jobs = $run.jobs | Where-Object name -ne 'pwa-ui (chromium 1/3)' }
        'extra-shard' { $run.jobs += @{ name = 'pwa-ui (webkit 4/4)'; head_sha = $head; status = 'completed'; conclusion = 'success' } }
        'running' { $run.jobs[1].status = 'in_progress' }
        'wrong-sha' { $run.jobs[1].head_sha = $live }
        'docs-only' { $run.jobs[-1].conclusion = 'skipped' }
        { $_ -in @('failure', 'cancelled', 'skipped') } { $run.jobs[1].conclusion = $fault }
    }
    $got = & $candidate -Runs @($run)
    $expected = if ($fault -in @('none', 'installer-red')) { $head } else { '' }
    if ($got.sha -ne $expected) { throw "candidate fixture failed: $fault" }
}
$oldLegs = Run 2 $head
$newLegs = Run 2 $head
$newLegs.jobs = @($newLegs.jobs | ForEach-Object {
    $_.name = $_.name -replace 'webkit ([123])/3', 'webkit $1/5'; $_
}) + @(4..5 | ForEach-Object { @{ name = "pwa-ui (webkit $_/5)"; head_sha = $head; status = 'completed'; conclusion = 'success' } })
$manifests = @(@($oldLegs.jobs.name), @($newLegs.jobs.name))
function FamilyCandidate($run) {
    function Get-Content { ConvertTo-Json -InputObject $manifests -Compress }
    & $candidate -Runs @($run)
}
foreach ($run in @($oldLegs, $newLegs)) {
    if ((FamilyCandidate $run).sha -ne $head) { throw 'an exact old or new Pages manifest was refused' }
    $missingLeg = $run.Clone()
    $missingLeg.jobs = @($run.jobs | Where-Object name -ne 'pwa-ui (chromium 1/3)')
    if ((FamilyCandidate $missingLeg).sha) { throw 'a missing leg passed an alternative Pages manifest' }
    $run.jobs = @($run.jobs) + @(@{ name = 'pwa-ui (webkit 6/6)'; head_sha = $head; status = 'completed'; conclusion = 'success' })
    if ((FamilyCandidate $run).sha) { throw 'an extra shard passed an alternative Pages manifest' }
}
$new = Run 2 $head; $old = Run 1 $live
if ((& $candidate -Runs @($old, $new)).sha -ne $head) { throw 'newest SHA did not win' }
if ((& $candidate -Runs @((Run 1 $head), (Run 2 $live))).sha -ne $live) { throw 'SHA lexical order replaced run order' }
$new.jobs[1].conclusion = 'cancelled'
if ((& $candidate -Runs @($new, $old)).sha -ne $live) { throw 'newest eligible SHA did not win' }
$new = Run 3 $live; $new.jobs[1].conclusion = 'skipped'
if ((& $candidate -Runs @($old, $new)).sha) { throw 'older evidence replaced the latest run for a SHA' }
# Retain the shared candidate and workflow fixtures after retiring the pure gate script.
$fastNames = @('plan', 'product (ubuntu-latest, 1/4)', 'product (ubuntu-latest, 2/4)', 'product (ubuntu-latest, 3/4)', 'product (ubuntu-latest, 4/4)')
$pwaNames = @(Get-Content -Raw (Join-Path $PSScriptRoot 'pages-jobs.json') | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_ -cnotin $fastNames })
function LaneJobs([string]$sha, [string[]]$names) { @($names | ForEach-Object { @{ name = $_; head_sha = $sha; status = 'completed'; conclusion = 'success' } }) }
function LaneRun([int]$number, [string]$sha, [string[]]$names) { @{ run_number = $number; head_sha = $sha; event = 'push'; head_branch = 'main'; jobs = (LaneJobs $sha $names) } }
$script:fullCalls = @()
function Candidate($runs, [hashtable]$fullBySha) {
    $calls = [System.Collections.Generic.List[string]]::new()
    $getFull = { param($sha) $calls.Add($sha); $fullBySha[$sha] }.GetNewClosure()
    $result = & $candidate -Runs @($runs) -GetFull $getFull
    $script:fullCalls = @($calls)
    $result
}
function FullRun([string]$sha, [string[]]$names, [string]$conclusion = 'success') { [pscustomobject]@{ Id = 77; Conclusion = $conclusion; jobs = (LaneJobs $sha $names) } }

foreach ($shard in $fastNames | Where-Object { $_ -like 'product*' }) {
    foreach ($fault in @('success', 'missing', 'failure', 'cancelled', 'skipped', 'in_progress')) {
        $run = LaneRun 2 $head ($fastNames + $pwaNames)
        if ($fault -eq 'missing') { $run.jobs = @($run.jobs | Where-Object name -ne $shard) }
        elseif ($fault -eq 'in_progress') { ($run.jobs | Where-Object name -eq $shard).status = $fault }
        else { ($run.jobs | Where-Object name -eq $shard).conclusion = $fault }
        if ([bool](& $candidate -Runs @($run)).sha -ne ($fault -eq 'success')) { throw "Linux product shard fixture failed: $shard $fault" }
    }
}
$historical = LaneRun 2 $head (@('plan', 'product (ubuntu-latest)') + $pwaNames)
if ((& $candidate -Runs @($historical)).sha -ne $head) { throw 'historical unsharded product evidence was refused' }
foreach ($extra in @('product (ubuntu-latest)', 'product (ubuntu-latest, 1/4)', 'product (ubuntu-latest, 5/5)')) {
    $run = LaneRun 2 $head ($fastNames + $pwaNames + $extra)
    if ((& $candidate -Runs @($run)).sha) { throw "mixed, duplicate or extra product evidence deployed: $extra" }
}
$moved = LaneRun 2 $head $fastNames
$got = Candidate @($moved) @{ $head = (FullRun $head $pwaNames) }
if ($got.sha -ne $head -or @($got.jobs).Count -ne $fastNames.Count + $pwaNames.Count -or ($script:fullCalls -join ',') -ne $head) { throw 'a FAST run with the PWA jobs in the same commit''s FULL run was refused' }
$got = Candidate @((LaneRun 2 $head ($fastNames + $pwaNames))) @{}
if ($got.sha -ne $head -or $script:fullCalls.Count) { throw 'a FAST run that holds every job needed a FULL lookup' }
$got = Candidate @($moved) @{ $head = $null }
if ($got.sha -or $got.reason -ne 'named-jobs-not-success' -or $script:fullCalls.Count -ne 1) { throw 'Pages deployed on a FAST run alone' }
$got = Candidate @($moved) @{}
if ($got.sha) { throw 'Pages deployed with no FULL run to read' }
$got = Candidate @((LaneRun 3 $live $fastNames), (LaneRun 2 $head $fastNames)) @{ $head = (FullRun $head $pwaNames) }
if ($got.sha -ne $head -or ($script:fullCalls -join ',') -ne "$live,$head") { throw 'the newest commit with a FULL run did not win over a newer one without' }
$got = Candidate @((LaneRun 2 $head ($fastNames + @($pwaNames | Where-Object { $_ -like 'pwa-ui*' })))) @{ $head = (FullRun $head @('pwa-e2e')) }
if ($got.sha -ne $head) { throw 'PWA jobs split between the lanes (pwa-ui in FAST, pwa-e2e in FULL, as when only one has moved) were refused' }
$got = Candidate @((LaneRun 2 $head ($fastNames + @('pwa-e2e')))) @{ $head = (FullRun $head @($pwaNames | Where-Object { $_ -like 'pwa-ui*' })) }
if ($got.sha -ne $head) { throw 'PWA jobs split between the lanes (pwa-e2e in FAST, pwa-ui in FULL) were refused' }
$redFast = LaneRun 2 $head $fastNames; $redFast.jobs[1].conclusion = 'failure'
$got = Candidate @($redFast) @{ $head = (FullRun $head $pwaNames) }
if ($got.sha -or $script:fullCalls.Count) { throw 'a red FAST job was read past, or cost a FULL lookup' }
$got = Candidate @($moved) @{ $head = (FullRun $head $pwaNames 'failure') }
if ($got.sha -ne $head) { throw 'a FULL run red elsewhere (spikes, Arm64) held the Pages deploy: only the named PWA jobs count' }
foreach ($fault in @('red-leg', 'cancelled-leg', 'missing-leg', 'extra-shard', 'running', 'wrong-sha', 'duplicate')) {
    $fullJobs = LaneJobs $head $pwaNames
    switch ($fault) {
        'red-leg' { $fullJobs[0].conclusion = 'failure' }
        'cancelled-leg' { $fullJobs[2].conclusion = 'cancelled' }
        'missing-leg' { $fullJobs = @($fullJobs | Where-Object { $_.name -ne 'pwa-ui (webkit 3/3)' }) }
        'extra-shard' { $fullJobs += @{ name = 'pwa-ui (webkit 4/4)'; head_sha = $head; status = 'completed'; conclusion = 'success' } }
        'running' { $fullJobs[1].status = 'in_progress'; $fullJobs[1].conclusion = $null }
        'wrong-sha' { $fullJobs[1].head_sha = $live }
        'duplicate' { $run = LaneRun 2 $head ($fastNames + @('pwa-e2e')) }
    }
    $fastRun = if ($fault -eq 'duplicate') { $run } else { $moved }
    $got = Candidate @($fastRun) @{ $head = [pscustomobject]@{ Id = 77; Conclusion = 'success'; jobs = $fullJobs } }
    if ($got.sha) { throw "Pages deployed on a FULL run with a $fault" }
}
$legacy = & $candidate -Runs @($moved)
if ($legacy.sha) { throw 'without a FULL lookup, a run lacking the PWA jobs deployed' }
$root = Split-Path -Parent $PSScriptRoot
$block = [regex]::Match($text, '(?ms)^  gate:\r?\n.*?^        run: \|\r?\n(.*?)(?=^  build:)')
if (-not $block.Success) { throw 'the actual Pages gate shell block was not found' }
function WorkflowGate(
    $runs, [string]$relation = 'identical', [string]$sha = $head, [switch]$Unreadable,
    [int]$TotalCount = 0, [switch]$AncestryError, [string]$Trigger = 'schedule',
    [switch]$NoCandidate, [string]$MainStatus = 'ahead', [switch]$MainError, [string]$AppAtRoot = 'true',
    [switch]$FullLane, [switch]$NoFullRun, [string]$FullEvent = 'workflow_run', [string]$FullBranch = 'main',
    [switch]$MalformedHistory, [switch]$RollbackToolError, [switch]$GateToolError, [string[]]$Files = @('pwa/index.html')
) {
    $dir = Join-Path ([IO.Path]::GetTempPath()) "pages-gate-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $dir | Out-Null
    $saved = @{}; foreach ($key in @('GITHUB_EVENT_NAME', 'GITHUB_REPOSITORY', 'GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY', 'GITHUB_RUN_ID', 'APP_AT_ROOT')) { $saved[$key] = [Environment]::GetEnvironmentVariable($key) }
    $ci = Run 2 $sha; $jobs = $ci.jobs; $ci.Remove('jobs'); $ci.id = 1; $siteVersion = $live; $fencePath = "compare/$head...$sha"
    if ($NoCandidate) { $jobs[1].conclusion = 'failure' }
    $fastJobs = $jobs; $fullReplies = @{}
    if ($FullLane -or $NoFullRun) {
        $fastJobs = @($jobs | Where-Object { $_.name -in $fastNames })
        $fullRuns = if ($NoFullRun) { @() } else { @(@{ id = 77; conclusion = 'success'; head_sha = $sha; event = $FullEvent; head_branch = $FullBranch }) }
        $fullReplies = @{ "actions/workflows/full.yml/runs?head_sha=$sha&per_page=20" = @{ workflow_runs = $fullRuns }
            'actions/runs/77/jobs?filter=latest&per_page=100' = @{ jobs = @($jobs | Where-Object { $_.name -notin $fastNames }) } }
    }
    $configUri = if ($AppAtRoot -eq 'true') { 'https://pages.invalid/config.js?gate=1' } else { 'https://pages.invalid/app/config.js?gate=1' }
    $historyPath = 'actions/workflows/pages.yml/runs?branch=main&event=workflow_dispatch&per_page=100'
    $replies = @{
        'actions/workflows/ci.yml/runs?branch=main&event=push&per_page=20' = @{ workflow_runs = @($ci) }
        'actions/runs/1/jobs?filter=latest&per_page=100' = @{ jobs = $fastJobs }
        $historyPath = @{ workflow_runs = @($runs); total_count = [Math]::Max($TotalCount, @($runs).Count) }
        $fencePath = @{ status = $relation }
        "compare/$sha...main" = @{ status = $MainStatus }
        "compare/$live...$sha" = @{ status = 'ahead'; files = @($Files | ForEach-Object { @{ filename = $_ } }) }
        'pages' = @{ html_url = 'https://pages.invalid/' }
    }
    if ($MalformedHistory) { $replies[$historyPath].total_count = '0' }
    foreach ($key in $fullReplies.Keys) { $replies[$key] = $fullReplies[$key] }
    $calls = [System.Collections.Generic.List[string]]::new()
    function gh {
        $path = "$($args[1])" -replace '^repos/example/repo/', ''
        $calls.Add($path)
        if ($args.Count -ne 2 -or $args[0] -ne 'api' -or -not $replies.ContainsKey($path)) { throw "unexpected API call: $args" }
        $global:LASTEXITCODE = 0
        if (($Unreadable -and $path -eq $historyPath) -or ($AncestryError -and $path -eq $fencePath) -or ($MainError -and $path -eq "compare/$sha...main")) { $global:LASTEXITCODE = 1; return }
        $replies[$path] | ConvertTo-Json -Depth 10 -Compress
    }
    function Invoke-RestMethod($Uri, $Headers) { if ($Uri -ne $configUri) { throw "unexpected site request: $Uri" }; 'APP_VERSION = "' + $siteVersion + '"' }
    $snapshotPath = Join-Path $dir 'rollback history.json'
    function New-TemporaryFile { New-Item -ItemType File -Path $snapshotPath }
    if ($RollbackToolError -or $GateToolError) {
        # Linux can resolve dotnet through both /usr/bin and /bin; exercise that on every host.
        $nativeDotnet = Get-Command dotnet -CommandType Application | Select-Object -First 1
        function Get-Command { @($nativeDotnet, $nativeDotnet) }
        function dotnet {
            if ($RollbackToolError -or $args[1] -eq 'pages-gate') { $global:LASTEXITCODE = 3 }
            else { & (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source @args; $global:LASTEXITCODE = $LASTEXITCODE }
        }
    }
    Push-Location $root
    try {
        $env:GITHUB_EVENT_NAME = $Trigger; $env:GITHUB_REPOSITORY = 'example/repo'; $env:GITHUB_RUN_ID = '1'; $env:APP_AT_ROOT = $AppAtRoot
        $env:GITHUB_OUTPUT = Join-Path $dir 'output'; $env:GITHUB_STEP_SUMMARY = Join-Path $dir 'summary'
        New-Item -ItemType File -Path @($env:GITHUB_OUTPUT, $env:GITHUB_STEP_SUMMARY) | Out-Null
        $step = Join-Path $dir 'gate.ps1'; Set-Content -LiteralPath $step -Value ($block.Groups[1].Value -replace '(?m)^          ', '')
        try { & $step } finally {
            if (Test-Path -LiteralPath $snapshotPath) { throw 'the rollback snapshot was not removed' }
            if ($GateToolError -and (Get-Content $env:GITHUB_OUTPUT)) { throw 'a refused native gate emitted success-shaped outputs' }
        }
        $output = @(Get-Content $env:GITHUB_OUTPUT); $decision = @($output | Where-Object { $_ -match '^deploy=(true|false)$' })
        if ($decision.Count -ne 1 -or @($calls | Where-Object { -not $replies.ContainsKey($_) }).Count) { throw 'the gate must emit exactly one decision using only mocked APIs' }
        $summary = @(Get-Content $env:GITHUB_STEP_SUMMARY)
        $fullIgnored = $NoFullRun -or $FullBranch -ne 'main'
        if ($Trigger -eq 'workflow_dispatch' -or $NoCandidate -or $fullIgnored) {
            $expectedCalls = if ($Trigger -eq 'workflow_dispatch') { 0 } elseif ($fullIgnored) { 3 } else { 2 }
            if ($output.Count -ne 1 -or $calls.Count -ne $expectedCalls -or $summary.Count) { throw 'manual dispatch and no-candidate exits must not emit a tested SHA or read deployment evidence' }
        } else {
            if ($output -notcontains "sha=$sha" -or @($calls | Where-Object { $_ -eq $historyPath }).Count -ne 1) { throw 'an automatic gate must emit its tested SHA after one bounded history read' }
            if ($summary.Count -ne ($jobs.Count + 1) -or $summary[0] -notlike "### Pages candidate $sha (*)" -or (Compare-Object @($jobs | ForEach-Object { "$($_.name): $($_.conclusion)" }) @($summary | Select-Object -Skip 1))) { throw 'the summary must identify the tested SHA and every named job conclusion' }
        }
        if ($decision[0] -eq 'deploy=true') { 'deploy' } else { 'skip' }
    } finally {
        Pop-Location
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
        Remove-Item -LiteralPath $dir -Recurse
    }
}
$manual = @{ head_sha = $head; display_title = 'Pages rollback'; status = 'completed'; conclusion = 'success'; event = 'workflow_dispatch'; head_branch = 'main'; created_at = '2026-11-11T18:00:00Z'; run_number = 90 }
foreach ($tick in 1..2) {
    if ((WorkflowGate $manual) -ne 'skip') { throw 'cron replayed bad B after rollback to good A, without new CI' }
}
foreach ($relation in @('behind', 'diverged', '')) {
    if ((WorkflowGate $manual $relation) -ne 'skip') { throw 'an unproven rollback fence was cleared' }
}
if ((WorkflowGate $manual 'ahead' ('c' * 40)) -ne 'deploy') { throw 'newer green C did not clear the B rollback fence' }
$resume = $manual.Clone(); $resume.display_title = 'Pages resume'; $resume.created_at = '2026-11-11T19:00:00Z'; $resume.run_number = 1
foreach ($outcome in @('failure', 'cancelled', $null)) {
    $resume.conclusion = $outcome
    if ((WorkflowGate @($manual, $resume)) -ne 'skip') { throw 'an unsuccessful resume cleared the rollback fence' }
}
$resume.conclusion = 'success'
if ((WorkflowGate @($manual, $resume)) -ne 'deploy') { throw 'explicit successful resume did not clear the rollback fence' }
$tie = $resume.Clone(); $tie.created_at = $manual.created_at
if ((WorkflowGate @($manual, $tie)) -ne 'skip') { throw 'equal-time rollback and resume must retain the fence' }
$resume.status = 'in_progress'
if ((WorkflowGate @($manual, $resume)) -ne 'skip') { throw 'pending resume cleared the rollback fence' }
$manual.status = 'queued'; $manual.conclusion = $null
if ((WorkflowGate $manual) -ne 'skip') { throw 'pending rollback did not hold the fence' }
if ((WorkflowGate @() -Unreadable) -ne 'skip') { throw 'unreadable history cleared the rollback fence' }
if ((WorkflowGate @() -MalformedHistory) -ne 'skip') { throw 'malformed history cleared the rollback fence' }
$refused = $false
try { WorkflowGate @() -RollbackToolError | Out-Null } catch { $refused = $_.Exception.Message -eq 'pages-rollback-evaluation-failed' }
if (-not $refused) { throw 'an unexpected native rollback exit did not fail the gate' }
$refused = $false
try { WorkflowGate @() -GateToolError | Out-Null } catch { $refused = $_.Exception.Message -eq 'pages-gate-evaluation-failed' }
if (-not $refused) { throw 'an unexpected native gate exit did not fail the gate' }
if ((WorkflowGate $manual -AncestryError) -ne 'skip') { throw 'failed ancestry lookup cleared the rollback fence' }
if ((WorkflowGate @($resume) -TotalCount 101) -ne 'skip') { throw 'truncated history cleared the rollback fence' }
if ((WorkflowGate @()) -ne 'deploy') { throw 'a history with no rollback in it held the deploy (no rollback was ever made, #4369)' }
if ((WorkflowGate @() -Files @('--notes.md', '--rollback-status', 'pwa/index.html')) -ne 'deploy') { throw 'an unrelated option-like root path blocked a Pages change' }
if ((WorkflowGate @() -Files @('--notes.md')) -ne 'skip') { throw 'an unrelated option-like root path caused a Pages deploy' }
foreach ($trigger in @('schedule', 'workflow_run')) {
    if ((WorkflowGate $manual -Trigger $trigger) -ne 'skip') { throw "$trigger bypassed the rollback fence" }
    if ((WorkflowGate @() -Trigger $trigger -NoCandidate) -ne 'skip') { throw "$trigger deployed without an eligible candidate" }
    foreach ($mainRelation in @('ahead', 'identical', 'behind', 'diverged', '')) {
        $got = WorkflowGate $manual 'ahead' ('c' * 40) -Trigger $trigger -MainStatus $mainRelation
        if (($got -eq 'deploy') -ne ($mainRelation -in @('ahead', 'identical'))) { throw "$trigger ignored main ancestry: $mainRelation" }
    }
    $refused = $false
    try { WorkflowGate $manual 'ahead' ('c' * 40) -Trigger $trigger -MainError | Out-Null } catch { $refused = $_.Exception.Message -eq 'pages-api-unavailable' }
    if (-not $refused) { throw "$trigger did not fail closed on main API error" }
    if ((WorkflowGate $manual 'ahead' ('c' * 40) -Trigger $trigger -AppAtRoot '') -ne 'deploy') { throw "$trigger did not read the /app live version" }
}
if ((WorkflowGate $manual 'ahead' ('c' * 40) -FullLane) -ne 'deploy') { throw 'a commit whose PWA jobs passed in its FULL run did not deploy' }
if ((WorkflowGate @() -NoFullRun) -ne 'skip') { throw 'Pages deployed on the FAST run alone' }
if ((WorkflowGate $manual 'ahead' ('c' * 40) -FullLane -FullEvent workflow_dispatch) -ne 'deploy') { throw 'a by-hand FULL run on main at the commit did not deploy' }
if ((WorkflowGate $manual 'ahead' ('c' * 40) -FullLane -FullEvent workflow_dispatch -FullBranch topic) -ne 'skip') { throw 'a by-hand FULL run on a BRANCH deployed a branch''s PWA' }
if ((WorkflowGate @() -Trigger workflow_dispatch -NoCandidate) -ne 'deploy') { throw 'manual dispatch must remain available without automatic CI evidence' }
Write-Host 'pages.yml waits for green main CI and verifies the live site: ok'
if ($failures.Count) { exit 1 }
