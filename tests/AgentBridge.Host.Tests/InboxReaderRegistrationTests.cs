using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Mcp;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6156: the bridge MCP server proves its session's reader with inbox.register (docs/design/doorbell-mailbox-delivery.md
// section 5). The host binds it to the credential's session and the caller's incarnation, and the proof ends with the pipe.
public sealed class InboxReaderRegistrationTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b", Other = "1f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-inbox-reader-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    readonly DateTimeOffset started; readonly DeliveryJournal journal; readonly InboxReadOps ops; readonly ProvenReaderGate readers;
    readonly MailboxReader reader;
    InboxSession[] live;

    public InboxReaderRegistrationTests()
    {
        started = time.GetUtcNow().AddHours(-1);
        journal = new(new byte[32], _ => { }, _ => { }, null, time: time);
        var store = new MailboxStore(folder, journal, i => blobs.TryAdd(i.Request, i), blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, _ => { }, time);
        live = [new(S, new(42, started), "account"), new(Other, new(43, started), "account")];
        reader = new(store, journal, id => blobs.GetValueOrDefault(id), _ => true, () => live, logs.Add);
        ops = new(reader);
        readers = new(ops.Readers);
    }

    public void Dispose() { journal.Dispose(); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    ProcessAncestry Under(int pid) => new([new(900, started, "pwsh.exe"), new PeerProcess(pid, started, "node.exe")], true);

    internal static LocalChannel Pipe(ProcessAncestry ancestry, Stream? wire = null)
    {
        var constructor = typeof(LocalChannel).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        var local = (LocalChannel)constructor.Invoke([wire ?? Stream.Null, "fixture", "fixture", "local", null, ProtocolJson.Options, 8]);
        typeof(LocalChannel).GetProperty(nameof(LocalChannel.Peer))!.SetValue(local, new PipePeer(int.MaxValue, "fixture", false, "agent") { Ancestry = ancestry });
        return local;
    }

    object Register(LocalChannel pipe, string? attributed = S, object? data = null) =>
        InboxReadOps.HandleRegister(ops, pipe, JsonSerializer.SerializeToElement(data ?? new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }), attributed, logs.Add);

    MessageRoute Route() => MailboxRouting.Decide(MessageDeliverySettings.All, AgentKind.Copilot, true, MailboxHealth.Healthy, readers,
        new(S, 42, started.UtcTicks), new(0, 1, 1, 1, S)).Route;

    // The proof ends on the pipe's Closed task, whose continuations run asynchronously: on the thread pool, which a loaded CI runner can
    // hold up for seconds, so wait generously (SpinUntil returns as soon as the route changes).
    bool TypedSoon() => SpinWait.SpinUntil(() => Route() == MessageRoute.Typed, TimeSpan.FromSeconds(30));

    [Fact]
    public async Task A_cold_reader_is_registered_after_a_successful_read_on_the_same_MCP_pipe_without_CLI_proof()
    {
        MailboxReader? ready = null;
        List<DoorbellTarget> cli = [];
        var cold = new InboxReadOps(() => ready) { ReadBy = cli.Add };
        var proof = new ProvenReaderGate(cold.Readers);
        await using var pipe = Pipe(Under(42));
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), (_, op, data) => Task.FromResult<object?>(op switch
        {
            "hello" => new { protocol = 1, machine = new { id = "m", name = "test", os = "windows", hostVersion = "0.0.0" }, capabilities = new[] { "inbox.read" } },
            "agent.hello" => new { principal = $"agent:m/{S}", scope = "read" },
            InboxReadOps.Register => InboxReadOps.HandleRegister(cold, pipe, data, S, logs.Add),
            _ => InboxReadOps.Handle(cold, pipe, op, data, logs.Add),
        }));
        await using var host = await McpHost.OpenAsync(server.Endpoint, "fixture-credential", time: time);
        var request = new { session = S };
        Assert.Equal("unavailable", (await host.CallAsync(InboxReadOps.Read, request)).GetProperty("refused").GetString());
        ready = reader;
        Assert.False((await host.CallAsync(InboxReadOps.Read, request)).TryGetProperty("refused", out var refused) && refused.ValueKind == JsonValueKind.String);
        Assert.Equal(MessageRoute.Mailbox, MailboxRouting.Decide(MessageDeliverySettings.All, AgentKind.Copilot, true,
            MailboxHealth.Healthy, proof, new(S, 42, started.UtcTicks), new(0, 1, 1, 1, S)).Route);
        Assert.Empty(cli);
        await pipe.DisposeAsync();
        Assert.True(SpinWait.SpinUntil(() => !proof.Proven(new(S, 42, started.UtcTicks)), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task Re_registering_a_live_pipe_moves_its_proof_to_the_new_bound_incarnation()
    {
        await using var pipe = Pipe(Under(42));
        Register(pipe);
        var next = started.AddMinutes(1);
        live = [new(S, new(42, next), "account")];
        typeof(LocalChannel).GetProperty(nameof(LocalChannel.Peer))!.SetValue(pipe,
            new PipePeer(int.MaxValue, "fixture", false, "agent") { Ancestry = new([new PeerProcess(42, next, "node.exe")], true) });
        Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(Register(pipe)));
        Assert.False(readers.Proven(new(S, 42, started.UtcTicks)));
        Assert.True(readers.Proven(new(S, 42, next.UtcTicks)));
    }

    [Fact]
    public async Task A_closed_pipe_is_never_acknowledged_as_registered()
    {
        var pipe = Pipe(Under(42));
        await pipe.DisposeAsync();
        Assert.Equal(new InboxReply(Refused: "unavailable"), Register(pipe));
        Assert.Equal(MessageRoute.Typed, Route());
    }

    [Fact]
    public async Task A_registered_reader_routes_to_the_mailbox_and_new_messages_go_typed_once_its_pipe_closes()
    {
        Assert.Equal(MessageRoute.Typed, Route());
        var pipe = Pipe(Under(42));
        Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(Register(pipe)));
        Assert.Equal(MessageRoute.Mailbox, Route());
        await pipe.DisposeAsync();
        Assert.True(TypedSoon());
        Assert.Contains($"inbox reader registered: session={S}", logs);
    }

    [Fact]
    public async Task Without_a_registration_the_host_bound_and_attributed_a_session_stays_typed()
    {
        (ProcessAncestry Caller, string? Attributed, object Data, string Reason)[] cases =
        [
            (Under(42), null, new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }, "unattributed"),
            (Under(42), Other, new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }, "session-mismatch"),
            (Under(43), S, new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }, "session-mismatch"),
            (ProcessAncestry.Unknown, S, new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }, "ancestry-unreadable"),
            (Under(42), S, new { session = S, reader = "inbox-reader v2", verbs = new[] { "read" } }, "reader"),
            (Under(42), S, new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "show" } }, "reader"),
            (Under(42), S, new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" }, extra = "x" }, "request"),
            (Under(42), S, new { session = S, reader = ProvenReaderGate.Capability, verbs = "read" }, "request"),
        ];
        foreach (var (caller, attributed, data, reason) in cases)
        {
            await using var pipe = Pipe(caller);
            Assert.Equal(new InboxReply(Refused: reason), Register(pipe, attributed, data));
            Assert.Equal(MessageRoute.Typed, Route());
        }
        var unwired = LocalApi.Handler(null!, null!, null!, logs.Add);
        await using var plain = Pipe(Under(42));
        Assert.Equal(new InboxReply(Refused: "unavailable"), await unwired(plain, InboxReadOps.Register,
            JsonSerializer.SerializeToElement(new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } })));
    }

    // #6161 slice 6: nothing in the producer is Copilot's. A bridge MCP server that Claude Code or Codex loads proves the
    // agent process above it, never its own. Claude's proven reader then rings (#8149); Codex's proof is data only and stays typed.
    [Theory, InlineData(AgentKind.Claude, "claude.exe", true), InlineData(AgentKind.Codex, "codex.exe", false)]
    public async Task A_reader_loaded_by_Claude_or_Codex_proves_that_agents_incarnation_and_only_Claude_rings(AgentKind agent, string image, bool rings)
    {
        var incarnation = new DoorbellTarget(S, 42, started.UtcTicks);
        await using var pipe = Pipe(new([new(77, started, "agent-bridge-host.exe"), new(42, started, image), new(900, started, "pwsh.exe")], true));
        Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(Register(pipe)));
        Assert.True(readers.Proven(incarnation));
        Assert.False(readers.Proven(new(S, 77, started.UtcTicks)));
        foreach (var mode in new[] { MessageDeliverySettings.All, MessageDeliverySettings.Fleet })
        {
            Assert.Equal(rings, MailboxRouting.MayMigrate(mode, agent, true, MailboxHealth.Healthy, readers, incarnation));
            Assert.Equal(rings ? MessageRoute.Mailbox : MessageRoute.Typed, MailboxRouting.Decide(mode, agent, true, MailboxHealth.Healthy, readers, incarnation, new(0, 1, 1, 1, S)).Route);
        }
    }

    // The CLI door (`inbox read --session-id`, no credential) proves through ReadBy for any agent: the read binds the agent process.
    [Theory, InlineData("claude.exe"), InlineData("codex.exe")]
    public async Task A_CLI_inbox_read_under_Claude_or_Codex_proves_the_agents_incarnation(string image)
    {
        List<DoorbellTarget> proved = [];
        var cli = new InboxReadOps(() => reader) { ReadBy = proved.Add };
        await using var pipe = Pipe(new([new(900, started, "pwsh.exe"), new(42, started, image)], true));
        Assert.Null(InboxReadOps.Handle(cli, pipe, InboxReadOps.Read, JsonSerializer.SerializeToElement(new { session = S }), logs.Add).Refused);
        Assert.Equal([new DoorbellTarget(S, 42, started.UtcTicks)], proved);
    }

    [Fact]
    public async Task A_second_pipe_from_the_same_incarnation_keeps_the_proof_until_the_last_one_closes()
    {
        var first = Pipe(Under(42));
        var second = Pipe(Under(42));
        Register(first);
        Register(second);
        await first.DisposeAsync();
        Assert.False(SpinWait.SpinUntil(() => Route() == MessageRoute.Typed, TimeSpan.FromMilliseconds(300)));
        await second.DisposeAsync();
        Assert.True(TypedSoon());
    }
}

// What the host wrote to a fixture pipe: how many events of a name it sent (#7699).
internal sealed class EventWire : MemoryStream
{
    readonly object gate = new();
    public override void Write(byte[] buffer, int offset, int count) { lock (gate) { base.Write(buffer, offset, count); } }
    public override void Write(ReadOnlySpan<byte> buffer) { lock (gate) { base.Write(buffer); } }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Write(buffer, offset, count); return Task.CompletedTask; }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Write(buffer.Span); return ValueTask.CompletedTask; }
    internal int Events(string name)
    {
        string text;
        lock (gate) { text = System.Text.Encoding.UTF8.GetString(ToArray()); }
        return text.Split($"\"ev\":\"{name}\"").Length - 1;
    }
}
