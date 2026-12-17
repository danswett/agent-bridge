using AgentBridge.Host.Delivery.Inbox;
using Xunit;

public sealed class CopilotInboxAdapterTests
{
    static InboxDispatch Input(InboxPriority priority = InboxPriority.Normal) => new(
        Guid.NewGuid(), "logical-session", Guid.NewGuid(), new string('a', 64),
        "  [person] complete\r\nmessage \t", priority,
        priority == InboxPriority.Urgent ? InboxVerb.Steer : InboxVerb.Send,
        priority == InboxPriority.Urgent ? "turn-1" : null,
        priority == InboxPriority.Urgent ? 7 : null);

    [Theory]
    [InlineData(false, "enqueue")]
    [InlineData(true, "immediate")]
    public async Task Whole_input_uses_the_native_schedule_without_normalizing_or_aborting(bool urgent, string mode)
    {
        var sdk = new FakeSdk(); var gate = new FakeGate();
        var adapter = new CopilotInboxAdapter(gate, sdk); var input = Input(urgent ? InboxPriority.Urgent : InboxPriority.Normal);
        Assert.Equal(InboxAdapterState.ProviderAdmitted, (await adapter.SubmitAsync(input)).State);
        Assert.Equal(new(input.OperationId, input.Text, mode), Assert.Single(sdk.Sends));
        Assert.Equal(input, gate.Seen);
        Assert.False(gate.Held);
        Assert.Equal("unsupported:applied-receipt", adapter.Capability("applied-receipt"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("legacy")]
    public async Task Missing_or_legacy_owners_never_reach_the_SDK_and_a_gate_refusal_is_not_latched(string? owner)
    {
        var sdk = new FakeSdk(); var gate = new FakeGate { Owner = owner };
        var adapter = new CopilotInboxAdapter(gate, sdk); var input = Input();
        Assert.Equal("input-not-admitted", (await adapter.SubmitAsync(input)).Reason);
        Assert.Empty(sdk.Sends);
        gate.Owner = "inbox";
        Assert.Equal(InboxAdapterState.ProviderAdmitted, (await adapter.SubmitAsync(input)).State);
        Assert.Single(sdk.Sends);
    }

    [Theory]
    [InlineData("cancel-turn")]
    [InlineData("answer")]
    public async Task Unsupported_controls_never_become_text_or_abort(string capability)
    {
        var sdk = new FakeSdk(); var adapter = new CopilotInboxAdapter(new FakeGate(), sdk);
        var result = await adapter.SubmitAsync(Input() with { Verb = capability == "answer" ? InboxVerb.Answer : InboxVerb.CancelTurn });
        Assert.Equal(InboxAdapterState.Unsupported, result.State);
        Assert.Equal("unsupported:" + capability, result.Reason);
        Assert.Equal(result.Reason, adapter.Capability(capability));
        Assert.Equal("unsupported:durable-idempotence", adapter.Capability("durable-idempotence"));
        Assert.Empty(sdk.Sends);
    }

    [Fact]
    public async Task Concurrent_retries_share_one_admission_and_conflicts_do_not_change_original_evidence()
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sdk = new FakeSdk { Send = _ => completion.Task }; var gate = new FakeGate();
        var adapter = new CopilotInboxAdapter(gate, sdk); var input = Input();
        var first = adapter.SubmitAsync(input); var retry = adapter.SubmitAsync(input);
        Assert.True(gate.Held);
        Assert.Same(first, retry);
        foreach (var conflicting in new[] { input with { Text = input.Text + " " }, input with { Fingerprint = new string('b', 64) },
            input with { Priority = InboxPriority.Urgent }, input with { RuntimeEpoch = Guid.NewGuid() },
            input with { LogicalSessionId = "other" }, input with { ExpectedOwnerRevision = 8 } })
        { Assert.Equal("identity-conflict", (await adapter.SubmitAsync(conflicting).WaitAsync(TimeSpan.FromSeconds(5))).Reason); }
        completion.SetResult("native-1");
        Assert.Equal("native-1", (await first).NativeId);
        Assert.Equal(await first, await adapter.SubmitAsync(input));
        Assert.Single(sdk.Sends); Assert.False(gate.Held);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("cancelled")]
    [InlineData("missing-id")]
    [InlineData("provider-specific")]
    public async Task Uncertain_calls_remain_reconciling_and_never_resubmit(string failure)
    {
        var sdk = new FakeSdk { Send = _ => failure switch
        {
            "timeout" => Task.FromException<string?>(new TimeoutException()),
            "io" => Task.FromException<string?>(new IOException()),
            "cancelled" => Task.FromCanceled<string?>(new CancellationToken(true)),
            "provider-specific" => Task.FromException<string?>(new InvalidOperationException()),
            _ => Task.FromResult<string?>(null)
        }};
        var gate = new FakeGate(); var adapter = new CopilotInboxAdapter(gate, sdk); var input = Input();
        var result = await adapter.SubmitAsync(input);
        Assert.Equal(InboxAdapterState.Reconciling, result.State);
        Assert.NotNull(result.Reason); Assert.Null(result.NativeId);
        Assert.Equal(result, await adapter.SubmitAsync(input)); Assert.Single(sdk.Sends);
        Assert.False(gate.Held);
    }

    [Fact]
    public async Task Invalid_controls_and_oversized_or_invalid_UTF8_are_refused_whole()
    {
        var sdk = new FakeSdk(); var adapter = new CopilotInboxAdapter(new FakeGate(), sdk);
        foreach (var input in new[] { Input(InboxPriority.Urgent) with { ExpectedTurnId = null },
            Input(InboxPriority.Urgent) with { ExpectedOwnerRevision = null },
            Input() with { Text = new string('x', 256 * 1024 + 1) }, Input() with { Text = "\ud800" },
            Input() with { OperationId = Guid.Empty }, Input() with { Fingerprint = "not-a-digest" },
            Input() with { Priority = InboxPriority.Urgent } })
        { Assert.Equal(InboxAdapterState.Refused, (await adapter.SubmitAsync(input)).State); }
        Assert.Empty(sdk.Sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lease_release_failure_preserves_admission_or_uncertainty_without_resubmitting(bool sdkFailed)
    {
        var sdk = new FakeSdk();
        if (sdkFailed) { sdk.Send = _ => Task.FromException<string?>(new TimeoutException()); }
        var adapter = new CopilotInboxAdapter(new FakeGate { ThrowOnRelease = true }, sdk); var input = Input();
        var result = await adapter.SubmitAsync(input);
        Assert.Equal(sdkFailed ? InboxAdapterState.Reconciling : InboxAdapterState.ProviderAdmitted, result.State);
        Assert.Equal(sdkFailed ? null : "native-1", result.NativeId);
        Assert.Contains("ownership-release-unknown:IOException", result.Reason);
        if (sdkFailed) { Assert.Contains("sdk-outcome-unknown:TimeoutException", result.Reason); }
        Assert.Equal(result, await adapter.SubmitAsync(input)); Assert.Single(sdk.Sends);
    }

    [Fact]
    public async Task Retained_attempts_are_bounded_without_evicting_prior_identity()
    {
        var sdk = new FakeSdk(); var adapter = new CopilotInboxAdapter(new FakeGate(), sdk); var first = Input();
        await adapter.SubmitAsync(first);
        for (var i = 1; i < 128; i++) { await adapter.SubmitAsync(Input()); }
        Assert.Equal("unsupported:adapter-lifetime-exhausted", (await adapter.SubmitAsync(Input())).Reason);
        Assert.Equal(InboxAdapterState.ProviderAdmitted, (await adapter.SubmitAsync(first)).State);
        Assert.Equal(128, sdk.Sends.Count);
    }

    [Fact]
    public async Task Cancellation_before_handoff_does_not_consume_the_identity_or_acquire_ownership()
    {
        var sdk = new FakeSdk(); var gate = new FakeGate();
        var adapter = new CopilotInboxAdapter(gate, sdk); var input = Input();
        Assert.Equal("cancelled-before-submit", (await adapter.SubmitAsync(input, new CancellationToken(true))).Reason);
        Assert.Empty(sdk.Sends); Assert.Null(gate.Seen);
        Assert.Equal(InboxAdapterState.ProviderAdmitted, (await adapter.SubmitAsync(input)).State);
        Assert.Single(sdk.Sends);
    }

    sealed class FakeSdk : ICopilotSdkInput
    {
        internal readonly List<CopilotSdkSend> Sends = [];
        internal Func<CopilotSdkSend, Task<string?>> Send = _ => Task.FromResult<string?>("native-1");
        public Task<string?> SendAsync(CopilotSdkSend input, CancellationToken cancellationToken)
        { Sends.Add(input); return Send(input); }
    }

    sealed class FakeGate : IInboxInputGate
    {
        internal string? Owner = "inbox";
        internal bool Held;
        internal bool ThrowOnRelease;
        internal InboxDispatch? Seen;
        public IDisposable? TryAcquireInbox(InboxDispatch input)
        {
            Seen = input;
            if (Owner != "inbox") { return null; }
            Assert.False(Held); Held = true; return new Lease(this);
        }
        sealed class Lease(FakeGate gate) : IDisposable
        {
            public void Dispose()
            {
                gate.Held = false;
                if (gate.ThrowOnRelease) { throw new IOException(); }
            }
        }
    }
}
