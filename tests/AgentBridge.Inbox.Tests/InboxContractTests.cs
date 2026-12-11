using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

public sealed class InboxContractTests
{
    static readonly Guid E1 = Guid.NewGuid(), E2 = Guid.NewGuid(), Q1 = Guid.NewGuid(), Q2 = Guid.NewGuid(), Stream = Guid.NewGuid();
    static readonly Origin Person = new(OriginKind.Person, "pc", null), Agent = new(OriginKind.Agent, "pc", "s1");
    DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    readonly FakeAdapter fake = new();
    ReferenceInbox Inbox() => new("acct", fake, () => now);

    EnvelopeFields F(Verb verb = Verb.Append, string text = "  [person] hi\r\n\t", long seq = 1, Guid? op = null, MessageClass cls = MessageClass.Normal,
        DateTimeOffset? expires = null, long rev = 0, Guid? question = null, AddressMode mode = AddressMode.Exact)
    {
        var (bytes, targeted) = (Encoding.UTF8.GetBytes(text), verb is Verb.Steer or Verb.CancelTurn or Verb.Answer);
        return new(1, op ?? Guid.NewGuid(), "acct", new("ls", mode, E1), Stream, 1, seq, verb, cls, Schedule.NextEligibleBoundary, targeted ? "t1" : null,
            targeted ? rev : null, verb == Verb.Answer ? question ?? Q1 : null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
            bytes, now, expires, "corr", null, null);
    }

    static string Check(EnvelopeFields f, Origin? origin = null, int hours = 0) => Envelope.Validate(Envelope.Create(f, origin ?? Person), "acct", f.CreatedAt.AddHours(hours)) ?? "ok";

    [Fact]
    public void Envelope_keeps_original_bytes_fingerprints_origin_and_refuses_invalid_work_before_custody()
    {
        var (f, launch, noEpoch) = (F(), F(Verb.LaunchInstruction) with { Destination = new("ls", AddressMode.Exact, null) }, new Destination("ls", AddressMode.SuccessorAllowed, null));
        Assert.Equal("  [person] hi\r\n\t", Encoding.UTF8.GetString(Envelope.Create(f, Person).Fields.Payload.Span));
        Assert.Equal(Envelope.Create(f, Person).Fingerprint, (Envelope.Create(f, Person) with { AcceptedAt = now }).Fingerprint);
        Assert.NotEqual(Envelope.Create(f, Person).Fingerprint, Envelope.Create(f, Agent).Fingerprint);
        Assert.NotEqual(Envelope.Create(f, Person).Fingerprint, Envelope.Create(F(text: "[person] hi", op: f.OperationId), Person).Fingerprint);
        Assert.Equal<string>(["ok", "unsupported-version", "account-mismatch", "payload-mismatch", "payload-mismatch", "answer-requires-person",
            "answer-requires-person", "fence-required", "fence-required", "question-id", "expiry-notice-only", "expiry-notice-only",
            "submission-window-ended", "clock-skew", "launch-request-id", "ok", "runtime-epoch-required", "runtime-epoch-required",
            "runtime-epoch-required", "runtime-epoch-required", "ok"], [
            Check(f), Check(f with { Version = 2 }), Check(f with { Account = "other" }), Check(f with { PayloadDigest = new('0', 64) }),
            Check(f with { OriginalUtf8Length = 3 }), Check(F(Verb.Answer, "[person] yes"), Agent), Check(F(Verb.Answer), new(OriginKind.Script, "pc", null)),
            Check(F(Verb.Steer) with { ExpectedTurnId = null }), Check(F(Verb.CancelTurn) with { ExpectedOwnerRevision = null }),
            Check(f with { QuestionId = Q1 }), Check(F(expires: now)), Check(F(Verb.Steer, cls: MessageClass.Expiring, expires: now)),
            Check(f, hours: 22), Check(f, hours: -2), Check(launch), Check(launch with { RequestId = Guid.NewGuid() }),
            Check(f with { Destination = noEpoch with { Mode = AddressMode.Exact } }), Check(F(Verb.Steer) with { Destination = noEpoch }),
            Check(F(Verb.CancelTurn) with { Destination = noEpoch }), Check(F(Verb.Answer) with { Destination = noEpoch }), Check(f with { Destination = noEpoch })]);
    }

    [Fact]
    public void Receipts_move_forward_only_terminals_are_final_and_unknown_stays_reconciling()
    {
        var done = new Receipt(S.Queued).Move(S.ProviderAdmitted).Move(S.RuntimeIngested).Move(S.Applied).Move(S.Processed);
        var unknown = new Receipt(S.Queued).Uncertain("timeout");
        Assert.True(done.IsTerminal && !unknown.IsTerminal && !unknown.Move(S.RuntimeIngested).Reconciling);
        Assert.Equal(S.Cancelled, new Receipt(S.CancelRequested).Uncertain("timeout").Move(S.Cancelled).State);
        Assert.All(new Func<Receipt>[] { () => done.Move(S.Queued), () => new Receipt(S.RuntimeIngested).Move(S.ProviderAdmitted),
            () => new Receipt(S.ProviderAdmitted).Move(S.Expired), () => new Receipt(S.IdentityConflict).Uncertain("x"), () => unknown.Move(S.Expired),
            () => unknown.Move(S.Superseded), () => unknown.Move(S.RejectedStale), () => unknown.Move(S.Withdrawn), () => unknown.Move(S.TargetEnded) },
            move => Assert.Throws<InvalidOperationException>(move));
    }

    [Theory]
    [InlineData(Verb.Append, AddressMode.Exact, true, "t2", 5, "stale:runtime-epoch")]
    [InlineData(Verb.Append, AddressMode.SuccessorAllowed, true, "t2", 5, null)]
    [InlineData(Verb.Steer, AddressMode.SuccessorAllowed, true, "t1", 0, "stale:runtime-epoch")]
    [InlineData(Verb.Steer, AddressMode.Exact, false, "t2", 0, "stale:turn")]
    [InlineData(Verb.CancelTurn, AddressMode.Exact, false, "t1", 1, "stale:owner-revision")]
    [InlineData(Verb.Answer, AddressMode.Exact, false, "t1", 0, "stale:question", true)]
    public void Fence_compares_epoch_turn_revision_and_question(Verb verb, AddressMode mode, bool replaced, string turn, long revision, string? expected,
        bool otherQuestion = false) => Assert.Equal(expected, Fence.Check(Envelope.Create(F(verb, mode: mode, question: otherQuestion ? Q2 : Q1), Person),
            new(replaced ? E2 : E1, turn, revision, new HashSet<Guid> { Q1 }), null));

    [Fact]
    public async Task Identical_retry_is_idempotent_and_conflicting_reuse_is_identity_conflict()
    {
        var (inbox, f) = (Inbox(), F());
        Assert.Equal(S.Queued, (await inbox.AdmitAsync(f, Person)).Receipt!.State);
        Assert.Equal(S.ProviderAdmitted, (await inbox.DispatchAsync(f.OperationId)).State);
        Assert.Equal(S.ProviderAdmitted, (await inbox.AdmitAsync(f, Person)).Receipt!.State);
        Assert.Equal(S.IdentityConflict, (await inbox.AdmitAsync(F(text: "other", op: f.OperationId), Person)).Receipt!.State);
        Assert.Equal((S.ProviderAdmitted, 1), ((await inbox.DispatchAsync(f.OperationId)).State, fake.Calls.Count));
    }

    [Theory]
    [InlineData(Verb.Steer, "unsupported:steer")]
    [InlineData(Verb.CancelTurn, "unsupported:cancel-turn")]
    [InlineData(Verb.Answer, "unsupported:answer")]
    [InlineData(Verb.Append, "unsupported:next-turn")]
    public async Task Undeclared_capability_stays_in_custody_and_never_falls_back(Verb verb, string reason)
    {
        fake.Declared = new() { [Cap.Append] = Capability.Supported, [Cap.NextEligibleBoundary] = new(Support.Qualified, "fake") };
        var (inbox, f) = (Inbox(), F(verb) with { Schedule = verb == Verb.Append ? Schedule.NextTurn : Schedule.NextEligibleBoundary });
        await inbox.AdmitAsync(f, Person);
        var r = await inbox.DispatchAsync(f.OperationId);
        Assert.Equal((verb == Verb.CancelTurn ? S.CancelRequested : S.Queued, reason, 0), (r.State, r.Reason, fake.Calls.Count));
    }

    [Fact]
    public async Task Exact_incarnation_and_owner_revision_fences_hold_at_intake_and_dispatch()
    {
        var (inbox, append, cancel) = (Inbox(), F(seq: 5), F(Verb.CancelTurn));
        var (a1, a2) = (F(Verb.Answer, seq: 3, rev: 1), F(Verb.Answer, seq: 4, rev: 1, question: Q2));
        fake.Questions.Add(Q2);
        foreach (var f in new[] { cancel, F(Verb.Steer, seq: 2) }) { await inbox.AdmitAsync(f, Person); }
        Assert.Equal("stale:owner-revision", (await inbox.AdmitAsync(F(Verb.Steer) with { StreamId = Guid.NewGuid() }, Agent)).Refused);
        Assert.True((await inbox.AdmitAsync(a1, Person)).Receipt is not null && (await inbox.AdmitAsync(a2, Person)).Receipt is not null);
        await inbox.AdmitAsync(append, Person);
        Assert.Equal([S.RejectedStale, S.ProviderAdmitted, S.ProviderAdmitted], [(await inbox.DispatchAsync(cancel.OperationId)).State,
            (await inbox.DispatchAsync(a1.OperationId)).State, (await inbox.DispatchAsync(a2.OperationId)).State]);
        fake.Epoch = E2;
        Assert.Equal("stale:runtime-epoch", (await inbox.AdmitAsync(F(seq: 6), Person)).Refused);
        Assert.Equal((S.RejectedStale, 4L), ((await inbox.DispatchAsync(append.OperationId)).State, inbox.OwnerRevision));
        Assert.Equal<string>(["answer", "answer"], fake.Calls);
    }

    [Fact]
    public async Task Sequence_gaps_hold_later_work_and_only_an_opted_in_notice_expires()
    {
        var (inbox, notice, next) = (Inbox(), F(cls: MessageClass.Expiring, expires: now.AddMinutes(5)), F(seq: 2));
        await inbox.AdmitAsync(next, Person);
        Assert.Equal("held:sequence-gap", (await inbox.DispatchAsync(next.OperationId)).Reason);
        Assert.Equal("foreign-or-stale-stream", (await inbox.AdmitAsync(notice, Agent)).Refused);
        await inbox.AdmitAsync(notice, Person);
        Assert.Equal("sequence-closed", (await inbox.AdmitAsync(F(), Person)).Refused);
        Assert.Equal(S.ProviderAdmitted, (await inbox.DispatchAsync(next.OperationId)).State);
        now = now.AddMinutes(6);
        Assert.Equal((S.Expired, 1), ((await inbox.DispatchAsync(notice.OperationId)).State, fake.Calls.Count));
    }

    [Fact]
    public async Task Effect_uncertainty_survives_expiry_target_end_and_redispatch()
    {
        var (inbox, notice, queued) = (Inbox(), F(cls: MessageClass.Expiring, expires: now.AddMinutes(1)), F(seq: 2));
        fake.Next = () => throw new TimeoutException();
        foreach (var f in new[] { notice, queued }) { await inbox.AdmitAsync(f, Person); }
        Assert.True((await inbox.DispatchAsync(notice.OperationId)).Reconciling);
        now = now.AddMinutes(2);
        inbox.EndTarget();
        Assert.Equal(new Receipt(S.Queued, true, "outcome-unknown:TimeoutException"), await inbox.DispatchAsync(notice.OperationId));
        Assert.Equal((S.TargetEnded, 1), ((await inbox.DispatchAsync(queued.OperationId)).State, fake.Calls.Count));
    }

    [Theory]
    [InlineData(Outcome.Stale, true, false, S.RejectedStale)]
    [InlineData(Outcome.Stale, false, false, S.Queued)]
    [InlineData(Outcome.Cancelled, false, false, S.CancelUnknown)]
    [InlineData(Outcome.Cancelled, false, true, S.Cancelled)]
    public async Task Only_proven_outcomes_are_terminal(Outcome outcome, bool provenNoEffect, bool ownerInputObserved, S expected)
    {
        if (!ownerInputObserved) { fake.Declared.Remove(Cap.ConcurrentOwnerInput); }
        var (inbox, f) = (Inbox(), F(outcome == Outcome.Stale ? Verb.Steer : Verb.CancelTurn));
        fake.Next = () => new(outcome, ProvenNoEffect: provenNoEffect);
        await inbox.AdmitAsync(f, Person);
        var r = await inbox.DispatchAsync(f.OperationId);
        Assert.Equal((expected, expected is S.Queued or S.CancelUnknown), (r.State, r.Reconciling));
    }

    sealed class FakeAdapter : IInboxAdapter
    {
        public Dictionary<Cap, Capability> Declared = Enum.GetValues<Cap>().Where(c => c is not Cap.EffectTimeFencing).ToDictionary(c => c, _ => Capability.Supported);
        public Guid Epoch = E1;
        public HashSet<Guid> Questions = [Q1];
        public List<string> Calls = [];
        public Func<AdapterResult> Next = () => new(Outcome.Admitted, "native-1");
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Declared, 256 * 1024), Epoch, new("t1", Questions)));
        Task<AdapterResult> Call(string name) { Calls.Add(name); return Task.FromResult(Next()); }
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct) => Call("send");
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => Call("steer");
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct) => Call("cancel");
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => Call("answer");
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) => Task.FromResult(new AdapterResult(Outcome.Unknown));
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
