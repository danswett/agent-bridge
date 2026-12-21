using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using Xunit;

namespace AgentBridge.Inbox.Tests.Keeper;

[Trait("Category", "Process")]
public sealed class AcpRuntimeTests
{
    // A minimal ACP agent over its own UTF-8 stdio: answers initialize and session/new, and echoes each prompt's text back as one
    // agent_message_chunk before ending the turn.
    const string FakeAgent = """
        $utf8 = [Text.UTF8Encoding]::new($false)
        $in = [IO.StreamReader]::new([Console]::OpenStandardInput(), $utf8)
        $out = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8); $out.AutoFlush = $true
        function Say($m) { $out.WriteLine(($m | ConvertTo-Json -Compress -Depth 9)) }
        while ($null -ne ($line = $in.ReadLine())) {
            $m = $line | ConvertFrom-Json
            if ($m.method -eq 'initialize') { Say @{ jsonrpc = '2.0'; id = $m.id; result = @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $true } } } }
            elseif ($m.method -eq 'session/new') { Say @{ jsonrpc = '2.0'; id = $m.id; result = @{ sessionId = 's1' } } }
            elseif ($m.method -eq 'session/prompt') {
                Say @{ jsonrpc = '2.0'; method = 'session/update'; params = @{ sessionId = 's1'; update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = $m.params.prompt[0].text } } } }
                Say @{ jsonrpc = '2.0'; id = $m.id; result = @{ stopReason = 'end_turn' } }
            }
        }
        """;

    static ProcessStartInfo Pwsh(string command) => new("pwsh", ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command])
    { WorkingDirectory = Path.GetTempPath() };

    static Envelope Env(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes,
            DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    [Fact]
    public async Task A_child_runtime_runs_a_whole_prompt_turn_over_utf8_stdio_without_typing()
    {
        await using var runtime = AcpRuntime.Start(Pwsh(FakeAgent));
        var acp = new AcpClient(runtime);
        var echoed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        acp.Notified += (method, p) =>
        {
            if (method == "session/update") { echoed.TrySetResult(p.GetProperty("update").GetProperty("content").GetProperty("text").GetString()!); }
        };
        var adapter = new CopilotAcpAdapter(acp, Path.GetTempPath());
        await adapter.NegotiateAsync(default).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(adapter.CanLoadSession);

        const string text = "héllo ✓ 🚀 \"quoted\" \\ end";
        var env = Env(text);
        var admitted = await adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(Outcome.Admitted, admitted.Outcome);
        Assert.Equal(text, await echoed.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        await foreach (var e in adapter.SubscribeAsync(0, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token))
        {
            if (e.Kind.StartsWith("turn-end:", StringComparison.Ordinal)) { Assert.Equal("turn-end:end_turn", e.Kind); break; }
        }
        Assert.Equal(ReceiptState.Processed, (await adapter.QueryOutcomeAsync(env.Fields.OperationId, default)).State);
    }

    // A runtime's stderr is no longer thrown away, but only its shape is kept: a line's number, its byte length and any allow-listed error
    // signature, never its words. A line that echoes a path or a secret must never reach the trace the keeper dumps into its log.
    [Fact]
    public async Task A_runtime_traces_its_stderr_by_shape_alone_and_its_exit()
    {
        const string leak = @"ENOENT: open C:\Users\victim\secret.txt token=ghp_FAKEsecret123";
        await using var runtime = AcpRuntime.Start(Pwsh($"[Console]::Error.WriteLine('{leak}'); [Console]::Error.WriteLine('policy could not load'); exit 3"));
        Assert.Equal(3, await runtime.Exited.WaitAsync(TimeSpan.FromSeconds(60)));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (runtime.Trace.Since(0).Count < 3 && DateTime.UtcNow < deadline) { await Task.Delay(50); }
        var lines = runtime.Trace.Since(0).Select(l => l.Line[13..]).ToList();
        Assert.DoesNotContain(lines, l => l.Contains("ghp_", StringComparison.Ordinal) || l.Contains("victim", StringComparison.Ordinal)
            || l.Contains("secret", StringComparison.Ordinal) || l.Contains("policy", StringComparison.Ordinal));
        Assert.Equal<string>(["runtime exited 3", $"stderr: line 1, {leak.Length} bytes, signs ENOENT", "stderr: line 2, 21 bytes"], [.. lines.Order()]);
    }

    [Fact]
    public void A_stderr_shape_counts_utf8_bytes_and_names_only_allow_listed_signatures()
    {
        Assert.Equal("stderr: line 4, 10 bytes", AcpRuntime.StderrShape(4, "héllo ✓"));
        Assert.Equal("stderr: line 1, 46 bytes, signs unauthorized rate-limit", AcpRuntime.StderrShape(1, "HTTP 401 Unauthorized; rate limit for user bob"));
        Assert.Equal("stderr: line 2, 9 bytes", AcpRuntime.StderrShape(2, "/home/bob"));
    }

    [Fact]
    public async Task Exit_comes_from_the_process_and_its_stream_then_ends()
    {
        await using var runtime = AcpRuntime.Start(Pwsh("exit 3"));
        Assert.Equal(3, await runtime.Exited.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Null(await runtime.ReadLineAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Disposal_ends_a_runtime_that_ignores_the_closed_input()
    {
        var runtime = AcpRuntime.Start(Pwsh("Start-Sleep -Seconds 600"));
        var id = runtime.Id;
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(runtime.Exited.IsCompleted);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(id).Kill());
    }

    [Fact]
    public async Task A_frame_with_a_line_break_is_refused_before_any_byte_is_written()
    {
        await using var runtime = AcpRuntime.Start(Pwsh(FakeAgent));
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.WriteLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"initialize\",\"params\":{}}\n{}", default).AsTask());
        await runtime.WriteLineAsync("""{"jsonrpc":"2.0","id":7,"method":"session/new","params":{}}""", default);
        using var reply = JsonDocument.Parse((await runtime.ReadLineAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(60)))!);
        Assert.Equal(7, reply.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public void Copilot_starts_in_acp_mode_with_the_launch_model_and_working_directory()
    {
        var info = AcpRuntime.Copilot("copilot", "/work", "claude-opus-5.5");
        Assert.Equal(["--acp", "--model", "claude-opus-5.5"], info.ArgumentList);
        Assert.Equal("/work", info.WorkingDirectory);
        Assert.Equal(["--acp"], AcpRuntime.Copilot("copilot", "/work").ArgumentList);
    }
}
