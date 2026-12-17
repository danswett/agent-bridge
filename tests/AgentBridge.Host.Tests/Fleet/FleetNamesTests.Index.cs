using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetNamesTests
{
    [Fact]
    public async Task Name_index_moves_a_committed_rename_and_clear_without_scanning_sessions()
    {
        var names = service.FleetNames!;
        var indexed = new IndexedSource(source);
        await CallAsync(new { id = Id, name = "Original" });
        Assert.Equal([Id], names.Find(indexed, "Original"));
        names.Committed += () =>
        {
            Assert.Empty(names.Find(indexed, "Original"));
            Assert.Equal(Saved().ContainsKey(Id) ? new[] { Id } : [], names.Find(indexed, "Replacement"));
        };
        await CallAsync(new { id = Id, name = "Replacement" });
        Assert.Empty(names.Find(indexed, "replacement"));
        await CallAsync(new { id = Id, name = "" });
        Assert.Empty(names.Find(indexed, "Replacement"));
    }

    [Fact]
    public async Task Name_index_retains_duplicates_but_excludes_ended_sessions_and_restores_resumed_names()
    {
        fixture.CopilotSession(OtherId, 101);
        fixture.Processes.Run(AgentKind.Copilot, 101);
        await source.RefreshAsync();
        await CallAsync(new { id = Id, name = "Shared" });
        var duplicate = await CallAsync(new { id = OtherId, name = "Shared" });
        Assert.Equal("present", duplicate.GetProperty("duplicateStatus").GetString());
        var indexed = new IndexedSource(source);
        Assert.Equal(new[] { Id, OtherId }.Order(), service.FleetNames!.Find(indexed, "Shared").Order());
        fixture.Processes.Exit(AgentKind.Copilot, 100);
        await source.RefreshAsync();
        Assert.Null(source.Get(Id));
        Assert.Equal([OtherId], service.FleetNames.Find(indexed, "Shared"));
        service = MakeService();
        Assert.Equal([OtherId], service.FleetNames!.Find(indexed, "Shared"));
        fixture.CopilotSession(Id, 102, name: "Unrelated workspace title");
        fixture.Processes.Run(AgentKind.Copilot, 102);
        await source.RefreshAsync();
        Assert.NotNull(source.Get(Id));
        Assert.Equal(new[] { Id, OtherId }.Order(), service.FleetNames.Find(indexed, "Shared").Order());
        await CallAsync(new { id = OtherId, name = "" });
        Assert.Equal([Id], service.FleetNames.Find(indexed, "Shared"));
    }

    sealed class IndexedSource(ISessionSource inner) : ISessionSource
    {
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public Session? Get(string id) => inner.Get(id);
        public IReadOnlyList<Session> Snapshot() => throw new InvalidOperationException("name lookup must not scan sessions");
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
