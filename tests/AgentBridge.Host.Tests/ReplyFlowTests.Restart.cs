using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class ReplyFlowTests
{
    ReplyService DurableReplier(P256KeyPair key, TimeProvider? time = null, Action<string>? log = null)
    {
        var ledger = new ReplyClaimLedger(Path.Combine(f.Root, "person-claims"), key, log ?? (_ => { }), time);
        Assert.True(ledger.Initialize());
        return Replier(time: time, history: new PersonReplyHistory(ledger));
    }

    static ReplyRequest PersonReply() => new()
    {
        Id = Id, Request = Guid.NewGuid().ToString("D"), Text = "one durable person reply",
        IntentSource = () => ReplyIntent.Steer,
    };

    void ServePerson(ReplyService replier, TaskCompletionSource<ReplyResult>? completed = null)
    {
        Serve(null, replier);
        host.Hub.Handler = async (c, op, data) =>
        {
            var result = await served.HandleAsync(c, op, data, null, null, replyIntent: () => ReplyIntent.Steer);
            if (result is ReplyResult reply) { completed?.TrySetResult(reply); }
            return result;
        };
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Person_reply_lost_response_reconnects_after_restart_without_typing_again(bool expireMemory)
    {
        using var key = P256KeyPair.Generate();
        var time = new FakeTimeProvider(Fixture.T0);
        var replier = DurableReplier(key, time);
        var request = PersonReply();
        var completed = new TaskCompletionSource<ReplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        injector.Gate = release.Task;
        ServePerson(replier, completed);
        using var lost = new CancellationTokenSource();
        var channel = await OpenAsync();
        var pending = channel.RequestAsync(Ops.SessionReply, new { id = Id, request = request.Request, text = request.Text }, ct: lost.Token);
        try
        {
            await injector.PlansReached(1).WaitAsync(Patience);
            lost.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AnswerOutcome.Delivered, (await completed.Task.WaitAsync(Patience)).Outcome);
        time.Advance(TimeSpan.FromMinutes(expireMemory ? 16 : 8));
        using var stopped = await gate.PrepareStopAsync(Patience);
        Assert.NotNull(stopped);
        ServePerson(expireMemory ? replier : DurableReplier(key, time));
        var retry = await ReplyAsync(await OpenAsync(), request.Text!, request.Request.ToUpperInvariant());
        Assert.Equal("delivered", retry.Outcome);
        Assert.Single(injector.Plans);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Person_reply_reuse_binds_the_exact_body_and_authenticated_device(bool restart)
    {
        using var key = P256KeyPair.Generate();
        var replier = DurableReplier(key);
        var request = PersonReply();
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request, "phone")).Outcome);
        if (restart) { replier = DurableReplier(key); }
        Assert.Equal(AnswerOutcome.Refused, (await replier.ReplyAsync(request with { Text = "changed reply" }, "phone")).Outcome);
        Assert.Equal(AnswerOutcome.Refused, (await replier.ReplyAsync(request, "another-device")).Outcome);
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request, "phone")).Outcome);
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task Person_reply_uncertain_typing_survives_restart_without_a_second_attempt()
    {
        using var key = P256KeyPair.Generate();
        var request = PersonReply();
        injector.OnInject = _ => throw new IOException("fixture lost injector response");
        var first = await DurableReplier(key).ReplyAsync(request, "phone");
        Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, first.KeyDisposition);
        var retry = await DurableReplier(key).ReplyAsync(request, "phone");
        Assert.Equal(AnswerOutcome.Unconfirmed, retry.Outcome);
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task Person_reply_missing_durable_evidence_never_falls_back_to_typing()
    {
        using var key = P256KeyPair.Generate();
        var replier = DurableReplier(key);
        File.Delete(Path.Combine(f.Root, "person-claims", ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName));
        var result = await replier.ReplyAsync(PersonReply(), "phone");
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task Person_reply_unfinished_claim_survives_restart_before_delivery()
    {
        using var key = P256KeyPair.Generate();
        var ledger = new ReplyClaimLedger(Path.Combine(f.Root, "person-claims"), key, _ => { });
        Assert.True(ledger.Initialize());
        var request = PersonReply();
        var history = new PersonReplyHistory(ledger);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ReplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = history.DeliverAsync(request, "phone", () => { reached.SetResult(); return finish.Task; });
        await reached.Task.WaitAsync(Patience);
        try
        {
            Assert.Equal(AnswerOutcome.Unconfirmed, (await DurableReplier(key).ReplyAsync(request, "phone")).Outcome);
            Assert.Empty(injector.Plans);
        }
        finally { finish.SetResult(new(AnswerOutcome.Unconfirmed)); await pending; }
    }

    [Fact]
    public async Task Person_reply_completion_write_failure_returns_uncertainty_without_retyping()
    {
        using var key = P256KeyPair.Generate();
        var fail = false;
        var ledger = new ReplyClaimLedger(Path.Combine(f.Root, "person-claims"), key, _ => { }, null,
            (path, bytes) => { if (fail) { throw new IOException("fixture marker write failure"); } DeviceMacFile.Write(path, bytes, _ => { }); });
        Assert.True(ledger.Initialize());
        var onInject = injector.OnInject;
        injector.OnInject = plan => { onInject?.Invoke(plan); fail = true; };
        var request = PersonReply();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier(history: new PersonReplyHistory(ledger)).ReplyAsync(request, "phone")).Outcome);
        Assert.Equal(AnswerOutcome.Delivered, (await DurableReplier(key).ReplyAsync(request, "phone")).Outcome);
        Assert.Single(injector.Plans);
    }

    [Theory, InlineData(AnswerOutcome.Refused, false), InlineData(AnswerOutcome.Stale, false), InlineData(AnswerOutcome.Delivered, true)]
    public async Task Person_reply_history_preserves_a_cleared_draft_even_when_delivery_or_completion_fails(AnswerOutcome outcome, bool failWrite)
    {
        using var key = P256KeyPair.Generate();
        var fail = false;
        var ledger = new ReplyClaimLedger(Path.Combine(f.Root, "person-claims"), key, _ => { }, null,
            (path, bytes) => { if (fail) { throw new IOException("fixture marker write failure"); } DeviceMacFile.Write(path, bytes, _ => { }); });
        Assert.True(ledger.Initialize());
        var original = new ReplyResult(outcome, "fixture stopped after clearing")
        { Cleared = new("unfinished draft", []), Input = ComposerInput.From("late draft"), Refusal = ReplyRefusal.Occupied };
        var result = await new PersonReplyHistory(ledger).DeliverAsync(PersonReply(), "phone",
            () => { fail = failWrite; return Task.FromResult(original); });
        Assert.Equal(original.Cleared, result.Cleared);
        Assert.Equal(failWrite ? AnswerOutcome.Unconfirmed : outcome, result.Outcome);
        if (!failWrite)
        {
            Assert.Equal(original.Reason, result.Reason);
            Assert.Same(original.Input, result.Input);
            Assert.Equal(original.Refusal, result.Refusal);
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Person_reply_non_person_delivery_does_not_depend_on_the_person_ledger(bool internalLane)
    {
        using var key = P256KeyPair.Generate();
        var logs = new List<string>();
        var replier = DurableReplier(key, log: logs.Add);
        File.Delete(Path.Combine(f.Root, "person-claims", ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName));
        var request = PersonReply() with { IntentSource = () => ReplyIntent.Unknown, ClaimGeneration = internalLane ? Guid.NewGuid() : null };
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request, "agent")).Outcome);
        Assert.Single(injector.Plans);
        if (internalLane) { Assert.Empty(logs); }
        else { Assert.Contains(logs, line => line.Contains("ledger unavailable", StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task Person_reply_proven_unsent_refusal_releases_only_that_claim()
    {
        using var key = P256KeyPair.Generate();
        var request = PersonReply();
        probe.Reason = "fixture read-only";
        var refused = await DurableReplier(key).ReplyAsync(request, "phone");
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, refused.KeyDisposition);
        Assert.Empty(injector.Plans);
        probe.Reason = null;
        Assert.Equal(AnswerOutcome.Delivered, (await DurableReplier(key).ReplyAsync(request, "phone")).Outcome);
        Assert.Single(injector.Plans);
    }

    [Theory, InlineData("files"), InlineData("clear"), InlineData("intent"), InlineData("mode")]
    public async Task Person_reply_restart_rejects_changed_attachments_clear_or_ingress(string change)
    {
        using var key = P256KeyPair.Generate();
        var request = PersonReply();
        Assert.Equal(AnswerOutcome.Delivered, (await DurableReplier(key).ReplyAsync(request, "phone")).Outcome);
        var changed = change switch
        {
            "files" => request with { Attachments = [new() { Id = Guid.NewGuid().ToString("D") }] },
            "clear" => request with { Clear = new() { Body = "b", By = "d", Mac = "m" } },
            "mode" => request with { Mode = ReplyMode.Queue },
            _ => request with { IntentSource = () => ReplyIntent.Unknown },
        };
        var refused = await DurableReplier(key).ReplyAsync(changed, "phone");
        Assert.Equal(AnswerOutcome.Refused, refused.Outcome);
        Assert.Contains("belongs to", refused.Reason);
        Assert.Single(injector.Plans);
    }
}
