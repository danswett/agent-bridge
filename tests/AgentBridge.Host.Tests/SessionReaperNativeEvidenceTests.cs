using AgentBridge.Host.Core;
using AgentBridge.Host.Reaping;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionReaperNativeEvidenceTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T19:00:00Z");
    static readonly SessionProcess Process = new(123, Now.AddHours(-3));
    static Session Idle => new()
    {
        Id = "12345678-1234-1234-1234-123456789abc", Title = "SG Builder", Agent = AgentKind.Copilot,
        Status = SessionStatus.Idle, StatusSince = Now.AddHours(-2), UpdatedAt = Now.AddHours(-2), Activity = new(),
    };
    static Task<SessionReaperEvidence> Read(Source source, FakeTimeProvider? clock = null) =>
        SessionReaperNativeEvidence.ReadAsync("fixture", source, clock ?? new(Now), CancellationToken.None);

    [Fact]
    public async Task Native_quiescence_does_not_infer_completion_custody_or_a_role()
    {
        await using var source = new Source();
        var result = await Read(source);
        var row = Assert.Single(result.Snapshot.Sessions);
        Assert.Null(row.Role);
        Assert.Equal(Now, row.At);
        Assert.Equal(Idle.StatusSince, row.IdleSince);
        Assert.Equal(0, row.RunningTools);
        Assert.False(row.AskingQuestion);
        Assert.Null(row.WorkComplete);
        Assert.Null(row.OpenOwnedPr);
        Assert.Null(row.Held);
        Assert.Null(row.Private);
        Assert.Null(row.Keep);
        Assert.Null(row.Git);
        Assert.Null(row.Verdict);
        Assert.Null(result.StopIntents);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("start")]
    [InlineData("pid")]
    [InlineData("future")]
    [InlineData("agent")]
    public async Task Unproved_native_process_identity_cannot_claim_quiescence(string missing)
    {
        await using var source = new Source
        {
            Bound = missing switch
            {
                "missing" => null,
                "start" => Process with { StartedAt = null },
                "pid" => Process with { Id = 0 },
                "future" => Process with { StartedAt = Now.AddMinutes(1) },
                _ => Process,
            },
            Current = missing == "agent" ? Idle with { Agent = AgentKind.Unknown } : Idle,
        };
        var result = await Read(source);
        var row = Assert.Single(result.Snapshot.Sessions);
        Assert.Null(row.Role);
        Assert.Null(row.RunningTools);
        Assert.Null(row.AskingQuestion);
    }

    [Theory]
    [InlineData("unaged")]
    [InlineData("tool")]
    [InlineData("delegate")]
    [InlineData("omitted")]
    public async Task Untrimmed_native_background_work_blocks_quiescence(string kind)
    {
        await using var source = new Source
        {
            Current = kind switch
            {
                "unaged" => Idle with { BackgroundUnaged = new() { Shells = 1 } },
                "tool" => Idle with { Activity = new() { CurrentTool = new()
                    { Id = "tool", Name = "fixture", Status = ToolStatus.Running, StartedAt = Now } } },
                "omitted" => Idle with { SubagentsMore = 1 },
                _ => Idle with { Subagents = [new()
                    { Id = "child", Kind = SubagentKind.Task, Status = SubagentStatus.Working }] },
            },
        };
        var row = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.NotEqual(0, row.RunningTools);
        Assert.Equal("idle", row.State);
    }

    [Theory]
    [InlineData("question")]
    [InlineData("delegate")]
    [InlineData("attention")]
    public async Task Native_questions_and_errors_never_become_a_confirmed_absence(string kind)
    {
        await using var source = new Source
        {
            Current = kind switch
            {
                "question" => Idle with { Question = new()
                    { Id = "ask", Kind = QuestionKind.Form, Message = "fixture", AskedAt = Now } },
                "delegate" => Idle with { WaitingOn = "child" },
                _ => Idle with { Attention = new() { Kind = AttentionKind.Error, Since = Now } },
            },
        };
        var row = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.NotEqual(false, row.AskingQuestion);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("process")]
    [InlineData("missing")]
    [InlineData("identity")]
    [InlineData("held")]
    public async Task Changing_or_missing_native_records_invalidate_the_whole_read(string change)
    {
        await using var source = new Source();
        source.OnRead = () =>
        {
            if (change == "revision") { source.Revision++; }
            if (change == "process") { source.Bound = Process with { StartedAt = Now }; }
            if (change == "missing") { source.Current = null; }
            if (change == "identity") { source.Current = Idle with { Id = Guid.Empty.ToString() }; }
            if (change == "held") { source.Held = new("fixture", [AgentKind.Copilot]); }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(source));
    }

    [Fact]
    public async Task A_slow_refresh_does_not_restamp_old_evidence_as_fresh()
    {
        var clock = new FakeTimeProvider(Now);
        await using var source = new Source { Refresh = () => clock.Advance(TimeSpan.FromMinutes(2)) };
        var result = await Read(source, clock: clock);
        Assert.False(SessionReaperPolicy.Fresh(result.Snapshot.At, clock.GetUtcNow()));
        Assert.False(SessionReaperPolicy.Fresh(Assert.Single(result.Snapshot.Sessions).At, clock.GetUtcNow()));
    }

    sealed class Source : ISessionSource
    {
        public long Revision { get; set; }
        public Session? Current { get; set; } = Idle;
        public SessionProcess? Bound { get; set; } = Process;
        public DiscoveryHeld? Held { get; set; }
        public Action? Refresh { get; init; }
        public Action? OnRead { get; set; }
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => [Idle];
        public Session? GetForStop(string id)
        {
            var current = Current;
            var change = OnRead; OnRead = null; change?.Invoke();
            return current;
        }
        public SessionProcess? ProcessOf(string id) => Bound;
        public Task RefreshAsync(CancellationToken cancellationToken = default)
        { Refresh?.Invoke(); return Task.CompletedTask; }
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public Session? Get(string id) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
