using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Transport.Tests;
using Xunit;

// X4 (K2): the keeper verb runs Copilot or Codex by the launch's agent, with the executable the host's ack named. A Copilot
// keeper is started exactly as before; a Codex keeper on a host that named no codex starts nothing.
public sealed class KeeperCommandCodexTests
{
    static readonly Guid Request = Guid.Parse("6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11"), Nonce = Guid.Parse("0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90");
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    static readonly KeeperHostDetails Both = new("acct", @"C:\store", @"C:\tools\copilot.exe", @"C:\tools\codex.exe");

    [Fact]
    public void The_runtime_is_the_launchs_agent_with_the_executable_the_host_named()
    {
        var copilot = KeeperCommand.Runtime(new KeeperArguments(Request, Nonce, @"C:\work", AcpPermissions.Ask, "gpt-6.1-sol"), Both);
        Assert.Equal((@"C:\tools\copilot.exe", @"C:\work"), (copilot.FileName, copilot.WorkingDirectory));
        Assert.Equal(["--acp", "--model", "gpt-6.1-sol"], copilot.ArgumentList);

        var codex = KeeperCommand.Runtime(new KeeperArguments(Request, Nonce, @"C:\work", AcpPermissions.AllowAll, "gpt-6.1-sol", Agent: KeeperArguments.Codex, Plan: true), Both);
        Assert.Equal((@"C:\tools\codex.exe", @"C:\work"), (codex.FileName, codex.WorkingDirectory));
        // The model and the mode are the thread's, never the command line's; what KeeperMain then checks is exactly this.
        Assert.Equal(["app-server"], codex.ArgumentList);
        Assert.Same(codex, CodexPermissions.Apply(codex, AcpPermissions.AllowAll));
    }

    sealed class Lines : AgentBridge.Inbox.Adapters.Copilot.IAcpLines
    {
        readonly System.Threading.Channels.Channel<string> toClient = System.Threading.Channels.Channel.CreateUnbounded<string>(), fromClient = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct) => await fromClient.Writer.WriteAsync(line, ct);
        public async Task<string> Next() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public void Reply(long id, string result) => toClient.Writer.TryWrite($$"""{"id":{{id}},"result":""" + result + "}");
        public void Say(string line) => toClient.Writer.TryWrite(line);
        public void End() => toClient.Writer.TryComplete();
    }

    // #8065 r5063903571: Codex's transport closing (EOF, or a frame it cannot read) with the runtime alive is told to the keeper,
    // which then halts (KeeperServe.TransportClosed) instead of running on, refusing every send and holding its drain lock.
    [Fact]
    public async Task Codex_closing_after_negotiation_is_told_to_the_keeper()
    {
        foreach (var close in new Action<Lines>[] { l => l.End(), l => l.Say("{not json") })
        {
            var (lines, closed) = (new Lines(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            var adapter = KeeperCommand.CodexAdapter(new KeeperArguments(Request, Nonce, @"C:\work", AcpPermissions.AllowAll, null, Agent: KeeperArguments.Codex), lines, () => closed.TrySetResult());
            var negotiate = adapter.NegotiateAsync(default);
            await lines.Next();
            lines.Reply(0, """{"userAgent":"codex"}""");
            await lines.Next();
            await lines.Next();
            lines.Reply(1, """{"thread":{"id":"thr_1"}}""");
            await negotiate.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(closed.Task.IsCompleted);

            close(lines);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // What the launch chose reaches Codex through the adapter the keeper builds: read off the wire it writes.
    [Fact]
    public async Task The_launchs_model_mode_and_permissions_reach_Codex_as_the_threads()
    {
        var lines = new Lines();
        var adapter = KeeperCommand.CodexAdapter(new KeeperArguments(Request, Nonce, @"C:\work", AcpPermissions.AllowAll, "gpt-6.1-sol", Agent: KeeperArguments.Codex, Plan: true), lines);
        Assert.Equal(KeeperCommand.NegotiateWithin, adapter.NegotiateWithin);

        var negotiate = adapter.NegotiateAsync(default);
        Assert.Contains("\"capabilities\":{\"experimentalApi\":true}", await lines.Next());
        lines.Reply(0, """{"userAgent":"codex"}""");
        await lines.Next();
        Assert.Equal("""{"id":1,"method":"thread/start","params":{"cwd":"C:\\work","model":"gpt-6.1-sol","approvalPolicy":"never"}}""", await lines.Next());
        lines.Reply(1, """{"thread":{"id":"thr_1"},"model":"gpt-6.1-sol"}""");
        await negotiate;
        Assert.Equal("thr_1", adapter.SessionId);

        // Without Plan mode nothing experimental is asked for; the permissions are still the thread's.
        var plain = new Lines();
        _ = KeeperCommand.CodexAdapter(new KeeperArguments(Request, Nonce, @"C:\work", AcpPermissions.AllowAll, null, Agent: KeeperArguments.Codex), plain).NegotiateAsync(default);
        Assert.DoesNotContain("capabilities", await plain.Next());
        plain.Reply(0, """{"userAgent":"codex"}""");
        await plain.Next();
        Assert.Equal("""{"id":1,"method":"thread/start","params":{"cwd":"C:\\work","approvalPolicy":"never"}}""", await plain.Next());
    }

    [Fact]
    public void A_Codex_launch_on_a_host_that_named_no_codex_starts_nothing()
    {
        var launch = new KeeperArguments(Request, Nonce, @"C:\work", AcpPermissions.AllowAll, null, Agent: KeeperArguments.Codex);
        var none = new KeeperHostDetails("acct", @"C:\store", @"C:\tools\copilot.exe");

        Assert.Equal(KeeperCommand.NoCodex, Assert.Throws<InvalidOperationException>(() => KeeperCommand.Runtime(launch, none)).Message);
        // A Copilot launch never needs it.
        Assert.Equal(@"C:\tools\copilot.exe", KeeperCommand.Runtime(launch with { Agent = KeeperArguments.Copilot }, none).FileName);
    }

    [WindowsFact("ack paths are Windows full paths")]
    public void The_ack_may_name_a_codex_and_one_that_is_not_a_full_path_is_a_bad_ack()
    {
        var named = KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", codex = @"C:\tools\codex.exe" }));
        Assert.Equal((Both, (string?)null), named);
        // Absent, as from a host that serves no Codex keepers: read as none, and the rest of the ack stands.
        Assert.Null(KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" })).Host!.Codex);
        foreach (var bad in new object?[] { "codex", "", 7, null, new[] { @"C:\tools\codex.exe" } })
        {
            Assert.Equal((null, "bad-ack"), KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", codex = bad })));
        }
    }
}