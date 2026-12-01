#Requires -Version 7
# Offline checks of tools/agents/reply-session.ps1 against a throwaway fake Home Assistant on localhost (#1634):
# it prints 'sent' (exit 0) only when the host said 'delivered' for its own request id, exits 3 when the host refused
# or said nothing, three rapid sends to one node all arrive once, in order, and only a session id or node id is a target
# (#4745). Nothing here reaches a real Home Assistant.
$ErrorActionPreference = 'Stop'
# The script prefers the User-scope token to this process's, so a run on a developer's machine would send their real token
# to the fake. The tests run a copy with that one read removed, and run nothing if it cannot be removed.
$source = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'reply-session.ps1') -Raw
$copy = $source -replace "\[Environment\]::GetEnvironmentVariable\([^)]*'User'\)", '$null'
if ($copy -ceq $source -or $copy -match 'GetEnvironmentVariable') { throw 'the User-scope token read could not be removed; nothing was run' }
$script = Join-Path ([IO.Path]::GetTempPath()) "reply-session-under-test-$([Guid]::NewGuid().ToString('N')).ps1"
Set-Content -LiteralPath $script -Value $copy
$node = 'agent_bridge_0123456789abcdef'
$other = 'agent_bridge_fedcba9876543210'
$failures = 0

function Assert([bool]$Ok, [string]$Name) {
    if ($Ok) { "ok   $Name" } else { "FAIL $Name"; $script:failures++ }
}

$port = Get-Random -Minimum 20000 -Maximum 40000
# Status is the session's status sensor: a delivered reply starts a turn, so it moves to 'working' (#150).
# Moves = $false keeps it still, as a session whose box never took the reply.
$fake = [hashtable]::Synchronized(@{ Mode = 'deliver'; Slot = $null; Ack = $null; Delivered = [System.Collections.ArrayList]::new(); Stop = $false
    Status = 'idle'; StatusChanged = '2026-11-10T08:00:00+00:00'; Moves = $true; FlipTo = $null; Rids = [System.Collections.ArrayList]::new()
    # What the state list answers (the session roster), every request made, and every node Send was pressed on.
    Roster = '[]'; RosterCode = 200; Calls = [System.Collections.ArrayList]::new(); Pressed = [System.Collections.ArrayList]::new() })
$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add("http://127.0.0.1:$port/")
$listener.Start()

$server = Start-ThreadJob -ArgumentList $listener, $fake -ScriptBlock {
    param($listener, $fake)
    while ($listener.IsListening) {
        try { $ctx = $listener.GetContext() } catch { break }
        $path = $ctx.Request.Url.AbsolutePath -replace '^/api/', ''
        $body = [IO.StreamReader]::new($ctx.Request.InputStream).ReadToEnd()
        [void]$fake.Calls.Add($path)
        $out = @{}
        $raw = $null
        if ($path -eq 'states') { $raw = $fake.Roster; $ctx.Response.StatusCode = $fake.RosterCode }
        elseif ($path -eq 'services/script/agent_bridge_reply_payload') {
            $fake.Slot = ($body | ConvertFrom-Json).payload | ConvertFrom-Json
        }
        elseif ($path -eq 'services/button/press') {
            # The host takes whatever is in the single slot when Send is pressed.
            [void]$fake.Pressed.Add((($body | ConvertFrom-Json).entity_id -replace '^button\.|_submit$', ''))
            $slot = $fake.Slot
            # A status change that is not a turn, such as background agents finishing, made as Send is pressed.
            if ($fake.FlipTo) { $fake.Status = $fake.FlipTo; $fake.StatusChanged = [DateTime]::UtcNow.ToString('o') }
            if ($slot -and $fake.Mode -eq 'deliver' -and $fake.Rids.Contains($slot.rid)) {
                # As the host does: a rid it already delivered is re-acked as a duplicate, and nothing is typed.
                $fake.Ack = @{ rid = $slot.rid; outcome = 'delivered'; duplicate = $true; at = [DateTime]::UtcNow.Ticks }
            }
            elseif ($slot -and $fake.Mode -eq 'deliver') {
                [void]$fake.Delivered.Add($slot.text); [void]$fake.Rids.Add($slot.rid)
                $fake.Ack = @{ rid = $slot.rid; outcome = 'delivered'; at = [DateTime]::UtcNow.Ticks }
                if ($fake.Moves) { $fake.Status = 'working'; $fake.StatusChanged = [DateTime]::UtcNow.ToString('o') }
            }
            elseif ($slot -and $fake.Mode -eq 'stuck-enter') {
                # The incident's first reply: typed, but the box changed before its Enter (ReplyService).
                $fake.Ack = @{ rid = $slot.rid; outcome = 'unconfirmed'; at = [DateTime]::UtcNow.Ticks; error = "the reply was typed into Copilot's input box, but the box changed before its Enter, so it was not sent and its words are still in the box" }
            }
            elseif ($slot -and $fake.Mode -eq 'unconfirmed') {
                $fake.Ack = @{ rid = $slot.rid; outcome = 'unconfirmed'; at = [DateTime]::UtcNow.Ticks; error = 'the session ended before it recorded the reply' }
            }
            elseif ($slot -and $fake.Mode -eq 'refuse') {
                $fake.Ack = @{ rid = $slot.rid; outcome = 'refused'; at = [DateTime]::UtcNow.Ticks; error = 'the session is waiting on a question' }
            }
            elseif ($slot -and $fake.Mode -eq 'refuse-box') {
                $fake.Ack = @{ rid = $slot.rid; outcome = 'refused'; at = [DateTime]::UtcNow.Ticks; error = "something is already typed in Copilot's input box at the machine (364 characters, not shown here); send or clear it there first" }
            }
        }
        # Every node answers, a lookalike's too, so a send that picks the wrong session would go through here.
        elseif ($path -like 'states/sensor.*_reply_payload') {
            $out = @{ state = 'x'; attributes = @{ at = $fake.Slot.at } }
        }
        elseif ($path -like 'states/sensor.*_activity') {
            $attrs = @{}
            if ($fake.Ack) { $attrs.reply_ack = $fake.Ack; if ($fake.Ack.error) { $attrs.error = $fake.Ack.error } }
            $out = @{ state = 'Done'; attributes = $attrs }
        }
        elseif ($path -like 'states/sensor.*_status') {
            $out = @{ state = $fake.Status; last_changed = $fake.StatusChanged; attributes = @{} }
        }
        if ($null -eq $raw) { $raw = $out | ConvertTo-Json -Depth 5 -Compress }
        $bytes = [Text.Encoding]::UTF8.GetBytes([string]$raw)
        $ctx.Response.ContentType = 'application/json'
        $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        $ctx.Response.Close()
    }
}

$env:AGENT_HA_URL = "http://127.0.0.1:$port/api"
$env:AGENT_HA_AGENT_TOKEN = 'test-token-not-real'

function Send([string]$Text, [string]$Rid, [string]$Target = $node) {
    $a = @('-NoProfile', '-File', $script, '-Session', $Target, '-Text', $Text, '-Rid', $Rid, '-AckSeconds', '3', '-SeenPolls', '4', '-Attempts', '1', '-StatusSeconds', '3')
    $out = & pwsh @a 2>&1 | Out-String
    [pscustomobject]@{ Exit = $LASTEXITCODE; Out = $out }
}

try {
    $fake.Mode = 'deliver'
    $r = Send 'hello' 'r-ok'
    Assert ($r.Exit -eq 0 -and $r.Out -match "(?m)^sent to $node") 'a delivered message exits 0 and says sent'

    $fake.Mode = 'refuse'; $fake.Ack = $null
    $r = Send 'too soon' 'r-refused'
    Assert ($r.Exit -eq 3 -and $r.Out -match 'Reply NOT sent' -and $r.Out -match 'waiting on a question' -and $r.Out -notmatch "(?m)^sent to $node") 'a refused message exits 3 and is not reported as sent'

    $fake.Mode = 'silent'; $fake.Ack = $null
    $r = Send 'lost' 'r-lost'
    Assert ($r.Exit -eq 3 -and $r.Out -match 'Reply NOT confirmed' -and $r.Out -notmatch "(?m)^sent to $node") 'a message the host never answers exits 3 after the wait'

    # A reply refused because stale text sits in the input box (#150) is a loud, distinct failure, never exit 0.
    $fake.Mode = 'refuse-box'; $fake.Ack = $null
    $r = Send 'hello' 'r-box'
    Assert ($r.Exit -eq 4 -and $r.Out -match 'do not keep retrying' -and $r.Out -match '364 characters' -and $r.Out -notmatch "(?m)^sent to $node") 'a refusal for text left in the input box exits 4 and says so'

    # The incident's first reply (#150): the host typed it but its Enter never went, so its words sit in the box and
    # block every later reply. That is not "may have arrived" (exit 2): it was not sent, and retrying cannot work.
    $fake.Mode = 'stuck-enter'; $fake.Ack = $null
    $r = Send 'hello' 'r-stuck'
    Assert ($r.Exit -eq 4 -and $r.Out -match 'still in the box' -and $r.Out -match 'do not keep retrying' -and $r.Out -notmatch "(?m)^sent to $node") 'a reply whose Enter never went exits 4, not "may have arrived"'
    $fake.Mode = 'unconfirmed'; $fake.Ack = $null
    $r = Send 'hello' 'r-unconf'
    Assert ($r.Exit -eq 2 -and $r.Out -match 'MAY have been delivered') 'any other unconfirmed reply still exits 2'

    # The host said delivered, but the session's status never moved (#150): treated as not delivered, never exit 0.
    $fake.Mode = 'deliver'; $fake.Ack = $null; $fake.Status = 'idle'; $fake.Moves = $false
    $r = Send 'hello' 'r-still'
    Assert ($r.Exit -eq 5 -and $r.Out -match 'did not show a turn' -and $r.Out -notmatch "(?m)^sent to $node") 'a delivered ack with no status change exits 5 and is not reported as sent'
    # Retrying that reply with its own rid gets the host's duplicate ack: it typed nothing, so it is not "sent" now either.
    $fake.Ack = $null
    $r = Send 'hello' 'r-still'
    Assert ($r.Exit -eq 2 -and $r.Out -match 'already handled rid r-still' -and $r.Out -notmatch "(?m)^sent to $node") 'a retry after exit 5 with the same rid gets a duplicate ack and exits 2, never 0'
    # A status change that is not a turn (background agents finishing as Send is pressed) is not taken as delivery.
    $fake.Ack = $null; $fake.Status = 'agents'; $fake.FlipTo = 'idle'
    $r = Send 'hello' 'r-flip'
    Assert ($r.Exit -eq 5 -and $r.Out -notmatch "(?m)^sent to $node") 'a status change other than a turn is not taken as delivery'
    $fake.FlipTo = $null
    # A turn that came and went between reads still shows: the same state, changed since.
    $fake.Ack = $null; $fake.Status = 'idle'; $fake.FlipTo = 'idle'
    $r = Send 'hello' 'r-blink'
    Assert ($r.Exit -eq 0 -and $r.Out -match "(?m)^sent to $node") 'a turn that came and went before the next read still counts as delivery'
    $fake.FlipTo = $null
    # A session already working cannot show a new turn by its status; the host's delivered ack stands.
    $fake.Status = 'working'; $fake.Ack = $null
    $r = Send 'hello' 'r-busy'
    Assert ($r.Exit -eq 0 -and $r.Out -match "(?m)^sent to $node" -and $r.Out -match 'already working') 'a delivered ack to a session already working exits 0 and says so'
    $fake.Mode = 'deliver'; $fake.Status = 'idle'; $fake.Moves = $true

    # An ack for an earlier send is not this send's outcome.
    $fake.Mode = 'silent'; $fake.Ack = @{ rid = 'someone-else'; outcome = 'delivered' }
    $r = Send 'overwritten' 'r-over'
    Assert ($r.Exit -eq 3 -and $r.Out -notmatch "(?m)^sent to $node") "another sender's ack is not taken as this send's"

    # Retrying a refused rid must not read the old refusal as the retry's outcome.
    $fake.Mode = 'deliver'; $fake.Ack = @{ rid = 'r-retry'; outcome = 'refused'; at = 1; error = 'old refusal' }
    $r = Send 'retry' 'r-retry'
    Assert ($r.Exit -eq 0 -and $r.Out -match '(?m)^sent to') 'a retry with the same rid is judged on the new ack, not the old refusal'
    $fake.Mode = 'silent'; $fake.Ack = @{ rid = 'r-stale'; outcome = 'refused'; at = 1; error = 'old refusal' }
    $r = Send 'retry' 'r-stale'
    Assert ($r.Exit -eq 3 -and $r.Out -match 'NOT confirmed') 'an old refusal for the same rid is not taken as the retry''s outcome'

    # Three rapid sends to one node: each is delivered once, in the order sent.
    $fake.Mode = 'deliver'; $fake.Ack = $null; $fake.Delivered.Clear()
    $procs = foreach ($n in 1..3) {
        $p = Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-File', $script, '-Session', $node, '-Text', "m$n", '-Rid', "rapid-$n", '-AckSeconds', '10', '-SeenPolls', '10', '-Attempts', '1', '-StatusSeconds', '5')
        Start-Sleep -Milliseconds 800
        $p
    }
    $procs | Wait-Process -Timeout 60
    Assert (@($procs | Where-Object { $_.ExitCode -ne 0 }).Count -eq 0) 'three rapid sends all exit 0'
    Assert (($fake.Delivered -join ',') -eq 'm1,m2,m3') 'three rapid sends arrive once each, in order'

    # Only an exact session id or node id is a target (#4745). A name is not an identity, so nothing is looked up from
    # one: whatever the roster would answer, nothing is asked and nothing is sent.
    function Row([string]$Name, [string]$Of = $other) { @{ entity_id = "sensor.${Of}_status"; state = 'idle'; attributes = @{ friendly_name = "$Name Status" } } }
    function Rows([object[]]$Items) { ConvertTo-Json -InputObject @($Items) -Depth 5 -Compress }
    # The halves differ, and the second is the other node, so a node cut from the wrong end of the id shows.
    $guid = '01234567-89ab-cdef-fedc-ba9876543210'
    $one = Rows (Row 'Copilot: SG Team Lead')
    $refused = @(
        @{ Case = 'a title one other session carries'; Target = 'SG Team Lead'; Roster = $one }
        @{ Case = 'a short form of a title'; Target = 'Team Lead'; Roster = $one }
        @{ Case = 'a folder name'; Target = 'some-repo'; Roster = Rows (Row 'Claude: some-repo') }
        @{ Case = 'a name two sessions carry'; Target = 'SG Team Lead'; Roster = Rows (Row 'Copilot: SG Team Lead'), (Row 'Codex: SG Team Lead' $node) }
        @{ Case = 'a name with an empty roster'; Target = 'SG Team Lead'; Roster = '[]' }
        @{ Case = 'a name with a null roster'; Target = 'SG Team Lead'; Roster = 'null' }
        @{ Case = 'a name with an absent roster answer'; Target = 'SG Team Lead'; Roster = '' }
        @{ Case = 'a name with an unreadable roster'; Target = 'SG Team Lead'; Roster = 'not json'; Code = 500 }
        @{ Case = 'a bare 8 hex prefix'; Target = '01234567' }
        @{ Case = 'a bare 16 hex prefix'; Target = '0123456789abcdef' }
        @{ Case = 'a session id without its dashes'; Target = $guid -replace '-', '' }
        @{ Case = 'a cut-off session id'; Target = '01234567-89ab-cdef' }
        @{ Case = 'text before a session id'; Target = "x$guid" }
        @{ Case = 'text after a session id'; Target = "${guid}0" }
        @{ Case = 'a line break after a session id'; Target = "$guid`n" }
        @{ Case = 'a name holding a node id'; Target = "SG $node" }
        @{ Case = 'text after a node id'; Target = "${node}0" }
        @{ Case = 'a line break after a node id'; Target = "$node`n" }
        @{ Case = 'a node id in capitals'; Target = $node.ToUpper() }
    )
    $fake.Status = 'idle'
    foreach ($c in $refused) {
        $fake.Roster = if ($c.ContainsKey('Roster')) { $c.Roster } else { $one }
        $fake.RosterCode = if ($c.Code) { $c.Code } else { 200 }
        $fake.Ack = $null; $fake.Calls.Clear(); $fake.Pressed.Clear()
        $r = Send 'for one session only' "r-$([Guid]::NewGuid().ToString('N'))" $c.Target
        Assert ($r.Exit -eq 1 -and $r.Out -match 'Not sent' -and $r.Out -match 'Names are not looked up' -and $r.Out -notmatch '(?m)^sent to' -and $fake.Calls.Count -eq 0) "$($c.Case) is not sent, and says why (exit $($r.Exit), $($fake.Calls.Count) requests, pressed '$($fake.Pressed -join ',')')"
    }
    # A full session id reaches its own node and no other, in either letter case, whatever the roster calls anyone.
    $fake.Roster = Rows (Row "Copilot: $guid"); $fake.RosterCode = 200
    foreach ($id in $guid, $guid.ToUpper()) {
        $fake.Ack = $null; $fake.Status = 'idle'; $fake.Pressed.Clear()
        $r = Send 'by id' "r-$([Guid]::NewGuid().ToString('N'))" $id
        Assert ($r.Exit -eq 0 -and $r.Out -cmatch "(?m)^sent to $node" -and ($fake.Pressed -join ',') -ceq $node) "the full session id $id reaches only its own node"
    }
}
finally {
    Remove-Item -LiteralPath $script -ErrorAction SilentlyContinue
    $listener.Stop(); $listener.Close()
    Stop-Job $server -ErrorAction SilentlyContinue; Remove-Job $server -Force -ErrorAction SilentlyContinue
    Remove-Item Env:\AGENT_HA_URL, Env:\AGENT_HA_AGENT_TOKEN -ErrorAction SilentlyContinue
}

if ($failures) { "$failures failure(s)"; exit 1 }
'reply-session: all checks passed'
