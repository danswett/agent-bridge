using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using AgentBridge.Transport.Tests;
using Xunit;

// #8586: the host sweep ends a session's queued mail only on an end proof that holds on two passes at least 15 minutes apart, with no live
// keeper, no suspended launch and no claim; any lapse or read fault starts over. A runtime's end settles only work addressed to that epoch.
public sealed class HostInboxEndTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "host-inbox-end-tests", Guid.NewGuid().ToString("N"));
    readonly List<string> logged = [];
    readonly string session = Guid.NewGuid().ToString("D");
    DateTimeOffset now = new(2026, 12, 19, 3, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    HostInbox Inbox(Func<string, bool?> gone, Func<Guid, bool>? alive = null) =>
        new(root, () => "acct", () => now, logged.Add) { Gone = gone, KeeperAlive = alive ?? (_ => false) };

    Envelope Mail(AddressMode mode = AddressMode.SuccessorAllowed, Guid? epoch = null)
    {
        var bytes = Encoding.UTF8.GetBytes("hi");
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, mode, epoch), Guid.NewGuid(), 1, 1, Verb.Append, MessageClass.Normal,
            Schedule.NextEligibleBoundary, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now,
            null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    Guid Queue(InboxStore store, Envelope? e = null)
    {
        e ??= Mail();
        Assert.Equal(ReceiptState.Queued, store.Admit(e).Receipt!.State);
        return e.Fields.OperationId;
    }

    void Pass(HostInbox inbox, TimeSpan after) { now += after; inbox.Sweep(); }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void Mail_to_a_session_gone_on_two_passes_15_minutes_apart_ends_target_ended_and_is_acked_in_that_sweep()
    {
        using var inbox = Inbox(_ => true);
        var store = inbox.OrCreate()!;
        var op = Queue(store);

        Pass(inbox, TimeSpan.Zero);
        Pass(inbox, TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.Equal(ReceiptState.Queued, store.Outcome(op)!.Value.Receipt.State);

        Pass(inbox, TimeSpan.FromSeconds(1));
        var o = store.Outcome(op)!.Value;
        Assert.Equal((ReceiptState.TargetEnded, true), (o.Receipt.State, o.Acked));
        Assert.StartsWith("target-ended:", o.Receipt.Reason, StringComparison.Ordinal);
        Assert.Contains(logged, l => l.Contains($"ended 1 queued operations of session {session}", StringComparison.Ordinal));
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_transient_miss_or_a_read_fault_never_ends_a_session_and_starts_the_proof_over()
    {
        var proofs = new Queue<Func<bool?>>([() => true, () => null, () => true, () => throw new IOException("busy"), () => true, () => false, () => true]);
        using var inbox = Inbox(_ => proofs.Dequeue()());
        var store = inbox.OrCreate()!;
        var op = Queue(store);

        Pass(inbox, TimeSpan.Zero);
        for (var i = 0; i < 6; i++) { Pass(inbox, TimeSpan.FromMinutes(15)); }
        Assert.Empty(proofs);
        Assert.Equal(ReceiptState.Queued, store.Outcome(op)!.Value.Receipt.State);
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_live_keeper_or_a_suspended_launch_keeps_the_sessions_mail_queued()
    {
        var alive = true;
        using var inbox = Inbox(_ => true, _ => alive);
        var store = inbox.OrCreate()!;
        var (request, nonce) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Null(store.BeginLaunch(request, nonce));
        Assert.Null(store.Register(request, nonce, "1:2"));
        Assert.Null(store.NameSession(request, "1:2", session));
        var op = Queue(store);

        Pass(inbox, TimeSpan.Zero);
        Pass(inbox, TimeSpan.FromMinutes(15)); // its keeper is alive
        alive = false;
        Assert.True(store.Suspend(request, "1:2"));
        Pass(inbox, TimeSpan.FromMinutes(15));
        Pass(inbox, TimeSpan.FromMinutes(15)); // an app update suspended it for a resume
        Assert.Equal(ReceiptState.Queued, store.Outcome(op)!.Value.Receipt.State);
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_claim_on_the_session_keeps_its_other_mail_queued()
    {
        using var inbox = Inbox(_ => true);
        var store = inbox.OrCreate()!;
        var (dispatching, op) = (Queue(store), Queue(store));
        Assert.Null(store.Transition(dispatching, 1, new Receipt(ReceiptState.Queued, true)));

        Pass(inbox, TimeSpan.Zero);
        Pass(inbox, TimeSpan.FromMinutes(15)); // a claim is dispatching the session
        Assert.Equal(ReceiptState.Queued, store.Outcome(op)!.Value.Receipt.State);
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_runtimes_end_settles_only_work_to_its_epoch_so_a_resumed_session_still_gets_its_mail()
    {
        using var inbox = Inbox(_ => false);
        var store = inbox.OrCreate()!;
        var epoch = Guid.NewGuid();
        var (answer, mail) = (Queue(store, Mail(AddressMode.Exact, epoch)), Queue(store));

        inbox.RuntimeEnded(session, epoch);
        Pass(inbox, TimeSpan.FromMinutes(15));
        Pass(inbox, TimeSpan.FromMinutes(15));

        Assert.Equal(ReceiptState.TargetEnded, store.Outcome(answer)!.Value.Receipt.State);
        Assert.Equal(ReceiptState.Queued, store.Outcome(mail)!.Value.Receipt.State);
        Assert.NotNull(store.Load(mail)); // still deliverable to the successor runtime
    }
}
