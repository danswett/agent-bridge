using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Xunit;

public sealed class ReplyKeyHandoffTests : IAsyncLifetime
{
    const string Target = "22222222-2222-4222-8222-222222222222";
    const string Other = "33333333-3333-4333-8333-333333333333";
    readonly Fixture fixture = new();
    readonly Console console = new();
    SessionSource source = null!;

    public async Task InitializeAsync()
    {
        var events = fixture.CopilotSession(Target, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        var other = fixture.CopilotSession(Other, 101);
        Fixture.Append(other, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 101);
        source = fixture.Source();
        await source.RefreshAsync();
        console.Typed = (pid, words) => Fixture.Append(pid == 100 ? events : other, Copilot.User(words, 10));
    }

    public async Task DisposeAsync() { await source.DisposeAsync(); fixture.Dispose(); }

    ReplyService Replier(Action<string>? log = null, AttachmentStore? attachments = null) => new(new DeliveryGate(), source, fixture.Processes,
        new Probe(), new Guard(), console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome,
            PlatformSupported = true,
            PreRead = false,
            ConfirmTimeout = TimeSpan.FromMilliseconds(100),
            PollInterval = TimeSpan.FromMilliseconds(10),
        }, log, attachments);

    static ReplyRequest Request() => new() { Id = Target, Request = Guid.NewGuid().ToString("D"), Text = "report" };

    const string Peer = "phone-device";
    AttachmentStore Store() => new(new AttachmentOptions { StagingRoot = Path.Combine(fixture.Root, "staging") }, sweep: false);

    static AttachmentRef Upload(AttachmentStore store)
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        var start = new AttachmentStart { Attachment = Guid.NewGuid().ToString(), Name = "shot.png", Type = "image/png", Size = png.Length,
            Sha256 = Attachments.Base64Url(SHA256.HashData(png)) };
        store.Start(Peer, start);
        Assert.True(store.Chunk(Peer, new() { Attachment = start.Attachment, Offset = 0, Data = Convert.ToBase64String(png) }).Complete);
        return new() { Id = start.Attachment };
    }

    static Action<string> FailTypedLog()
    {
        var fail = true;
        return line =>
        {
            if (fail && line.StartsWith("typed a reply into", StringComparison.Ordinal))
            { fail = false; throw new IOException("fixture log unavailable after the injector returned"); }
        };
    }

    [Fact]
    public async Task An_exception_after_typing_an_attachment_reply_keeps_its_staged_copy_and_consumes_the_upload()
    {
        using var store = Store();
        var request = Request() with { Attachments = [Upload(store)] };
        var replier = Replier(FailTypedLog(), store);
        var result = await replier.ReplyAsync(request, Peer);
        Assert.Equal((AnswerOutcome.Unconfirmed, ReplyKeyDisposition.MayHaveBeenSent), (result.Outcome, result.KeyDisposition));
        Assert.Single(Directory.GetFiles(store.StagingRoot));
        Assert.Equal(0, store.Count);
        Assert.Equal(result.KeyDisposition, (await replier.ReplyAsync(request, Peer)).KeyDisposition);
        Assert.Equal(1, console.Calls);
    }

    [Fact]
    public async Task A_proven_nothing_typed_keeps_the_upload_for_another_try_even_when_its_log_fails()
    {
        using var store = Store();
        console.Status = InjectionStatus.NothingTyped;
        var result = await Replier(FailTypedLog(), store).ReplyAsync(Request() with { Attachments = [Upload(store)] }, Peer);
        Assert.Equal((AnswerOutcome.Refused, ReplyKeyDisposition.NoKeysSent), (result.Outcome, result.KeyDisposition));
        Assert.Empty(Directory.GetFiles(store.StagingRoot));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task An_exception_after_typing_without_a_callback_never_proves_no_keys_went()
    {
        var replier = Replier(FailTypedLog());
        var request = Request();
        var result = await replier.ReplyAsync(request);
        Assert.Equal((AnswerOutcome.Unconfirmed, ReplyKeyDisposition.MayHaveBeenSent), (result.Outcome, result.KeyDisposition));
        Assert.Equal(1, console.Calls);
        var duplicate = await replier.ReplyAsync(request);
        Assert.Equal(result.KeyDisposition, duplicate.KeyDisposition);
        Assert.Equal(1, console.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_proven_pre_injector_refusal_or_failed_preflight_records_no_keys(bool exception)
    {
        var request = Request() with
        {
            StillCurrent = exception ? () => throw new IOException("fixture preflight failed") : () => false,
        };
        var result = await Replier().ReplyAsync(request);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(0, console.Calls);
    }

    [Fact]
    public async Task A_sessions_delivered_outcome_is_never_disclosed_to_another_target()
    {
        var replier = Replier();
        var request = Request();
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request)).Outcome);
        var foreign = await replier.ReplyAsync(request with { Id = Other });
        Assert.Equal((AnswerOutcome.Refused, ReplyKeyDisposition.MayHaveBeenSent), (foreign.Outcome, foreign.KeyDisposition));
        Assert.Equal(1, console.Calls);
    }

    [Fact]
    public async Task Claim_outcomes_are_scoped_to_the_canonical_target_and_generation()
    {
        var replier = Replier();
        var request = Request() with { ClaimGeneration = Guid.NewGuid() };
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request)).Outcome);
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request)).Outcome);
        Assert.Equal(1, console.Calls);
        var next = await replier.ReplyAsync(request with { ClaimGeneration = Guid.NewGuid(), StillCurrent = () => false });
        Assert.Equal((AnswerOutcome.Stale, ReplyKeyDisposition.NoKeysSent), (next.Outcome, next.KeyDisposition));
        Assert.Equal(AnswerOutcome.Delivered, (await replier.ReplyAsync(request with { Id = Other })).Outcome);
        Assert.Equal(2, console.Calls);
    }

    [Fact]
    public void Protocol_callers_cannot_supply_or_observe_a_claim_generation()
    {
        var request = Request() with { ClaimGeneration = Guid.NewGuid() };
        var wire = JsonSerializer.SerializeToElement(request, ProtocolJson.Options);
        Assert.False(wire.TryGetProperty("claimGeneration", out _));
        var spoof = JsonSerializer.Deserialize<ReplyRequest>(
            $$"""{"id":"{{Target}}","request":"{{request.Request}}","claimGeneration":"{{request.ClaimGeneration}}"}""", ProtocolJson.Options)!;
        Assert.Null(spoof.ClaimGeneration);
    }

    sealed class Probe : IAgentHaBridgeProbe { public string? Active() => null; }
    sealed class Guard : ITargetGuard { public string? Refuse(int processId) => null; }
    sealed class Console : IConsoleInjector
    {
        public int Calls;
        public InjectionStatus Status = InjectionStatus.Typed;
        public Action<int, string>? Typed;
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConsoleScreen(
            [
                "\u25CF Done.", "", "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", "\u2503",
                "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580",
                " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab",
            ], null));
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Status == InjectionStatus.Typed) { Typed?.Invoke(processId, plan.Sends[0].Text); }
            return Task.FromResult(new InjectionResult(Status, "fixture"));
        }
    }
}
