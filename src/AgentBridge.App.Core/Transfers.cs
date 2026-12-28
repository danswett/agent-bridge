using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// Bringing a session that ended on one of the account's machines to another, and resuming it
// there as a session of its own (docs/protocol/v1-transfer.md, the PWA's pwa/js/transfer.js).
// The app is a person's device, kind "app": it signs a command for the machine the session is on
// (the source), naming it, the session and the machine it goes to (the target), and sends
// session.launch with it to the target, which carries it to the source. The original stays.

// What one of the account's machines offers for a transfer: its resumable sessions, and its
// static key from the channel's handshake, which a command for it is signed for.
public sealed record TransferSource(string HostId, string MachineName, byte[] Key, IReadOnlyList<ResumableSession> Resumable);

// What the account's other machines hand on (Found), and those not heard from (Missing: named on the page as not listed).
// Pending: machines whose kept link was still coming up and could not be asked over a short channel either; not failed, so not named,
// and asked again once their link changes (Copilot review, #8837).
public sealed record TransferSources(IReadOnlyList<TransferSource> Found, IReadOnlyList<(string HostId, string Name)> Missing)
{
    public IReadOnlyList<(string HostId, string Name)> Pending { get; init; } = [];
}

public static class Transfers
{
    // How long a command may be carried out for, as the PWA signs it: the source takes at most ten
    // minutes (TransferProtocol.MaxLifetime).
    public static readonly TimeSpan CommandLifetime = TimeSpan.FromMinutes(5);
    // A transfer waits up to twelve minutes for its outcome, and is resent for up to twenty from
    // its first send: a host taking transfers remembers a launch's outcome for 25 minutes after
    // it settles (v1-transfer.md), so no resend in that time finds it forgotten.
    public static readonly TimeSpan LaunchTimeout = TimeSpan.FromMinutes(12);
    public static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(20);

    // A session.transfer command signed by this device (key) for the source (machinePublic):
    // the body's exact bytes, this device's public key, and the MAC only the two can make.
    public static SignedCommand Sign(P256KeyPair key, byte[] machinePublic, string session, string to, DateTimeOffset now, string request) =>
        SignCommand(key, machinePublic, TransferProtocol.Action, session, to, now, request);

    // Any signed command this device makes (v1-transfer.md, "The signed command"): a transfer, or
    // an answer to a folder-trust question (action launch.trust:<choice>, session the question).
    // question and shown: an escaped approval's confirmation names the question and what was read
    // (#803); nothing else does.
    public static SignedCommand SignCommand(P256KeyPair key, byte[] machinePublic, string action, string session, string to, DateTimeOffset now, string request,
        string? question = null, string? shown = null) =>
        SignBody(key, machinePublic, action, session, to, now, request, CommandLifetime, question, shown);

    // An Update now press (#1159, v1-update.md "The press"), as the PWA's signUpdateNow: for that
    // machine alone, no session, its request only inside, and args binding now, the release shown
    // and what the confirmation showed (accept, absent for one press on a quiet machine). It lives
    // ManageProtocol.MaxLifetime, as every press that manages a machine.
    public static SignedCommand SignUpdateNow(P256KeyPair key, byte[] machinePublic, string release, UpdateBusy? accept, DateTimeOffset now, string request,
        bool uncheckedPolicy = false)
    {
        var machine = Wire.DeviceId(machinePublic);
        var args = JsonSerializer.SerializeToElement(new UpdateNowArgs { Now = true, Release = release, Accept = accept, Unchecked = uncheckedPolicy ? true : null }, ProtocolJson.Options);
        return SignBody(key, machinePublic, UpdateProtocol.NowAction, null, machine, now, request, ManageProtocol.MaxLifetime, args: args);
    }

    // A manage.agents.set press (Phase 1, #6382), as the PWA's: for that machine alone, its args signed inside, living
    // ManageProtocol.MaxLifetime.
    public static SignedCommand SignAgents(P256KeyPair key, byte[] machinePublic, JsonElement args, DateTimeOffset now, string request) =>
        SignBody(key, machinePublic, ManageProtocol.AgentsSet, null, Wire.DeviceId(machinePublic), now, request, ManageProtocol.MaxLifetime, args: args);

    static SignedCommand SignBody(P256KeyPair key, byte[] machinePublic, string action, string? session, string to, DateTimeOffset now, string request,
        TimeSpan lifetime, string? question = null, string? shown = null, JsonElement? args = null)
    {
        var issued = now.ToUnixTimeSeconds();
        var body = JsonSerializer.SerializeToUtf8Bytes(new CommandBody
        {
            V = 1,
            Action = action,
            Request = request,
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(key.Public) },
            Target = new CommandTarget { Machine = Wire.DeviceId(machinePublic), Session = session, Question = question, Shown = shown },
            To = to,
            IssuedAt = issued,
            ExpiresAt = issued + (long)lifetime.TotalSeconds,
            Args = args,
        }, ProtocolJson.Options);
        return new SignedCommand
        {
            Body = BlobFormat.Base64Url(body),
            By = BlobFormat.Base64Url(key.Public),
            Mac = BlobFormat.Base64Url(CommandMac.Of(key, machinePublic, body)),
        };
    }

    // What each machine (by its host id) hands on, from the launch.options its own connection holds (LaunchOptionsCache, #7708): read
    // over that connection only when what it holds is not fresh, all at once; one not answering by the deadline (on that clock) counts as failed. Its key is the one its
    // link's handshake proved, which signing checks (SignTransfer). One whose link is not up, proved no key or does not say it serves is asked over a
    // short channel of its own under the same deadline (Fleet.AskTransferAsync), as the PWA does (transferSourcesOf); one that cannot answer there counts as failed too,
    // unless its kept link is coming up when that ask fails, read then and not before, as it may drop meanwhile: that one is pending, not failed (Copilot review, #8837).
    // progress hears what has answered so far, each time one more machine with sessions answers before the last: a fresh cache at once,
    // so one slow machine never holds back what is already known (Copilot review, #8837).
    // force (Reload) reads every machine again, fresh or not (Copilot review, #9498).
    public static async Task<TransferSources> FromCachesAsync(Fleet fleet, IReadOnlyList<(string HostId, Machine Machine)> machines, TimeSpan deadline, TimeProvider time,
        Action<IReadOnlyList<TransferSource>>? progress = null, bool force = false)
    {
        var (missing, pending) = (new List<(string, string)>(), new List<(string, string)>());
        var asks = machines.Select(async p =>
        {
            var h = p.Machine.Host;
            if (h.State != LinkState.Connected || h.Hello is null || !h.Can(TransferProtocol.ServeCapability) || fleet.TransferKey(p.HostId, h.PeerKey) is not { } key)
            {
                using var cts = new CancellationTokenSource();
                try { return await fleet.AskTransferAsync(p.HostId, p.Machine.Name, deadline, cts.Token).WaitAsync(deadline, time); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    cts.Cancel();
                    lock (missing) { (h.State == LinkState.Connecting ? pending : missing).Add((p.HostId, p.Machine.Name)); }
                    return null;
                }
            }
            var cache = h.LaunchOptionsCache;
            var options = !force && cache.Fresh(h.Can(LaunchProtocol.Notice)) ? cache.Options : null;
            if (options is null)
            {
                using var cts = new CancellationTokenSource(); // a read past the deadline is cancelled, not left running (Copilot review, #8837)
                try
                {
                    var asked = cache.Generation;
                    options = await h.ReadAsync<LaunchOptions>(LaunchProtocol.Options, timeout: deadline, ct: cts.Token).WaitAsync(deadline, time);
                    cache.Offer(options, asked);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    cts.Cancel();
                    cache.Failed();
                    lock (missing) { missing.Add((p.HostId, p.Machine.Name)); }
                    return null;
                }
            }
            List<ResumableSession> resumable = [.. options.Resumable.Where(r => LaunchProtocol.Agents.Contains(r.Launcher))];
            return resumable.Count == 0 ? null : new TransferSource(p.HostId, p.Machine.Name, key, resumable);
        }).ToList();
        List<TransferSource> Answered() => [.. asks.Where(a => a.IsCompletedSuccessfully).Select(a => a.Result).OfType<TransferSource>()];
        var told = 0;
        await SettleAsync(asks, () => { if (Answered() is { Count: var n } so && n > told) { told = n; progress?.Invoke(so); } });
        return new TransferSources(Answered(), missing) { Pending = pending };
    }

    // Waits for every ask, calling `answered` before each wait while one is still running. The running set is captured once per wait,
    // so asks that finish meanwhile never leave Task.WhenAny an empty set to throw on (Copilot review, #8837).
    internal static async Task SettleAsync(IReadOnlyList<Task> asks, Action answered)
    {
        while (asks.Any(a => !a.IsCompleted))
        {
            answered();
            if (asks.Where(a => !a.IsCompleted).ToList() is { Count: > 0 } running) { await Task.WhenAny(running); }
        }
    }

    // One machine asked over a short channel: null when it does not serve or has nothing resumable this app can launch. One whose
    // channel proved no key cannot be signed for, so counts as not answering.
    public static async Task<TransferSource?> AskAsync(IClientChannel ch, byte[]? key, string hostId, string name, TimeSpan timeout, CancellationToken ct)
    {
        var hello = await ch.HelloAsync(ct);
        if (!hello.Capabilities.Contains(TransferProtocol.ServeCapability)) { return null; }
        if (key is null) { throw new IOException("its key was not proved"); }
        var options = await ch.ReadAsync<LaunchOptions>(LaunchProtocol.Options, null, timeout, ct);
        List<ResumableSession> resumable = [.. options.Resumable.Where(r => LaunchProtocol.Agents.Contains(r.Launcher))];
        return resumable.Count == 0 ? null : new TransferSource(hostId, name, key, resumable);
    }
}
