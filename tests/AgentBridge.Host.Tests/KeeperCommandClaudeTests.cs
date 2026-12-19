using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Keeper;
using Xunit;

// CK R1 and R2: a Claude keeper runs `claude -p` with the executable the host's ack named, under the session id the keeper chose,
// and serves it with the Claude adapter under that same id. A host names a claude only while agents.headless.claude is on.
public sealed class KeeperCommandClaudeTests
{
    static readonly Guid Request = Guid.Parse("6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11"), Nonce = Guid.Parse("0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90");
    const string Session = "5b0e2c4a-9d1f-4e8b-a7c3-2f6d8e1b0a94";
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    static readonly KeeperArguments Launch = new(Request, Nonce, @"C:\work", AcpPermissions.Ask, "claude-opus-5.5", Agent: KeeperArguments.Claude);

    [Fact]
    public void A_Claude_launch_runs_the_named_claude_with_the_keepers_own_command_line_and_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var info = KeeperCommand.Runtime(Launch, new("acct", @"C:\store", @"C:\tools\copilot.exe", Claude: @"C:\tools\claude.exe"), Session);

        Assert.Equal((@"C:\tools\claude.exe", @"C:\work"), (info.FileName, info.WorkingDirectory));
        Assert.Equal(ClaudePermissions.Arguments(Session, "claude-opus-5.5"), info.ArgumentList);
        // What KeeperMain then checks is exactly this line, which grants nothing.
        Assert.Same(info, ClaudePermissions.Apply(info, AcpPermissions.Ask));
    }

    [Fact]
    public void A_Claude_launch_on_a_host_that_named_no_claude_starts_nothing()
    {
        var none = new KeeperHostDetails("acct", @"C:\store", @"C:\tools\copilot.exe");

        Assert.Equal(KeeperCommand.NoClaude, Assert.Throws<InvalidOperationException>(() => KeeperCommand.Runtime(Launch, none, Session)).Message);
        Assert.Equal(@"C:\tools\copilot.exe", KeeperCommand.Runtime(Launch with { Agent = KeeperArguments.Copilot, Model = null }, none).FileName);
    }

    [Fact]
    public void An_ack_without_a_copilot_is_still_bad_and_a_claude_that_is_a_shim_or_a_bare_name_is_a_bad_ack()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var claudeOnly = Json(new { result = "registered", account = "acct", store = @"C:\store", claude = @"C:\tools\claude.exe" });

        // The host names a Copilot CLI to every keeper, as it always has.
        Assert.Equal((null, "bad-ack"), KeeperCommand.ReadAck(claudeOnly));
        var both = Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", claude = @"C:\tools\claude.exe" });
        Assert.Equal((new KeeperHostDetails("acct", @"C:\store", @"C:\tools\copilot.exe", @"C:\tools\claude.exe"), (string?)null), KeeperCommand.ReadAck(both));
        foreach (var bad in new object?[] { "claude", @"C:\npm\claude.cmd", @"C:\tools\claude.ps1", "", 7, null })
        {
            Assert.Equal((null, "bad-ack"), KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", claude = bad })));
        }
        // Absent, as from a host whose switch is off: read as none, and a Copilot keeper's ack stands as it always was.
        Assert.Null(KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" })).Host!.Claude);
    }

    sealed class Lines : AgentBridge.Inbox.Adapters.Copilot.IAcpLines
    {
        readonly System.Threading.Channels.Channel<string> toClient = System.Threading.Channels.Channel.CreateUnbounded<string>(), fromClient = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct) => await fromClient.Writer.WriteAsync(line, ct);
        public async Task<string> Next() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public void Close() => toClient.Writer.TryComplete();
    }

    [Fact]
    public async Task The_Claude_adapter_serves_the_session_the_command_line_named_within_the_keepers_bound()
    {
        var lines = new Lines();
        var adapter = KeeperCommand.ClaudeAdapter(Session, lines);

        Assert.Equal((Session, KeeperCommand.NegotiateWithin), (adapter.SessionId, adapter.NegotiateWithin));
        var negotiate = adapter.NegotiateAsync(default);
        Assert.Contains("\"subtype\":\"initialize\"", await lines.Next());
        lines.Close();
        await Assert.ThrowsAnyAsync<Exception>(() => negotiate);
    }

    [Fact]
    public async Task Only_the_Claude_processs_exit_ends_its_session()
    {
        var lines = new Lines();
        var adapter = KeeperCommand.ClaudeAdapter(Session, lines);
        var exited = new TaskCompletionSource<int>();
        var ending = KeeperCommand.EndOnExit(exited.Task, adapter);
        var first = adapter.SubscribeAsync(0, default).FirstAsync().AsTask();
        lines.Close();
        await Task.Delay(100);
        Assert.False(first.IsCompleted);

        exited.SetResult(0);
        await ending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ended", (await first.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
    }
}
