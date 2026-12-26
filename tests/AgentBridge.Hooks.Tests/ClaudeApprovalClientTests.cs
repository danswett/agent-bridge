using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AgentBridge.Hooks;
using Xunit;

namespace AgentBridge.Hooks.Tests;

// #1003 C2: the hook asks the host over the local pipe, and only after proving the pipe's server is the host. The server here is this test
// process, so its image is Environment.ProcessPath; any other image is a squatter and hears nothing, the credential above all.
[SupportedOSPlatform("windows")]
public sealed class ClaudeApprovalClientTests
{
    const string PipeOnly = "the hook proves the pipe's server only on Windows";

    const string Token = "session-credential";
    const string Event = "{\"tool_name\":\"Bash\"}";
    readonly string _pipe = "ab-claude-approval-" + Guid.NewGuid().ToString("N");
    readonly List<string> _log = [];
    readonly List<JsonElement> _heard = [];

    static async Task Write(Stream pipe, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        await pipe.WriteAsync(frame);
        await pipe.FlushAsync();
    }

    static async Task<JsonElement?> Read(Stream pipe)
    {
        var header = new byte[4];
        if (await pipe.ReadAtLeastAsync(header, 4, false) < 4) { return null; }
        var body = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)];
        await pipe.ReadExactlyAsync(body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    // A host that answers hello and agent.hello, then gives approval.wait the reply written for it, after an event and a progress frame.
    async Task Serve(NamedPipeServerStream server, string waitReply)
    {
        await server.WaitForConnectionAsync();
        while (await Read(server) is { } request)
        {
            _heard.Add(request);
            var id = request.GetProperty("id").GetInt32();
            var op = request.GetProperty("op").GetString();
            if (op == ClaudeApprovalClient.Op)
            {
                await Write(server, "{\"ev\":\"session\",\"seq\":1,\"data\":{}}");
                await Write(server, $"{{\"re\":{id},\"progress\":{{}}}}");
                await Write(server, $"{{\"re\":99,\"ok\":true,\"result\":{{\"verdict\":\"allow\"}}}}");
                await Write(server, waitReply.Replace("RE", id.ToString(), StringComparison.Ordinal));
            }
            else { await Write(server, $"{{\"re\":{id},\"ok\":true,\"result\":{{}}}}"); }
        }
    }

    async Task<string?> Ask(string waitReply, string? hostImage = null, string ev = Event)
    {
        await using var server = new NamedPipeServerStream(_pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serving = Serve(server, waitReply);
        var verdict = await ClaudeApprovalClient.AskAsync(_pipe, hostImage ?? Environment.ProcessPath!, Token, ev, _log.Add);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        return verdict;
    }

    [WindowsTheory(PipeOnly)]
    [Trait("Category", "Network")]
    [InlineData("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"allow\"}}", "allow", null)]
    [InlineData("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"deny\"}}", "deny", null)]
    [InlineData("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"none\",\"reason\":\"timeout\"}}", null, "timeout")]
    [InlineData("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"Allow\"}}", null, "none")]
    [InlineData("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"none\",\"reason\":\"Event: {secret}\"}}", null, "none")]
    [InlineData("{\"re\":RE,\"ok\":false,\"error\":{\"code\":\"not-found\"}}", null, "refused")]
    public async Task Only_the_proven_hosts_exact_allow_or_deny_is_a_verdict(string waitReply, string? verdict, string? logged)
    {
        Assert.Equal(verdict, await Ask(waitReply));
        Assert.Equal(logged is null ? [] : [logged], _log);
        Assert.Equal(["hello", "agent.hello", ClaudeApprovalClient.Op], _heard.Select(r => r.GetProperty("op").GetString()));
        Assert.Equal(Token, _heard[1].GetProperty("data").GetProperty("token").GetString());
        Assert.Equal(Event, _heard[2].GetProperty("data").GetProperty("event").GetString());
    }

    [WindowsFact(PipeOnly)]
    [Trait("Category", "Network")]
    public async Task A_pipe_served_by_any_other_image_hears_nothing()
    {
        var squatted = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "agent-bridge-host.exe");
        Assert.Null(await Ask("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"allow\"}}", squatted));
        Assert.Equal(["server-image"], _log);
        Assert.Empty(_heard);
    }

    [WindowsFact(PipeOnly)]
    [Trait("Category", "Network")]
    public async Task A_cjk_event_within_the_event_cap_is_still_asked()
    {
        var ev = "{\"tool_name\":\"" + new string('漢', 11_000) + "\"}";
        Assert.Equal("allow", await Ask("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"allow\"}}", ev: ev));
        Assert.Equal(ev, _heard[2].GetProperty("data").GetProperty("event").GetString());
    }

    // An emoji is a surrogate pair; escaped it is 12 bytes, so an event under the cap could outgrow the frame and skip the host.
    [WindowsFact(PipeOnly)]
    [Trait("Category", "Network")]
    public async Task An_emoji_event_within_the_event_cap_is_still_asked()
    {
        var ev = "{\"tool_name\":\"" + string.Concat(Enumerable.Repeat("😀", 8_000)) + "\\\"\t\"}";
        Assert.True(ev.Length <= ClaudeApprovalClient.MaxEvent);
        Assert.Equal("allow", await Ask("{\"re\":RE,\"ok\":true,\"result\":{\"verdict\":\"allow\"}}", ev: ev));
        Assert.Equal(ev, _heard[2].GetProperty("data").GetProperty("event").GetString());
    }

    [WindowsFact(PipeOnly)]
    [Trait("Category", "Network")]
    public async Task No_host_is_no_verdict()
    {
        Assert.Null(await ClaudeApprovalClient.AskAsync(_pipe, Environment.ProcessPath!, Token, Event, _log.Add));
        Assert.Equal(["unreachable"], _log);
    }

    // #10181 r5059845695: the right image, user and elevation prove nothing if the runtime was told at start to load other code. A host whose
    // environment arms a CLR profiler (here a bogus one: the runtime starts anyway) hears nothing.
    [WindowsFact(PipeOnly)]
    [Trait("Category", "Network")]
    public async Task A_host_started_with_a_profiler_hears_nothing()
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(shell, ["-NoProfile", "-NonInteractive", "-Command",
            $"$s = New-Object System.IO.Pipes.NamedPipeServerStream('{_pipe}', 'InOut'); [Console]::Out.WriteLine('ready'); [Console]::Out.Flush(); $s.WaitForConnection(); Start-Sleep -Seconds 10"])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var prefix in new[] { "COR", "CORECLR" })
        {
            start.Environment[prefix + "_ENABLE_PROFILING"] = "1";
            start.Environment[prefix + "_PROFILER"] = "{00000000-0000-0000-0000-000000000001}";
            start.Environment[prefix + "_PROFILER_PATH"] = Path.Combine(Path.GetTempPath(), "no-such-profiler.dll");
        }
        using var child = Process.Start(start)!;
        try
        {
            // Probing the pipe with File.Exists would take its only instance, so the server says when it listens.
            Assert.Equal("ready", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(child.HasExited);
            Assert.Null(await ClaudeApprovalClient.AskAsync(_pipe, shell, Token, Event, _log.Add));
            Assert.Equal(["server-injected"], _log);
        }
        finally { child.Kill(); }
    }

    [Theory]
    [InlineData("CORECLR_ENABLE_PROFILING=1", true)]
    [InlineData("cor_enable_profiling=1", true)]
    [InlineData("COMPlus_EnableDiagnostics=1", true)]
    [InlineData("DOTNET_STARTUP_HOOKS=C:\\x.dll", true)]
    [InlineData("DOTNET_ADDITIONAL_DEPS=C:\\x.json", true)]
    [InlineData("DOTNET_SHARED_STORE=C:\\x", true)]
    [InlineData("PATH=C:\\x", false)]
    [InlineData("DOTNET_ROOT=C:\\dotnet", false)]
    [InlineData("DOTNET_CLI_TELEMETRY_OPTOUT=1", false)]
    [InlineData("DOTNET_NOLOGO=1", false)]
    [InlineData("=C:=C:\\x", false)]
    public void An_environment_that_loads_code_into_the_runtime_is_injected(string variable, bool injected)
    {
        Assert.Equal(injected, ClaudeApprovalClient.InjectedEnv("ALLUSERSPROFILE=C:\\ProgramData\0" + variable + "\0USERNAME=me\0\0"));
    }

    [Fact]
    public void Only_allow_or_deny_is_printed()
    {
        Assert.Contains("\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}", ClaudeApprovalClient.Reply("allow"), StringComparison.Ordinal);
        Assert.Contains("\"decision\":{\"behavior\":\"deny\"", ClaudeApprovalClient.Reply("deny"), StringComparison.Ordinal);
        Assert.All(new[] { "Allow", "none", "", null }, v => Assert.Equal("", ClaudeApprovalClient.Reply(v)));
    }
}

public sealed class WindowsFactAttribute : FactAttribute { public WindowsFactAttribute(string why) { if (!OperatingSystem.IsWindows()) { Skip = why; } } }
public sealed class WindowsTheoryAttribute : TheoryAttribute { public WindowsTheoryAttribute(string why) { if (!OperatingSystem.IsWindows()) { Skip = why; } } }
