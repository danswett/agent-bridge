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

// What the account's other machines hand on (Found), and those not heard from (Missing): one whose link is not up yet, or whose read
// failed (Failed, named on the page as not listed).
public sealed record TransferSources(IReadOnlyList<TransferSource> Found, IReadOnlyList<(string HostId, string Name, bool Failed)> Missing);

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
    // over that connection only when what it holds is not fresh, all at once, never over a channel of its own; one not answering by the deadline (on that clock) counts as failed. One that does not serve
    // (no sessions.transfer.serve) offers nothing; its key is the one its link's handshake proved, which signing checks (SignTransfer).
    public static async Task<TransferSources> FromCachesAsync(IReadOnlyList<(string HostId, Machine Machine)> machines, TimeSpan deadline, TimeProvider time)
    {
        var missing = new List<(string, string, bool)>();
        var found = await Task.WhenAll(machines.Select(async p =>
        {
            var h = p.Machine.Host;
            if (h.State != LinkState.Connected || h.Hello is null)
            {
                lock (missing) { missing.Add((p.HostId, p.Machine.Name, false)); }
                return null;
            }
            if (!h.Can(TransferProtocol.ServeCapability)) { return null; }
            var cache = h.LaunchOptionsCache;
            var options = cache.Fresh(h.Can(LaunchProtocol.Notice)) ? cache.Options : null;
            if (options is null)
            {
                try
                {
                    var asked = cache.Generation;
                    options = await h.ReadAsync<LaunchOptions>(LaunchProtocol.Options, timeout: deadline).WaitAsync(deadline, time);
                    cache.Offer(options, asked);
                }
                catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or JsonException)
                {
                    cache.Failed();
                    lock (missing) { missing.Add((p.HostId, p.Machine.Name, true)); }
                    return null;
                }
            }
            List<ResumableSession> resumable = [.. options.Resumable.Where(r => LaunchProtocol.Agents.Contains(r.Launcher))];
            return resumable.Count == 0 ? null : new TransferSource(p.HostId, p.Machine.Name, h.PeerKey ?? [], resumable);
        }));
        return new TransferSources([.. found.OfType<TransferSource>()], missing);
    }
}
