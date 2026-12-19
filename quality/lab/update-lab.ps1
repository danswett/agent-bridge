# The update lab, stage 1 (#8399, part of #8397): on a hosted Windows runner, the newest published
# release is installed from its Setup as N-1 and really started; this candidate, packed unsigned as
# N, is offered through the feed override (feed.txt) and then only watched; the same bits repacked
# as N+1 are offered and watched again. An outside probe (agent-bridge-quality update-lab-probe)
# reads the host's pipe and the app's window every 100 ms throughout, and update-lab-verdict turns
# what this script recorded and what the probe saw into result.json: pass, fail or invalid.
#
# One stage per invocation, so each workflow step holds only what it needs:
#   download  the only stage with a token: finds and verifies the published Setup (as beta-acceptance.ps1 step 1).
#   pack      builds the candidate as N with its own build/pack-app.ps1 and repacks it as N+1.
#   run       installs, starts, offers, waits, uninstalls and judges.
#   decide    whether this attempt runs at all: the first always does; the second (the workflow's
#             retry job, on a fresh runner) only when the first left no pass and no fail.
# A stage never throws: it records its phases in run.json, and the run stage always ends in a
# verdict. Every wait is bounded; a product that never updates is a fail with what was last read.
# Who a failure belongs to goes by phase: what fails before the first offer is recorded under
# `setup`, and what fails on the lab's side from the first offer on under `lab`; the judge calls
# neither the candidate's (UpdateLabVerdict).
# Sessions are not started yet: a launch needs a host that is not elevated and, for a headless
# session, a real Copilot token (the run record says so).
#
# -Case runs one case of the lab (agent-bridge-quality update-lab-plan): the main path, or a fault
# staged from outside the product before an offer. The plan says what is offered and whether the
# copy must reach it or stay where it was; this script only stages, offers, waits and records.
#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('decide', 'download', 'pack', 'run')][string]$Stage,
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string]$Arch,
    [Parameter(Mandatory)][string]$Out,
    [string]$Repo = 'danswett/agent-bridge',
    # The candidate's checkout, whose own scripts build it (pack).
    [string]$Candidate,
    [ValidateSet('record', 'gate')][string]$Mode = 'record',
    # 2 is the one retry of an invalid run; -First is the folder the first attempt's result.json was downloaded to.
    [ValidateSet(1, 2)][int]$Attempt = 1,
    [ValidateSet('main', 'app-closed', 'host-killed', 'damaged-package', 'feed-away', 'in-tray', 'leftover-package', 'leftover-record', 'bad-release')][string]$Case = 'main',
    [string]$First,
    # How long each offered update is watched before it counts as never having happened.
    [ValidateRange(1, 60)][int]$WaitMinutes = 20)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$runtime = "win-$Arch"
$runFile = Join-Path $Out 'run.json'
$run = if (Test-Path $runFile) { Get-Content $runFile -Raw | ConvertFrom-Json -AsHashtable }
else { [ordered]@{ schemaVersion = 1; arch = $Arch; versions = [ordered]@{}; setup = @(); updates = @(); after = @(); lab = @(); notes = [ordered]@{} } }
function Save-Run { $run | ConvertTo-Json -Depth 6 | Set-Content $runFile }
. (Join-Path $PSScriptRoot 'beta-pair.ps1')

# Only fixed codes reach run.json and the artifact; the message itself goes to the job log alone.
function Get-LabCode($Exception) {
    if ("$($Exception.Message)" -cmatch '^lab:([a-z0-9-]+)$') { return $Matches[1] }
    return Get-BetaFailureCode $Exception
}

# A phase of $List (setup, lab or after). A setup phase is not run once an earlier one did not pass.
function Phase([string]$List, [string]$Name, [scriptblock]$Body) {
    $entry = [ordered]@{ name = $Name; outcome = 'not-run'; detail = '' }
    if ($List -ne 'setup' -or -not @($run.setup | Where-Object { $_.outcome -ne 'pass' })) {
        try { $entry.detail = "$(& $Body)"; $entry.outcome = 'pass' }
        catch {
            $entry.outcome = 'fail'; $entry.detail = Get-LabCode $_.Exception
            Write-Host "::error title=Update lab $Arch $Name::$($_.Exception.Message)"
        }
    }
    $run[$List] = @($run[$List]) + $entry
    Save-Run
}

if ($Stage -eq 'decide') {
    # Only a verdict the first attempt itself wrote spares the retry: a job that died, timed out or
    # uploaded nothing judged nothing, exactly as an invalid one did.
    $verdict = ''
    try { $read = (Get-Content (Join-Path $First 'result.json') -Raw | ConvertFrom-Json).verdict; if ($read -is [string]) { $verdict = $read } } catch { $verdict = '' }
    $go = $Attempt -eq 1 -or $verdict -cnotin 'pass', 'fail'
    Write-Host "attempt $Attempt$(if ($Attempt -gt 1) { ": the first attempt's verdict was '$($verdict -creplace '[^a-z]', '?')'" }): $(if ($go) { 'the lab runs' } else { 'nothing to run again' })"
    if ($env:GITHUB_OUTPUT) { "go=$("$go".ToLowerInvariant())" | Add-Content $env:GITHUB_OUTPUT }
    return
}

if ($Stage -eq 'download') {
    Phase setup 'download' {
        $key = "win-$Arch"
        $manifest = $null
        foreach ($tag in @(gh release list --repo $Repo --exclude-drafts --limit 40 --json tagName --jq '.[].tagName')) {
            $dir = Join-Path $Out "manifest-$tag"
            gh release download $tag --repo $Repo --pattern beta-release.json --dir $dir --clobber 2>$null
            if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $dir 'beta-release.json'))) {
                $manifest = Get-Content (Join-Path $dir 'beta-release.json') -Raw | ConvertFrom-Json
                break
            }
        }
        if (-not $manifest) { throw 'lab:no-published-release' }
        # Strict mode throws on a field the manifest lacks: that is an invalid manifest, said as one.
        $d = try { $manifest.downloads.$key } catch { $null }
        $version = try { "$($manifest.version)" } catch { '' }
        if (-not $d -or $version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'lab:manifest-invalid' }
        $setup = Join-Path $Out 'published-Setup.exe'
        Invoke-WebRequest -Uri $d.url -OutFile $setup -MaximumRetryCount 3
        if ((Get-Item $setup).Length -ne $d.sizeBytes) { throw 'lab:setup-size-mismatch' }
        if ((Get-FileHash $setup -Algorithm SHA256).Hash -ne "$($d.sha256)") { throw 'lab:setup-hash-mismatch' }
        if ((Get-AuthenticodeSignature $setup).Status -notin 'Valid', 'NotSigned') { throw 'lab:setup-signature-invalid' }
        # N and N+1 only have to be newer than N-1: the next two patch numbers, in what an assembly version can hold.
        $v = [version]$version
        if ($v.Build + 2 -gt 65534) { throw 'lab:version-out-of-range' }
        $run.versions.published = "$v"
        $run.versions.n = "$($v.Major).$($v.Minor).$($v.Build + 1)"
        $run.versions.next = "$($v.Major).$($v.Minor).$($v.Build + 2)"
        "$v"
    }
    return
}

# Candidate and product code run from here on: neither inherits the job's tokens.
foreach ($n in 'GH_TOKEN', 'GITHUB_TOKEN', 'ACTIONS_RUNTIME_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_URL') {
    [Environment]::SetEnvironmentVariable($n, $null)
}

if ($Stage -eq 'pack') {
    Phase setup 'pack' {
        if (-not $Candidate -or -not (Test-Path (Join-Path $Candidate 'build/pack-app.ps1'))) { throw 'lab:no-candidate' }
        $Candidate = (Resolve-Path $Candidate).Path
        $run.versions.candidate = "$(git -C $Candidate rev-parse HEAD)"
        # The candidate's build scripts are not written for strict mode, which a called script inherits.
        Set-StrictMode -Off
        # Unsigned and not a release build, as ci.yml's app-pack is away from the publish path.
        try { & (Join-Path $Candidate 'build/pack-app.ps1') -Version $run.versions.n -Runtime $runtime -Out (Join-Path $Out 'n') | Out-Host }
        catch { Write-Host "pack-app.ps1: $($_.Exception.Message)"; throw 'lab:pack-failed' }
        # The same bits under the next version, as measure-update-gap does: pack-app.ps1 -PackOnly
        # refuses a folder whose notices name another version, so vpk is given what it gives it.
        . (Join-Path $Candidate 'build/app-channels.ps1')
        $channel = (Get-AppChannel $runtime).Channel
        $publish = Join-Path $Out 'n/publish'
        $more = if ($runtime -ne 'win-x64') { @('--runtime', $runtime) } else { @() }
        & vpk pack -u $AppPackId -v $run.versions.next -c $channel -p $publish -e AgentBridge.exe -o (Join-Path $Out 'next/releases') `
            --packTitle $AppProductName --icon (Join-Path $publish $AppIconFile) @more | Out-Host
        if ($LASTEXITCODE) { throw 'lab:repack-failed' }
        $feeds = @('n', 'next')
        if ($Case -eq 'bad-release') {
            # A release whose host exits at once, made of the candidate's own files: the host's
            # assembly is overwritten with zeros, so the host's process starts and ends at once
            # while the app, the launcher and the package around it are whole.
            $bad = Join-Path $Out 'bad/publish'
            $null = New-Item -ItemType Directory (Join-Path $Out 'bad')
            Copy-Item $publish $bad -Recurse
            $payload = Join-Path $bad 'agent-bridge-host.dll'
            if (-not (Test-Path $payload)) { throw 'lab:no-host-payload' }
            [IO.File]::WriteAllBytes($payload, [byte[]]::new((Get-Item $payload).Length))
            & vpk pack -u $AppPackId -v $run.versions.n -c $channel -p $bad -e AgentBridge.exe -o (Join-Path $Out 'bad/releases') `
                --packTitle $AppProductName --icon (Join-Path $bad $AppIconFile) @more | Out-Host
            if ($LASTEXITCODE) { throw 'lab:bad-repack-failed' }
            $feeds += 'bad'
        }
        foreach ($feed in $feeds) {
            if (-not (Test-Path (Join-Path $Out "$feed/releases/releases.$channel.json"))) { throw 'lab:no-feed' }
        }
        "$($run.versions.n), $($run.versions.next)"
    }
    return
}

$installDir = Join-Path $env:LOCALAPPDATA 'AgentBridgeApp'
$dataRoot = Join-Path $env:LOCALAPPDATA 'AgentBridge'
$repoRoot = Split-Path (Split-Path $PSScriptRoot)
$quality = Join-Path $repoRoot 'tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll'
$samples = Join-Path $Out 'samples.jsonl'
$stopProbe = Join-Path $Out 'probe.stop'
$processes = [Collections.Generic.List[object]]::new()
$state = @{ Installed = $false; Relay = $null; Probe = $null; Plan = $null }
$run['case'] = $Case

# The product's processes from this installation, whatever folder under it they run from.
function Get-LabProcess([string]$Name) {
    try { @(Get-Process -Name $Name -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($installDir, [StringComparison]::OrdinalIgnoreCase) }) }
    catch { @() } # One ended as it was read.
}

# The version a process of the installation runs: its own folder's, as Velopack records it, or
# the folder's name where versions sit side by side. One started before $Since cannot be running
# what was offered then, whatever its folder says now, so it still counts as $Before.
function Read-LabVersion([string]$Name, [datetime]$Since, [string]$Before) {
    # Read while an update may be replacing the very files and processes looked at: unreadable is unread.
    try {
        $p = Get-LabProcess $Name | Sort-Object StartTime | Select-Object -Last 1
        if (-not $p) { return '' }
        if ($p.StartTime.ToUniversalTime() -lt $Since) { return $Before }
        $folder = Split-Path $p.Path
        $record = Join-Path $folder 'sq.version'
        if ((Test-Path $record) -and (Get-Content $record -Raw) -match '<version>([^<]+)</version>') { return $Matches[1] }
        if ((Split-Path $folder -Leaf) -match '^\d+\.\d+\.\d+$') { return $Matches[0] }
    }
    catch { Write-Verbose "$Name could not be read: $($_.Exception.Message)" }
    return ''
}

# A look that cannot be taken just now (a file mid-replacement, the relay busy) is a no, and is taken again.
function Wait-Lab([int]$Seconds, [scriptblock]$Until) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $last = $null
    while ($clock.Elapsed.TotalSeconds -lt $Seconds) {
        try { if (& $Until) { return $true } } catch { $last = $_.Exception.Message }
        Start-Sleep -Milliseconds 500
    }
    if ($last) { Write-Host "a wait ran out, and its last look failed: $last" }
    return $false
}

# The probe's newest complete reading, or nothing.
function Read-LabSample {
    $line = Get-Content $samples -Tail 2 -ErrorAction SilentlyContinue | Where-Object { $_ -match '\}\s*$' } | Select-Object -Last 1
    if ($line) { try { $line | ConvertFrom-Json } catch { $null } }
}

# What a case stages for an offer, from outside the product, by the fixed name its plan uses
# (UpdateLabCases). Staging that cannot be done is the harness's failure: the run is invalid.
function Invoke-LabStaging([string]$Action, [string]$Target) {
    $feed = Join-Path $Out 'n/releases'
    switch ($Action) {
        'end-app' {
            # Ended, not quit: nothing outside the product can press Quit in the tray. The host is left alone.
            Get-LabProcess 'AgentBridge' | Stop-Process -Force
            if (-not (Wait-Lab 30 { @(Get-LabProcess 'AgentBridge').Count -eq 0 })) { throw 'lab:app-not-ended' }
        }
        'to-tray' {
            # As a person closes the window: the product hides it to the tray and keeps running.
            foreach ($p in Get-LabProcess 'AgentBridge' | Where-Object { $_.MainWindowHandle -ne 0 }) { $null = $p.CloseMainWindow() }
            if (-not (Wait-Lab 60 { $s = Read-LabSample; $s -and -not $s.window })) { throw 'lab:window-not-closed' }
            if (@(Get-LabProcess 'AgentBridge').Count -eq 0) { throw 'lab:app-exited-instead' }
        }
        'end-host-when-downloaded' {
            # After the offer, not before it: once the product has the package, or after two minutes anyway.
            $seen = Wait-Lab 120 { @(Get-ChildItem (Join-Path $installDir 'packages') -Filter "*$Target*.nupkg" -ErrorAction SilentlyContinue).Count -gt 0 }
            if (-not (Wait-Lab 15 { @(Get-LabProcess 'agent-bridge-host').Count -gt 0 })) { throw 'lab:no-host-to-end' }
            Get-LabProcess 'agent-bridge-host' | Stop-Process -Force
            if ($seen) { 'package-seen' } else { 'package-not-seen' }
        }
        { $_ -in 'damage-feed', 'fill-feed' } {
            $to = Join-Path $Out $(if ($Action -eq 'fill-feed') { 'later' } else { 'damaged' })
            $null = New-Item -ItemType Directory $to
            Copy-Item $feed (Join-Path $to 'releases') -Recurse
            if ($Action -eq 'fill-feed') { return }
            $packages = @(Get-ChildItem (Join-Path $to 'releases') -Filter '*.nupkg')
            if (-not $packages) { throw 'lab:no-package-to-damage' }
            foreach ($package in $packages) {
                # The same name and size with other bytes: the feed beside it still gives the checksum of what was packed.
                $bytes = [IO.File]::ReadAllBytes($package.FullName)
                $at = [int][Math]::Floor($bytes.Length / 2)
                for ($i = $at; $i -lt [Math]::Min($at + 64, $bytes.Length); $i++) { $bytes[$i] = $bytes[$i] -bxor 0xFF }
                [IO.File]::WriteAllBytes($package.FullName, $bytes)
            }
        }
        'plant-partial-package' {
            # What a download cut off half way leaves: the package's real name over the first half of its bytes.
            $full = @(Get-ChildItem $feed -Filter '*-full.nupkg')
            if (-not $full) { throw 'lab:no-package-to-plant' }
            $null = New-Item -ItemType Directory -Force (Join-Path $installDir 'packages')
            foreach ($package in $full) {
                $half = [byte[]]::new([int][Math]::Floor($package.Length / 2))
                $in = [IO.File]::OpenRead($package.FullName)
                try { $in.ReadExactly($half, 0, $half.Length) } finally { $in.Dispose() }
                [IO.File]::WriteAllBytes((Join-Path $installDir 'packages' $package.Name), $half)
            }
        }
        'plant-install-record' {
            # What an install interrupted while it held the host leaves (the app's HostManager.InstallOwnership,
            # as StopAndApplyAsync first writes it): this user's and this installation's, with no host named yet.
            $record = Join-Path $dataRoot 'default' 'host.update.json'
            if (Test-Path $record) { throw 'lab:install-record-present' }
            [ordered]@{ Id = [guid]::NewGuid().ToString('N'); User = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
                Installation = (Join-Path $installDir 'current'); ProfileFolder = (Join-Path $dataRoot 'default'); Host = $null; Stopped = $false
            } | ConvertTo-Json -Compress | Set-Content $record
        }
        default { throw 'lab:unknown-staging' }
    }
}

# Whether the lab's own machinery has failed, before the first offer or since.
function Test-LabBroken { @(@($run.setup) + @($run.lab) | Where-Object { $_.outcome -ne 'pass' }).Count -gt 0 }

# The launcher first: it would start the host again.
function Stop-LabProduct { 'agent-bridge-hostw', 'agent-bridge-host', 'AgentBridge' | ForEach-Object { Get-LabProcess $_ } | Stop-Process -Force -ErrorAction SilentlyContinue }

try {
    Phase setup 'plan' {
        $state.Plan = dotnet $quality update-lab-plan --case $Case | ConvertFrom-Json -AsHashtable
        if ($LASTEXITCODE -or -not $state.Plan -or -not $state.Plan.offers) { throw 'lab:no-plan' }
        $Case
    }
    Phase setup 'clean-runner' {
        if (-not $IsWindows) { throw 'lab:not-windows' }
        if ((Test-Path $installDir) -or (Test-Path $dataRoot)) { throw 'lab:runner-not-clean' }
        Assert-BetaRegistrations
    }
    Phase setup 'relay' {
        $dll = Join-Path $repoRoot 'tools/AgentBridge.AcceptRelay/bin/Release/net10.0/accept-relay.dll'
        $relay = New-BetaProcess 'dotnet' @($dll, 'serve', '--port', '0') @{ DOTNET_NOLOGO = '1' } $processes
        $state.Relay = Read-BetaReady $relay
        $null = $relay.StandardOutput.ReadToEndAsync(); $null = $relay.StandardError.ReadToEndAsync()
        $health = Read-BetaHealth $state.Relay
        if ($health.ok -ne $true -or $health.online -ne 0) { throw 'acceptance relay was not empty and healthy' }
    }
    Phase setup 'install' {
        # A software key before the host first starts, so no TPM key is made on the runner (beta-pair.ps1).
        $null = New-Item -ItemType Directory $dataRoot
        New-BetaIdentity $dataRoot
        $state.Installed = $true
        $p = Start-Process (Join-Path $Out 'published-Setup.exe') -ArgumentList '--silent' -PassThru
        $null = $p.Handle # Kept, or the exit code of a process not waited on with -Wait reads as nothing.
        if (-not $p.WaitForExit(300000)) { Stop-Process -Id $p.Id -Force; throw 'lab:setup-timeout' }
        if ($p.ExitCode -ne 0) { throw 'lab:setup-failed' }
        $record = Join-Path $installDir 'current/sq.version'
        if (-not (Test-Path $record) -or (Get-Content $record -Raw) -notmatch "<version>$([regex]::Escape($run.versions.published))</version>") { throw 'lab:installed-another-version' }
        $run.versions.published
    }
    Phase setup 'sign-in' {
        # Whatever Setup started goes, so the host first serves already signed in to the loopback relay;
        # an app Setup did start is first left to finish its first run, which registers the logon task.
        if (Wait-Lab 15 { @(Get-LabProcess 'AgentBridge').Count -gt 0 }) {
            $null = Wait-Lab 60 { @(Get-ScheduledTask -TaskName 'AgentBridgeHost_*' -ErrorAction SilentlyContinue).Count -gt 0 }
        }
        Stop-LabProduct
        $null = Invoke-BetaCommand (Join-Path $installDir 'current/agent-bridge-host.exe') @('sign-in', '--relay', $state.Relay) @{} $processes 60
    }
    Phase setup 'start' {
        # As a person opens it: the app registers the host's logon task on its first run and starts the host through it.
        $started = (Get-Date).ToUniversalTime()
        $null = Start-Process (Join-Path $installDir 'current/AgentBridge.exe') -PassThru
        if (-not (Wait-Lab 180 { @(Get-LabProcess 'AgentBridge' | Where-Object { $_.MainWindowHandle -ne 0 }).Count -gt 0 })) { throw 'lab:no-app-window' }
        if (-not (Wait-Lab 180 { @(Get-LabProcess 'agent-bridge-host').Count -gt 0 })) { throw 'lab:no-host' }
        $run.notes.relayOnline = [bool](Wait-Lab 60 { (Read-BetaHealth $state.Relay).online -eq 1 })
        $run.versions.appAtStart = Read-LabVersion 'AgentBridge' $started ''
        $run.versions.hostAtStart = Read-LabVersion 'agent-bridge-host' $started ''
        if ($run.versions.appAtStart -ne $run.versions.published -or $run.versions.hostAtStart -ne $run.versions.published) { throw 'lab:started-another-version' }
    }
    Phase setup 'probe' {
        $state.Probe = New-BetaProcess 'dotnet' @($quality, 'update-lab-probe', '--root', $installDir, '--profile-folder', (Join-Path $dataRoot 'default'),
            '--out', $samples, '--stop', $stopProbe) @{ DOTNET_NOLOGO = '1' } $processes
        $seen = Wait-Lab 90 { $s = Read-LabSample; $s -and $s.hostProcess -and $s.hostPipe -and $s.window }
        if ($state.Probe.HasExited) { throw 'lab:probe-exited' }
        if (-not $seen) { throw 'lab:no-baseline' }
        # A baseline the judge can count: at 100 ms a reading, well over the twenty it asks for before the first offer.
        Start-Sleep -Seconds 5
    }
    $run.notes.sessions = 'not-run: a launch is refused from an elevated host, and a headless session needs a Copilot token'

    if (-not @($run.setup | Where-Object { $_.outcome -ne 'pass' })) {
        $before = $run.versions.published
        $went = $true
        foreach ($offer in $state.Plan.offers) {
            $target = if ($offer.version) { "$($run.versions[$offer.version])" } else { '' }
            # The host's end is staged once the offer is made; everything else before it.
            $staging = @($offer['before'] | Where-Object { $_ })
            # Staging before the first offer is setup; once the candidate has been offered it is the lab's, beside what was already seen.
            $list = if (@($run.updates).Count) { 'lab' } else { 'setup' }
            foreach ($action in $staging | Where-Object { $_ -ne 'end-host-when-downloaded' }) { Phase $list "stage-$action" { Invoke-LabStaging $action $target } }
            if (Test-LabBroken) { $went = $false; break }
            # What the lab touches besides its staging: where the installed copy looks for releases.
            # A folder of the offer's own, so the product sees the source change and checks it afresh.
            $offered = (Get-Date).ToUniversalTime()
            Set-Content (Join-Path $dataRoot 'app' 'feed.txt') (Join-Path $Out $offer.feed 'releases')
            $update = [ordered]@{ name = $offer.name; target = $target; from = $before; offeredUtc = $offered.ToString('o'); reachedUtc = $null
                waitSeconds = $(if ($offer.waitSeconds) { $offer.waitSeconds } else { $WaitMinutes * 60 }); appAfter = ''; hostAfter = ''; complete = $false }
            # Recorded as soon as it is made: whatever breaks from here on, the offer and what was read of it are evidence.
            $run.updates = @($run.updates) + $update
            Save-Run
            if ($staging -contains 'end-host-when-downloaded') { Phase lab 'stage-end-host-when-downloaded' { Invoke-LabStaging 'end-host-when-downloaded' $target } }
            if (Test-LabBroken) { $went = $false; break }
            # A closed app has no process to read a version from, and the plan does not judge it.
            $on = {
                param($version)
                $update.appAfter = if ($offer.app) { Read-LabVersion 'AgentBridge' $offered $before } else { '' }
                $update.hostAfter = Read-LabVersion 'agent-bridge-host' $offered $before
                (-not $offer.app -or $update.appAfter -eq $version) -and $update.hostAfter -eq $version
            }
            if ($offer.expect -eq 'stay') {
                # Nothing to wait for: the copy is watched for the whole time, then read once.
                Start-Sleep -Seconds $update.waitSeconds
                $reached = & $on $before
            }
            else {
                $reached = Wait-Lab $update.waitSeconds { & $on $target }
                if ($reached) { $update.reachedUtc = (Get-Date).ToUniversalTime().ToString('o') }
            }
            # Watched to its end: only now does "never reached" prove anything.
            $update.complete = $true
            # What the product's updater last said it was doing, in its own words, with the user's folder taken out.
            $said = Get-ChildItem (Join-Path $dataRoot 'app') -Filter '*.log' -ErrorAction SilentlyContinue |
                Select-String -Pattern 'installing \d+\.\d+\.\d+' | Select-Object -Last 1
            $update.updaterSaid = if ($said) { $line = $said.Line.Replace($env:USERPROFILE, '~'); $line.Substring(0, [Math]::Min(300, $line.Length)) } else { '' }
            Save-Run
            Write-Host "offer $($offer.name) ($($offer.expect) $target): as expected=$reached app=$($update.appAfter) host=$($update.hostAfter) updater: $($update.updaterSaid)"
            # Nothing more is offered to a copy that did not do what this offer asked: what it does next is not this candidate's.
            if (-not $reached) { $went = $false; break }
            if ($offer.expect -ne 'stay') { $before = $target }
            # Long enough for the new window and host to be read as back before the next offer, and
            # for the thirty seconds of readings after an arrival that the judge asks for.
            Start-Sleep -Seconds 35
        }
        if ($run.notes.relayOnline -and $went) {
            # The relay is the lab's stand-in. If it is the one that is down, whether the host came
            # back to it was not checked, and that is never the candidate's failure.
            $back = Wait-Lab 60 { (Read-BetaHealth $state.Relay).online -eq 1 }
            $up = $back -or $(try { [bool](Read-BetaHealth $state.Relay).ok } catch { $false })
            if ($up) { Phase after 'relay-return' { if (-not $back) { throw 'lab:host-not-back-on-relay' } } }
            else { $run.after = @($run.after) + [ordered]@{ name = 'relay-return'; outcome = 'not-checked'; detail = 'lab-relay-down' }; Save-Run }
        }
        # The product's own measurement (#8398), when a version that writes it is installed: numbers only.
        $said = @(Get-ChildItem (Join-Path $dataRoot 'app'), (Join-Path $dataRoot 'default/logs') -Filter '*.log' -ErrorAction SilentlyContinue |
            Select-String -Pattern '(host|window) was (?:away|gone) ([0-9]+(?:\.[0-9]+)?) s' -AllMatches | ForEach-Object { $_.Matches } |
            ForEach-Object { "$($_.Groups[1].Value.ToLowerInvariant()) $($_.Groups[2].Value) s" })
        $run.notes.productSwitch = $said
    }
}
catch {
    # The harness itself broke. Before the first offer that is setup; after it, the lab's own
    # failure beside whatever the offers already recorded, which the judge still weighs.
    Write-Host "::error title=Update lab $Arch harness::$($_.Exception.Message)"
    $list = if (@($run.updates).Count) { 'lab' } else { 'setup' }
    $run[$list] = @($run[$list]) + [ordered]@{ name = 'harness'; outcome = 'fail'; detail = (Get-LabCode $_.Exception) }
}
finally {
    if ($state.Probe) {
        # Checked at the end, not only at the baseline: a probe that died on the way watched nothing after it.
        Phase lab 'probe-alive' { if ($state.Probe.HasExited) { throw 'lab:probe-died' } }
        Set-Content $stopProbe 'stop'
        if (-not $state.Probe.WaitForExit(15000)) { Write-Host 'the probe did not stop by itself' }
        # The probe holds one end of the host's pipe between readings. Were that to keep a restarted
        # host from claiming the pipe's name, every "host away" would be the probe's doing. So when
        # the last reading shows a host process whose pipe does not answer, the pipe is read once
        # more now that the probe has let go: a host that answers only then was in the probe's
        # shadow, and the run judges nothing (the judge makes it invalid, never a fail).
        $last = Read-LabSample
        if ($state.Installed -and $last -and $last.hostProcess -and -not $last.hostPipe) {
            Phase lab 'probe-held-pipe' {
                $again = Join-Path $Out 'recheck.jsonl'
                $second = New-BetaProcess 'dotnet' @($quality, 'update-lab-probe', '--root', $installDir, '--profile-folder', (Join-Path $dataRoot 'default'),
                    '--out', $again, '--stop', (Join-Path $Out 'recheck.stop'), '--max-minutes', '1') @{ DOTNET_NOLOGO = '1' } $processes
                Start-Sleep -Seconds 20
                Set-Content (Join-Path $Out 'recheck.stop') 'stop'
                $null = $second.WaitForExit(15000)
                if ((Test-Path $again) -and (Select-String -Path $again -Pattern '"hostPipe":true' -Quiet)) { throw 'lab:host-claimed-its-pipe-once-the-probe-left' }
                'host-not-serving-without-the-probe-either'
            }
        }
    }
    if ($state.Installed) {
        Phase after 'uninstall' {
            # As beta-acceptance.ps1 step 6: the uninstaller a person runs, then what it left.
            Get-LabProcess 'AgentBridge' | Stop-Process -Force
            $update = Join-Path $installDir 'Update.exe'
            if (-not (Test-Path $update)) { throw 'lab:no-uninstaller' }
            $p = Start-Process $update -ArgumentList '--uninstall', '--silent' -PassThru
            $null = $p.Handle
            if (-not $p.WaitForExit(300000)) { Stop-Process -Id $p.Id -Force; throw 'lab:uninstall-timeout' }
            if ($p.ExitCode -ne 0) { throw 'lab:uninstall-failed' }
            $null = Wait-Lab 30 { -not (Test-Path $installDir) }
            $left = @()
            if (Test-Path $installDir) { $left += 'folder' }
            if (Get-Process AgentBridge, agent-bridge-host, agent-bridge-hostw, Update -ErrorAction SilentlyContinue) { $left += 'process' }
            $runKey = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue
            if ($runKey -and ($runKey.PSObject.Properties | Where-Object { $_.Value -is [string] -and $_.Value -like '*AgentBridgeApp*' })) { $left += 'run-entry' }
            if (Get-ScheduledTask -TaskName 'AgentBridgeHost_*' -ErrorAction Stop) { $left += 'logon-task' }
            if (Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like '*AgentBridgeApp*' }) { $left += 'uninstall-entry' }
            $menu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
            if (Get-ChildItem $menu -Filter '*.lnk' -Recurse -ErrorAction SilentlyContinue | Where-Object { $_.BaseName -like '*Slipgates*' }) { $left += 'shortcut' }
            if ($left) { throw "lab:left-$($left -join '-')" }
        }
        Stop-LabProduct
    }
    for ($i = $processes.Count - 1; $i -ge 0; $i--) {
        try { if (-not $processes[$i].HasExited) { $processes[$i].Kill($true) }; $processes[$i].Dispose() } catch { Write-Host 'a lab process could not be ended' }
    }
    Save-Run
}
$summary = if ($env:GITHUB_STEP_SUMMARY) { @('--summary', $env:GITHUB_STEP_SUMMARY) } else { @() }
dotnet $quality update-lab-verdict --run $runFile --samples $samples --mode $Mode.ToLowerInvariant() --attempt $Attempt --case $Case --out (Join-Path $Out 'result.json') @summary
$code = $LASTEXITCODE
# The three files uploaded are chosen by name. The candidate ran as this same account and could
# have written to them, so each is held to a size a real run cannot reach, and one that is not a
# plain file is not uploaded at all.
foreach ($cap in @{ 'result.json' = 2MB; 'run.json' = 2MB; 'samples.jsonl' = 64MB }.GetEnumerator()) {
    $file = Get-Item -LiteralPath (Join-Path $Out $cap.Key) -Force -ErrorAction SilentlyContinue
    if ($file -and ($file.LinkType -or $file.PSIsContainer -or $file.Length -gt $cap.Value)) {
        Remove-Item -LiteralPath $file.FullName -Recurse -Force
        Set-Content -LiteralPath $file.FullName '{"removed":"not a plain file within the lab''s upload cap"}'
        Write-Host "::warning title=Update lab $Arch::$($cap.Key) was not a plain file within its upload cap and was replaced"
    }
}
exit $code
