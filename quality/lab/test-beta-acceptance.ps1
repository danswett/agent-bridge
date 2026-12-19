# Offline checks for the Beta acceptance harness (#1185): the simulated agent against a
# stand-in hook, and the workflow's safety properties. No network, no install. Runs on Windows
# and Linux (the lab-scripts suite is a Linux CI job), so paths are built with Join-Path.
#Requires -Version 7
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$failures = 0
function Check([string]$name, [scriptblock]$body) {
    try { & $body; Write-Host "ok   $name" }
    catch { $script:failures++; Write-Host "FAIL $name : $($_.Exception.Message)" }
}
function Assert($c, $m) { if (-not $c) { throw $m } }

Check 'the PWA driver refuses unsafe inputs and requires host-side answer delivery offline' {
    node --test (Join-Path $PSScriptRoot 'accept-pwa.test.mjs')
    Assert ($LASTEXITCODE -eq 0) 'PWA acceptance driver checks failed'
}

Check 'the simulated agent writes a transcript with the question and runs the hook for each event' {
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "accept-sim-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $scratch | Out-Null
    try {
        # A stand-in for the hook, which is run as: <hook> <agent> <hook-name>.
        if ($IsWindows) {
            $stand = Join-Path $scratch 'hook.cmd'
            Set-Content $stand "@echo off`r`nif `"%2`"==`"ask_user`" (echo {`"permissionDecision`":`"allow`"}) else echo {}"
        }
        else {
            $stand = Join-Path $scratch 'hook.sh'
            Set-Content $stand "#!/bin/sh`ncat >/dev/null`nif [ `"`$2`" = ask_user ]; then echo '{`"permissionDecision`":`"allow`"}'; else echo '{}'; fi"
            chmod +x $stand
        }
        $r = & (Join-Path $PSScriptRoot 'agent-sim.ps1') -Hook $stand -CopilotHome (Join-Path $scratch 'home') -Question 'Q-marker?'
        Assert ($r.Hooks.Count -eq 2 -and ($r.Hooks.Exit | Select-Object -Unique) -eq 0) 'hooks did not run and exit 0'
        Assert (($r.Hooks | Where-Object Hook -eq 'ask_user').Output -match 'allow') 'ask_user reply'
        $lines = Get-Content $r.Transcript | ForEach-Object { $_ | ConvertFrom-Json }
        Assert ($lines[0].type -eq 'session.start' -and $lines[1].type -eq 'user.message') 'event order'
        Assert ((Get-Content $r.Transcript -Raw) -match 'Q-marker\?') 'question missing'
    }
    finally { Remove-Item $scratch -Recurse -Force }
}

Check 'a batch hook in a path with a space runs, and one with a cmd metacharacter is refused' {
    if (-not $IsWindows) { return }
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "accept sim $([guid]::NewGuid().ToString('N'))"
    $bad = Join-Path ([IO.Path]::GetTempPath()) "accept&sim-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $scratch, $bad | Out-Null
    try {
        foreach ($d in $scratch, $bad) { Set-Content (Join-Path $d 'hook.cmd') "@echo off`r`necho {}" }
        $r = & (Join-Path $PSScriptRoot 'agent-sim.ps1') -Hook (Join-Path $scratch 'hook.cmd') -CopilotHome (Join-Path $scratch 'home') -Question 'Q?'
        Assert (($r.Hooks.Exit | Select-Object -Unique) -eq 0 -and $r.Hooks[0].Output -eq '{}') 'a spaced path did not run'
        $refused = $false
        try { & (Join-Path $PSScriptRoot 'agent-sim.ps1') -Hook (Join-Path $bad 'hook.cmd') -CopilotHome (Join-Path $bad 'home') -Question 'Q?' | Out-Null } catch { $refused = $true }
        Assert $refused 'a path with & was not refused'
    }
    finally { Remove-Item $scratch, $bad -Recurse -Force }
}

Check 'the uninstall step checks the host logon task under the name the product registers' {
    $harness = Get-Content ([IO.Path]::Combine($PSScriptRoot, 'beta-acceptance.ps1')) -Raw
    $product = Get-Content ([IO.Path]::Combine($PSScriptRoot, '..', '..', 'src', 'AgentBridge.App.Core', 'HostManager.cs')) -Raw
    Assert ($product -match '\$"(AgentBridgeHost)_\{profile\}') 'the product task name prefix changed'
    Assert ($harness -match "Get-ScheduledTask -TaskName 'AgentBridgeHost_\*'") 'uninstall does not look for the host task'
    Assert ($harness -notmatch 'Get-ScheduledTask[^\r\n]*SilentlyContinue') 'the task check must fail closed'
    Assert ($harness -match '(?s)\$left \+= Get-ScheduledTask.*if \(\$left\.Count\) \{ throw') 'the task is not part of the leftovers'
}

Check 'the workflow is dispatch-only, has no cron, secrets or environment, and only the report job writes' {
    $path = [IO.Path]::Combine($PSScriptRoot, '..', '..', '.github', 'workflows', 'beta-acceptance.yml')
    $y = (Get-Content $path | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
    Assert ($y -match '(?m)^on:\s*\n\s+workflow_dispatch:\s*\n\s*\npermissions') 'trigger is not workflow_dispatch alone'
    Assert ($y -notmatch 'pull_request|schedule|cron') 'a forbidden trigger'
    Assert ($y -notmatch 'secrets\.|environment:') 'the workflow must use no secrets or environment'
    Assert ((([regex]::Matches($y, 'issues: write')).Count -eq 1) -and $y -match '(?s)report:.*issues: write') 'issues: write only on the reporting job'
    Assert ($y -notmatch 'uses: [^\n]+@(?![0-9a-f]{40}\b)') 'an action is not pinned to a SHA'
    Assert ($y -match 'fetch-depth: 0' -and $y -match "dotnet-version: '10.0.x'") 'Beta source checkout and SDK setup are missing'
}

. (Join-Path $PSScriptRoot 'beta-pair.ps1')
Check 'pairing reports actual results and cleans isolated files and only owned processes on every exit' {
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "beta-pair-test-$([guid]::NewGuid().ToString('N'))"
    $null = New-Item -ItemType Directory $scratch
    $normal = Join-Path $scratch 'normal-identity'
    Set-Content $normal 'untouched'
    $before = (Get-FileHash $normal).Hash
    function Assert-BetaIsolation($HostExe) {
        if ($script:pairCase -eq 'unsupported') { throw 'installed host does not support isolated profiles' }
    }
    function Assert-BetaRegistrations {
        if ($script:pairCase -eq 'registered') { throw 'external agent registrations are present' }
    }
    function Invoke-BetaCommand($File, $Arguments, $Environment, $Processes, $Seconds = 120) {
        if ($File -eq 'git' -and $Arguments -contains 'archive') {
            Assert ($Arguments[-1] -eq ('a' * 40)) 'source did not use the resolved Beta commit'
        }
        if ($File -eq 'dotnet') {
            Assert ($Environment.DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -eq '0') 'isolated dotnet home can edit PATH'
            Assert ($Arguments -contains '-nodeReuse:false' -and $Arguments -contains '-p:UseSharedCompilation=false') 'build can leave shared servers behind'
        }
        if ($Arguments -contains 'sign-in') {
            $script:pairRoot = $Environment.AGENT_BRIDGE_PROFILE_ROOT
            Assert ([IO.Path]::IsPathFullyQualified($script:pairRoot)) 'identity root is not absolute'
            Assert (Test-Path (Join-Path $script:pairRoot 'default\key.json')) 'ephemeral identity was not created'
            Assert ($Arguments[-1] -eq 'http://127.0.0.1:12345') 'sign-in did not use the READY loopback relay'
            if ($script:pairCase -eq 'signin') { throw 'acceptance command failed (exit 4)' }
        }
        return ''
    }
    function New-BetaProcess($File, $Arguments, $Environment, $Processes) {
        if ($Arguments -contains 'serve' -and $File -ne 'dotnet') {
            Assert ($Environment.AGENT_BRIDGE_PROFILE_ROOT -eq $script:pairRoot) 'serve used a different identity'
            Assert ($Arguments -contains '--copilot-home' -and $Arguments -contains '--claude-home' -and $Arguments -contains '--codex-home') 'serve reads normal agent homes'
            $own = Split-Path $script:pairRoot
            Assert ($Environment.TMP -eq $Environment.TEMP -and $Environment.TMP.StartsWith($own)) 'serve reads shared temporary registrations'
        }
        $p = [pscustomobject]@{ StartInfo = $true; HasExited = $false
            StandardOutput = [IO.StringReader]::new(''); StandardError = [IO.StringReader]::new('') }
        if ($script:pairCase -eq 'exit' -and $Arguments -contains '--name') { $p.HasExited = $true }
        $p | Add-Member ScriptMethod Kill {
            param($tree) $this.HasExited = $true; $script:pairStopped++
            if ($script:pairCase -eq 'cleanup') { throw 'fake cleanup failure' }
        }
        $p | Add-Member ScriptMethod WaitForExit { param($ms) return $true }
        $p | Add-Member ScriptMethod Dispose {
            $script:pairDisposed++
            if ($script:pairCase -eq 'dispose') { throw 'fake disposal failure' }
        }
        $Processes.Add($p)
        return $p
    }
    function Read-BetaReady($Process) {
        if ($script:pairCase -eq 'ready') { throw 'relay readiness timed out' }
        if ($script:pairCase -eq 'invalid') { throw 'relay readiness line is invalid' }
        if ($script:pairCase -eq 'cancel') { throw [OperationCanceledException]::new('cancelled') }
        return 'http://127.0.0.1:12345'
    }
    function Read-BetaHealth($Relay) {
        $script:pairHealth++
        return @{ ok = $true; online = $(if ($script:pairHealth -eq 1 -and $script:pairCase -ne 'occupied') { 0 } else { 1 }) }
    }
    try {
        $codes = @{ unsupported = 'isolation-unsupported'; registered = 'external-registrations'; ready = 'ready-timeout'
            invalid = 'ready-invalid'; occupied = 'relay-occupied'; signin = 'command-exit-4'; timeout = 'presence-timeout'
            exit = 'process-exited'; cancel = 'cancelled' }
        foreach ($case in 'pass', 'unsupported', 'registered', 'ready', 'invalid', 'occupied', 'signin', 'timeout', 'exit', 'cancel', 'cleanup', 'dispose') {
            $script:pairCase = $case; $script:pairHealth = 0; $script:pairRoot = $null
            $script:pairStopped = 0; $script:pairDisposed = 0
            $wait = if ($case -eq 'timeout') { 0 } else { 1 }
            $r = Invoke-BetaPair 'fake-host' ('a' * 40) $scratch $wait
            Assert ($r.result -eq $(if ($case -eq 'pass') { 'PASS' } else { 'FAIL' })) "wrong result for ${case}: $($r.detail)"
            Assert ($r.detail -and $r.result -ne 'NOT RUN') "missing reason for $case"
            Assert ($r.detail -notlike "*$scratch*" -and $r.detail -notlike "*$script:pairRoot*key*") "private path leaked for $case"
            if ($codes[$case]) { Assert ($r.detail -clike "* ($($codes[$case]))") "reason for $case is not $($codes[$case]): $($r.detail)" }
            $owned = if ($case -in 'unsupported', 'registered') { 0 } elseif ($case -in 'pass', 'timeout', 'exit', 'cleanup', 'dispose') { 2 } else { 1 }
            $stopped = if ($case -eq 'exit') { 1 } else { $owned }
            Assert ($script:pairStopped -eq $stopped -and $script:pairDisposed -eq $owned) "owned processes leaked for $case"
            if ($script:pairRoot) { Assert (-not (Test-Path (Split-Path $script:pairRoot))) "isolated identity leaked for $case" }
            Assert ((Get-FileHash $normal).Hash -eq $before) "normal identity changed for $case"
        }
    }
    finally { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

Check 'the isolation gate inspects the installed transport for the UTF-16 marker at either byte alignment' {
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "beta-iso-test-$([guid]::NewGuid().ToString('N'))"
    $null = New-Item -ItemType Directory $scratch
    $exe = Join-Path $scratch 'agent-bridge-host.exe'
    $dll = Join-Path $scratch 'AgentBridge.Transport.dll'
    $marker = [Text.Encoding]::Unicode.GetBytes('AGENT_BRIDGE_PROFILE_ROOT')
    function Get-Refusal { try { Assert-BetaIsolation $exe; return $null } catch { return $_.Exception.Message } }
    try {
        Assert ((Get-Refusal) -eq 'installed host profile isolation cannot be verified') 'a missing transport was not refused'
        [IO.File]::WriteAllBytes($dll, [Text.Encoding]::UTF8.GetBytes('AGENT_BRIDGE_PROFILE_ROOT'))
        Assert ((Get-Refusal) -eq 'installed host does not support isolated profiles') 'a transport without the UTF-16 marker was accepted'
        foreach ($pad in 2, 3) {
            [IO.File]::WriteAllBytes($dll, [byte[]](@(0) * $pad + $marker + @(0)))
            Assert ($null -eq (Get-Refusal)) "a UTF-16 marker at offset $pad was refused"
        }
    }
    finally { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

Check 'the registration gate refuses sentinel agent-ha-bridge registrations in the runtime or temporary roots' {
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "beta-reg-test-$([guid]::NewGuid().ToString('N'))"
    $userHome = Join-Path $scratch 'home'
    $temp = Join-Path $scratch 'temp'
    $null = New-Item -ItemType Directory $userHome, $temp
    try {
        Assert-BetaRegistrations $userHome $temp
        foreach ($sentinel in [IO.Path]::Combine($userHome, '.agent-ha-bridge', 'runtime', 'agent-bridge-claude'), (Join-Path $temp 'agent-bridge-codex')) {
            $null = New-Item -ItemType Directory $sentinel
            Set-Content (Join-Path $sentinel 'sentinel.json') '{}'
            $refused = $false
            try { Assert-BetaRegistrations $userHome $temp } catch { $refused = $_.Exception.Message -eq 'external agent registrations are present' }
            Assert $refused "a sentinel registration in $(Split-Path $sentinel -Leaf) was not refused"
            Remove-Item -LiteralPath $sentinel -Recurse -Force
        }
    }
    finally { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

Check 'READY parsing refuses non-loopback endpoints and accepts only the exact relay line' {
    foreach ($line in 'READY relay=https://example.com', 'READY relay=http://127.0.0.1:1234/path', 'READY relay=http://127.0.0.1:65536', 'noise') {
        $p = [pscustomobject]@{ StandardOutput = [IO.StringReader]::new($line) }
        $refused = $false
        try { Read-BetaReady $p | Out-Null } catch { $refused = $true }
        Assert $refused "unsafe READY line accepted"
    }
    $p = [pscustomobject]@{ StandardOutput = [IO.StringReader]::new('READY relay=http://127.0.0.1:12345') }
    Assert ((Read-BetaReady $p) -eq 'http://127.0.0.1:12345') 'valid READY line refused'
}

Check 'process launch preserves arguments and strips job credentials without changing the parent environment' {
    $tracked = [Collections.Generic.List[object]]::new()
    $names = 'GH_TOKEN', 'GITHUB_TOKEN', 'ACTIONS_RUNTIME_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_URL'
    $fakeEnv = @{}
    foreach ($n in $names) { $fakeEnv[$n] = 'acceptance-test-sentinel' }
    try {
        $received = Invoke-BetaCommand (Get-Process -Id $PID).Path @('-NoProfile', '-Command', '[Environment]::GetCommandLineArgs() | ConvertTo-Json -Compress; #', '--output=C:\x\y.tar', '-p:A=false', '-nodeReuse:false') $fakeEnv $tracked 10 | ConvertFrom-Json
        Assert (($received[-3..-1] -join '|') -ceq '--output=C:\x\y.tar|-p:A=false|-nodeReuse:false') 'wrapper changed native arguments'
        foreach ($n in $names) {
            Assert (-not $tracked[0].StartInfo.Environment.ContainsKey($n)) 'child inherited a job credential'
            Assert ($fakeEnv[$n] -eq 'acceptance-test-sentinel') 'caller environment was modified'
        }
    }
    finally { foreach ($p in $tracked) { if (-not $p.HasExited) { $p.Kill($true) }; $p.Dispose() } }
}

Check 'command deadlines clean descendants even after the command root exits' {
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "beta-pipe-test-$([guid]::NewGuid().ToString('N'))"
    $null = New-Item -ItemType Directory $scratch
    $runner = ${function:Invoke-BetaCommand}; $script:pipeChild = $null
    $mark = Join-Path $scratch 'child.pid'
    $code = "`$p = [Diagnostics.Process]::Start('$((Get-Process -Id $PID).Path.Replace("'", "''"))', '-NoProfile -Command Start-Sleep -Seconds 25'); [IO.File]::WriteAllText('$($mark.Replace("'", "''"))', [string]`$p.Id)"
    function Assert-BetaIsolation {}
    function Assert-BetaRegistrations {}
    function Invoke-BetaCommand($File, $Arguments, $Environment, $Processes, $Seconds = 120) {
        try { & $runner (Get-Process -Id $PID).Path @('-NoProfile', '-Command', $code) @{} $Processes 10; throw [OperationCanceledException]::new() }
        finally { if (Test-Path $mark) { $script:pipeChild = Get-Process -Id ([int][IO.File]::ReadAllText($mark)) -ErrorAction SilentlyContinue } }
    }
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $r = Invoke-BetaPair 'fake-host' ('a' * 40) $scratch
        Assert ($r.result -eq 'FAIL' -and $r.detail -match '\((cancelled|(command|output-drain)-timeout)\)$') "unexpected command result: $($r.detail)"
        Assert ($clock.Elapsed.TotalSeconds -lt 16) 'inherited output pipe bypassed the deadline'
        Assert (Test-Path $mark) 'the output-holding descendant did not start'
        if ($IsWindows -and $script:pipeChild) { Assert ($script:pipeChild.WaitForExit(2000)) 'owned descendant survived pairing cleanup after its parent exited' }
    }
    finally {
        if ($script:pipeChild) { $null = $script:pipeChild.WaitForExit(30000); $script:pipeChild.Dispose() }
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}

Check 'the update lab harness parses, bounds every wait and reports only fixed codes' {
    $path = Join-Path $PSScriptRoot 'update-lab.ps1'
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$errors)
    Assert (-not $errors) "update-lab.ps1 does not parse: $($errors | Select-Object -First 1)"
    $harness = Get-Content $path -Raw
    Assert ($harness -notmatch '\.WaitForExit\(\)|Start-Process[^\r\n]*-Wait\b|Wait-Process|while \(\$true\)') 'a wait with no bound'
    Assert ($harness -notmatch "throw '(?!lab:[a-z0-9-]+'|acceptance relay was not empty and healthy')") 'a failure that is not a fixed code'
    # Only the lab's own feeds and the candidate's publish folder are ever copied: never the product's logs or data.
    $copies = @([regex]::Matches($harness, '(?m)^.*Copy-Item.*$') | ForEach-Object { $_.Value.Trim() })
    Assert (-not ($copies | Where-Object { $_ -cnotin 'Copy-Item $publish $bad -Recurse', 'Copy-Item $feed (Join-Path $to ''releases'') -Recurse' })) 'the harness copies something other than its own feeds'
    Assert ($harness -notmatch '(?<!@)\(Get-LabProcess[^)]*\)\.Count') 'a count of what may be one process or none: strict mode refuses it'
    Assert ($harness -match '\[ValidateRange\(1, 60\)\]\[int\]\$WaitMinutes = 20') 'the wait for an update is not bounded at 20 minutes by default'
}

Check 'the update lab harness looks where the product keeps its feed override, versions and logon task' {
    $harness = Get-Content (Join-Path $PSScriptRoot 'update-lab.ps1') -Raw
    $src = [IO.Path]::Combine($PSScriptRoot, '..', '..', 'src')
    Assert ((Get-Content ([IO.Path]::Combine($src, 'AgentBridge.App', 'Platform.cs')) -Raw) -match 'Path\.Combine\(Paths\.AppData, "feed\.txt"\)') 'the app reads its feed override from somewhere else'
    Assert ((Get-Content ([IO.Path]::Combine($src, 'AgentBridge.Host', 'HostUpdates.cs')) -Raw) -match 'Path\.Combine\(AppFolder, "feed\.txt"\)') 'the host reads its feed override from somewhere else'
    Assert ($harness -match "Set-Content \(Join-Path \`$dataRoot 'app' 'feed\.txt'\)") 'the harness does not write the feed override beside the app''s data'
    Assert ((Get-Content ([IO.Path]::Combine($src, 'AgentBridge.Transport', 'ProfileFolders.cs')) -Raw) -match 'SpecialFolder\.LocalApplicationData\), "AgentBridge"\)') 'the product keeps its data somewhere else'
    Assert ($harness -match "\`$dataRoot = Join-Path \`$env:LOCALAPPDATA 'AgentBridge'") 'the harness looks for the product''s data somewhere else'
    Assert ($harness -match "Get-ScheduledTask -TaskName 'AgentBridgeHost_\*' -ErrorAction Stop") 'uninstall does not look for the host task, failing closed'
}

Check 'an update lab stage records its phase, ends cleanly on failure and skips setup after a failed phase' {
    $out = Join-Path ([IO.Path]::GetTempPath()) "update-lab-test-$([guid]::NewGuid().ToString('N'))"
    try {
        foreach ($attempt in 1, 2) {
            pwsh -NoProfile -File (Join-Path $PSScriptRoot 'update-lab.ps1') -Stage pack -Arch arm64 -Out $out *> $null
            Assert ($LASTEXITCODE -eq 0) 'a stage that failed must still end cleanly: only the run stage gives the verdict'
        }
        $run = Get-Content (Join-Path $out 'run.json') -Raw | ConvertFrom-Json
        $said = @($run.setup | ForEach-Object { "$($_.name) $($_.outcome) $($_.detail)".Trim() }) -join '; '
        Assert ($said -eq 'pack fail no-candidate; pack not-run') "unexpected run record: $said"
        Assert ($run.arch -eq 'arm64' -and @($run.updates).Count -eq 0 -and @($run.after).Count -eq 0) 'the run record is not the one the judge reads'
    }
    finally { Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction SilentlyContinue }
}

Check 'the update lab stages its faults on files the product really reads, and only there' {
    $harness = Get-Content (Join-Path $PSScriptRoot 'update-lab.ps1') -Raw
    $src = [IO.Path]::Combine($PSScriptRoot, '..', '..', 'src')
    $owner = Get-Content ([IO.Path]::Combine($src, 'AgentBridge.App.Core', 'HostManager.InstallOwnership.cs')) -Raw
    Assert ($owner -match 'Path\.Combine\(layout\.ProfileFolder, "host\.update\.json"\)') 'the app keeps its install record somewhere else'
    Assert ($owner -match 'record InstallOwnership\(string Id, string User, string Installation, string ProfileFolder, InstallHost\? Host,\s+bool Stopped = false,') 'the install record has other fields than the lab plants'
    Assert ($harness -match "Join-Path \`$dataRoot 'default' 'host\.update\.json'") 'the lab plants the install record somewhere else'
    Assert ((Get-Content ([IO.Path]::Combine($src, 'AgentBridge.Host', 'AgentBridge.Host.csproj')) -Raw) -match '<AssemblyName>agent-bridge-host</AssemblyName>') 'the host''s assembly has another name than the one the bad release overwrites'
    $pack = Get-Content ([IO.Path]::Combine($PSScriptRoot, '..', '..', 'build', 'pack-app.ps1')) -Raw
    Assert ($pack -match "Publish 'src/AgentBridge\.Host/AgentBridge\.Host\.csproj' \`$hostFlags" -and $pack -match "\`$hostFlags = @\('--self-contained'\)") 'the host is no longer published as files beside the app: overwriting its assembly may not be what makes it exit'
    Assert ((Get-Content ([IO.Path]::Combine($src, 'AgentBridge.App', 'MainWindow.xaml.cs')) -Raw) -match 'AppWindow\.Closing \+=') 'closing the window is no longer the app''s to turn into the tray'
    # The plan's staging names are the ones this script knows, and the cases it accepts are the judge's.
    $known = @([regex]::Matches($harness, "(?m)^        (?:'([a-z-]+)'|\{ \`$_ -in '([a-z-]+)', '([a-z-]+)' \}) \{") | ForEach-Object { $_.Groups[1..3].Value } | Where-Object { $_ } | Sort-Object)
    Assert (($known -join ' ') -eq 'damage-feed end-app end-host-when-downloaded fill-feed plant-install-record plant-partial-package to-tray') "the staging steps are: $known"
}

Check 'the update lab''s staging changes only what it says, and refuses what it does not know' {
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'update-lab.ps1'), [ref]$null, [ref]$null)
    foreach ($f in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Get-LabProcess', 'Wait-Lab', 'Invoke-LabStaging' }, $false)) {
        . ([scriptblock]::Create($f.Extent.Text))
    }
    $Out = Join-Path ([IO.Path]::GetTempPath()) "update-lab-test-$([guid]::NewGuid().ToString('N'))"
    $installDir = Join-Path $Out 'install'
    $dataRoot = Join-Path $Out 'data'
    try {
        $feed = Join-Path $Out 'n/releases'
        $null = New-Item -ItemType Directory $feed, (Join-Path $dataRoot 'default')
        $package = [byte[]](0..999 | ForEach-Object { $_ % 251 })
        [IO.File]::WriteAllBytes((Join-Path $feed 'Lab-1.2.3-full.nupkg'), $package)
        Set-Content (Join-Path $feed 'releases.win.json') '{"Assets":[]}'
        $listing = { param($d) @(Get-ChildItem $d | ForEach-Object { "$($_.Name) $($_.Length)" }) -join '; ' }

        Invoke-LabStaging 'fill-feed' ''
        Assert ((& $listing (Join-Path $Out 'later/releases')) -eq (& $listing $feed)) 'the feed that comes back is not the one that was packed'
        Assert (-not (Compare-Object $package ([IO.File]::ReadAllBytes((Join-Path $Out 'later/releases/Lab-1.2.3-full.nupkg'))))) 'the feed that comes back was changed'

        Invoke-LabStaging 'damage-feed' ''
        Assert ((& $listing (Join-Path $Out 'damaged/releases')) -eq (& $listing $feed)) 'the damaged feed differs in more than bytes'
        $damaged = [IO.File]::ReadAllBytes((Join-Path $Out 'damaged/releases/Lab-1.2.3-full.nupkg'))
        $changed = @(0..999 | Where-Object { $damaged[$_] -ne $package[$_] })
        Assert ($changed.Count -eq 64 -and $changed[0] -eq 500 -and $changed[-1] -eq 563) "the damage is $($changed.Count) bytes from $($changed | Select-Object -First 1)"
        Assert ((Get-Content (Join-Path $Out 'damaged/releases/releases.win.json') -Raw) -eq (Get-Content (Join-Path $feed 'releases.win.json') -Raw)) 'the damaged feed''s index was changed: it must still give the checksum of what was packed'
        Assert (-not (Compare-Object $package ([IO.File]::ReadAllBytes((Join-Path $feed 'Lab-1.2.3-full.nupkg'))))) 'the good feed was damaged too'

        Invoke-LabStaging 'plant-partial-package' ''
        $half = [IO.File]::ReadAllBytes((Join-Path $installDir 'packages/Lab-1.2.3-full.nupkg'))
        Assert ($half.Length -eq 500 -and -not (Compare-Object $half $package[0..499])) 'the partial package is not the first half of the real one'

        if ($IsWindows) {
            Invoke-LabStaging 'plant-install-record' ''
            $record = Get-Content (Join-Path $dataRoot 'default/host.update.json') -Raw | ConvertFrom-Json
            Assert ((@($record.PSObject.Properties.Name) -join ' ') -ceq 'Id User Installation ProfileFolder Host Stopped') 'the planted record is not the one the app writes'
            Assert ($record.Id -match '^[0-9a-f]{32}$' -and $record.User -match '^S-1-' -and $record.Installation -eq (Join-Path $installDir 'current') -and $record.ProfileFolder -eq (Join-Path $dataRoot 'default') -and
                $null -eq $record.Host -and $record.Stopped -eq $false) 'the planted record names another installation'
            $again = try { Invoke-LabStaging 'plant-install-record' ''; '' } catch { $_.Exception.Message }
            Assert ($again -eq 'lab:install-record-present') 'a record already there was overwritten'
        }
        $unknown = try { Invoke-LabStaging 'restart-windows' ''; '' } catch { $_.Exception.Message }
        Assert ($unknown -eq 'lab:unknown-staging') 'a staging step the harness does not know was accepted'
        $twice = try { Invoke-LabStaging 'damage-feed' ''; '' } catch { 'refused' }
        Assert ($twice -eq 'refused') 'a feed was damaged over one already there'
    }
    finally { Remove-Item -LiteralPath $Out -Recurse -Force -ErrorAction SilentlyContinue }
}

Check 'the update lab holds what it uploads to plain files within a size cap' {
    $harness = Get-Content (Join-Path $PSScriptRoot 'update-lab.ps1') -Raw
    $at = $harness.IndexOf('$code = $LASTEXITCODE')
    Assert ($at -gt 0 -and $harness.TrimEnd().EndsWith('exit $code')) 'the caps are not the last thing the run stage does, or they lose the verdict''s exit code'
    $Out = Join-Path ([IO.Path]::GetTempPath()) "update-lab-test-$([guid]::NewGuid().ToString('N'))"
    $null = New-Item -ItemType Directory $Out
    try {
        $Arch = 'x64'
        Set-Content (Join-Path $Out 'result.json') '{"verdict":"pass"}'
        [IO.File]::WriteAllBytes((Join-Path $Out 'run.json'), [byte[]]::new(2MB + 1))
        $null = New-Item -ItemType Directory (Join-Path $Out 'samples.jsonl')
        Set-Content (Join-Path $Out 'samples.jsonl/inside.txt') 'x'
        $caps = $harness.Substring($at) -replace '(?m)^exit \$code\s*$', ''
        $LASTEXITCODE = 0
        $said = & ([scriptblock]::Create($caps)) 6>&1 | Out-String
        Assert ((Get-Content (Join-Path $Out 'result.json') -Raw).Trim() -eq '{"verdict":"pass"}') 'a small plain file was replaced'
        foreach ($name in 'run.json', 'samples.jsonl') {
            $file = Get-Item (Join-Path $Out $name)
            Assert (-not $file.PSIsContainer -and $file.Length -lt 200 -and (Get-Content $file.FullName -Raw) -match '"removed"') "$name was left as it was"
            Assert ($said -match [regex]::Escape("$name was not a plain file")) "$name was replaced without a word"
        }
    }
    finally { Remove-Item -LiteralPath $Out -Recurse -Force -ErrorAction SilentlyContinue }
}

Check 'the update lab runs a second time only when the first attempt left no pass and no fail' {
    $out = Join-Path ([IO.Path]::GetTempPath()) "update-lab-test-$([guid]::NewGuid().ToString('N'))"
    $first = Join-Path $out 'first'
    $null = New-Item -ItemType Directory $first
    $was = $env:GITHUB_OUTPUT
    try {
        $env:GITHUB_OUTPUT = Join-Path $out 'output.txt'
        # What the first attempt left, the attempt asking, and whether it runs.
        foreach ($case in @(
                @($null, 1, 'true'), @('{"verdict":"pass"}', 1, 'true'), @('{"verdict":"pass"}', 2, 'false'), @('{"verdict":"fail"}', 2, 'false'),
                @('{"verdict":"invalid"}', 2, 'true'), @($null, 2, 'true'), @('{', 2, 'true'), @('{"other":1}', 2, 'true'), @('{"verdict":"Pass"}', 2, 'true'),
                @('{"verdict":["pass"]}', 2, 'true'), @('{"verdict":"pass\n::error::x"}', 2, 'true'))) {
            Remove-Item (Join-Path $first 'result.json'), $env:GITHUB_OUTPUT -ErrorAction SilentlyContinue
            if ($null -ne $case[0]) { Set-Content (Join-Path $first 'result.json') $case[0] }
            $said = pwsh -NoProfile -File (Join-Path $PSScriptRoot 'update-lab.ps1') -Stage decide -Arch x64 -Out (Join-Path $out 'lab') -Attempt $case[1] -First $first 6>&1 | Out-String
            Assert ($LASTEXITCODE -eq 0) 'the decision must end cleanly whatever the first attempt left'
            Assert ((Get-Content $env:GITHUB_OUTPUT -Raw).Trim() -eq "go=$($case[2])") "attempt $($case[1]) after '$($case[0])' did not say go=$($case[2])"
            Assert ($said -notmatch '(?m)^::') 'what the first attempt left reached the job log as a workflow command'
        }
        pwsh -NoProfile -File (Join-Path $PSScriptRoot 'update-lab.ps1') -Stage decide -Arch x64 -Out (Join-Path $out 'lab') -Attempt 3 *> $null
        Assert ($LASTEXITCODE -ne 0) 'a third attempt was accepted'
    }
    finally { $env:GITHUB_OUTPUT = $was; Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction SilentlyContinue }
}

Check 'the update lab harness reads a version from the running process''s own folder, and never from one older than the offer' {
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'update-lab.ps1'), [ref]$null, [ref]$null)
    foreach ($f in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Get-LabProcess', 'Read-LabVersion', 'Wait-Lab' }, $false)) {
        . ([scriptblock]::Create($f.Extent.Text))
    }
    # A stand-in under its own name, so nothing here can be taken for the product.
    $installDir = Join-Path ([IO.Path]::GetTempPath()) "update-lab-test-$([guid]::NewGuid().ToString('N'))"
    $folder = Join-Path $installDir 'current'
    $null = New-Item -ItemType Directory $folder
    $image = Join-Path $folder $(if ($IsWindows) { 'lab-standin.exe' } else { 'lab-standin' })
    Copy-Item $(if ($IsWindows) { Join-Path $env:SystemRoot 'System32\ping.exe' } else { (Get-Command sleep -CommandType Application | Select-Object -First 1).Source }) $image
    Set-Content (Join-Path $folder 'sq.version') '<package><metadata><version>1.2.3</version></metadata></package>'
    $before = (Get-Date).ToUniversalTime().AddSeconds(-1)
    $process = if ($IsWindows) { Start-Process $image -ArgumentList '-n', '60', '127.0.0.1' -PassThru -WindowStyle Hidden } else { Start-Process $image -ArgumentList '60' -PassThru }
    try {
        Assert (Wait-Lab 20 { @(Get-LabProcess 'lab-standin').Count -eq 1 }) 'the stand-in was not found under the installation'
        Assert ((Read-LabVersion 'lab-standin' $before '1.0.0') -eq '1.2.3') 'the version of the folder the process runs from was not read'
        Assert ((Read-LabVersion 'lab-standin' (Get-Date).ToUniversalTime().AddMinutes(1) '1.0.0') -eq '1.0.0') 'a process older than the offer was taken to run what was offered'
        Remove-Item (Join-Path $folder 'sq.version')
        Assert ((Read-LabVersion 'lab-standin' $before '1.0.0') -eq '') 'a folder that names no version was given one'
        Assert ((Read-LabVersion 'lab-standin-absent' $before '1.0.0') -eq '') 'a process that does not run was given a version'
        $elsewhere = $installDir; $installDir = Join-Path $elsewhere 'other'
        Assert (@(Get-LabProcess 'lab-standin').Count -eq 0) 'a process outside the installation was counted'
        $installDir = $elsewhere
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Assert (-not (Wait-Lab 1 { throw 'cannot look' } 6>$null)) 'a look that fails must be a no'
        Assert ($clock.Elapsed.TotalSeconds -lt 10) 'a wait outlasted its bound'
    }
    finally {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $null = $process.WaitForExit(10000)
        Remove-Item -LiteralPath $installDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

exit ($failures ? 1 : 0)
