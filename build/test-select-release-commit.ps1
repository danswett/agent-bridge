# Checks build/select-release-commit.ps1 against fixtures: nothing is read from GitHub.
#
#   dotnet build tools/AgentBridge.Quality -c Release
#   pwsh build/test-select-release-commit.ps1
#
# What it guards: the release train publishes the newest main commit whose FAST lane passed (ci.yml's
# quality-gate and the x64 app build) AND whose FULL lane passed (full.yml: the x64 self-test, pack and
# installer; Arm64 may be red), that is a descendant of the latest release's commit, whose FULL run's
# packages for both architectures are unexpired and whose run number is above every published version;
# and publishes nothing when that commit is already out, or has no FULL run yet.
#Requires -Version 7
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'select-release-commit.ps1')

$failures = 0
function Check([string]$name, $actual, $expected) {
    if ($actual -ceq $expected) { Write-Host "PASS $name" } else { $script:failures++; Write-Host "FAIL ${name}: expected '$expected', got '$actual'" }
}
function Run([string]$sha, [int]$number, [string]$gate = 'success', [string]$x64 = 'success', [string]$arm = 'success', [string]$conclusion = 'success', [bool]$fresh = $true, [hashtable]$more = @{}, [string]$relied = '', [bool]$noFull = $false, [string]$fullConclusion = 'success', [bool]$fullFresh = $true, [hashtable]$fullMore = @{}, [int]$fullNumber = 1) {
    $fullJobs = @{ 'full-gate' = 'success'; 'app-selftest (win-x64)' = 'success'; 'app-pack (win-x64)' = 'success'; 'app-installer (win-x64)' = 'success'; 'app-pack (win-arm64)' = 'success'; 'app-installer (win-arm64)' = 'success'; 'app-selftest (win-arm64)' = 'success'; 'pwa-ui (webkit 1/3)' = 'success'; 'spikes' = 'success' }
    foreach ($key in $fullMore.Keys) { if ($null -eq $fullMore[$key]) { $fullJobs.Remove($key) } else { $fullJobs[$key] = $fullMore[$key] } }
    $full = if ($noFull) { $null } else { [pscustomobject]@{ Number = $fullNumber; Conclusion = $fullConclusion; AllJobs = $fullJobs; ArtifactsUnexpired = ($fullFresh -and $fresh) } }
    $all = @{ 'quality-gate' = $gate; 'app (win-x64)' = $x64; 'app (win-arm64)' = $arm }
    foreach ($key in $more.Keys) { $all[$key] = $more[$key] }
    [pscustomobject]@{ Sha = $sha; Number = $number; Conclusion = $conclusion
        Jobs = @{ 'quality-gate' = $gate; 'app-x64' = $x64; 'app-arm64' = $arm }; ArtifactsUnexpired = $fresh; AllJobs = $all
        ReliedParent = $(if ($relied) { $relied } else { $null }); Full = $full }
}
$out = [pscustomobject]@{ Tag = 'v0.1.100'; Commit = 'sha100' }
$follows = { param($sha, $base) $sha -cne 'stray' }
function Pick($runs, $latest = $out) { $r = Select-ReleaseCommit -Runs $runs -Latest $latest -IsDescendant $follows; if ($r) { $r.Sha } else { $null } }

Check 'newest passing commit wins' (Pick @((Run 'sha103' 103), (Run 'sha102' 102))) 'sha103'
Check 'a red newest run is skipped for the next passing one' (Pick @((Run 'sha103' 103 -gate failure), (Run 'sha102' 102))) 'sha102'
Check 'an arm64 app job failure does not stop the pick when quality-gate and x64 passed' (Pick @((Run 'sha103' 103 -arm failure), (Run 'sha102' 102))) 'sha103'
Check 'a run with no arm64 job result at all is still picked' (Pick @(([pscustomobject]@{ Sha = 'sha103'; Number = 103; Conclusion = 'success'; Jobs = @{ 'quality-gate' = 'success'; 'app-x64' = 'success' }; ArtifactsUnexpired = $true; AllJobs = @{}; Full = [pscustomobject]@{ Conclusion = 'success'; AllJobs = @{ 'full-gate' = 'success'; 'app-selftest (win-x64)' = 'success'; 'app-pack (win-x64)' = 'success'; 'app-installer (win-x64)' = 'success'; 'app-pack (win-arm64)' = 'success'; 'app-installer (win-arm64)' = 'success' }; ArtifactsUnexpired = $true } }))) 'sha103'
# The FULL lane (full.yml, never a merge gate) gates the release: the newest commit whose FAST lane passed AND whose FULL
# run passed, its required jobs (the x64 self-test, pack and installer) green. Arm64 stays waived.
Check 'a commit with no FULL run yet is not picked, the next one with a FULL run is' (Pick @((Run 'sha103' 103 -noFull $true), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run whose x64 self-test failed is not picked' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-x64)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run whose x64 installer failed is not picked' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-x64)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a required FULL job that did not run at all is not a pass' (Pick @((Run 'sha103' 103 -fullMore @{ 'app-pack (win-x64)' = $null }), (Run 'sha102' 102))) 'sha102'
Check 'a required FULL job that was skipped is not a pass' (Pick @((Run 'sha103' 103 -fullMore @{ 'app-selftest (win-x64)' = 'skipped' }), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run red only for Arm64 is publishable' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-arm64)' = 'failure'; 'product (windows-11-arm)' = 'failure' }), (Run 'sha102' 102))) 'sha103'
Check 'a FULL run red in WebKit is not picked (FULL gates the release, not only its Windows jobs)' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'pwa-ui (webkit 1/3)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run red in a spikes job is not picked' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'spikes' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run still running is not picked' (Pick @((Run 'sha103' 103 -fullConclusion ''), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run that timed out is not picked' (Pick @((Run 'sha103' 103 -fullConclusion timed_out), (Run 'sha102' 102))) 'sha102'
Check 'FULL packages that expired skip to the next commit, whatever FAST built' (Pick @((Run 'sha103' 103 -fullFresh $false), (Run 'sha102' 102))) 'sha102'
Check 'a green FAST lane is no pass without FULL' (Pick @((Run 'sha103' 103 -noFull $true))) $null
Check 'a FULL run with a FAST red lane is still no pass' (Pick @((Run 'sha103' 103 -gate failure), (Run 'sha102' 102))) 'sha102'
Check 'nothing picked says there is no FULL run' ((Select-ReleaseCommit -Runs @((Run 'sha103' 103 -noFull $true)) -Latest $out -IsDescendant $follows -Explain) -match 'sha103.*no FULL run') $true
Check 'nothing picked names the FULL job that failed' ((Select-ReleaseCommit -Runs @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-x64)' = 'failure' })) -Latest $out -IsDescendant $follows -Explain) -match 'sha103.*app-selftest \(win-x64\)') $true
Check 'a run with no Full property at all (an older record) is not a pass' (Pick @(([pscustomobject]@{ Sha = 'sha103'; Number = 103; Conclusion = 'success'; Jobs = @{ 'quality-gate' = 'success'; 'app-x64' = 'success'; 'app-arm64' = 'success' }; ArtifactsUnexpired = $true; AllJobs = @{ 'quality-gate' = 'success' } }), (Run 'sha102' 102))) 'sha102'
# Quality's conditions (4217): the Arm64 package is required, not optional; FULL's own run number is never the version; the FULL run is found by
# head_sha, never by branch; and a FULL run with a skipped lane (WebKit) is not selectable, which the aggregate full-gate shows.
Check 'an Arm64 pack that failed is not publishable: only the Arm64 self-test is waived' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-pack (win-arm64)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'an Arm64 pack that did not run is not publishable' (Pick @((Run 'sha103' 103 -fullMore @{ 'app-pack (win-arm64)' = $null }), (Run 'sha102' 102))) 'sha102'
Check 'an Arm64 installer that did not run at all is still publishable (waived)' (Pick @((Run 'sha103' 103 -fullMore @{ 'app-installer (win-arm64)' = $null }), (Run 'sha102' 102))) 'sha103'
Check 'the x64 installer is not waived: failed, it is not publishable' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-x64)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
# x64 stays strict (Quality's condition on 4220): its self-test, pack, installer and SBOM are each required, and an absent or skipped x64 job is no pass.
foreach ($job in 'app-selftest (win-x64)', 'app-pack (win-x64)', 'app-installer (win-x64)') {
    Check "an absent $job is not a pass" (Pick @((Run 'sha103' 103 -fullMore @{ $job = $null }), (Run 'sha102' 102))) 'sha102'
    Check "a skipped $job is not a pass" (Pick @((Run 'sha103' 103 -fullMore @{ $job = 'skipped' }), (Run 'sha102' 102))) 'sha102'
    Check "a cancelled $job is not a pass" (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ $job = 'cancelled' }), (Run 'sha102' 102))) 'sha102'
}
# What is waived is RECORDED, never silent: the train's publish summary carries this notice (and full-red's alert names a red Arm64 job too, while publish continues).
function Waived($run) { Format-WaivedNotice $run }
Check 'a red Arm64 installer is waived and the notice names it' ((Waived (Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-arm64)' = 'failure' })) -match 'app-installer \(win-arm64\): failure') $true
Check 'a red Arm64 self-test is waived and the notice names it' ((Waived (Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-arm64)' = 'failure' })) -match 'app-selftest \(win-arm64\): failure') $true
Check 'an Arm64 installer that did not run is in the notice too' ((Waived (Run 'sha103' 103 -fullMore @{ 'app-installer (win-arm64)' = $null })) -match 'app-installer \(win-arm64\): not run') $true
Check 'an Arm64 installer that was skipped is in the notice too' ((Waived (Run 'sha103' 103 -fullMore @{ 'app-installer (win-arm64)' = 'skipped' })) -match 'app-installer \(win-arm64\): skipped') $true
Check 'the notice says publish continued' ((Waived (Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-arm64)' = 'failure' })) -match 'waived') $true
Check 'all green Arm64 checks have no notice' ((Waived (Run 'sha103' 103)) -eq $null) $true
Check 'a red x64 installer is not in the notice: it is not waived' ((Waived (Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-x64)' = 'failure' })) -match 'win-x64') $false
Check 'the selection says what was waived' ((Select-ReleaseCommit -Runs @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-arm64)' = 'failure' })) -Latest $out -IsDescendant $follows -Explain) -match 'selected sha103.*waived.*app-installer \(win-arm64\)') $true
# The Arm64 jobs that RUN the app are waived whatever they are called (owner: only the Arm64 PACK is required): the Arm64 app job, and a sharded self-test.
Check 'a red app (win-arm64) job in a FULL run is NOT waived: it holds the Arm64 pack (the owner waives what runs the app and its tests, not the pack)' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app (win-arm64)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a red sharded Arm64 self-test is waived' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-arm64) 2/3' = 'failure'; 'app-selftest (win-arm64) 3/3' = 'cancelled' }), (Run 'sha102' 102))) 'sha103'
Check 'a red sharded x64 self-test is not waived' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-x64) 2/3' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'the notice names a sharded Arm64 self-test that was red' ((Format-WaivedNotice (Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-selftest (win-arm64) 2/3' = 'failure' })) -match 'app-selftest \(win-arm64\) 2/3: failure') $true
# The x64 package is what the version is read from: without it the packages are incomplete (red), whatever else is there.
Check 'FULL packages: no x64 package is incomplete' ((Get-FullPackages (@('agent-bridge-windows-arm64-0.1.103', 'sbom-win-x64-0.1.103', 'sbom-win-arm64-0.1.103')) 103).Complete) $false
# The wiring of Get-ReleaseRuns, with a mock gh: a FULL run counts only if it is for this commit (its title, or a push's head_sha), a push or workflow_run run on main, with its
# packages and SBOMs (paginated) complete. A dispatch for another commit made at this head has this head_sha and fails closed (the go-live proof covers it).
$script:mockFullRows = @()
$script:mockArtifacts = @()
function Invoke-ReleaseGh {
    $call = $args -join ' '
    if ($call -match 'workflows/ci\.yml/runs') { return "100`tsha103`t103`tsuccess" }
    if ($call -match 'actions/runs/100/jobs') { return @("quality-gate`tsuccess`t1", "app (win-x64)`tsuccess`t2", "plan`tsuccess`t3") }
    if ($call -match 'workflows/full\.yml/runs') { return $script:mockFullRows }
    if ($call -match 'actions/runs/200/jobs') { return @("full-gate`tsuccess", "app-selftest (win-x64)`tsuccess", "app-pack (win-x64)`tsuccess", "app-installer (win-x64)`tsuccess", "app-pack (win-arm64)`tsuccess") }
    if ($call -match 'actions/runs/200/artifacts') { if ($call -notmatch '--paginate') { throw 'the artifacts call is not paginated' }; return $script:mockArtifacts }
    $null
}
$good = @('agent-bridge-windows-0.1.103', 'agent-bridge-windows-arm64-0.1.103', 'sbom-win-x64-0.1.103', 'sbom-win-arm64-0.1.103', 'agent-bridge-windows-installer-input-0.1.103', 'agent-bridge-windows-arm64-installer-input-0.1.103')
function Gather($rows, $artifacts) { $script:mockFullRows = $rows; $script:mockArtifacts = $artifacts; @(Get-ReleaseRuns 'o/r' 1)[0] }
$rowPush = "200`tsuccess`tsha103`tpush`tmain"
Check 'wiring: a FULL run for this commit with complete packages and SBOMs is complete' (Gather @($rowPush) $good).Full.ArtifactsUnexpired $true
Check 'wiring: the version is 0.1.<the FAST number>' (Gather @($rowPush) $good).Version '0.1.103'
Check 'wiring: a missing Arm64 SBOM makes it incomplete' (Gather @($rowPush) ($good | Where-Object { $_ -ne 'sbom-win-arm64-0.1.103' })).Full.ArtifactsUnexpired $false
Check 'wiring: a missing installer input makes it incomplete' (Gather @($rowPush) ($good | Where-Object { $_ -ne 'agent-bridge-windows-arm64-installer-input-0.1.103' })).Full.ArtifactsUnexpired $false
Check 'wiring: a missing x64 package makes it incomplete' (Gather @($rowPush) ($good | Where-Object { $_ -ne 'agent-bridge-windows-0.1.103' })).Full.ArtifactsUnexpired $false
Check 'wiring: more than a page of unrelated artifacts does not hide the packages' (Gather @($rowPush) (@(1..150 | ForEach-Object { "logs-$_" }) + $good)).Full.ArtifactsUnexpired $true
Check 'wiring: a FULL run whose head_sha is another commit is not this commit''s' ((Gather @("200`tsuccess`tshaOther`tpush`tmain") $good).Full -eq $null) $true
Check 'wiring: a by-hand (workflow_dispatch) run on main at the commit is accepted' ((Gather @("200`tsuccess`tsha103`tworkflow_dispatch`tmain") $good).Full -ne $null) $true
Check 'wiring: a by-hand run on a BRANCH at the commit is not accepted' ((Gather @("200`tsuccess`tsha103`tworkflow_dispatch`tfeature") $good).Full -eq $null) $true
Check 'wiring: a scheduled run is not accepted' ((Gather @("200`tsuccess`tsha103`tschedule`tmain") $good).Full -eq $null) $true
Check 'wiring: a run on another branch is not accepted' ((Gather @("200`tsuccess`tsha103`tpush`tfeature") $good).Full -eq $null) $true
Check 'wiring: a workflow_run run on main is accepted for the commit its title names' ((Gather @("200`tsuccess`tshaTip`tworkflow_run`tmain`t`tFull sha103") $good).Full -ne $null) $true
Check 'wiring: an untitled workflow_run run names no commit' ((Gather @("200`tsuccess`tsha103`tworkflow_run`tmain") $good).Full -eq $null) $true
Check 'wiring: the first valid row is used when a newer one is not' ((Gather @("201`tfailure`tsha103`tworkflow_dispatch`tfeature", $rowPush) $good).Full.Id) '200'
Check 'wiring: no FULL run at all is no Full' ((Gather @() $good).Full -eq $null) $true
Check 'an Arm64 pack that was skipped is not publishable' (Pick @((Run 'sha103' 103 -fullMore @{ 'app-pack (win-arm64)' = 'skipped' }), (Run 'sha102' 102))) 'sha102'
Check 'an Arm64 installer that failed is still publishable: it installs and starts the app, the Arm64 self-test the owner waived (#4159)' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'app-installer (win-arm64)' = 'failure' }), (Run 'sha102' 102))) 'sha103'
Check 'a FULL run with no aggregate full-gate result is not selectable' (Pick @((Run 'sha103' 103 -fullMore @{ 'full-gate' = $null }), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run whose full-gate failed (a WebKit job skipped) is not selectable' (Pick @((Run 'sha103' 103 -fullConclusion failure -fullMore @{ 'full-gate' = 'failure'; 'pwa-ui (webkit 1/3)' = 'skipped' }), (Run 'sha102' 102))) 'sha102'
Check 'a FULL run whose full-gate was skipped is not selectable' (Pick @((Run 'sha103' 103 -fullMore @{ 'full-gate' = 'skipped' }), (Run 'sha102' 102))) 'sha102'
Check 'the version floor is the FAST run number, not the FULL run''s own' (Pick @((Run 'sha099b' 99 -fullNumber 5000), (Run 'sha102' 102))) 'sha102'
Check 'the FULL run''s own small number does not lower it' (Pick @((Run 'sha103' 103 -fullNumber 1))) 'sha103'
function Names([string]$v, [string[]]$except = @()) { @("agent-bridge-windows-0.1.$v", "agent-bridge-windows-arm64-0.1.$v", "sbom-win-x64-0.1.$v", "sbom-win-arm64-0.1.$v", "agent-bridge-windows-installer-input-0.1.$v", "agent-bridge-windows-arm64-installer-input-0.1.$v") | Where-Object { $_ -cnotin $except } }
Check 'FULL packages complete: both packages and both SBOMs under the FAST run number' (Get-FullPackages (Names 103) 103).Complete $true
Check 'FULL packages: the version is 0.1.<the FAST run number>' (Get-FullPackages (Names 103) 103).Version '0.1.103'
Check 'FULL packages: no Arm64 SBOM is incomplete' (Get-FullPackages (Names 103 @('sbom-win-arm64-0.1.103')) 103).Complete $false
Check 'FULL packages: no Arm64 package is incomplete' (Get-FullPackages (Names 103 @('agent-bridge-windows-arm64-0.1.103')) 103).Complete $false
Check 'FULL packages: no x64 SBOM is incomplete' (Get-FullPackages (Names 103 @('sbom-win-x64-0.1.103')) 103).Complete $false
Check 'FULL packages: packages under FULL''s own run number are not the FAST run''s' (Get-FullPackages (Names 7) 103).Complete $false
Check 'FULL packages: no x64 installer input is incomplete (the train''s verify downloads it)' (Get-FullPackages (Names 103 @('agent-bridge-windows-installer-input-0.1.103')) 103).Complete $false
Check 'FULL packages: no Arm64 installer input is incomplete' (Get-FullPackages (Names 103 @('agent-bridge-windows-arm64-installer-input-0.1.103')) 103).Complete $false
Check 'FULL packages: the missing installer input is named' ((Get-FullPackages (Names 103 @('agent-bridge-windows-installer-input-0.1.103')) 103).Missing -join ',') 'agent-bridge-windows-installer-input-0.1.103'
Check 'FULL packages: none at all is incomplete and names what is missing' ((Get-FullPackages @() 103).Missing.Count -gt 0) $true
Check 'a run with an Arm64 SBOM missing (packages incomplete) is not publishable' (Pick @((Run 'sha103' 103 -fullFresh $false), (Run 'sha102' 102))) 'sha102'
Check 'a failed x64 app job is not a pass' (Pick @((Run 'sha103' 103 -x64 failure), (Run 'sha102' 102))) 'sha102'
Check 'a cancelled run counts when quality-gate and both apps succeeded' (Pick @((Run 'sha103' 103 -conclusion cancelled))) 'sha103'
Check 'an arm64-only failed run (conclusion failure, gate and x64 green) is publishable' (Pick @((Run 'sha103' 103 -arm failure -conclusion failure), (Run 'sha102' 102))) 'sha103'
Check 'a failed run with quality-gate red is not publishable' (Pick @((Run 'sha103' 103 -gate failure -conclusion failure), (Run 'sha102' 102))) 'sha102'
Check 'a run whose only failed jobs are Arm64 jobs is publishable' (Pick @((Run 'sha103' 103 -conclusion failure -more @{ 'app (win-arm64)' = 'failure'; 'product (windows-11-arm)' = 'failure' }), (Run 'sha102' 102))) 'sha103'
Check 'a failed non-Arm64 job (relay-image-sarif) beside green gate and x64 is not publishable' (Pick @((Run 'sha103' 103 -conclusion failure -more @{ 'app (win-arm64)' = 'failure'; 'relay-image-sarif' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a failed publish job is not publishable' (Pick @((Run 'sha103' 103 -conclusion failure -more @{ 'publish' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a cancelled run with a failed relay-image-sarif is not publishable' (Pick @((Run 'sha103' 103 -conclusion cancelled -more @{ 'relay-image-sarif' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a run whose job results are unknown is not publishable' (Pick @(([pscustomobject]@{ Sha = 'sha103'; Number = 103; Conclusion = 'success'; Jobs = @{ 'quality-gate' = 'success'; 'app-x64' = 'success' }; ArtifactsUnexpired = $true }), (Run 'sha102' 102))) 'sha102'
Check 'a failed run with a cancelled non-Arm64 delivery job is not publishable' (Pick @((Run 'sha103' 103 -conclusion failure -more @{ 'sign' = 'cancelled' }), (Run 'sha102' 102))) 'sha102'
Check 'a superseded (cancelled) run with a cancelled delivery job still counts' (Pick @((Run 'sha103' 103 -conclusion cancelled -more @{ 'sign' = 'cancelled' }))) 'sha103'
Check 'a failed non-Arm64 delivery job (attest) is not publishable' (Pick @((Run 'sha103' 103 -conclusion failure -more @{ 'attest' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'a timed-out run is not eligible' (Pick @((Run 'sha103' 103 -conclusion timed_out))) $null
Check 'an unfinished run is not eligible' (Pick @((Run 'sha103' 103 -conclusion ''))) $null
Check 'a cancelled run with an app job cancelled does not count' (Pick @((Run 'sha103' 103 -x64 cancelled -conclusion cancelled))) $null
Check 'expired artifacts skip to the next commit' (Pick @((Run 'sha103' 103 -fresh $false), (Run 'sha102' 102))) 'sha102'
Check 'a commit already released publishes nothing' (Pick @((Run 'sha100' 100), (Run 'sha099' 99))) $null
Check 'nothing newer than the latest release publishes nothing' (Pick @((Run 'sha100' 100))) $null
Check 'a commit that does not follow the latest release is skipped' (Pick @((Run 'stray' 104), (Run 'sha102' 102))) 'sha102'
Check 'a run number not above every published version is skipped' (Pick @((Run 'sha099b' 99), (Run 'sha102' 102))) 'sha102'
Check 'no release yet takes the newest passing run' (Pick @((Run 'sha001' 1)) $null) 'sha001'
Check 'nothing selected says why' ((Select-ReleaseCommit -Runs @((Run 'sha103' 103 -gate failure)) -Latest $out -IsDescendant $follows -Explain) -match 'sha103.*quality-gate') $true

# A run that relied on an in-flight parent to test only its own change (item A, #2454) is publishable only if that parent, and what it
# relied on, passed the same checks: the commit it names holds the parent's change, which that run never tested.
Check 'a run that relied on a passing parent is picked' (Pick @((Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102))) 'sha103'
Check 'a run that relied on a parent that failed is skipped for an older run that relied on nothing' (Pick @((Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -gate failure), (Run 'sha101' 101))) 'sha101'
Check 'a failure further back the chain skips the run' (Pick @((Run 'sha104' 104 -relied 'sha103'), (Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -gate failure), (Run 'sha101' 101))) 'sha101'
Check 'a run that relied on a cancelled parent is skipped: the parent never tested its change (the parent itself still counts as a superseded run)' (Pick @((Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -conclusion cancelled), (Run 'sha101' 101))) 'sha102'
Check 'a run that relied on a parent still running is skipped' (Pick @((Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -conclusion ''), (Run 'sha101' 101))) 'sha101'
Check 'a run whose relied-on parent is not among the runs is skipped' (Pick @((Run 'sha103' 103 -relied 'shaGone'), (Run 'sha102' 102))) 'sha102'
Check 'a parent that passes, beside a green chain, is picked' (Pick @((Run 'sha104' 104 -relied 'sha103'), (Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102))) 'sha104'
Check 'a later run that relies on nothing covers the failed one and is picked' (Pick @((Run 'sha104' 104), (Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -gate failure))) 'sha104'
Check 'a reliance loop is not a pass' (Pick @((Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -relied 'sha103'))) $null
Check 'a skipped relied-on run says why' ((Select-ReleaseCommit -Runs @((Run 'sha103' 103 -relied 'sha102'), (Run 'sha102' 102 -gate failure)) -Latest $out -IsDescendant $follows -Explain) -match 'sha103.*relied on sha102') $true
Check 'the plan-base record of a run that relied on nothing reads as none' ((ConvertFrom-PlanBase ('base=' + ('a' * 40) + ' relied-parent=none')) -eq $null) $true
Check 'the plan-base record names the relied-on parent' (ConvertFrom-PlanBase ('base=' + ('a' * 40) + ' relied-parent=' + ('b' * 40))) ('b' * 40)
function Reads([string]$m) { try { ConvertFrom-PlanBase $m | Out-Null; 'read' } catch { 'refused' } }
Check 'a plan-base record not in the shape is an error, not a guess' (Reads 'base=x relied-parent=y') 'refused'
Check 'no plan-base record at all relied on nothing' ((ConvertFrom-PlanBase $null) -eq $null) $true

function Signed([string]$v) { try { Assert-TrainMayPublish $v; "published" } catch { "refused" } }
function Stops { try { Select-ReleaseCommit -Runs @((Run "sha103" 103)) -Latest $out -IsDescendant { throw "gh failed" } | Out-Null; "went on" } catch { "stopped" } }
Check "a throwing descendant check stops the selection" (Stops) "stopped"
Check "signing on refuses" (Signed "true") "refused"
Check "a run missing a job key is not a pass" (Pick @(([pscustomobject]@{ Sha = "sha103"; Number = 103; Conclusion = "success"; Jobs = @{ "quality-gate" = "success"; "app-arm64" = "success" }; ArtifactsUnexpired = $true }), (Run "sha102" 102))) "sha102"
Check "a truthy non-boolean descendant answer is not a yes" ((Select-ReleaseCommit -Runs @((Run "sha103" 103)) -Latest $out -IsDescendant { "ahead" })) $null
Check "a null descendant answer is not a yes" ((Select-ReleaseCommit -Runs @((Run "sha103" 103)) -Latest $out -IsDescendant { $null })) $null
Check "signing unset may publish" (Signed "") "published"
foreach ($v in "True", "TRUE", " true", "true ", "yes", "1") { Check "signing $v refuses" (Signed $v) "refused" }
foreach ($v in "false", "False", " FALSE ", $null) { Check "signing $v may publish" (Signed $v) "published" }

# What the train's pick job hands its other jobs (S2, #4104): the commit, the version (0.1.<the FAST run's number>), the FAST run's id and number, the FULL run's
# id (where the packages, SBOMs and installer inputs are: the FAST run builds none of them, so a download from its id finds nothing) and the waived-Arm64 notice
# for the publish summary. One line each. The train appends them to GITHUB_OUTPUT as written and uses them to pick the commit it publishes, so a value that is not
# plainly what it should be (a newline, "::", a stray space) is refused, never handed on.
$sha40 = 'a' * 40
function PickRun([hashtable]$over = @{}) {
    $run = [ordered]@{ Id = 4101; Sha = $sha40; Number = 103; Version = '0.1.103'; Full = [pscustomobject]@{ Id = 4202; Conclusion = 'success'; AllJobs = @{ 'full-gate' = 'success'; 'app-installer (win-arm64)' = 'failure'; 'app-selftest (win-arm64)' = 'success' }; ArtifactsUnexpired = $true } }
    foreach ($key in $over.Keys) { $run[$key] = $over[$key] }
    [pscustomobject]$run
}
function Refused($run) { try { Get-PickOutputs $run | Out-Null; $false } catch { $true } }
function RefusedAll([string]$field, [object[]]$values) { @($values | Where-Object { Refused (PickRun @{ $field = $_ }) }).Count -eq $values.Count }
$lines = @(Get-PickOutputs (PickRun))
Check 'pick outputs: the commit, the version and the FAST run' ($lines[0..3] -join '|') "sha=$sha40|version=0.1.103|run=4101|number=103"
Check 'pick outputs: the FULL run id, where the packages are' $lines[4] 'full-run=4202'
Check 'pick outputs: the waived Arm64 result is named for the summary' ($lines[5] -match '^waived=Arm64 checks waived for this release, which was published: .*app-installer \(win-arm64\): failure') $true
Check 'pick outputs: every line is plain printable text, with no control character and no ::' (@($lines | Where-Object { $_ -cmatch '[^ -~]' -or $_.Contains('::') }).Count) 0
Check 'pick outputs: a sharded Arm64 self-test and an installer that did not run are named, and pass' (@(Get-PickOutputs (PickRun @{ Full = [pscustomobject]@{ Id = 9; AllJobs = @{ 'full-gate' = 'success'; 'app-selftest (win-arm64) 2/3' = 'failure' } } }))[5] -match 'app-installer \(win-arm64\): not run' -and @(Get-PickOutputs (PickRun @{ Full = [pscustomobject]@{ Id = 9; AllJobs = @{ 'full-gate' = 'success'; 'app-selftest (win-arm64) 2/3' = 'failure' } } }))[5] -match 'app-selftest \(win-arm64\) 2/3: failure') $true
$clean = PickRun @{ Full = [pscustomobject]@{ Id = 9; AllJobs = @{ 'full-gate' = 'success'; 'app-installer (win-arm64)' = 'success'; 'app-selftest (win-arm64)' = 'success' } } }
Check 'pick outputs: nothing waived is an empty notice' (@(Get-PickOutputs $clean)[5]) 'waived='
Check 'pick outputs: a pick with no FULL run id is an error, never a guess' (Refused (PickRun @{ Full = $null })) $true
# One rule at a time, each with the values that would otherwise be accepted.
Check 'rule: the sha is exactly 40 lowercase hex characters' (RefusedAll 'Sha' @('sha103', ('a' * 39), ('a' * 41), ('A' * 40), ($sha40 + "`n"), ($sha40.Substring(0, 39) + "`nsha=evil"), ($sha40 + ' '), '')) $true
Check 'rule: the version is digits.digits.digits' (RefusedAll 'Version' @('', '0.1', '0.1.x', 'v0.1.103', ' ', '0.1.103 ', "0.1.103`n", "0.1.103`nsha=evil", '0.1.103.4')) $true
Check 'rule: the FAST run id is digits only' (RefusedAll 'Id' @('', ' ', 'abc', '-1', '41.01', "4101`nsha=evil", "4101`n", ([string][char]0x0664 + [char]0x0661))) $true
Check 'rule: the FAST run number is digits only' (RefusedAll 'Number' @('', ' ', 'abc', '-1', "103`nsha=evil", "103`n", '10 3')) $true
Check 'rule: the FULL run id is digits only' (@(@('', ' ', 'abc', '-1', "4202`nsha=evil", "4202`n", ([string][char]0x0664 + [char]0x0661)) | Where-Object { Refused (PickRun @{ Full = [pscustomobject]@{ Id = $_; AllJobs = @{} } }) }).Count) 7
Check 'rule: a waived result is one of GitHub''s words, never a line or a ::' (@(@("failure`nsha=evil", 'x::y', 'FAILURE', ' ', 'oops') | Where-Object { Refused (PickRun @{ Full = [pscustomobject]@{ Id = 9; AllJobs = @{ 'app-installer (win-arm64)' = $_ } } }) }).Count) 5
Check 'rule: a waived name is the closed list EXACTLY, so a prefix, a suffix or a newline is not waived and never reaches the notice' (@(@("app-selftest (win-arm64)x", "app-selftest (win-arm64)`nsha=evil", "app-selftest (win-arm64)`n", 'app-selftest (win-arm64) 2/', 'app-selftest (win-arm64) a/3', 'xapp-installer (win-arm64)') | Where-Object { Test-ArmWaived $_ }).Count) 0
Check 'rule: such a name stays a red job (not waived), and the notice never carries it' ((@(Get-PickOutputs (PickRun @{ Full = [pscustomobject]@{ Id = 9; AllJobs = @{ "app-selftest (win-arm64)`nsha=evil" = 'failure' } } }))[5]) -notmatch 'evil') $true
Check 'rule: the real waived names are waived (the self-test with or without a shard, the installer, the Arm64 tests)' @(@('app-selftest (win-arm64)', 'app-selftest (win-arm64) 2/3', 'app-installer (win-arm64)', 'product (windows-11-arm)') | Where-Object { -not (Test-ArmWaived $_) }).Count 0
# The owner's Arm64 conditions: the Arm64 PACK is required; what runs the app (its self-test, its installer) and its tests are waived. The pre-split app job (pack and self-test in one) is not.
Check 'owner conditions: the pre-split Arm64 app job is not waived (it holds the pack)' (Test-ArmWaived 'app (win-arm64)') $false
Check 'owner conditions: a red pre-split Arm64 app job in a FULL run blocks the pick' (Pick @((Run 'sha103' 103 -fullMore @{ 'app (win-arm64)' = 'failure' }), (Run 'sha102' 102))) 'sha102'
Check 'owner conditions: the Arm64 pack is never waived' (Test-ArmWaived 'app-pack (win-arm64)') $false
if ($failures) { Write-Host "$failures failed"; exit 1 }
Write-Host 'all passed'
