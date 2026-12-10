using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;
using Xunit;

public sealed class ProtectedInputObserverTests : IDisposable
{
    const string Id = "22222222-2222-4222-8222-222222222222";
    readonly Fixture f = new();
    readonly string events;

    public ProtectedInputObserverTests() => events = f.CopilotSession(Id, 100);
    public void Dispose() => f.Dispose();
    static string Ask(string id, int at, string? agent = null) =>
        Copilot.ToolStart(id, "ask_user", new { unsupported = "still protected" }, at, agent);

    [Theory]
    [InlineData(null)]
    [InlineData("helper")]
    public void A_single_main_or_delegate_form_retains_its_identity_without_requiring_an_answerable_schema(string? agent)
    {
        Fixture.Append(events, Ask("q1", 1, agent));
        var state = new CopilotInput(events).Read();
        Assert.True(state.Asking);
        Assert.Equal((ProtectedInputKind.Form, "q1", agent),
            (state.ProtectedInput.Kind, state.ProtectedInput.CallId, state.ProtectedInput.AgentId));
    }

    [Fact]
    public void Permission_competing_and_resumed_inputs_are_not_reported_as_one_current_form()
    {
        var input = new CopilotInput(events);
        Fixture.Append(events, Copilot.Event("permission.requested", new { requestId = "r1" }, 1));
        Assert.Equal(ProtectedInputKind.Permission, input.Read().ProtectedInput.Kind);
        Fixture.Append(events, Ask("q1", 2));
        Assert.Equal(ProtectedInputKind.Competing, input.Read().ProtectedInput.Kind);
        Fixture.Append(events, Copilot.Event("permission.completed", new { requestId = "r1" }, 3), Ask("q2", 4, "helper"));
        Assert.Equal(ProtectedInputKind.Competing, input.Read().ProtectedInput.Kind);
        Fixture.Append(events, Copilot.ToolDone("q1", 5));
        Assert.Equal("q2", input.Read().ProtectedInput.CallId);
        Fixture.Append(events, Copilot.Event("session.resume", new { }, 6));
        var resumed = input.Read();
        Assert.True(resumed.Asking && resumed.Resumed);
        Assert.Equal(ProtectedInputKind.Resumed, resumed.ProtectedInput.Kind);
        Fixture.Append(events, Copilot.ToolDone("q2", 7, agentId: "helper"));
        Assert.Equal(ProtectedInputKind.None, input.Read().ProtectedInput.Kind);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("truncated")]
    [InlineData("replaced")]
    public void Incomplete_or_replaced_transcripts_invalidate_the_diagnostic(string change)
    {
        Fixture.Append(events, Ask("q1", 1));
        var input = new CopilotInput(events);
        Assert.Equal(ProtectedInputKind.Form, input.Read().ProtectedInput.Kind);
        if (change == "partial") { File.AppendAllText(events, "{\"type\":\"tool.execution_complete\""); }
        else if (change == "truncated") { File.WriteAllText(events, "\n"); }
        else
        {
            File.Move(events, events + ".old");
            Fixture.Append(events, Ask("q2", 2));
        }
        Assert.Equal(ProtectedInputKind.Unknown, input.Read().ProtectedInput.Kind);
        if (change == "replaced")
        {
            Assert.Equal("q2", input.Read().ProtectedInput.CallId);
        }
    }

    [Fact]
    public void An_unreadable_transcript_is_unknown_and_still_protects_input()
    {
        var state = new CopilotInput(events).Read();
        Assert.False(state.Readable);
        Assert.True(state.Asking);
        Assert.Equal(ProtectedInputKind.Unknown, state.ProtectedInput.Kind);
    }

    [Fact]
    public async Task A_cold_observer_reuses_the_reply_cache_and_reads_only_appended_events()
    {
        Fixture.Append(events, Copilot.User("go", 0));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var replier = Replier(source);
        Fixture.Append(events, Ask("q1", 1, "helper"));
        var process = Assert.IsType<SessionProcess>(source.ProcessOf(Id));
        Assert.Equal(ProtectedInputKind.Form, replier.ObserveProtectedInput(Id, source.Revision, process).Kind);
        var cached = Assert.IsType<CopilotInput>(replier.InputOf(Id));
        var read = cached.BytesRead;
        Fixture.Append(events, Copilot.ToolDone("q1", 2, agentId: "helper"));
        Assert.Equal(ProtectedInputKind.None, replier.ObserveProtectedInput(Id, source.Revision, process).Kind);
        Assert.Same(cached, replier.InputOf(Id));
        Assert.Equal(new FileInfo(events).Length, cached.BytesRead);
        Assert.True(cached.BytesRead > read);
    }

    [Fact]
    public async Task Source_changes_pid_reuse_and_forms_from_a_previous_process_are_unknown()
    {
        Fixture.Append(events, Ask("q1", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var replier = Replier(source);
        var process = Assert.IsType<SessionProcess>(source.ProcessOf(Id));
        Assert.Equal(ProtectedInputKind.Unknown, replier.ObserveProtectedInput(Id, source.Revision - 1, process).Kind);
        Assert.Equal(ProtectedInputKind.Form, replier.ObserveProtectedInput(Id, source.Revision, process).Kind);
        f.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddSeconds(2));
        Assert.Equal(ProtectedInputKind.Unknown, replier.ObserveProtectedInput(Id, source.Revision, process).Kind);
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(events)!, "inuse.100.lock"), Fixture.T0.AddSeconds(2).UtcDateTime);
        await source.RefreshAsync();
        process = Assert.IsType<SessionProcess>(source.ProcessOf(Id));
        Assert.Equal(Fixture.T0.AddSeconds(2), process.StartedAt);
        Assert.Equal(ProtectedInputKind.Unknown, replier.ObserveProtectedInput(Id, source.Revision, process).Kind);
        Fixture.Append(events, Copilot.ToolDone("q1", 3), Ask("q2", 4));
        Assert.Equal("q2", replier.ObserveProtectedInput(Id, source.Revision, process).CallId);
        f.Processes.Exit(AgentKind.Copilot, 100);
        Assert.Equal(ProtectedInputKind.Unknown, replier.ObserveProtectedInput(Id, source.Revision, process).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Permission_and_competing_prompts_from_an_old_process_are_unknown(bool competing)
    {
        Fixture.Append(events, Copilot.Event("permission.requested", new { requestId = "r1" }, 1));
        if (competing) { Fixture.Append(events, Ask("q1", 1)); }
        f.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddSeconds(2));
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(events)!, "inuse.100.lock"), Fixture.T0.AddSeconds(2).UtcDateTime);
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Equal(ProtectedInputKind.Unknown,
            Replier(source).ObserveProtectedInput(Id, source.Revision, Assert.IsType<SessionProcess>(source.ProcessOf(Id))).Kind);
    }

    [Theory]
    [InlineData("permission", ProtectedInputKind.Permission)]
    [InlineData("competing", ProtectedInputKind.Competing)]
    [InlineData("resumed-competing", ProtectedInputKind.Competing)]
    public async Task Current_permissions_and_competing_prompts_keep_their_distinct_observer_diagnostic(string shape, ProtectedInputKind expected)
    {
        if (shape == "resumed-competing")
        {
            Fixture.Append(events, Ask("old", 0, "old-helper"), Copilot.Event("session.resume", new { }, 1));
        }
        else { Fixture.Append(events, Copilot.Event("permission.requested", new { requestId = "r1" }, 1)); }
        if (shape != "permission") { Fixture.Append(events, Ask("fresh", 2, "helper")); }
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Equal(expected, Replier(source).ObserveProtectedInput(Id, source.Revision, Assert.IsType<SessionProcess>(source.ProcessOf(Id))).Kind);
    }

    ReplyService Replier(ISessionSource source) => new(new DeliveryGate(), source, f.Processes,
        new Probe(), new Guard(), new NoKeys(), new ReplyOptions { CopilotHome = f.CopilotHome, PreRead = false });
    sealed class Probe : IAgentHaBridgeProbe { public string? Active() => null; }
    sealed class Guard : ITargetGuard { public string? Refuse(int processId) => null; }
    sealed class NoKeys : IConsoleInjector
    {
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("an observer must not read the screen");
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("an observer must not send keys");
    }
}
