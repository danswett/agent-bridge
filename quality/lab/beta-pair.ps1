#Requires -Version 7
# Only the disposable published-installer acceptance runner calls this; tests replace the IO.
function New-BetaProcess($File, $Arguments, $Environment, $Processes) {
    if ($IsWindows) {
        $Environment = $Environment.Clone(); $Environment.BETA_CHILD_COMMAND = @{ File = $File; Arguments = @($Arguments) } | ConvertTo-Json -Compress
        $Arguments = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'beta-child.ps1'))
        $File = Join-Path $PSHOME 'pwsh.exe'
    }
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    foreach ($a in $Arguments) { $info.ArgumentList.Add("$a") }
    foreach ($n in $Environment.Keys) { $info.Environment[$n] = $Environment[$n] }
    foreach ($n in 'GH_TOKEN', 'GITHUB_TOKEN', 'ACTIONS_RUNTIME_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_URL') {
        $null = $info.Environment.Remove($n)
    }
    $p = [Diagnostics.Process]::new()
    $p.StartInfo = $info
    $Processes.Add($p)
    if (-not $p.Start()) { throw 'acceptance process did not start' }
    return $p
}

function Invoke-BetaCommand($File, $Arguments, $Environment, $Processes, $Seconds = 120) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $p = New-BetaProcess $File $Arguments $Environment $Processes
    $stdout = $p.StandardOutput.ReadToEndAsync()
    $stderr = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($Seconds * 1000)) { throw 'acceptance command timed out' }
    $remaining = [int][Math]::Max(0, $Seconds * 1000 - $clock.ElapsedMilliseconds)
    if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), $remaining)) {
        throw 'acceptance output drain timed out'
    }
    if ($p.ExitCode -ne 0) { throw "acceptance command failed (exit $($p.ExitCode))" }
    $null = $stderr.GetAwaiter().GetResult()
    return $stdout.GetAwaiter().GetResult()
}

function Read-BetaReady($Process) {
    $line = $Process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(60000)) { throw 'relay readiness timed out' }
    $value = $line.GetAwaiter().GetResult()
    # No non-loopback endpoint, path, userinfo or redirect is an acceptance relay.
    if ($value -cnotmatch '^READY relay=(http://127\.0\.0\.1:[1-9][0-9]{0,4})$') { throw 'relay readiness line is invalid' }
    $uri = [uri]$Matches[1]
    if ($uri.Port -gt 65535) { throw 'relay readiness port is invalid' }
    return $uri.AbsoluteUri.TrimEnd('/')
}

function Read-BetaHealth($Relay) {
    Invoke-RestMethod "$Relay/healthz" -TimeoutSec 5 -MaximumRedirection 0
}

function Assert-BetaIsolation($HostExe) {
    $dll = Join-Path (Split-Path $HostExe) 'AgentBridge.Transport.dll'
    if (-not (Test-Path -LiteralPath $dll)) { throw 'installed host profile isolation cannot be verified' }
    $bytes = [IO.File]::ReadAllBytes($dll)
    $even = [Text.Encoding]::Unicode.GetString($bytes)
    $odd = [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
    if (-not ($even.Contains('AGENT_BRIDGE_PROFILE_ROOT') -or $odd.Contains('AGENT_BRIDGE_PROFILE_ROOT'))) {
        throw 'installed host does not support isolated profiles'
    }
}

# serve also scans agent-ha-bridge's registration folders (SessionSourceOptions.ForCurrentUser),
# which no flag moves. The host gets a scratch TMP/TEMP, but its profile root cannot be redirected,
# so any registration there or in this temp folder could bring machine sessions into acceptance.
function Assert-BetaRegistrations($UserHome = [Environment]::GetFolderPath('UserProfile'), $Temp = [IO.Path]::GetTempPath()) {
    foreach ($root in [IO.Path]::Combine($UserHome, '.agent-ha-bridge', 'runtime'), $Temp) {
        foreach ($agent in 'agent-bridge-claude', 'agent-bridge-codex') {
            if (Test-Path -LiteralPath (Join-Path $root $agent)) { throw 'external agent registrations are present' }
        }
    }
}

# Only these fixed, path-free reasons are reported; anything else (system text, child output) is not.
$script:BetaFailureCodes = @{
    'Beta tag did not resolve to a commit' = 'commit-invalid'
    'installed host profile isolation cannot be verified' = 'isolation-unverifiable'
    'installed host does not support isolated profiles' = 'isolation-unsupported'
    'external agent registrations are present' = 'external-registrations'
    'acceptance process did not start' = 'process-start-failed'
    'acceptance command timed out' = 'command-timeout'
    'acceptance output drain timed out' = 'output-drain-timeout'
    'relay readiness timed out' = 'ready-timeout'
    'relay readiness line is invalid' = 'ready-invalid'
    'relay readiness port is invalid' = 'ready-invalid'
    'acceptance relay was not empty and healthy' = 'relay-occupied'
    'relay or installed host exited before presence' = 'process-exited'
    'installed host presence timed out' = 'presence-timeout'
}

function Get-BetaFailureCode($Exception) {
    if ($Exception -is [OperationCanceledException]) { return 'cancelled' }
    $message = "$($Exception.Message)"
    if ($message -cmatch '^acceptance command failed \(exit (-?[0-9]{1,10})\)$') { return "command-exit-$($Matches[1])" }
    if ($script:BetaFailureCodes.ContainsKey($message)) { return $script:BetaFailureCodes[$message] }
    return 'unexpected'
}

function New-BetaIdentity($Root) {
    $folder = Join-Path $Root 'default'
    $null = New-Item -ItemType Directory $folder
    # A fresh software test key avoids creating a persistent TPM key on the runner.
    $key = [Security.Cryptography.ECDiffieHellman]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $p = $key.ExportParameters($true)
        @{ d = [Convert]::ToHexString($p.D); x = [Convert]::ToHexString($p.Q.X); y = [Convert]::ToHexString($p.Q.Y) } |
            ConvertTo-Json -Compress | Set-Content (Join-Path $folder 'key.json')
    }
    finally { $key.Dispose() }
}

function Invoke-BetaPair($HostExe, $Commit, $RepositoryRoot, [int]$WaitSeconds = 60) {
    $processes = [Collections.Generic.List[object]]::new()
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "beta-pair-$([guid]::NewGuid().ToString('N'))"
    $failure = $null
    $stage = 'input and installed-host isolation'
    $result = [ordered]@{ result = 'FAIL'; detail = '' }
    try {
        if ($Commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Beta tag did not resolve to a commit' }
        Assert-BetaIsolation $HostExe
        Assert-BetaRegistrations
        $null = New-Item -ItemType Directory $scratch
        $source = Join-Path $scratch 'source'
        $null = New-Item -ItemType Directory $source
        $archive = Join-Path $scratch 'source.tar'
        $empty = @{}
        $stage = 'Beta source fetch and extraction'
        $null = Invoke-BetaCommand 'git' @('-C', $RepositoryRoot, 'fetch', '--no-tags', 'origin', $Commit) $empty $processes
        $null = Invoke-BetaCommand 'git' @('-C', $RepositoryRoot, 'archive', '--format=tar', "--output=$archive", $Commit) $empty $processes
        $null = Invoke-BetaCommand 'tar' @('-xf', $archive, '-C', $source) $empty $processes
        $project = [IO.Path]::Combine($source, 'tools', 'AgentBridge.AcceptRelay')
        $buildEnv = @{
            DOTNET_CLI_HOME = (Join-Path $scratch 'dotnet-home')
            DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'; DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
            DOTNET_NOLOGO = '1'; DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
        }
        $stage = 'Beta relay build'
        $null = Invoke-BetaCommand 'dotnet' @('build', $project, '-c', 'Release', '--nologo',
            '-nodeReuse:false', '-p:UseSharedCompilation=false') $buildEnv $processes 300
        $dll = [IO.Path]::Combine($project, 'bin', 'Release', 'net10.0', 'accept-relay.dll')
        $stage = 'relay readiness'
        $relayProcess = New-BetaProcess 'dotnet' @($dll, 'serve', '--port', '0') $buildEnv $processes
        $relayError = $relayProcess.StandardError.ReadToEndAsync()
        $relay = Read-BetaReady $relayProcess
        $relayOutput = $relayProcess.StandardOutput.ReadToEndAsync()
        $before = Read-BetaHealth $relay
        if ($before.ok -ne $true -or $before.online -ne 0) { throw 'acceptance relay was not empty and healthy' }
        $identity = Join-Path $scratch 'identity'
        $stage = 'temporary identity creation'
        New-BetaIdentity $identity
        $hostTemp = Join-Path $scratch 'temp'
        $null = New-Item -ItemType Directory $hostTemp
        $hostEnv = @{ AGENT_BRIDGE_PROFILE_ROOT = $identity; TMP = $hostTemp; TEMP = $hostTemp }
        $stage = 'installed-host sign-in'
        $null = Invoke-BetaCommand $HostExe @('sign-in', '--relay', $relay) $hostEnv $processes 60
        $agentHome = Join-Path $scratch 'agents'
        $null = New-Item -ItemType Directory $agentHome
        $stage = 'installed-host serve and bounded presence'
        $hostProcess = New-BetaProcess $HostExe @('serve', '--relay', $relay, '--name', 'beta-acceptance',
            '--copilot-home', $agentHome, '--claude-home', $agentHome, '--codex-home', $agentHome) $hostEnv $processes
        $hostOutput = $hostProcess.StandardOutput.ReadToEndAsync()
        $hostError = $hostProcess.StandardError.ReadToEndAsync()
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($clock.Elapsed.TotalSeconds -lt $WaitSeconds) {
            if ($relayProcess.HasExited -or $hostProcess.HasExited) { throw 'relay or installed host exited before presence' }
            $health = Read-BetaHealth $relay
            if ($health.ok -eq $true -and $health.online -eq 1) {
                $result.result = 'PASS'
                $result.detail = "Beta source $Commit; installed host signed in and present on the empty loopback relay"
                break
            }
            Start-Sleep -Milliseconds 250
        }
        if ($result.result -ne 'PASS') { throw 'installed host presence timed out' }
    }
    catch { $failure = "Beta pairing failed during $stage ($(Get-BetaFailureCode $_.Exception))" }
    finally {
        for ($i = $processes.Count - 1; $i -ge 0; $i--) {
            $p = $processes[$i]
            try {
                if ($p.StartInfo -and -not $p.HasExited) { $p.Kill($true); if (-not $p.WaitForExit(10000)) { throw 'process cleanup timed out' } }
            }
            catch { $failure = 'acceptance process cleanup failed' }
            finally {
                try { $p.Dispose() } catch { $failure = 'acceptance process disposal failed' }
            }
        }
        try { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force } }
        catch { $failure = 'acceptance scratch cleanup failed' }
        if ($failure) { $result.result = 'FAIL'; $result.detail = $failure }
    }
    return $result
}
