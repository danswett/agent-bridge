using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Xunit;

// v1-sessions.md inputOwner: the session shows "inbox" exactly while the host's input ownership says the inbox owns it, read on each commit
// and never decided by the source; a change after the last commit is shown when the owner says so (InputOwnerChangedAsync).
public sealed class SessionInputOwnerTests : IAsyncLifetime
{
    const string Id = "99999999-9999-4999-8999-999999999999";
    readonly Fixture fixture = new();
    SessionSource source = null!;
    bool owned;

    public async Task InitializeAsync()
    {
        fixture.CopilotSession(Id, 100, name: "Headless session");
        fixture.Processes.Run(AgentKind.Copilot, 100);
        source = new SessionSource(fixture.Options(), fixture.Processes, TimeProvider.System);
        source.InboxOwned = id => id == Id && owned;
        await source.RefreshAsync();
    }

    public async Task DisposeAsync() { await source.DisposeAsync(); fixture.Dispose(); }

    static bool Sent(Session s) => JsonSerializer.SerializeToElement(s, ProtocolJson.Options).TryGetProperty("inputOwner", out _);

    [Fact]
    public async Task The_session_says_inbox_only_while_the_inbox_owns_its_input()
    {
        Assert.Null(source.Get(Id)!.InputOwner);
        Assert.False(Sent(source.Get(Id)!));
        owned = true;
        await source.InputOwnerChangedAsync(Id);
        Assert.Equal("inbox", source.Get(Id)!.InputOwner);
        Assert.Equal("inbox", JsonSerializer.SerializeToElement(source.Snapshot().Single(s => s.Id == Id), ProtocolJson.Options).GetProperty("inputOwner").GetString());
        owned = false;
        await source.InputOwnerChangedAsync(Id);
        Assert.Null(source.Get(Id)!.InputOwner);
        Assert.False(Sent(source.Get(Id)!));
        // Read again on any later commit, even of an unchanged session.
        owned = true;
        await source.RefreshAsync();
        Assert.Equal("inbox", source.Get(Id)!.InputOwner);
    }

    [Fact]
    public void Any_other_value_reads_as_absent()
    {
        var json = JsonSerializer.Serialize(source.Get(Id)!, ProtocolJson.Options).TrimEnd('}') + ",\"inputOwner\":\"console\"}";
        Assert.Null(JsonSerializer.Deserialize<Session>(json, ProtocolJson.Options)!.InputOwner);
    }
}
