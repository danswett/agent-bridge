using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// CallerGuard and scoped credentials govern pipe ops; script management is the host command line or the app's confirmed press (docs/protocol/local-pipe.md).
public static class LocalApi
{
    // Management ops that only read.
    static readonly HashSet<string> Reads = [HostOps.Status, HostOps.Subscribe, HostOps.RosterStats, AgentBridge.Local.Updates.HostUpdateOps.Proof];

    // Session ops that act as the person.
    static readonly HashSet<string> Acts =
        [Ops.SessionAnswer, Ops.SessionReply, Ops.SessionStop, Pauses.Op, Ops.AttachmentStart, Ops.AttachmentChunk, Ops.AttachmentDiscard, LaunchProtocol.Launch];

    // What an agent's hello offers: reading only.
    static readonly HashSet<string> AgentCapabilities = [Capabilities.SessionsRead, UsageProtocol.Capability];

    public static Func<IProtocolChannel, string, JsonElement, Task<object?>> Handler(SessionService sessions, HostControl control, ICallerGuard callers, Action<string>? log = null,
        RemoteAuthorization? authorization = null, AgentCredentials? credentials = null, AgentBridge.Host.Lite.ILiteSender? lite = null, AgentBridge.Host.Fleet.FleetList? fleet = null,
        AgentAuditLog? audit = null, TimeProvider? auditTime = null, AgentPipeLaunch? agentLaunch = null,         SamePcPinHandoff? samePcPin = null, AgentPipeLaunch? grantLaunch = null, FleetStopCommands? fleetStop = null, FleetResumeCommands? fleetResume = null,
        AgentBridge.Host.Lite.FleetRemoteLaunchSender? remoteLaunch = null, ScriptAdmission? scriptAdmission = null, ClaudeApprovalWait? approvalWait = null,
        Func<string, JsonElement, Func<bool>, object>? priority = null, Func<JsonElement, object>? inbox = null, InboxReadOps? mailbox = null, AgentBridge.Host.Lite.ReplyMarkers? replyMarkers = null, KeeperRegisterOp? keeperRegister = null, KeeperSessionOp? keeperSession = null, KeeperAttentionOp? keeperAttention = null, KeeperQuestionOp? keeperQuestion = null,
        HostMeter? meter = null, MachineLoadReads? loadReads = null, KeeperChannels? keeperTurns = null, TurnCancelOp? turnCancel = null, Func<JsonElement, object>? clearEnded = null) =>
                Handler(sessions, control, callers, log, authorization, credentials,
                    lite is null || credentials is null ? lite : new AgentBridge.Host.Lite.LiteSendLimits(lite, credentials), fleet, audit, new RefusalAudits(auditTime ?? TimeProvider.System), agentLaunch, samePcPin, grantLaunch, fleetStop, fleetResume, remoteLaunch, scriptAdmission, approvalWait, priority, inbox, mailbox, replyMarkers, keeperRegister, keeperSession, keeperAttention, keeperQuestion, meter, loadReads, keeperTurns, turnCancel, clearEnded);

    static Func<IProtocolChannel, string, JsonElement, Task<object?>> Handler(SessionService sessions, HostControl control, ICallerGuard callers, Action<string>? log,
        RemoteAuthorization? authorization, AgentCredentials? credentials, AgentBridge.Host.Lite.ILiteSender? lite, AgentBridge.Host.Fleet.FleetList? fleet,
        AgentAuditLog? audit, RefusalAudits refusals, AgentPipeLaunch? agentLaunch, SamePcPinHandoff? samePcPin, AgentPipeLaunch? grantLaunch, FleetStopCommands? fleetStop, FleetResumeCommands? fleetResume,
        AgentBridge.Host.Lite.FleetRemoteLaunchSender? remoteLaunch, ScriptAdmission? scriptAdmission, ClaudeApprovalWait? approvalWait,
        Func<string, JsonElement, Func<bool>, object>? priority, Func<JsonElement, object>? inbox, InboxReadOps? mailbox, AgentBridge.Host.Lite.ReplyMarkers? replyMarkers,
        KeeperRegisterOp? keeperRegister, KeeperSessionOp? keeperSession, KeeperAttentionOp? keeperAttention, KeeperQuestionOp? keeperQuestion, HostMeter? meter, MachineLoadReads? loadReads, KeeperChannels? keeperTurns, TurnCancelOp? turnCancel, Func<JsonElement, object>? clearEnded) => async (channel, op, data) =>
    {
        try
        {
            if (op != LaunchProtocol.Launch || credentials?.Of(channel)?.FleetLaunch != true)
            { credentials?.CheckScriptOperation(channel, op, log); }
        }
        catch (InvalidOperationException e)
        {
            AuditScriptAction(credentials?.ScriptPrincipal(channel), op, "refused", audit, e.Message);
            throw;
        }
        // The update observer may ask for a switch's restart (bound by the host to the pending transaction) and read the
        // host's proof of its start (#8403), and nothing else, other reads included. A launch keeps its own audited refusal
        // below; a handler built without a guard classifies no one.
        ICallerGuard? guard = callers;
        if (op != LaunchProtocol.Launch && op != AgentBridge.Local.Updates.HostUpdateOps.Proof
            && !(op == HostOps.Restart && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("switch", out _))
            && guard?.Classify(channel) is { Kind: CallerKind.UpdateObserver } observer)
        {
            throw Refuse(op, observer, "the update observer may only restart the host for a switch", log);
        }
        if (op == LaunchProtocol.Launch && credentials?.IsScriptConnection(channel) == true)
        {
            InvalidOperationException FleetRefusal(string why)
            {
                var refusal = Refuse(op, callers.Classify(channel), why, log);
                AuditScriptAction(credentials.ScriptPrincipal(channel), op, "refused", audit, refusal.Message);
                return refusal;
            }
            if (data.ValueKind != JsonValueKind.Object || System.Text.Encoding.UTF8.GetByteCount(data.GetRawText()) > LaunchProtocol.MaxRequest
                || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
                || data.EnumerateObject().Any(p => p.Name is not ("request" or "agent" or "workspace" or "permissions"
                    or "model" or "effort" or "context" or "prompt" or "role" or "sessionRole" or "displayRole" or "fleetName" or "mcpProfiles")))
            { throw FleetRefusal("fleet launch contains unsupported fields or exceeds its size limit"); }
            LaunchRequest request;
            try { request = data.Deserialize<LaunchRequest>(ProtocolJson.Options) ?? throw new ArgumentException("fleet launch needs a request"); }
            catch (JsonException) { throw FleetRefusal("fleet launch needs a valid request"); }
            string? Refusal() => credentials.Of(channel) is not { } script ? "the script credential is no longer live"
                : callers.Classify(channel, fresh: true).Kind == CallerKind.Agent ? "fleet launch is refused inside an agent session"
                : credentials.FleetGrant.CheckLaunch(script, (channel as LocalChannel)?.Peer?.Ancestry ?? ProcessAncestry.Unknown, request);
            if (Refusal() is { } reason) { throw FleetRefusal(reason); }
            var live = credentials.Of(channel) ?? throw FleetRefusal("the script credential is no longer live");
            AuditScriptAction(credentials.PrincipalOf(live), op, "attempted", audit);
            return await sessions.LaunchFleetAsync(request, credentials.PrincipalOf(live), audit, Refusal,
                actual => credentials.FleetGrant.CheckDispatch(actual, request));
        }
        if (op is "launches.status" or "launches.list") { return sessions.LaunchStatus(data, op == "launches.list"); }
        // B1 (#7696): counts only, for any same-user pipe caller (agents included), as launches.status; never over the relay.
        if (op == HostMeter.Op)
        {
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any()) { throw new ArgumentException($"{op} takes {{}}"); }
            return meter?.Snapshot() ?? throw new InvalidOperationException($"refused: {op} isn't available on this host");
        }
        // read_machine_load (owner, m232): a machine's load for any same-user pipe caller, agents included; another machine's only over
        // the end-to-end channel (MachineLoadReads). A script credential is refused it above, as every op it was not given.
        if (op == MachineLoadReads.Op)
        { return loadReads is null ? throw new InvalidOperationException($"refused: {op} isn't available on this host") : await loadReads.ReadAsync(data); }
        if (op == FleetRoleLaunchSettings.Op)
        {
            var caller = callers.Classify(channel, fresh: true);
            var read = data.ValueKind == JsonValueKind.Object && !data.EnumerateObject().Any();
            var person = caller.Kind == CallerKind.App && credentials?.IsCredentialed(channel) != true;
            var policyReader = read && caller.Kind == CallerKind.Agent && credentials?.Of(channel) is { Kind: "session" } held
                && held.Scope != AgentPolicy.ScopeNone;
            if (channel is not LocalChannel || !person && !policyReader)
            { throw Refuse(op, caller, "person-only: only the local app may change role launch settings; reads need the app or a live session read credential", log); }
            void AuthorizeChange()
            {
                var now = callers.Classify(channel, fresh: true);
                if (now.Kind != CallerKind.App || credentials?.IsCredentialed(channel) == true)
                { throw Refuse(op, now, "person-only: the local app must still authorize the setting change", log); }
            }
            var result = control.RoleLaunchSettings(data, AuthorizeChange);
            if (policyReader && credentials?.Of(channel) is null)
            { throw Refuse(op, caller, "the credential is no longer live", log); }
            return result;
        }
        if (op == HostOps.FleetRoles)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (channel is not LocalChannel || caller.Kind != CallerKind.App || credentials?.IsCredentialed(channel) == true)
            { throw Refuse(op, caller, "person-only: only the person in the local app may read or change the role catalog", log); }
            return control.FleetRoles(data, () =>
            {
                var now = callers.Classify(channel, fresh: true);
                if (now.Kind != CallerKind.App || credentials?.IsCredentialed(channel) == true)
                { throw Refuse(op, now, "person-only: the local app must still authorize the catalog change", log); }
            });
        }
        if (op == HostOps.AgentSwitches)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (channel is not LocalChannel || caller.Kind != CallerKind.App || credentials?.IsCredentialed(channel) == true)
            { throw Refuse(op, caller, "person-only: only the person in the local app may change the agent switches", log); }
            return control.AgentSwitches(data, () =>
            {
                var now = callers.Classify(channel, fresh: true);
                if (now.Kind != CallerKind.App || credentials?.IsCredentialed(channel) == true)
                { throw Refuse(op, now, "person-only: the local app must still authorize the change", log); }
            });
        }
        if (op == FleetWorkerSettings.Op)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (channel is not LocalChannel || caller.Kind != CallerKind.App || credentials?.Of(channel) is not null)
            { throw Refuse(op, caller, "only the local app may read or change workspace fleet workers", log); }
            return control.WorkspaceFleetWorkers(data);
        }
        if (op is SessionWindows.Show or SessionInput.Clear or SessionHeadless.Op or SessionQueueActions.Op)
        {
            var caller = callers.Classify(channel, fresh: true);
            // Convert to headless also from the person's own terminal (agent-bridge-host fleet headless), as session.stop is.
            // IsCredentialed, not Of: an expired or revoked credential never makes its pipe the person's (#10090 review).
            if (channel is not LocalChannel || credentials?.IsCredentialed(channel) == true
                || !(caller.Kind == CallerKind.App || op == SessionHeadless.Op && caller.Kind == CallerKind.HostCli))
            {
                throw Refuse(op, caller, op switch
                {
                    SessionInput.Clear => "clearing an input box is for the person in the app",
                    SessionQueueActions.Op => "acting on a queued message is for the person in the app",
                    SessionHeadless.Op => "converting a session to headless is for the person in the app",
                    _ => "showing a session window is for the person in the app",
                }, log);
            }
        }
        if (op == HostOps.WorkspaceAdd)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (channel is not LocalChannel || caller.Kind != CallerKind.App || credentials?.Of(channel) is not null)
            { throw Refuse(op, caller, "person-only: only the person in the local app may approve a folder", log); }
            return control.WorkspaceAdd(data);
        }
        if (op is HostOps.WorkspaceList or HostOps.WorkspaceRemove)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (channel is not LocalChannel || caller.Kind != CallerKind.App || credentials?.Of(channel) is not null)
            { throw Refuse(op, caller, "person-only: only the person in the local app may see or remove an approved folder", log); }
            return op == HostOps.WorkspaceList ? control.WorkspaceList() : control.WorkspaceRemove(data);
        }
        if (op == SamePcPinProtocol.Op)
        {
            // Ruling item 3 (#3450): the person's signed-in app on this machine, never an agent, script, CLI or relay peer.
            var caller = callers.Classify(channel, fresh: true);
            if (samePcPin is null || channel is not LocalChannel || caller.Kind != CallerKind.App || credentials?.Of(channel) is not null)
            { throw Refuse(op, caller, "only the signed-in app on this machine may hand this host its roster root", log); }
            return await samePcPin.HandleAsync(data, CancellationToken.None);
        }
        if (op is "scripts.add" or "scripts.revoke" or "scripts.grant-fleet" or "scripts.revoke-fleet" or "scripts.list" or "scripts.confirm")
        { return Cli.ScriptCredentialCommands.Handle(channel, op, data, callers, credentials, audit); }
        // #6873: the fleet flags are the person's, from the app or the person's own host command line; never an agent, script or credential.
        bool FleetPerson(Caller caller) => channel is LocalChannel local && credentials?.IsCredentialed(channel) != true && (caller.Kind == CallerKind.App
            || caller.Kind == CallerKind.HostCli && GrantCommands.PersonInvocation(local.Peer?.Ancestry ?? ProcessAncestry.Unknown,
                () => KnownAgents.Running(new AgentBridge.Host.Core.Processes.SystemProcessInspector())));
        if (op == AgentBridge.Host.Lite.FleetFlags.SetOp)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (sessions.FleetFlags is not { } flags || !FleetPerson(caller)) { throw Refuse(op, caller, "person-only: only the person in the app or at the host command line may set the fleet flags", log); }
            return flags.Handle(data);
        }
        // #9062 B2d: the same person writes any session's assignment; a session's own credential, only its own (FleetAssign).
        if (op == AgentBridge.Host.Fleet.FleetAssign.Op)
        {
            return fleet?.Assign is { } assign ? assign.Handle(channel, data, FleetPerson(callers.Classify(channel, fresh: true)))
                : throw new InvalidOperationException($"refused: {op} isn't available on this host");
        }
        // #8568 item 4: clearing ended sessions' inbox rows is the person's, from their own terminal (agent-bridge-host inbox clear-ended),
        // gated as fleet headless and session.stop: a local, uncredentialed host CLI that is not inside an agent. Not PersonInvocation, which
        // needs a desktop-shell parent and so refuses the person's terminal; the CLI also refuses an agent and needs a typed confirmation.
        if (op == HostInbox.ClearEndedOp)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (clearEnded is null || channel is not LocalChannel || credentials?.IsCredentialed(channel) == true || caller.Kind != CallerKind.HostCli)
            { throw Refuse(op, caller, "person-only: clearing ended sessions' inbox rows is for the person at the host command line", log); }
            return clearEnded(data);
        }
        // The person's inbox commands (#5868) take the same gate; `inbox` stays null until the mailbox is activated (#5865).
        if (op is "priority.issue" or "priority.revoke" or MailboxPersonCommands.Op)
        {
            bool Person() => channel is LocalChannel local && callers.Classify(channel, fresh: true).Kind == CallerKind.HostCli
                && credentials?.IsCredentialed(channel) != true && GrantCommands.PersonInvocation(
                    local.Peer?.Ancestry ?? ProcessAncestry.Unknown, () => KnownAgents.Running(new AgentBridge.Host.Core.Processes.SystemProcessInspector()));
            if (!Person() || (op == MailboxPersonCommands.Op ? inbox is null : priority is null))
            { throw Refuse(op, callers.Classify(channel), "person-invoked host CLI required", log); }
            return op == MailboxPersonCommands.Op ? inbox!(data) : priority!(op, data, Person);
        }
        // The scheduled-task launcher (#3305 S1a): judged by the host with the hello rule, from its own process chain, never by what it says about itself.
        if (op is ScriptAdmission.AdmitOp or ScriptAdmission.FinishedOp)
        {
            if (scriptAdmission is null || channel is not LocalChannel caller) { throw new InvalidOperationException("refused: refused"); }
            return scriptAdmission.Handle(op, data, caller.Peer?.Ancestry ?? ProcessAncestry.Unknown);
        }
        if (op is AgentProtocol.Adopt or AgentProtocol.Revoke or AgentProtocol.Credential)
        {
            if (credentials is null || !OperatingSystem.IsWindows() || channel is not LocalChannel local)
            {
                throw new InvalidOperationException($"refused: {op} isn't available on this host");
            }
            if (op == AgentProtocol.Credential)
            {
                if (credentials.Of(channel) is not null) { throw new InvalidOperationException("refused: this connection already has an agent credential"); }
                var claim = credentials.Claim(local.Peer?.Ancestry ?? ProcessAncestry.Unknown);
                if (claim is not { Token: { } token, Credential: { } issued }) { throw new InvalidOperationException($"refused: {claim.Refusal}"); }
                return new AgentCredentialResult(token, credentials.PrincipalOf(issued), issued.Scope, issued.ExpiresAt);
            }
            var person = callers.Classify(channel, fresh: true);
            if (credentials.IsCredentialed(channel) || person.Kind is not (CallerKind.App or CallerKind.HostCli))
            {
                throw Refuse(op, person, "adopting a session, or ending its adoption, is for the person at this machine, from the app or the host's own command line", log);
            }
            try
            {
                if (credentials.Problem is not null) { throw new InvalidOperationException("refused: the credential store is unavailable"); }
                if (op == AgentProtocol.Revoke)
                {
                    var revoke = data.Deserialize<AgentRevokeRequest>(ProtocolJson.Options);
                    if (string.IsNullOrEmpty(revoke?.Session) || !AgentCredentials.ValidSession(revoke.Session))
                    { throw new ArgumentException("agent.revoke needs a valid session"); }
                    var live = sessions?.ProcessOf(revoke.Session);
                    var revoked = credentials.Revoke(revoke.Session, $"revoked by a person ({person.Description})", live);
                    if (credentials.Problem is not null) { throw new InvalidOperationException("refused: the credential store is unavailable"); }
                    return new AgentRevokeResult(revoke.Session, revoked);
                }
                var adopt = data.Deserialize<AgentAdoptRequest>(ProtocolJson.Options);
                if (string.IsNullOrEmpty(adopt?.Session)) { throw new ArgumentException("agent.adopt needs a session"); }
                if (sessions.ProcessForAdoption(adopt.Session) is not { Id: > 0, StartedAt: { } started } process)
                {
                    throw new InvalidOperationException("refused: the host has no running process for that session to adopt");
                }
                var adoption = credentials.Adopt(adopt.Session, process.Id, started, adopt.Scope ?? AgentProtocol.ScopeRead,
                    preserveExisting: person.Kind == CallerKind.App);
                if (credentials.Problem is not null) { throw new InvalidOperationException("refused: the credential store is unavailable"); }
                return new AgentAdoptResult(adoption.Session, adoption.Scope, adoption.ExpiresAt);
            }
            catch (JsonException) { throw new ArgumentException($"{op} needs a session"); }
            catch (ArgumentException e) { throw new InvalidOperationException($"refused: {e.Message}"); }
        }
        if (op == DisplayTitles.Op)
        {
            var caller = callers.Classify(channel, fresh: true);
            var credentialed = credentials?.IsCredentialed(channel) == true;
            // Phase 1 (#6382): with agents.restrictions off, a session holding a live agent credential may set a title too.
            if (credentialed ? sessions.RestrictionsOff?.Invoke() != true || credentials!.Of(channel) is not { Kind: "session" } live || !credentials.IsLive(live)
                : caller.Kind is not (CallerKind.App or CallerKind.HostCli))
            { throw Refuse(op, caller, "only the person in the app or host command line may set a display title", log); }
            return await sessions.HandleAsync(channel, op, data);
        }
        if (op == Fleet.FleetNames.Op)
        {
            var caller = callers.Classify(channel, fresh: true);
            if (caller.Kind is not (CallerKind.App or CallerKind.HostCli))
            {
                throw Refuse(op, caller, "only the app or host command line may set a fleet name", log);
            }
            return await sessions.RenameFleetSessionAsync(data, fleet?.WarningRoster, channel.Closed);
        }
            if (op == ClaudeApprovalWait.Op)
            {
                if (approvalWait is null || credentials is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: approval.wait isn't available on this host"); }
                return await approvalWait.HandleAsync(credentials, callers, channel, data);
            }
            if (op == AgentBridge.Host.Lite.LiteAgentSend.Op)
            {
                var attempted = false;
                bool Append(AgentAuditEntry entry, string? text) { attempted = true; return audit?.Append(entry, text) == true; }
                try { return await AgentBridge.Host.Lite.LiteAgentSend.HandleAsync(credentials, lite, channel, data, appendAttempt: Append, replies: replyMarkers); }
                catch (Exception) when (!attempted && credentials?.ScriptPrincipal(channel) is not null)
                {
                    AuditScriptAction(credentials.ScriptPrincipal(channel), op, "refused", audit);
                    throw;
                }
            }
            if (op == AgentBridge.Host.Lite.LiteAgentReceipt.Op) { return await AgentBridge.Host.Lite.LiteAgentReceipt.HandleAsync(credentials, (lite is AgentBridge.Host.Lite.LiteSendLimits limited ? limited.Inner : lite) as AgentBridge.Host.Lite.ILiteReceipts, channel, data, appendAttempt: audit is null ? null : audit.Append); }
            // Chief ruling (A), Dec 15: the person in the local app (never an agent, script or credentialed connection) reads fleet.list and
            // fleet.find too, read-only, so the Fleet page is built from the roster; the same projection, paging and audit.
            bool PersonRead() => channel is LocalChannel && credentials?.IsCredentialed(channel) != true && callers.Classify(channel, fresh: true).Kind == CallerKind.App;
            if (op == AgentBridge.Host.Fleet.FleetList.Op) { return await (fleet ?? new AgentBridge.Host.Fleet.FleetList(credentials, null)).HandleAsync(channel, data, auditLog: audit, person: PersonRead()); }
            if (op == AgentBridge.Host.Fleet.FleetList.FindOp) { return await (fleet ?? new AgentBridge.Host.Fleet.FleetList(credentials, null)).FindAsync(channel, data, auditLog: audit, person: PersonRead()); }
            if (op == AgentBridge.Host.Fleet.RoleSeatSelfClaim.Op)
            { return fleet?.SeatClaim is { } seatClaim ? await seatClaim.HandleAsync(channel, data) : throw new InvalidOperationException($"refused: {op} isn't available on this host"); }
            if (op is InboxReadOps.Read or InboxReadOps.Commit or InboxReadOps.Unread) { return InboxReadOps.Handle(mailbox, channel, op, data, log); }
            // Headless launch (L1a-2b): the keeper is identified by the pipe itself, so no credential is asked for here.
            if (op == KeeperRegisterOp.Op)
            {
                if (keeperRegister is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: keeper.register isn't available on this host"); }
                return await keeperRegister.HandleAsync(channel, data);
            }
            if (op == KeeperSessionOp.Op)
            {
                if (keeperSession is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: keeper.session isn't available on this host"); }
                return keeperSession.Handle(channel, data);
            }
            if (op == KeeperAttentionOp.Op)
            {
                if (keeperAttention is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: keeper.attention isn't available on this host"); }
                return keeperAttention.Handle(channel, data);
            }
            if (op == KeeperQuestionOp.Op)
            {
                if (keeperQuestion is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: keeper.question isn't available on this host"); }
                return keeperQuestion.Handle(channel, data);
            }
            if (op == AgentBridge.Inbox.Keeper.KeeperTurnReport.Op)
            {
                if (keeperTurns is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: keeper.turn isn't available on this host"); }
                return keeperTurns.Report(channel, data, DateTimeOffset.UtcNow);
            }
            if (op == AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Op)
            {
                if (keeperTurns is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: keeper.end-result isn't available on this host"); }
                return keeperTurns.EndResult(channel, data);
            }
            // The person's app, or a live lead session's own credential; never a worker, a script or the CLI.
            if (op == TurnCancelOp.Op)
            {
                if (turnCancel is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: turn.cancel isn't available on this host"); }
                var canceller = callers.Classify(channel, fresh: true);
                if (canceller.Kind == CallerKind.App) { return turnCancel.Handle(null, data, DateTimeOffset.UtcNow); }
                if (canceller.Kind == CallerKind.Agent && credentials?.Of(channel) is { Kind: "session" } lead && credentials.IsLive(lead) && sessions.IsLead(lead))
                { return turnCancel.Handle(lead.Session, data, DateTimeOffset.UtcNow); }
                throw Refuse(op, canceller, "cancelling another session's turn is for the person or a lead", log);
            }
            if (op == InboxReadOps.Register)
            { return InboxReadOps.HandleRegister(mailbox, channel, data, mailbox is null ? null : credentials?.Of(channel) is { Kind: "session" } held ? held.Session : null, log); }
            // Pipe only, and Windows only for now (§3.4): a relay channel never reaches this handler.
            if (op == AgentProtocol.Hello)
            {
                if (credentials is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: agent.hello isn't available on this host"); }
                AgentHelloRequest request;
                try { request = data.Deserialize<AgentHelloRequest>(ProtocolJson.Options) ?? throw new ArgumentException("agent.hello needs a token"); }
                catch (JsonException) { throw new ArgumentException("agent.hello needs a token"); }
                var ancestry = (channel as LocalChannel)?.Peer?.Ancestry ?? ProcessAncestry.Unknown;
                if (request.Token is null) { return HelloByAncestry(credentials, sessions, callers, audit, log, channel, ancestry); }
                var scriptPrincipal = credentials.ScriptPrincipal(request.Token);
                var decision = credentials.Check(request.Token, ancestry, agentCaller: callers.Classify(channel, fresh: true).Kind == CallerKind.Agent);
                if (decision.Accepted is not { } credential)
                {
                    AuditScriptAction(scriptPrincipal, op, "refused", audit);
                    log?.Invoke($"local pipe: refused agent.hello: {decision.Refusal}");
                    throw new InvalidOperationException($"refused: {decision.Refusal}");
                }
                AuditScriptAction(scriptPrincipal, op, "accepted", audit);
                return credentials.Accept(channel, credential);
            }
            // The credential this connection said hello with, judged again; no data is read and no token is answered.
            if (op == AgentProtocol.Renew)
            {
                if (credentials is null || !OperatingSystem.IsWindows()) { throw new InvalidOperationException("refused: agent.renew isn't available on this host"); }
                var caller = (channel as LocalChannel)?.Peer?.Ancestry ?? ProcessAncestry.Unknown;
                var renewal = credentials.Renew(channel, caller, held => AuditAgentAction(credentials, held, op, credentials.PrincipalOf(held), "attempted", audit));
                if ((renewal.Renewed || renewal.Refusal is not null) && credentials.PrincipalOn(channel) is { } on) { AuditRenewal(on, renewal.Renewed ? "accepted" : "refused", audit, log); }
                if (renewal.Credential is not { } extended) { throw new InvalidOperationException($"refused: {renewal.Refusal}"); }
                return new AgentRenewResult(credentials.PrincipalOf(extended), extended.Scope, extended.ExpiresAt, renewal.Renewed);
            }
        // Managing a machine from another device (#801) is for the relay alone. Refused here for
        // every caller, the app included, so nothing on this machine, an agent least of all, can
        // reach it, and the #67 guard below stays exactly as it was.
        if (ManageProtocol.IsOp(op))
        {
            throw Refuse(op, callers.Classify(channel), ManageService.ThroughTheRelay, log);
        }
        if (op.StartsWith("host.", StringComparison.Ordinal))
        {
            if (!Reads.Contains(op) && callers.Classify(channel, fresh: true) is { Kind: not CallerKind.App } caller
                && !(caller.Kind == CallerKind.HostCli && op == HostOps.Restart)
                // The update observer only for a switch's restart, which the host binds to the pending transaction.
                && !(caller.Kind == CallerKind.UpdateObserver && op == HostOps.Restart && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("switch", out _))
                && !(op == HostOps.UpdateReport && callers.IsUpdateReporter(channel)))
            {
                throw Refuse(op, caller, op is HostOps.UpdateReport or HostOps.UpdateDepart
                    ? $"only the {Product.App} beside this host reports its updates, and takes other devices' presses of Install"
                    : caller.Kind == CallerKind.Agent
                    ? $"stopping, restarting, signing in, changing settings and reading the relay account are for the person, from the {Product.App}"
                    : $"only the {Product.App} beside this host may stop, restart, sign in, change settings or read the relay account", log);
            }
            if (authorization is not null && op.StartsWith("host.peers.", StringComparison.Ordinal)) { return authorization.Manage(op, data); }
            return await control.HandleAsync(channel, op, data);
        }
        // The update observer is anything else of the user's here: it may ask only for a switch's restart.
        if (op == LaunchProtocol.Launch && callers.Classify(channel, fresh: true) is { Kind: CallerKind.Other or CallerKind.UpdateObserver } untraced)
        {
            const string why = "untraceableCaller: launching sessions requires the app or the host's own command line";
            AuditRefusal("unknown:local", [], op, data, audit, why, refusals);
            throw Refuse(op, untraced, why, log);
        }
        if (op == Ops.SessionAnswer && credentials?.Of(channel) is { } answering)
        {
            // Refusals must not copy arbitrary answer fields into the audit trail.
            var target = AnswerAuditTarget(data);
            AuditAgentAction(credentials, answering, op, target, "refused", audit, sessions?.RefusedAnswerGate(target, data));
            throw Refuse(op, new Caller(CallerKind.Agent, credentials.PrincipalOf(answering)),
                "answering, replying, ending and launching sessions are for the person, from the app or a phone", log);
        }
        if (op is FleetStopCommands.Op or FleetEndBatch.Op)
        {
            // Same grant gate as a granted launch: only a live agent session credential, never a script, the app or the CLI.
            var ending = callers.Classify(channel, fresh: true);
            if (fleetStop is null || credentials is null || ending.Kind != CallerKind.Agent || credentials.Of(channel) is not { Kind: "session" } ender)
            { throw Refuse(op, ending, "fleet end needs a live agent session credential", log); }
            Task<FleetEndCommands.TargetRead> ReadTarget(string session, string machine) => FleetEndCommands.ReadTargetAsync(session, machine,
                async (_, query) => fleet is null ? throw new HostErrorException("roster unavailable")
                    : JsonSerializer.SerializeToElement(await fleet.FindAsync(channel, JsonSerializer.SerializeToElement(query, ProtocolJson.Options), auditLog: audit), ProtocolJson.Options));
            if (op == FleetStopCommands.Op) { return await fleetStop.HandleAsync(ender, data, ReadTarget); }
            try
            {
                if (ProtocolJson.ByteCount(data) > 16384) { throw new JsonException("batch too large"); }
                FleetEndCommands.BatchObject(data, "request", "grant", "sessions", "target", "chiefOverride");
                var batch = data.Deserialize<FleetEndBatchRequest>(FleetEndCommands.BatchJson) ?? throw new JsonException("missing batch");
                var targets = AgentBridge.Protocol.FleetEndBatchRequest.Create(batch.Sessions);
                return await fleetStop.HandleBatchAsync(ender, batch with { Sessions = targets.Sessions }, ReadTarget);
            }
            catch (JsonException) { throw Refuse(op, ending, "fleet end batch needs a valid bounded request", log); }
        }
        if (op == FleetResumeCommands.Op)
        {
            // Only a live agent session credential, as for fleet.end; the handler decides whether it is a coordinator's.
            var resuming = callers.Classify(channel, fresh: true);
            if (fleetResume is null || credentials is null || resuming.Kind != CallerKind.Agent || credentials.Of(channel) is not { Kind: "session" } coordinator)
            { throw Refuse(op, resuming, "fleet resume needs a live agent session credential", log); }
            return await fleetResume.HandleAsync(coordinator, data);
        }
        if (grantLaunch is not null && op is LaunchProtocol.Launch or FleetLaunchCommands.WatchOp && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("grant", out _)
            && credentials is { } grantIssuer && callers.Classify(channel, fresh: true) is { Kind: CallerKind.Agent } granted
            && grantIssuer.Of(channel) is { Kind: "session" } grantee)
        {
            if (!grantIssuer.IsLive(grantee)) { throw Refuse(op, granted, "the credential is no longer live", log); }
            if (op == FleetLaunchCommands.WatchOp && FleetGrantLaunch.TryParse(data)?.WatchUntil is null)
            { throw new ArgumentException("fleet.launch.watch needs a grantless launch and watchUntil"); }
            if (op == LaunchProtocol.Launch && FleetGrantLaunch.TryParse(data) is { Target: "auto" } automatic && sessions.FleetAutoLaunch is { } placement)
            { return await placement.RunAsync(grantee, automatic); }
            // G9c2: a target that is another host goes to the remote sender (one signed send, no HA); anything else stays local.
            if (remoteLaunch is not null && FleetGrantLaunch.TryParse(data) is { } named && remoteLaunch.IsRemote(named.Target))
            {
                using var stop = new CancellationTokenSource();
                var sending = remoteLaunch.SendAsync(grantee, named, stop.Token);
                if (named.WatchUntil is not null)
                {
                    await Task.WhenAny(sending, channel.Closed);
                    if (channel.Closed.IsCompleted) { stop.Cancel(); }
                }
                return await sending;
            }
            return await grantLaunch.LaunchGrantedAsync(grantee, data, channel.Closed);
        }
        if (op is LaunchProtocol.Launch or LaunchProtocol.Options
            && callers.Classify(channel).Kind == CallerKind.Agent)
        {
            if (credentials is { } store && store.Of(channel) is { Kind: "session" } launchReader
                && launchReader.Scope != AgentPolicy.ScopeNone)
            {
                // With the durable record, its outcome answers a repeat (AgentPipeLaunch), not the launcher's memory.
                if (op == LaunchProtocol.Launch && agentLaunch is null
                    && sessions.ReplayAgentLaunch(data, store.PrincipalOf(launchReader)) is { } replay)
                {
                    var result = await replay;
                    if (store.IsLive(launchReader)) { return result; }
                    throw Refuse(op, callers.Classify(channel), "the credential is no longer live", log);
                }
                if (op == LaunchProtocol.Options)
                {
                    var offered = await sessions.HandleAsync(channel, op, data);
                    if (!store.IsLive(launchReader)) { throw Refuse(op, callers.Classify(channel), "the credential is no longer live", log); }
                    if (offered is not LaunchOptions choices) { throw Refuse(op, callers.Classify(channel), "launch options are unavailable", log); }
                    return store.LaunchGate.ProjectOptions(choices);
                }
            }
            if (op == LaunchProtocol.Options)
            { throw Refuse(op, callers.Classify(channel), "a live session read credential is required", log); }
        }
        if ((agentLaunch ?? (op == LaunchWatch.Op ? grantLaunch : null)) is { } launchRecords
            && op is AgentPipeLaunch.StatusOp or LaunchWatch.Op)
        {
            var asking = callers.Classify(channel, fresh: true);
            if (asking.Kind != CallerKind.Agent || credentials?.Of(channel) is not { Kind: "session" } statusReader || !credentials.IsLive(statusReader))
            { throw Refuse(op, asking, "a live session read+reply+launch credential is required", log); }
            return op == LaunchWatch.Op ? await launchRecords.WatchAsync(statusReader, data, channel.Closed) : launchRecords.Status(statusReader, data);
        }
        if (agentLaunch is not null && op == LaunchProtocol.Launch && credentials is { } launchIssuer
            && callers.Classify(channel, fresh: true) is { Kind: CallerKind.Agent } launching && launchIssuer.Of(channel) is { Kind: "session" } launcher)
        {
            if (!launchIssuer.IsLive(launcher)) { throw Refuse(op, launching, "the credential is no longer live", log); }
            return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("grant", out _) ? await agentLaunch.LaunchGrantedAsync(launcher, data, channel.Closed)
                : await agentLaunch.LaunchAsync(launcher, data);
        }
        if (Acts.Contains(op) && callers.Classify(channel, fresh: op == Ops.SessionReply) is { Kind: CallerKind.Agent } agent)
        {
            const string why = "answering, replying, ending and launching sessions are for the person, from the app or a phone";
            if (op is LaunchProtocol.Launch or Ops.SessionStop or Pauses.Op && credentials?.Of(channel) is { } credential)
            {
                // A pause is a stop to the audit log, as when it is taken (StopAudit).
                AuditRefusal(credentials, credential, op == Pauses.Op ? Ops.SessionStop : op, data, audit, why, refusals);
            }
            throw Refuse(op, agent, why, log);
        }
        // A fleet launch (its body names a grant, empty when grantless, or a target) is taken only by the grant paths above. One that took none
        // of them (its caller not seen as an agent with a live session credential) is refused: never started here as a plain launch with its
        // target, name and role dropped and no fleet record or receipt.
        if (op is LaunchProtocol.Launch or FleetLaunchCommands.WatchOp && data.ValueKind == JsonValueKind.Object
            && (data.TryGetProperty("grant", out _) || data.TryGetProperty("target", out var aimed) && aimed.ValueKind != JsonValueKind.Null))
        {
            const string why = "fleetUnrouted: a fleet launch needs a live agent session credential; nothing was started";
            var aiming = callers.Classify(channel, fresh: true);
            if (FleetGrantLaunch.TryParse(data) is not { } refused) { throw Refuse(op, aiming, why, log); }
            log?.Invoke($"local pipe: refused {op} from {aiming.Description}: fleetUnrouted");
            return FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), refused, "scope");
        }
        // What a device says it shows decides whether the person is using it, and a device in use
        // holds back the person's pushes (#1190): an agent saying it would silence them.
        if (op == Ops.SessionsFocus && callers.Classify(channel) is { Kind: CallerKind.Agent } focused)
        {
            throw Refuse(op, focused, "telling the host the person is using the app is for the person, from the app or a phone", log);
        }
        // A whole past conversation of every session, words the person pasted into other sessions
        // included, is more than an agent reading the latest exchange needs, until agents have a
        // principal of their own (design §5.5, #45; docs/protocol/v1-history.md).
        if (op is HistoryProtocol.Op or ThumbnailProtocol.Op or QuestionProtocol.Op && callers.Classify(channel) is { Kind: CallerKind.Agent } reader)
        {
            throw Refuse(op, reader, op == QuestionProtocol.Op
                ? "reading a session's whole question is for the person, from the app or a phone"
                : "reading a session's history is for the person, from the app or a phone", log);
        }
        if (op == Ops.SessionGet && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("include", out var include) && include.ValueKind == JsonValueKind.String && include.GetString() == "queue"
            && callers.Classify(channel) is { Kind: CallerKind.Agent } queueReader)
        {
            throw Refuse(op, queueReader, "reading pending messages is for the person, from the app or a phone", log);
        }
        var replyCaller = op == Ops.SessionReply && channel is LocalChannel && credentials?.Of(channel) is null
            ? callers.Classify(channel, fresh: true).Kind : CallerKind.Other;
        ReplyIntent ReplyIntentNow() => replyCaller is (CallerKind.App or CallerKind.HostCli)
            && !channel.Closed.IsCompleted && credentials?.Of(channel) is null
            && callers.Classify(channel, fresh: true).Kind == replyCaller ? ReplyIntent.Steer : ReplyIntent.Unknown;
        // #7699: a host with a mailbox tells an inbox reader when to register, so the reader need not poll.
        string[] Signals() => mailbox is not null && channel is LocalChannel ? [InboxReadOps.SignalCapability] : [];
        // Shaped inside the service, so hello.changed compares what this caller is told (#651).
        return await sessions.HandleAsync(channel, op, data, hello => callers.Classify(channel).Kind switch
        {
            CallerKind.App => hello with { Capabilities = [.. hello.Capabilities.Where(c => c is not (SessionWindows.Capability or SessionInput.Capability or SessionHeadless.Capability or SessionQueueActions.DiscardCapability or SessionQueueActions.PromoteCapability or SessionQueueActions.DeliverCapability)
                || channel is LocalChannel && credentials?.IsCredentialed(channel) != true), HostOps.Capability, HostOps.WorkspacesCapability,
                .. credentials is not null && OperatingSystem.IsWindows() ? new[] { AgentProtocol.AdoptCapability, HostOps.ScriptCredentialsCapability } : [],
                .. control.HasAgentReadiness ? new[] { HostOps.AgentReadinessCapability } : [],
                .. control.HasAgentSetup ? new[] { HostOps.AgentSetupCapability, HostOps.AgentMcpSetupCapability, HostOps.AgentMcpMultiAgentSetupCapability } : [],
                .. control.HasAgentInstall ? new[] { HostOps.AgentInstallCapability } : [],
                .. control.HasAgentVerification ? new[] { HostOps.AgentVerificationCapability } : [],
                .. control.HasAgentSignIn ? new[] { HostOps.AgentSignInCapability } : []] },
            CallerKind.Agent => hello with { Capabilities = [.. hello.Capabilities.Where(AgentCapabilities.Contains),
                .. credentials is not null && OperatingSystem.IsWindows() ? new[] { AgentProtocol.AncestryHelloCapability } : [], .. Signals()] },
            _ => hello with { Capabilities = [.. hello.Capabilities.Where(c => c is not (SessionWindows.Capability or SessionInput.Capability or SessionHeadless.Capability or SessionQueueActions.DiscardCapability or SessionQueueActions.PromoteCapability or SessionQueueActions.DeliverCapability)), .. Signals()] },
        }, actionAudit: op is (LaunchProtocol.Launch or Ops.SessionAnswer or Ops.SessionStop or Pauses.Op or SessionQueueActions.Op)
            && callers.Classify(channel).Kind is (CallerKind.App or CallerKind.HostCli) ? audit : null,
            replyIntent: op == Ops.SessionReply ? ReplyIntentNow : null,
            // A pipe that ever said hello with a credential is never the person's, even once it expired or was revoked (#8477 review).
            untracedAnswer: op == Ops.SessionAnswer && channel is LocalChannel
                ? () => credentials?.IsCredentialed(channel) == true || callers.Classify(channel, fresh: true).Kind == CallerKind.Other : null,
            // question.input: the person in the app or host command line only, never an agent, a credential or an untraced caller.
            // IsCredentialed, not Of: a credential that expired or was revoked never makes its pipe the person's (#8481 review).
            personNow: () => channel is LocalChannel && credentials?.IsCredentialed(channel) != true && callers.Classify(channel).Kind is CallerKind.App or CallerKind.HostCli);
    };

    internal sealed class RefusalAudits(TimeProvider time)
    {
        public TimeProvider Time { get; } = time;
        public Dictionary<string, (long At, int Written, int Suppressed, long Last)> Windows { get; } = new(StringComparer.Ordinal);
    }

    static void AuditRefusal(AgentCredentials credentials, AgentCredential caller, string op, JsonElement data, AgentAuditLog? audit, string why, RefusalAudits refusals)
        => AuditRefusal(credentials.PrincipalOf(caller), caller.Chain, op, data, audit, why, refusals);

    internal static void AuditRefusal(string principal, string[] chain, string op, JsonElement data, AgentAuditLog? audit, string why, RefusalAudits refusals)
    {
        lock (refusals.Windows)
        {
            var now = refusals.Time.GetTimestamp();
            // Fixed hours start at the first successful record; expired principals consume no memory.
            foreach (var stale in refusals.Windows.Where(w => refusals.Time.GetElapsedTime(w.Value.At, now) >= TimeSpan.FromHours(1)).Select(w => w.Key).ToArray())
            { refusals.Windows.Remove(stale); }
            var state = refusals.Windows.GetValueOrDefault(principal, (At: now, Written: 0, Suppressed: 0, Last: now));
            var summary = state.Written >= 60;
            if (summary)
            {
                if (state.Suppressed < int.MaxValue) { state.Suppressed++; }
                refusals.Windows[principal] = state;
                if (refusals.Time.GetElapsedTime(state.Last, now) < TimeSpan.FromMinutes(1)) { return; }
            }
            string? Field(string name)
            {
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) { return null; }
                try { return v.GetString(); }
                catch (InvalidOperationException) { return null; } // An unpaired surrogate is not a usable field.
            }
            // A refused request is unvalidated: never copy arbitrary text as an id into the audit.
            var request = Guid.TryParse(Field("request"), out var r) ? r.ToString("D") : Guid.NewGuid().ToString("D");
            var target = op == LaunchProtocol.Launch ? "local" : Guid.TryParse(Field("id"), out var id) ? id.ToString("D") : "unknown";
            var reason = summary ? $"{state.Suppressed} additional launch or stop attempts were refused" : why;
            var entry = new AgentAuditEntry("local", request, principal, chain, op, target, "refused", reason);
            bool written;
            try { written = audit?.Append(entry, !summary && op == LaunchProtocol.Launch ? Field("prompt") : null) == true; }
            catch (Exception) { throw AuditUnavailable(); }
            if (!written) { throw AuditUnavailable(); }
            refusals.Windows[principal] = (state.At, Math.Min(60, state.Written + 1), 0, now);
        }
    }

    static InvalidOperationException AuditUnavailable() =>
        new("refused: auditUnwritable: the agent audit log could not be written; nothing was launched or stopped");

    static string AnswerAuditTarget(JsonElement data)
    {
        try
        {
            return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var session) ? session.ToString("D") : "unknown";
        }
        catch (InvalidOperationException) { return "unknown"; }
    }

    internal static void AuditAgentAction(AgentCredentials credentials, AgentCredential caller, string op, string target, string outcome, AgentAuditLog? audit, GateAuditMetadata? gate = null)
    {
        var entry = new AgentAuditEntry("local", Guid.NewGuid().ToString("D"), credentials.PrincipalOf(caller), caller.Chain, op, target, outcome, Gate: gate);
        bool written;
        try { written = audit?.Append(entry) == true; }
        catch (Exception) { throw AgentActionAuditUnavailable(); }
        if (!written) { throw AgentActionAuditUnavailable(); }
    }

    static void AuditRenewal(string principal, string outcome, AgentAuditLog? audit, Action<string>? log)
    {
        try { if (audit?.Append(new("local", Guid.NewGuid().ToString("D"), principal, [], AgentProtocol.Renew, principal, outcome)) == true) { return; } }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        log?.Invoke($"local pipe: the audit row for agent.renew ({outcome}) for {principal} could not be written");
    }

    // A tokenless agent.hello (#7427): attributed to the one live Copilot session whose process is among the caller's ancestors, or pending
    // while a Copilot CLI in the chain has not been discovered yet. A new incarnation's record is audited before it is used.
    static object HelloByAncestry(AgentCredentials credentials, SessionService sessions, ICallerGuard callers, AgentAuditLog? audit, Action<string>? log,
        IProtocolChannel channel, ProcessAncestry ancestry)
    {
        var decision = credentials.Attribute(ancestry, sessions.CopilotProcesses(), agentCaller: callers.Classify(channel, fresh: true).Kind == CallerKind.Agent,
            audit is null ? null : c => audit.Append(new AgentAuditEntry("local", Guid.NewGuid().ToString("D"), credentials.PrincipalOf(c), [], AgentProtocol.Hello,
                "credential", "accepted", "attributed by process ancestry")));
        if (decision.RetryAfterMs is { } retry) { return new AgentHelloPending(retry); }
        if (decision.Accepted is not { } credential)
        {
            log?.Invoke($"local pipe: refused tokenless agent.hello: {decision.Refusal}");
            throw new InvalidOperationException($"refused: {decision.Refusal}");
        }
        return credentials.Accept(channel, credential);
    }

    static void AuditScriptAction(string? principal, string op, string outcome, AgentAuditLog? audit, string? refusal = null)
    {
        if (principal is null) { return; }
        // Unknown operation names are untrusted content, not safe audit fields.
        var entry = new AgentAuditEntry("local", Guid.NewGuid().ToString("D"), principal, [],
            AgentCredentials.ScriptOperation(op), "credential", outcome);
        bool written;
        try { written = audit?.Append(entry) == true; }
        catch (Exception) { throw AgentActionAuditUnavailable(refusal); }
        if (!written) { throw AgentActionAuditUnavailable(refusal); }
    }

    static InvalidOperationException AgentActionAuditUnavailable(string? refusal = null) =>
        new("refused: auditUnwritable: the agent audit log could not be written; nothing was done"
            + (refusal is null ? "" : $"; {refusal}"));

    static InvalidOperationException Refuse(string op, Caller caller, string why, Action<string>? log)
    {
        log?.Invoke($"local pipe: refused {op} from {caller.Description}");
        return new InvalidOperationException($"refused: this connection is from {caller.Description}; {why}");
    }
}

// One host per profile on a machine: a lock file in the profile's folder, held for the life of
// the process and let go by the OS however it ends. A host restarting itself starts the one
// that replaces it only after letting go (HostHandover).
public sealed class HostLock : IDisposable
{
    readonly FileStream file;

    HostLock(FileStream file) { this.file = file; }

    public static HostLock? TryAcquire(string folder, TimeSpan wait, string name = "host.lock")
    {
        var path = Path.Combine(folder, name);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try { return new HostLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(250); }
            catch (IOException) { return null; }
        }
    }

    public void Dispose() => file.Dispose();
}

// host.restart (#239): the replacement is started once this host has finished stopping, every
// disposal done and its lock let go, never when the restart is asked for. It was started at once
// and waited 15 s for the lock, while the old host's shutdown could take far longer (a usage
// monitor's disposal alone waits up to 90 s for a probe): the replacement gave up, the old host
// exited, and the restart ended with no host at all, which nothing brings back until sign-in
// (#106). Started this late it finds the lock free, so a restart ends with exactly one host: this
// one is no longer serving, and a host something else started meanwhile keeps the lock and the
// replacement stands back. A host that fails on its way out still hands over.
public sealed class HostHandover
{
    int requested;

    HostHandover() { }

    public bool Requested => Volatile.Read(ref requested) == 1;

    // Asked for by host.restart, before the host is told to stop.
    public void Request() => Volatile.Write(ref requested, 1);

    // Run by the logon task's launcher (#106).
    public bool Supervised { get; private init; }

    bool checkStop;

    // Whether the app stopped this host while it was starting, which no pipe could tell it (#106's
    // review): the app's Stop leaves the launcher's stop marker, and a host the launcher started is
    // to look for it once its pipe is open, always (#986: a host that skipped the look resumed
    // agents that outlive it). So is a host its launcher could not vouch for, one started outside
    // the launcher's kill-on-close job or under a launcher the app cannot find by its record
    // (HostLauncherContract.CheckStopVariable, #420's review), and its replacement. Never for a
    // host started any other way (by hand, after the app's Stop), which the marker does not concern.
    public bool StoppedFromTheApp(string profileFolder) =>
        (Supervised || checkStop) && File.Exists(Path.Combine(profileFolder, HostLauncherContract.StopMarker));

    public static async Task<int> RunAsync(Func<HostHandover, Task<int>> serve, Action<bool> startReplacement, bool supervised = false, bool checkStop = false)
    {
        var handover = new HostHandover { Supervised = supervised, checkStop = checkStop };
        try
        {
            var code = await serve(handover);
            // Under the logon task's launcher (#106) the launcher starts the replacement, and keeps
            // watching it: one this host started would be watched by nothing.
            return handover.Requested && supervised ? HostLauncherContract.Restart : code;
        }
        finally
        {
            // A supervised host that fails on its way out ends as a crash instead, which the
            // launcher starts again too.
            if (handover.Requested && !supervised) { startReplacement(checkStop); }
        }
    }
}
