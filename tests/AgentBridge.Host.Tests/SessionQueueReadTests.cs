using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class SessionQueueReadTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";

    [Fact]
    public async Task The_existing_session_read_explicitly_reports_an_unavailable_queue()
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"));
        var channel = new ReadChannel();
        async Task<JsonElement> Read(object data) => JsonSerializer.SerializeToElement(
            await service.HandleAsync(channel, Ops.SessionGet, JsonSerializer.SerializeToElement(data)), ProtocolJson.Options);
        Assert.False((await Read(new { id = Id })).TryGetProperty("queue", out _));
        var queue = (await Read(new { id = Id, include = "queue" })).GetProperty("queue");
        Assert.False(queue.GetProperty("available").GetBoolean());
        Assert.False(queue.GetProperty("durable").GetBoolean());
        Assert.Empty(queue.GetProperty("messages").EnumerateArray());
        Assert.True((await Read(new { id = "missing", include = "queue" })).GetProperty("missing").GetBoolean());
    }

    [Fact]
    public async Task Queue_metadata_is_opt_in_and_does_not_change_the_source_roster()
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var reads = 0;
        var snapshot = new SessionQueue(true, 1, [new("request", "owner:person", f.Time.GetUtcNow(), 3, "urgent", 7, "preview")]);
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"))
        {
            PendingQueue = id => { Assert.Equal(Id, id); reads++; return snapshot; },
        };
        var result = Assert.IsType<Session>(await service.HandleAsync(new ReadChannel(), Ops.SessionGet,
            JsonSerializer.SerializeToElement(new { id = Id, include = "queue" })));
        Assert.Same(snapshot, result.Queue);
        Assert.Equal(1, reads);
        Assert.Null(source.Get(Id)!.Queue);
        Assert.Null(Assert.Single(source.List().Sessions).Queue);
        Assert.InRange(ProtocolJson.ByteCount(result), 1, SessionBudget.MaxSessionBytes);
    }

    sealed class ReadChannel : IProtocolChannel
    {
        public string PeerId => "person";
        public string PeerName => "Fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) =>
            Task.FromResult(1L);
    }
}
