using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Tests.Adapters;

// Shared conformance for every IInboxAdapter (inbox-contract §3, §5, §8). A provider's test class derives from this and supplies a driver
// over its own fake runtime; every fact below then runs against that adapter unchanged. The facts pin what custody (InboxHost), replies
// (InboxReplies) and state (RuntimeState) rely on, not any one provider's wire protocol:
// - ordinary next-turn messages are supported, and anything declared unsupported carries its reason (undeclared is unsupported);
// - admitted means the input was handed to the runtime, once per operation; the same identity replays, another fingerprint conflicts;
// - input sent while a turn runs is held in order, never refused, typed or dropped;
// - a normal turn end is processed evidence, and events report turn-start and turn-end:<reason> in order;
// - a lost transport is unknown, never ended; ended needs keeper-observed exit.
public abstract class AdapterConformance
{
    protected abstract IInboxAdapter Adapter { get; }
    // Plays the runtime's side of negotiation and returns the adapter's negotiation.
    protected abstract Task<Negotiation> ReadyAsync();
    // Waits until the runtime began a turn on input with exactly this text (consumed, not just queued), and returns what EndTurn needs.
    protected abstract Task<object> ReceivedAsync(string text);
    // Ends the turn normally (the provider's ordinary stop reason).
    protected abstract void EndTurn(object turn);
    // The transport closes without the process being seen to exit.
    protected abstract void LoseTransport();
    // The keeper observed the runtime process exit.
    protected abstract void Exit();
    // True when the runtime received nothing more for a short while.
    protected abstract Task<bool> SilentAsync();

    protected static Envelope Append(string text, Guid? op = null, int pad = 0)
    {
        var bytes = Encoding.UTF8.GetBytes(text + new string('x', pad));
        return Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.NewGuid(), 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes,
            DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    Task<List<string>> Kinds(int count) => Adapter.SubscribeAsync(0, default)
        .Where(e => e.Kind is "turn-start" or "unknown" or "ended" || e.Kind.StartsWith("turn-end:", StringComparison.Ordinal))
        .Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task Conformance_ordinary_messages_are_supported_and_oversized_input_has_no_effect()
    {
        var n = await ReadyAsync();
        // Undeclared is unsupported and the core never falls back, so only what is declared unsupported must say why.
        Assert.True(n.Capabilities.Allows(Cap.Append) && n.Capabilities.Allows(Cap.NextTurn), "every adapter carries ordinary next-turn messages");
        foreach (var (cap, c) in n.Capabilities.Declared)
        {
            if (c.Level == Support.Unsupported) { Assert.False(string.IsNullOrWhiteSpace(c.Reason), $"{cap} is unsupported without a reason"); }
        }
        Assert.True(n.Capabilities.MaxInputBytes > 0);
        var big = await Adapter.SendAsync(Append("", pad: n.Capabilities.MaxInputBytes + 1), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((Outcome.Unsupported, true), (big.Outcome, big.ProvenNoEffect));
        Assert.True(await SilentAsync());
    }

    [Fact]
    public async Task Conformance_input_is_admitted_once_per_operation_and_a_normal_turn_end_is_processed()
    {
        await ReadyAsync();
        var env = Append("hello é 🚀");
        var admitted = await Adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Outcome.Admitted, admitted.Outcome);
        var turn = await ReceivedAsync("hello é 🚀");
        Assert.Equal(admitted, await Adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(10)));
        var conflict = await Adapter.SendAsync(Append("other", env.Fields.OperationId), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), (conflict.Outcome, conflict.ProvenNoEffect, conflict.State));
        EndTurn(turn);
        Assert.Equal<string>(["turn-start", "turn-end:"], (await Kinds(2)).Select(k => k.StartsWith("turn-end:", StringComparison.Ordinal) ? "turn-end:" : k));
        // An outcome query is optional (§5): an adapter reports processed evidence for the turn that consumed it, or claims nothing.
        var q = await Adapter.QueryOutcomeAsync(env.Fields.OperationId, default);
        Assert.True(q is { Outcome: Outcome.Evidence, State: S.Processed } || q.Outcome is Outcome.Unknown or Outcome.Unsupported,
            $"a query claimed {q.Outcome}/{q.State} without processed evidence");
        Assert.True(await SilentAsync());
    }

    [Fact]
    public async Task Conformance_input_during_a_turn_is_held_in_order_never_refused()
    {
        await ReadyAsync();
        await Adapter.SendAsync(Append("first"), default).WaitAsync(TimeSpan.FromSeconds(10));
        var first = await ReceivedAsync("first");
        var (second, third) = (Adapter.SendAsync(Append("second"), default), Adapter.SendAsync(Append("third"), default));
        // A runtime-owned next-turn queue may already hold them; what matters is that no turn starts on them while this one runs.
        Assert.False(second.IsCompleted && (await second).Outcome is Outcome.Refused or Outcome.Unsupported);
        EndTurn(first);
        var next = await ReceivedAsync("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        EndTurn(next);
        await ReceivedAsync("third");
        Assert.Equal(Outcome.Admitted, (await third.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
    }

    [Fact]
    public async Task Conformance_a_lost_transport_is_unknown_and_only_exit_is_ended()
    {
        await ReadyAsync();
        await Adapter.SendAsync(Append("working"), default).WaitAsync(TimeSpan.FromSeconds(10));
        await ReceivedAsync("working");
        LoseTransport();
        var lost = await Kinds(2);
        Assert.Equal<string>(["turn-start", "unknown"], lost);
        var late = await Adapter.SendAsync(Append("late"), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(late.ProvenNoEffect || late.Outcome == Outcome.Unknown, "input after a lost transport must not claim an effect");
        Assert.NotEqual(Outcome.Admitted, late.Outcome);
        // A window can only miss a wrong "ended" here, never fail a correct adapter; the real one is awaited below.
        Assert.DoesNotContain("ended", await KindsWithin(TimeSpan.FromMilliseconds(300)));
        Exit();
        var all = new List<string>();
        await foreach (var e in Adapter.SubscribeAsync(0, default).WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token))
        {
            all.Add(e.Kind);
            if (e.Kind == "ended") { break; }
        }
        Assert.Equal("ended", all.LastOrDefault()); // a stream that finishes without it, or a timeout, fails here
        Assert.Equal<string>(["turn-start", "unknown"], all.Where(k => k is "turn-start" or "unknown").Distinct());
    }

    async Task<List<string>> KindsWithin(TimeSpan window)
    {
        using var cts = new CancellationTokenSource(window);
        var kinds = new List<string>();
        try { await foreach (var e in Adapter.SubscribeAsync(0, cts.Token)) { kinds.Add(e.Kind); } }
        catch (OperationCanceledException) { }
        return kinds;
    }
}
