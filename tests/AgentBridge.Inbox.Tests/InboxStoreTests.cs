using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

public sealed partial class InboxStoreTests : IDisposable
{
    static readonly Guid E1 = Guid.NewGuid();
    static readonly Origin Person = new(OriginKind.Person, "pc", null);
    readonly string root = Path.Combine(AppContext.BaseDirectory, "inbox-store-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    readonly Guid stream = Guid.NewGuid();

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    // Off Windows the public Open refuses (see the encryption test); the logic still runs there behind the internal test key wrap.
    InboxStore Open(string account = "acct", StoreLimits? limits = null) => OperatingSystem.IsWindows()
        ? InboxStore.Open(root, account, () => now, limits) : InboxStore.Open(root, account, () => now, (key, _) => key, limits);

    Envelope E(long seq, string text = "hi", Verb verb = Verb.Append, string session = "ls", Guid? op = null, string account = "acct", Origin? origin = null)
    {
        var (bytes, targeted) = (Encoding.UTF8.GetBytes(text), verb is Verb.Steer or Verb.CancelTurn or Verb.Answer);
        return Envelope.Create(new(1, op ?? Guid.NewGuid(), account, new(session, AddressMode.Exact, E1), stream, 1, seq, verb, MessageClass.Normal,
            Schedule.NextEligibleBoundary, targeted ? "t1" : null, targeted ? 0 : null, verb == Verb.Answer ? Guid.NewGuid() : null, "text/plain",
            bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "corr", null, null), origin ?? Person);
    }

    static string Text(InboxStore s, Guid id) => Encoding.UTF8.GetString(s.Load(id)!.Fields.Payload.Span);
    static string R(InboxStore s, Envelope e) => s.Admit(e).Refused ?? "ok";

    [Fact]
    public void Reopen_keeps_dedup_evidence_and_the_gap_watermark()
    {
        var (a, b, d) = (E(1), E(2), E(4));
        using (var s = Open())
        {
            Assert.All(new[] { a, b, d }, e => Assert.Equal(S.Queued, s.Admit(e).Receipt!.State));
            Assert.Equal(2, s.Watermark(stream, 1));
        }
        using (var s = Open())
        {
            Assert.Equal(2, s.Watermark(stream, 1));
            Assert.Equal((S.Queued, (string?)null), (s.Admit(a).Receipt!.State, s.Admit(a).Refused));
            Assert.Equal(S.IdentityConflict, s.Admit(E(1, "other", op: a.Fields.OperationId)).Receipt!.State);
            Assert.Equal(["sequence-closed", "sequence-closed", "ok"], new[] { R(s, E(2)), R(s, E(4)), R(s, E(3)) });
            Assert.Equal(4, s.Watermark(stream, 1));
            Assert.Equal("hi", Text(s, a.Fields.OperationId));
            Assert.Equal(4, s.Outbox(0).Count);
        }
    }

    [Fact]
    public void A_receipt_update_and_its_outbox_row_commit_together_or_not_at_all()
    {
        using var s = Open();
        var a = E(1);
        s.Admit(a);
        var id = a.Fields.OperationId;
        s.Fault = point => { if (point == "after-receipt") { throw new IOException("crash between receipt and outbox"); } };
        Assert.Throws<IOException>(() => s.Transition(id, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
        Assert.Equal((S.Queued, 1L), (s.Outcome(id)!.Value.Receipt.State, s.Outcome(id)!.Value.Revision));
        Assert.Equal((1, 1), (s.History(id).Count, s.Outbox(0).Count));
        s.Fault = null;
        Assert.Null(s.Transition(id, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
        Assert.Equal([S.Queued, S.ProviderAdmitted], s.History(id));
        Assert.Equal((2L, S.ProviderAdmitted), (s.Outbox(1).Single().Revision, s.Outbox(1).Single().State));
    }

    [Fact]
    public void A_result_ack_needs_the_final_revision_and_fingerprint_and_keeps_the_evidence()
    {
        var a = E(1);
        var id = a.Fields.OperationId;
        using (var s = Open())
        {
            s.Admit(a);
            var early = s.AckOutcome(id, a.Fingerprint, 1);
            Assert.Null(s.Transition(id, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
            Assert.Equal([false, false, false, true, true], new[] { early, s.AckOutcome(id, a.Fingerprint, 1), s.AckOutcome(id, new string('0', 64), 2),
                s.AckOutcome(id, a.Fingerprint, 2), s.AckOutcome(id, a.Fingerprint, 2) });
            Assert.Null(s.Load(id));
        }
        using (var s = Open())
        {
            var o = s.Outcome(id)!.Value;
            Assert.Equal((S.Withdrawn, 2L, true), (o.Receipt.State, o.Revision, o.Acked));
            Assert.Equal(S.Withdrawn, s.Admit(a).Receipt!.State);
            Assert.Equal(S.IdentityConflict, s.Admit(E(1, "other", op: id)).Receipt!.State);
        }
    }

    [Fact]
    public void Persisted_strings_are_bounded_and_refused_at_admission()
    {
        using var s = Open();
        var (max, over) = (new string('s', InboxStore.MaxNameBytes), new string('s', InboxStore.MaxNameBytes - 1) + "é");
        Assert.Equal(["field-too-long", "field-too-long", "field-too-long", "ok"], new[] {
            R(s, E(1, session: over)), R(s, E(1, origin: new(OriginKind.Agent, over, "s1"))), R(s, E(1, origin: new(OriginKind.Agent, "pc", over))),
            R(s, E(1, session: max, origin: new(OriginKind.Agent, max, max))) });
        var id = s.Outbox(0).Single().Op;
        Assert.Equal("field-too-long", s.Transition(id, 1, new Receipt(S.Queued).Uncertain(new string('r', InboxStore.MaxReasonBytes + 1))));
        Assert.Null(s.Transition(id, 1, new Receipt(S.Queued).Uncertain(new string('r', InboxStore.MaxReasonBytes))));
    }

    [Fact]
    public void Bodies_are_encrypted_at_rest_with_dpapi_on_windows_and_the_store_refuses_elsewhere()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => InboxStore.Open(root, "acct", () => now));
            return;
        }
        var marker = "plaintext-marker-" + Guid.NewGuid();
        var e = E(1, marker);
        using (var s = Open()) { s.Admit(e); }
        var disk = Directory.GetFiles(root, "*", SearchOption.AllDirectories).SelectMany(File.ReadAllBytes).ToArray();
        Assert.Equal(-1, disk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)));
        using (var s = Open()) { Assert.Equal(marker, Text(s, e.Fields.OperationId)); }
    }

    [Fact]
    public void The_complete_envelope_round_trips_through_reopen()
    {
        var e = Envelope.Create(E(1, "  [x] y\r\n", Verb.Answer).Fields with { Destination = new("ls", AddressMode.SuccessorAllowed, E1), Schedule = Schedule.NextTurn,
            Class = MessageClass.Urgent, ReplyTo = "r", Supersedes = Guid.NewGuid(), ExpectedOwnerRevision = 7, CreatedAt = now.ToOffset(TimeSpan.FromHours(-8)) },
            new(OriginKind.Person, "pc", "s9"));
        using (var s = Open()) { Assert.Equal("ok", R(s, e)); }
        using (var s = Open())
        {
            var back = s.Load(e.Fields.OperationId)!;
            Assert.Equal(e.Fields with { Payload = default }, back.Fields with { Payload = default });
            Assert.Equal(e.Fields.Payload.ToArray(), back.Fields.Payload.ToArray());
            Assert.Equal((e.Origin, e.Fingerprint, (DateTimeOffset?)now), (back.Origin, back.Fingerprint, back.AcceptedAt));
        }
    }

    [Fact]
    public void Stream_ownership_and_epoch_rollover_follow_the_a1_sequence_rules_across_reopen()
    {
        static Envelope Epoch2(Envelope e) => Envelope.Create(e.Fields with { StreamEpoch = 2 }, e.Origin);
        var (one, three, two) = (E(1), E(3), E(2));
        using (var s = Open()) { Assert.Equal(["ok", "ok"], new[] { R(s, one), R(s, three) }); }
        using var store = Open();
        Assert.Equal(["foreign-or-stale-stream", "stream-epoch-open", "ok", "stream-epoch-open"],
            new[] { R(store, E(2, origin: new(OriginKind.Agent, "pc", "s1"))), R(store, Epoch2(E(1))), R(store, two), R(store, Epoch2(E(1))) });
        Assert.All(new[] { one, two, three }, e => Assert.Null(store.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn))));
        Assert.Equal(["ok", "foreign-or-stale-stream", "sequence-closed"], new[] { R(store, Epoch2(E(1))), R(store, E(4)), R(store, Epoch2(E(1))) });
    }

    [Fact]
    public void A_stale_transition_never_overwrites_a_committed_reconciling_receipt_or_deletes_its_body()
    {
        using var s = Open();
        var (a, b) = (E(1), E(2));
        var (id, claim) = (a.Fields.OperationId, new Receipt(S.Queued).Uncertain("dispatching"));
        Assert.Equal(["ok", "ok"], new[] { R(s, a), R(s, b) });
        Assert.Null(s.Transition(id, 1, claim));
        Assert.Equal(["stale-revision", "illegal-transition", "illegal-transition"], new[] { s.Transition(id, 1, new Receipt(S.Queued).Move(S.Withdrawn))!,
            s.Transition(id, 2, new Receipt(S.Queued).Move(S.Withdrawn))!, s.Transition(id, 2, new Receipt(S.Queued, false, "cleared"))! });
        Assert.Equal((claim, 2L), (s.Outcome(id)!.Value.Receipt, s.Outcome(id)!.Value.Revision));
        Assert.Equal("hi", Text(s, id));
        Assert.Null(s.Transition(id, 2, claim.Move(S.ProviderAdmitted)));
        Assert.Equal("illegal-transition", s.Transition(id, 3, new Receipt(S.Withdrawn)));
        Assert.Null(s.Transition(id, 3, new Receipt(S.ProviderAdmitted).Move(S.Processed)));
        Assert.Equal("illegal-transition", s.Transition(id, 4, new Receipt(S.Processed, false, "again")));
        Assert.Null(s.Transition(b.Fields.OperationId, 1, claim));
        Assert.Null(s.Transition(b.Fields.OperationId, 2, new Receipt(S.Queued).Move(S.RejectedStale, "proven"), provenNoEffect: true));
        Assert.Null(s.Load(b.Fields.OperationId));
    }
    [Fact]
    public void A_cancel_is_admitted_as_requested_and_cancel_unknown_must_stay_reconciling()
    {
        using var s = Open();
        var (a, b) = (E(1, "", Verb.CancelTurn), E(2, "", Verb.CancelTurn));
        Assert.Equal((S.CancelRequested, S.CancelRequested), (s.Admit(a).Receipt!.State, s.Admit(b).Receipt!.State));
        var (ida, idb) = (a.Fields.OperationId, b.Fields.OperationId);
        Assert.Equal("illegal-transition", s.Transition(ida, 1, new Receipt(S.CancelUnknown)));
        Assert.Null(s.Transition(ida, 1, new Receipt(S.CancelRequested).Uncertain("no ownership proof")));
        Assert.Equal("illegal-transition", s.Transition(ida, 2, new Receipt(S.CancelUnknown)));
        Assert.Null(s.Transition(ida, 2, new Receipt(S.CancelUnknown, true).Move(S.Cancelled)));
        Assert.Null(s.Transition(idb, 1, new Receipt(S.CancelRequested).Move(S.Cancelled)));
        Assert.Equal([S.CancelRequested, S.CancelUnknown, S.Cancelled], s.History(ida));
        Assert.Equal((S.Cancelled, false), (s.Outcome(idb)!.Value.Receipt.State, s.Outcome(idb)!.Value.Receipt.Reconciling));
    }

    [Fact]
    public void A_failed_admission_leaves_no_partial_rows_and_oversized_payloads_are_refused()
    {
        using var s = Open();
        var a = E(1);
        s.Fault = point => { if (point == "after-receipt") { throw new IOException("crash during admission"); } };
        Assert.Throws<IOException>(() => s.Admit(a));
        s.Fault = null;
        Assert.Null(s.Outcome(a.Fields.OperationId));
        Assert.Null(s.Load(a.Fields.OperationId));
        Assert.Equal((0, 0L), (s.Outbox(0).Count, s.Watermark(stream, 1)));
        Assert.Equal(["ok", "payload-too-large"], new[] { R(s, a), R(s, E(2, new string('x', InboxStore.MaxPayloadBytes + 1))) });
    }

    [Fact]
    public void The_store_runs_wal_with_full_sync_incremental_vacuum_and_a_page_cap()
    {
        using var s = Open();
        Assert.Equal(new object?[] { "wal", 2L, 2L, 32768L, 4096L, 16777216L },
            new[] { "journal_mode", "synchronous", "auto_vacuum", "max_page_count", "page_size", "journal_size_limit" }.Select(s.Pragma));
    }
    [Fact]
    public void The_key_wrap_seam_and_fault_hook_are_not_reachable_from_production_code()
    {
        var visible = typeof(InboxStore).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        Assert.DoesNotContain(visible, m => m.Name == "Fault" || m is MethodBase method && method.GetParameters().Any(p => p.ParameterType == typeof(Func<byte[], bool, byte[]>)));
        Assert.Equal(["AgentBridge.Inbox.Tests"], typeof(InboxStore).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>().Select(a => a.AssemblyName));
    }
}
