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
        var bad = new byte[] { 0xff };
        var (f, launch, noEpoch) = (F(), F(Verb.LaunchInstruction) with { Destination = new("ls", AddressMode.Exact, null) }, new Destination("ls", AddressMode.SuccessorAllowed, null));
        Assert.Equal("  [person] hi\r\n\t", Encoding.UTF8.GetString(Envelope.Create(f, Person).Fields.Payload.Span));
        Assert.Equal(Envelope.Create(f, Person).Fingerprint, (Envelope.Create(f, Person) with { AcceptedAt = now }).Fingerprint);
        Assert.NotEqual(Envelope.Create(f, Person).Fingerprint, Envelope.Create(f, Agent).Fingerprint);
        Assert.NotEqual(Envelope.Create(f, Person).Fingerprint, Envelope.Create(F(text: "[person] hi", op: f.OperationId), Person).Fingerprint);
        Assert.Equal<string>(["ok", "unsupported-version", "account-mismatch", "payload-mismatch", "payload-mismatch", "answer-requires-person",
            "answer-requires-person", "fence-required", "fence-required", "question-id", "expiry-notice-only", "expiry-notice-only",
            "submission-window-ended", "clock-skew", "launch-request-id", "ok", "runtime-epoch-required", "runtime-epoch-required",
            "runtime-epoch-required", "runtime-epoch-required", "ok", "undefined-enum", "undefined-enum",
            "invalid-utf8", "payload-mismatch", "invalid-identity", "invalid-identity", "invalid-identity", "invalid-identity", "launch-request-id"], [
            Check(f), Check(f with { Version = 2 }), Check(f with { Account = "other" }), Check(f with { PayloadDigest = new('0', 64) }),
            Check(f with { OriginalUtf8Length = 3 }), Check(F(Verb.Answer, "[person] yes"), Agent), Check(F(Verb.Answer), new(OriginKind.Script, "pc", null)),
            Check(F(Verb.Steer) with { ExpectedTurnId = null }), Check(F(Verb.CancelTurn) with { ExpectedOwnerRevision = null }),
            Check(f with { QuestionId = Q1 }), Check(F(expires: now)), Check(F(Verb.Steer, cls: MessageClass.Expiring, expires: now)),
            Check(f, hours: 22), Check(f, hours: -2), Check(launch), Check(launch with { RequestId = Guid.NewGuid() }),
            Check(f with { Destination = noEpoch with { Mode = AddressMode.Exact } }), Check(F(Verb.Steer) with { Destination = noEpoch }),
            Check(F(Verb.CancelTurn) with { Destination = noEpoch }), Check(F(Verb.Answer) with { Destination = noEpoch }), Check(f with { Destination = noEpoch }),
            Check(f with { Destination = f.Destination with { Mode = (AddressMode)7 } }), Check(f, new((OriginKind)9, "pc", null)),
            Check(f with { Payload = bad, OriginalUtf8Length = 1, PayloadDigest = Convert.ToHexString(SHA256.HashData(bad)) }), Check(F(text: new('a', 256 * 1024 + 1))),
            Check(f with { OperationId = Guid.Empty }), Check(F(seq: 0)), Check(f with { StreamEpoch = 0 }), Check(f with { Destination = f.Destination with { LogicalSessionId = "" } }),
            Check(launch with { RequestId = Guid.NewGuid(), Destination = f.Destination })]);
        Assert.Equal("unsupported:max-input-bytes", new Capabilities(fake.Declared, 4).Missing(Envelope.Create(f, Person)));
    }

    [Fact]
    public void Receipts_move_forward_only_terminals_are_final_and_unknown_stays_reconciling()
    {
        var done = new Receipt(S.Queued).Move(S.ProviderAdmitted).Move(S.RuntimeIngested).Move(S.Applied).Move(S.Processed);
        var unknown = new Receipt(S.Queued).Uncertain("timeout");
        Assert.True(done.IsTerminal && !unknown.IsTerminal && !unknown.Move(S.RuntimeIngested).Reconciling
            && new Receipt(S.CancelRequested).Uncertain("timeout") is { State: S.CancelUnknown, Reconciling: true } c && c.Move(S.Cancelled).IsTerminal);
        Assert.All(new Func<Receipt>[] { () => done.Move(S.Queued), () => new Receipt(S.RuntimeIngested).Move(S.ProviderAdmitted),
            () => new Receipt(S.ProviderAdmitted).Move(S.Expired), () => new Receipt(S.IdentityConflict).Uncertain("x"), () => unknown.Move(S.Expired),
            () => unknown.Move(S.Superseded), () => unknown.Move(S.RejectedStale), () => unknown.Move(S.Withdrawn), () => unknown.Move(S.TargetEnded) },
            move => Assert.Throws<InvalidOperationException>(move));
    }

    [Theory]
    [InlineData(Verb.Append, AddressMode.Exact, true, "t2", 5, "stale:runtime-epoch")]
    [InlineData(Verb.Steer, AddressMode.SuccessorAllowed, true, "t1", 0, "stale:runtime-epoch")]
    [InlineData(Verb.Steer, AddressMode.Exact, false, "t2", 0, "stale:turn")]
    [InlineData(Verb.Answer, AddressMode.Exact, false, "t1", 0, "stale:question", true)]
    public void Fence_compares_epoch_turn_revision_and_question(Verb verb, AddressMode mode, bool replaced, string turn, long revision, string? expected,
        bool otherQuestion = false) => Assert.Equal(expected, Fence.Check(Envelope.Create(F(verb, mode: mode, question: otherQuestion ? Q2 : Q1), Person),
            new(replaced ? E2 : E1, turn, revision, new HashSet<Guid> { Q1 }), null));

    [Fact]
    public async Task Identical_retry_is_idempotent_and_conflicting_reuse_is_identity_conflict()
    {
        var (inbox, f) = (Inbox(), F());
        Assert.Equal((S.Queued, S.ProviderAdmitted), ((await inbox.AdmitAsync(f, Person)).Receipt!.State, (await inbox.DispatchAsync(f.OperationId)).State));
        Assert.Equal((S.ProviderAdmitted, S.IdentityConflict), ((await inbox.AdmitAsync(f, Person)).Receipt!.State,
            (await inbox.AdmitAsync(F(text: "other", op: f.OperationId), Person)).Receipt!.State));
        Assert.Equal((S.ProviderAdmitted, 1), ((await inbox.DispatchAsync(f.OperationId)).State, fake.Calls.Count));
    }

    [Theory]
    [InlineData(Verb.Steer, Cap.Steer, "unsupported:steer")]
    [InlineData(Verb.Append, Cap.NextTurn, "unsupported:next-turn")]
    [InlineData(Verb.Answer, Cap.AnswerResolution, "unsupported:answer-resolution")]
    [InlineData(Verb.Answer, Cap.SafePoints, null)]
    public async Task Undeclared_capability_stays_in_custody_and_a1_answers_stay_unsupported(Verb verb, Cap removed, string? missing)
    {
        fake.Declared.Remove(removed);
        var (inbox, f) = (Inbox(), F(verb) with { Schedule = removed == Cap.NextTurn ? Schedule.NextTurn : Schedule.NextEligibleBoundary });
        await inbox.AdmitAsync(f, Person);
        var r = await inbox.DispatchAsync(f.OperationId);
        Assert.Equal((S.Queued, verb == Verb.Answer ? "unsupported:answer" : missing, 0), (r.State, r.Reason, fake.Calls.Count));
        Assert.Equal(missing, (await fake.NegotiateAsync(default)).Capabilities.Missing(Envelope.Create(f, Person)));
    }
    [Fact]
    public async Task Exact_incarnation_and_owner_revision_fences_hold_at_intake_and_dispatch()
    {
        var (inbox, append, cancel, s1, s2) = (Inbox(), F(seq: 5), F(Verb.CancelTurn), F(Verb.Steer, seq: 3, rev: 1), F(Verb.Steer, seq: 4, rev: 1));
        foreach (var f in new[] { cancel, F(Verb.Steer, seq: 2) }) { await inbox.AdmitAsync(f, Person); }
        Assert.Equal("stale:owner-revision", (await inbox.AdmitAsync(F(Verb.Steer) with { StreamId = Guid.NewGuid() }, Agent)).Refused);
        Assert.True((await inbox.AdmitAsync(s1, Person)).Receipt is not null && (await inbox.AdmitAsync(s2, Person)).Receipt is not null);
        await inbox.AdmitAsync(append, Person);
        Assert.Equal([S.RejectedStale, S.ProviderAdmitted, S.ProviderAdmitted], [(await inbox.DispatchAsync(cancel.OperationId)).State,
            (await inbox.DispatchAsync(s1.OperationId)).State, (await inbox.DispatchAsync(s2.OperationId)).State]);
        fake.Epoch = E2;
        inbox.EndTarget("ls", E2); // a stale exact operation settles, never waits for a successor of the ended E2
        Assert.Equal("stale:runtime-epoch", (await inbox.AdmitAsync(F(seq: 6), Person)).Refused);
        Assert.Equal((S.RejectedStale, 4L, "steer,steer"), ((await inbox.DispatchAsync(append.OperationId)).State, inbox.OwnerRevision, string.Join(",", fake.Calls)));
    }

    [Fact]
    public async Task Effect_uncertainty_survives_expiry_and_target_end_and_an_ended_target_takes_no_new_work()
    {
        var (inbox, notice, queued) = (Inbox(), F(cls: MessageClass.Expiring, expires: now.AddMinutes(1)), F(seq: 2));
        fake.Next = () => throw new TimeoutException();
        foreach (var f in new[] { notice, queued }) { await inbox.AdmitAsync(f, Person); }
        Assert.True((await inbox.DispatchAsync(notice.OperationId)).Reconciling);
        now = now.AddMinutes(2);
        inbox.EndTarget("ls", E1);
        Assert.Equal(new Receipt(S.TargetEnded), (await inbox.AdmitAsync(F(seq: 3), Person)).Receipt);
        Assert.Equal(new Receipt(S.Queued, true, "outcome-unknown:TimeoutException"), await inbox.DispatchAsync(notice.OperationId));
        Assert.Equal((S.TargetEnded, 1), ((await inbox.DispatchAsync(queued.OperationId)).State, fake.Calls.Count));
        var successor = F(seq: 3) with { Destination = new("ls", AddressMode.SuccessorAllowed, null) };
        await inbox.AdmitAsync(successor, Person);
        Assert.Equal("held:target-ended", (await inbox.DispatchAsync(successor.OperationId)).Reason);
        (fake.Epoch, fake.Next) = (E2, () => new(Outcome.Admitted, "native-2"));
        Assert.Equal(S.ProviderAdmitted, (await inbox.DispatchAsync(successor.OperationId)).State);
    }

    // §2 person rule and the §7 a1/e/g row: rebase only over the same person's own accepted envelopes, never over runtime-UI or
    // unknown increments, a future revision or another principal's input. Agents and cancel never rebase (tested above).
    [Theory]
    [InlineData("own", 0, null)]
    [InlineData("own", 2, "stale:owner-revision")]
    [InlineData("ui", 0, "stale:owner-revision")]
    [InlineData("foreign", 0, "stale:owner-revision")]
    public async Task Person_rebase_passes_only_over_the_persons_own_known_increments(string between, long expected, string? refused)
    {
        var (inbox, steer) = (Inbox(), F(Verb.Steer, seq: 2, rev: expected));
        await inbox.AdmitAsync(F(), Person);
        if (between == "ui") { inbox.ObserveOwnerInput(); }
        if (between == "foreign") { await inbox.AdmitAsync(F() with { StreamId = Guid.NewGuid() }, new(OriginKind.Person, "phone", null)); }
        Assert.Equal(refused, (await inbox.AdmitAsync(steer, Person)).Refused);
        if (refused is null)
        {
            inbox.ObserveOwnerInput(); // a UI increment after acceptance also defeats the dispatch-time rebase
            Assert.Equal(S.RejectedStale, (await inbox.DispatchAsync(steer.OperationId)).State);
        }
    }

    [Fact]
    public async Task Gaps_hold_later_work_only_notices_expire_and_epoch_rollover_needs_a_closed_gap_free_stream()
    {
        var (inbox, notice, next) = (Inbox(), F(cls: MessageClass.Expiring, expires: now.AddMinutes(5)), F(seq: 2));
        var (gapped, closed) = (notice with { OperationId = Guid.NewGuid(), SenderSequence = 2, StreamId = Guid.NewGuid() }, notice with { OperationId = Guid.NewGuid(), StreamId = Guid.NewGuid() });
        var huge = new[] { F(seq: 4294967297), F(seq: 2147483649), next }; // never narrowed to int
        foreach (var f in huge.Concat([gapped, closed])) { await inbox.AdmitAsync(f, Person); }
        foreach (var f in huge) { Assert.Equal("held:sequence-gap", (await inbox.DispatchAsync(f.OperationId)).Reason); }
        Assert.Equal("foreign-or-stale-stream", (await inbox.AdmitAsync(notice, Agent)).Refused);
        await inbox.AdmitAsync(notice, Person);
        Assert.Equal("sequence-closed", (await inbox.AdmitAsync(F(), Person)).Refused);
        Assert.Equal(S.ProviderAdmitted, (await inbox.DispatchAsync(next.OperationId)).State);
        Assert.Equal("stream-epoch-open", (await inbox.AdmitAsync(F() with { StreamEpoch = 2 }, Person)).Refused);
        now = now.AddMinutes(6);
        foreach (var f in new[] { notice, gapped, closed }) { Assert.Equal(S.Expired, (await inbox.DispatchAsync(f.OperationId)).State); }
        Assert.Equal("stream-epoch-open", (await inbox.AdmitAsync(gapped with { OperationId = Guid.NewGuid(), SenderSequence = 1, StreamEpoch = 2 }, Person)).Refused);
        Assert.NotNull((await inbox.AdmitAsync(closed with { OperationId = Guid.NewGuid(), StreamEpoch = 2 }, Person)).Receipt);
    }
    [Theory]
    [InlineData(true, S.RejectedStale)]
    [InlineData(false, S.Queued)]
    public async Task Only_a_proven_no_effect_stale_is_terminal(bool provenNoEffect, S expected)
    {
        var (inbox, f) = (Inbox(), F(Verb.Steer));
        fake.Next = () => new(Outcome.Stale, ProvenNoEffect: provenNoEffect);
        await inbox.AdmitAsync(f, Person);
        var r = await inbox.DispatchAsync(f.OperationId);
        Assert.Equal((expected, !provenNoEffect), (r.State, r.Reconciling));
    }
    [Fact]
    public async Task A_claimed_send_is_dispatched_once_survives_target_end_and_completes_by_compare_and_set()
    {
        var (inbox, f) = (Inbox(), F());
        fake.SendGate = new();
        await inbox.AdmitAsync(f, Person);
        var (first, duplicate) = (inbox.DispatchAsync(f.OperationId), inbox.DispatchAsync(f.OperationId));
        inbox.EndTarget("ls", E1);
        Assert.Equal((S.Queued, true, 1), (await duplicate.WaitAsync(TimeSpan.FromSeconds(5))) is var held ? (held.State, held.Reconciling, fake.Calls.Count) : default);
        Assert.Equal((S.Queued, true), (await inbox.DispatchAsync(f.OperationId)) is var during ? (during.State, during.Reconciling) : default);
        fake.SendGate.SetResult(new(Outcome.Admitted, "native-1"));
        Assert.Equal((S.ProviderAdmitted, S.ProviderAdmitted, 1), ((await first).State, (await inbox.DispatchAsync(f.OperationId)).State, fake.Calls.Count));
    }

    [Fact]
    public async Task Concurrent_identical_admissions_are_accepted_once_retries_need_no_negotiation_and_its_failure_is_reported()
    {
        var (inbox, f) = (Inbox(), F());
        fake.NegotiateGate = new();
        var (a, b) = (inbox.AdmitAsync(f, Person), inbox.AdmitAsync(f, Person));
        fake.NegotiateGate.SetResult();
        Assert.Equal(((await a).Receipt, 1L), ((await b).Receipt, inbox.OwnerRevision));
        fake.NegotiateGate = new();
        fake.NegotiateGate.SetException(new TimeoutException()); // retained evidence stays reachable without the runtime (§2)
        Assert.Equal((S.Queued, S.IdentityConflict), ((await inbox.AdmitAsync(f, Person)).Receipt!.State, (await inbox.AdmitAsync(F(text: "x", op: f.OperationId), Person)).Receipt!.State));
        Assert.Equal(("runtime-unreachable", "held:runtime-unreachable"), ((await inbox.AdmitAsync(F(seq: 2), Person)).Refused, (await inbox.DispatchAsync(f.OperationId)).Reason));
        await Assert.ThrowsAsync<ArgumentException>(() => inbox.DispatchAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task A_retry_whose_negotiation_fails_still_gets_the_receipt_its_twin_put_in_custody()
    {
        var (inbox, f, first, second) = (Inbox(), F(), new TaskCompletionSource(), new TaskCompletionSource());
        fake.NegotiateGate = first;
        var a = inbox.AdmitAsync(f, Person);
        fake.NegotiateGate = second;
        var b = inbox.AdmitAsync(f, Person);
        first.SetResult();
        second.SetException(new TimeoutException());
        Assert.Equal(((await a).Receipt, null), ((await b).Receipt, (await b).Refused));
    }

    [Fact]
    public async Task A_notice_that_expires_during_negotiation_is_never_handed_off()
    {
        var (inbox, notice) = (Inbox(), F(cls: MessageClass.Expiring, expires: now.AddMinutes(1)));
        await inbox.AdmitAsync(notice, Person);
        fake.NegotiateGate = new();
        var dispatch = inbox.DispatchAsync(notice.OperationId);
        now = now.AddMinutes(2);
        fake.NegotiateGate.SetResult();
        Assert.Equal((S.Expired, 0), ((await dispatch).State, fake.Calls.Count));
    }

    sealed class FakeAdapter : IInboxAdapter
    {
        public Dictionary<Cap, Capability> Declared = Enum.GetValues<Cap>().Where(c => c is not Cap.EffectTimeFencing).ToDictionary(c => c, _ => Capability.Supported);
        public Guid Epoch = E1;
        public List<string> Calls = [];
        public Func<AdapterResult> Next = () => new(Outcome.Admitted, "native-1");
        public TaskCompletionSource? NegotiateGate;
        public TaskCompletionSource<AdapterResult>? SendGate;
        public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
        {
            if (NegotiateGate is { } gate) { await gate.Task; }
            return new(new(Declared, 256 * 1024), Epoch, new("t1", new HashSet<Guid> { Q1 }));
        }
        Task<AdapterResult> Call(string name) { Calls.Add(name); return SendGate?.Task ?? Task.FromResult(Next()); }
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
