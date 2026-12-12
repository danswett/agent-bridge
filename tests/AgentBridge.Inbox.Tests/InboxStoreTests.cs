using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

public sealed class InboxStoreTests : IDisposable
{
    static readonly Guid E1 = Guid.NewGuid();
    static readonly Origin Person = new(OriginKind.Person, "pc", null);
    readonly string root = Path.Combine(AppContext.BaseDirectory, "inbox-store-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    readonly Guid stream = Guid.NewGuid();

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    // Off Windows the public Open refuses (see the encryption test); the logic still runs there behind the internal test key wrap.
    InboxStore Open(string account = "acct") => OperatingSystem.IsWindows()
        ? InboxStore.Open(root, account, () => now) : InboxStore.Open(root, account, () => now, (key, _) => key);

    Envelope E(long seq, string text = "hi", Verb verb = Verb.Append, string session = "ls", Guid? op = null, string account = "acct", Origin? origin = null)
    {
        var (bytes, targeted) = (Encoding.UTF8.GetBytes(text), verb is Verb.Steer or Verb.CancelTurn or Verb.Answer);
        return Envelope.Create(new(1, op ?? Guid.NewGuid(), account, new(session, AddressMode.Exact, E1), stream, 1, seq, verb, MessageClass.Normal,
            Schedule.NextEligibleBoundary, targeted ? "t1" : null, targeted ? 0 : null, verb == Verb.Answer ? Guid.NewGuid() : null, "text/plain",
            bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "corr", null, null), origin ?? Person);
    }

    static string Text(byte[]? body) => Encoding.UTF8.GetString(body!);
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
            Assert.Equal("hi", Text(s.Body(a.Fields.OperationId)));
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
        Assert.Throws<IOException>(() => s.Transition(id, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
        Assert.Equal((S.Queued, 1L), (s.Outcome(id)!.Value.Receipt.State, s.Outcome(id)!.Value.Revision));
        Assert.Equal((1, 1), (s.History(id).Count, s.Outbox(0).Count));
        s.Fault = null;
        Assert.Equal(2, s.Transition(id, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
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
            Assert.Equal(2, s.Transition(id, new Receipt(S.Queued).Move(S.Withdrawn)));
            Assert.Equal([false, false, false, true, true], new[] { early, s.AckOutcome(id, a.Fingerprint, 1), s.AckOutcome(id, new string('0', 64), 2),
                s.AckOutcome(id, a.Fingerprint, 2), s.AckOutcome(id, a.Fingerprint, 2) });
            Assert.Null(s.Body(id));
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
        Assert.Throws<ArgumentException>(() => s.Transition(id, new Receipt(S.Queued).Uncertain(new string('r', InboxStore.MaxReasonBytes + 1))));
        Assert.Equal(2, s.Transition(id, new Receipt(S.Queued).Uncertain(new string('r', InboxStore.MaxReasonBytes))));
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
        using (var s = Open()) { Assert.Equal(marker, Text(s.Body(e.Fields.OperationId))); }
    }

    [Fact]
    public void The_key_wrap_seam_and_fault_hook_are_not_reachable_from_production_code()
    {
        var visible = typeof(InboxStore).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        Assert.DoesNotContain(visible, m => m.Name == "Fault" || m is MethodBase method && method.GetParameters().Any(p => p.ParameterType == typeof(Func<byte[], bool, byte[]>)));
        Assert.Equal(["AgentBridge.Inbox.Tests"], typeof(InboxStore).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>().Select(a => a.AssemblyName));
    }
}
