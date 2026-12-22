using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// HOLD plan B1b (docs/design/doorbell-mailbox-delivery.md, "The stuck flag across hosts"; Chief S53, Dec 14): a stuck hold's flag to the
// Chief wherever it runs. Each try reads this host's agents.chiefRole seat afresh and takes the holder's host from the registry, never
// from the seat, as fleet.find role does (FleetList.HostOfAsync). A holder here is offered the local item; one elsewhere gets
// agent.mailbox.flag, one hop, on the peer link's own-account channel. Every try ends in one log line; the lane tries again after
// FlagEvery while the hold stands, whatever this try did.
public sealed class MailboxFlagSender(Func<bool> on, Func<string?> chiefRole, IRoleSeatClient? seats, Func<string, CancellationToken, Task<string?>> hostOf,
    IFleetLaunchLink link, Action<string, string> offer, Func<string, bool> live, Action<string> log)
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    internal TimeSpan WatchEvery { get; init; } = TimeSpan.FromMilliseconds(500);

    // From the lane's SendFlags, outside its lock: the reads and the send run apart, so a pass never waits on the network.
    public void Flag(string session, MailboxStuck hold) => _ = Task.Run(async () =>
    {
        using var limit = new CancellationTokenSource(Limit);
        await FlagAsync(session, hold, limit.Token);
    });

    internal async Task FlagAsync(string session, MailboxStuck hold, CancellationToken ct)
    {
        try { log($"mailbox stuck: {await TryAsync(session, hold, ct)} session={session}"); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"mailbox stuck: flag to the Chief failed ({e.GetType().Name}) session={session}"); }
    }

    async Task<string> TryAsync(string session, MailboxStuck hold, CancellationToken ct)
    {
        static string NotOffered(string code) => $"flag to the Chief not offered ({code})";
        // Own account only (the link's channel rule), and nothing while FleetMode is off or this host is read-only (the receiver's on).
        if (!on()) { return NotOffered(MailboxFlagReceiver.Off); }
        if (chiefRole() is not { } role || !LaunchProtocol.IsRole(role)) { return NotOffered("no-chief-role"); }
        if (seats is null) { return NotOffered(MailboxFlagReceiver.Unavailable); }
        SeatHolder seat;
        string? host;
        try
        {
            seat = await seats.ReadAsync(role, ct);
            if (seat.Error is not null) { return NotOffered(MailboxFlagReceiver.Unavailable); }
            if (seat.HolderSessionId is not { } holder || !FleetSessionMatch.IsId(holder) || seat.Epoch < 1) { return NotOffered("no-holder"); }
            if (holder == session) { return NotOffered("chief-stuck"); }
            host = await hostOf(holder, ct);
        }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { return NotOffered(MailboxFlagReceiver.Unavailable); }
        var chief = seat.HolderSessionId!;
        if (host is null || host == link.Self && !live(chief)) { return NotOffered("not-present"); }
        if (!on()) { return NotOffered(MailboxFlagReceiver.Off); }
        if (host == link.Self)
        {
            try { offer(chief, DeliveryLaneScheduler.StuckText(session, hold.Reason, hold.Held, hold.Since)); }
            catch (MailboxFlagRefusedException e) { return $"flag to the Chief refused ({e.Code})"; }
            return "flag offered to the Chief here";
        }
        var data = JsonSerializer.SerializeToElement(new
        {
            v = 1, session, reason = hold.Reason, held = Math.Min(hold.Held, MailboxFlagReceiver.MaxHeld), since = hold.Since.ToUniversalTime(),
            chief, roleId = RoleSeatId.For(role), epoch = seat.Epoch,
        });
        JsonElement answer;
        try { answer = await RequestWatchedAsync(host, data, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return $"flag to the Chief cancelled ({MailboxFlagReceiver.Off})"; }
        var code = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "unreadable";
        // Offered only when the peer says both: a contradictory answer is unreadable, never success.
        var applied = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("applied", out var a) && a.ValueKind == JsonValueKind.True;
        if (applied != (code == MailboxFlagReceiver.Applied)) { code = "unreadable"; }
        return applied && code == MailboxFlagReceiver.Applied ? $"flag offered to the Chief on host {host[..Math.Min(8, host.Length)]}" : $"flag to the Chief refused ({code})";
    }

    // #7438 review: the switch is watched until the answer (as FleetRemoteLaunchSender.RequestWatchedAsync does), so one turned off
    // during the peer handshake cancels the send; and the wait ends at `ct` even though the link's open ignores it. A late channel
    // is still closed by the link, and its fault is observed here.
    async Task<JsonElement> RequestWatchedAsync(string host, JsonElement data, CancellationToken ct)
    {
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            try
            {
                using var tick = new PeriodicTimer(WatchEvery);
                while (await tick.WaitForNextTickAsync(watching.Token)) { if (!on()) { flight.Cancel(); return; } }
            }
            catch (OperationCanceledException) { }
        });
        Task<JsonElement>? sending = null;
        try
        {
            sending = link.RequestAsync(host, link.Account, MailboxFlagReceiver.Op, data, flight.Token);
            return await sending.WaitAsync(flight.Token);
        }
        finally
        {
            watching.Cancel();
            await watcher;
            _ = sending?.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}

// #7438 review: a local lane that refused or dropped the flag, by the lane's code, so the sender logs that code, not a bare failure.
public sealed class MailboxFlagRefusedException(string code) : InvalidOperationException($"the lane did not take the flag ({code})")
{
    public string Code { get; } = code;
}
