using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.AgentEnvelope;

namespace AgentBridge.Host.Lite;

// S12b (#5658): agent.send --expects-reply writes the S12a reply marker before delivery. The store opens on first use so a damaged
// or locked marker file refuses that send instead of stopping the host.
public sealed class ReplyMarkers(string profileFolder, Func<string?> account, TimeProvider? time = null) : IDisposable
{
    readonly Lock gate = new();
    ReplyExpectations? store;

    internal Guid Expect(AgentCredential caller, string machine, string addressee)
    {
        if (account() is not { Length: > 0 } bound)
        {
            throw new InvalidOperationException("refused: replyUnbound: this host has no signed-in account to bind a reply marker to; nothing was sent");
        }
        var incarnation = Incarnation?.Invoke(caller) ?? new SessionProcess(caller.RootPid, caller.RootStartUtc);
        try { return Open().Expect(bound, caller.Session, incarnation, machine, addressee).Correlation; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("refused: replyMarkerUnwritable: the reply marker could not be written; nothing was sent", e);
        }
    }

    // #7509 gpt P1: the asker's incarnation a reply is later claimed against (the receive path supplies the session's discovered process).
    // Null: the credential's root, as before. A headless session's credential is rooted at its keeper while its session runs as the keeper's
    // Copilot child, so the host binds the proven runtime incarnation instead (ProvenIncarnation).
    internal Func<AgentCredential, SessionProcess>? Incarnation { get; set; }

    // The caller's session's discovered process when it is a proven descendant of the credential's root (pid and start time, within a
    // second, as discovery and the process table read them separately); otherwise the root itself, so nothing unproven is ever bound and
    // the claim's exact-incarnation fence is unchanged: a restarted runtime or a process outside the root's tree still refuses. Headless
    // credentials only (their launch id is the provisional one): a console credential is rooted at the session's own process, and binds it.
    internal static SessionProcess ProvenIncarnation(AgentCredential caller, Func<string, SessionProcess?> discovered, Func<int, AgentBridge.Local.ProcessAncestry> ancestry)
    {
        var root = new SessionProcess(caller.RootPid, caller.RootStartUtc);
        if (caller.RootPid <= 0 || !AgentCredentials.Provisional(caller.LaunchId) || discovered(caller.Session) is not { StartedAt: { } at } process || process.Id == caller.RootPid) { return root; }
        static bool Near(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= TimeSpan.FromSeconds(1);
        try
        {
            var chain = ancestry(process.Id).Processes;
            return chain is [var self, ..] && self.Id == process.Id && self.StartedAt is { } own && Near(own, at)
                && chain.Skip(1).Any(p => p.Id == caller.RootPid && p.StartedAt is { } started && Near(started, caller.RootStartUtc)) ? process : root;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return root; }
    }

    internal bool NotSent(Guid correlation) => Open().NotSent(correlation);

    internal string? Claim(Guid correlation, VerifiedEnvelope reply, Func<string, SessionProcess?> process, bool replay = false)
    {
        if (account() != reply.Body.Account || reply.Body.Principal.Kind != "agent") { return "replyMarkerBinding"; }
        try
        {
            var body = reply.Body;
            return Open().Claim(correlation, Guid.Parse(body.Request), body.Account, body.Principal.Machine,
                body.Principal.Session, body.Target.Session ?? "", process, replay);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { return "replyMarkerUnwritable"; }
    }

    internal bool Release(Guid correlation, VerifiedEnvelope reply)
    {
        try { return Open().Release(correlation, Guid.Parse(reply.Body.Request)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return false; }
    }
    // #6430: production settlement goes through this wrapper; the receive path supplies evidence attributed to the exact
    // delivered request, never a transport ACK or a generic Working event.
    internal bool Delivered(Guid correlation, ReplyEvidence evidence) => Open().Delivered(correlation, evidence);
    internal bool Observe(Guid correlation, ReplyEvidence evidence, AgentBridge.Protocol.SessionStatus status) =>
        Open().Observe(correlation, evidence, status);

    internal TimeSpan? Ttl { get; init; }
    internal int? MaxBytes { get; init; }

    ReplyExpectations Open()
    {
        lock (gate) { return store ??= new ReplyExpectations(profileFolder, time ?? TimeProvider.System, Ttl, MaxBytes ?? int.MaxValue); }
    }

    public void Dispose()
    {
        lock (gate) { store?.Dispose(); }
    }
}
