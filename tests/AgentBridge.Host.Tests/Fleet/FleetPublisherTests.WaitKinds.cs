using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Xunit;

// Roster cut 14 (#5728): a tool-permission prompt is its own wait kind, published only where the relay and every reader take it.
public sealed partial class FleetPublisherTests
{
    [Theory]
    [InlineData(true, SessionStatus.Waiting, "approval")]
    [InlineData(false, SessionStatus.Waiting, null)]
    [InlineData(true, SessionStatus.Working, null)]
    [InlineData(true, SessionStatus.Ending, null)]
    // An errored session reads "waiting" to a relay without lane errors; its prompt is still no wait.
    [InlineData(true, SessionStatus.Errored, null)]
    public async Task An_approval_prompt_on_a_waiting_row_is_an_approval_wait_only_where_taken(bool kinds, SessionStatus status, string? expected)
    {
        var asked = Ask(QuestionKind.Approval) with { AskedAt = Fixture.T0.AddMinutes(3) };
        source.Sessions = [NewSession(1) with { Status = status, Question = asked }];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsWait: true, relaySupportsWaitKinds: kinds));
        var row = Assert.Single(Published(sent[^1]));
        Assert.Null(RosterFields.Check(sent[^1], "machine", out _, out _, out _));
        if (expected is null) { Assert.False(row.TryGetProperty("wait", out _)); return; }
        Assert.Equal("waiting", row.GetProperty("state").GetString());
        Assert.Equal((expected, asked.AskedAt), RosterWait.Read(row));
    }

    // Dark until an SRE-confirmed reader floor: an older reader host refuses a wait kind it lacks. A flip is a reviewed change to this pin.
    [Fact]
    public void Production_keeps_approval_waits_dark()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var publication = program[program.IndexOf("fleetPublication.RunAsync(", StringComparison.Ordinal)..];
        publication = publication[..publication.IndexOf(")));", StringComparison.Ordinal)];
        Assert.Contains("relaySupportsWaitKinds: false,", publication);
    }

    [Fact]
    public void Readers_take_an_approval_wait_on_a_waiting_row_and_nothing_else()
    {
        static bool Valid(string state, string kind) => RosterWait.ValidRow(JsonDocument.Parse(
            $"{{\"state\":\"{state}\",\"wait\":{{\"kind\":\"{kind}\",\"since\":\"2026-12-15T09:00:00Z\"}}}}").RootElement);
        Assert.True(Valid("waiting", "approval"));
        Assert.True(Valid("waiting", "form"));
        Assert.False(Valid("working", "approval"));
        Assert.False(Valid("waiting", "trust"));
    }
}
