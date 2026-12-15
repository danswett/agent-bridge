using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.McpShim;
using Xunit;

// The MCP shim's relay (#7455) against fake servers: what an agent's CLI sees when an update ends the server under it.
public sealed class McpShimRelayTests
{
    static readonly RelayTiming Quick = new(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), 2);

    [Fact]
    public async Task Lines_pass_both_ways_through_one_server()
    {
        var servers = new List<FakeServer>();
        await using var run = new Run(_ => { var s = new FakeServer(servers.Count + 1); servers.Add(s); return s; });

        run.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":1,"result":{"server":1}}""", await run.NextAsync());
        run.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        run.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"read_inbox"}}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":2,"result":{"server":1}}""", await run.NextAsync());

        await run.EndAsync();
        Assert.Single(servers);
        Assert.Equal(3, servers[0].Received.Count);
        Assert.True(servers[0].Disposed);
    }

    [Fact]
    public async Task A_server_an_update_ends_answers_its_held_call_as_interrupted_and_the_next_call_reaches_a_restarted_one_after_its_initialize_is_replayed()
    {
        var servers = new List<FakeServer>();
        await using var run = new Run(_ => { var s = new FakeServer(servers.Count + 1) { Holds = servers.Count == 0 ? "tools/call" : null }; servers.Add(s); return s; });
        const string initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""";
        run.Send(initialize);
        await run.NextAsync();
        run.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        run.Send("""{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"send_to_agent_session"}}""");
        await servers[0].ReceivedAsync(3);

        servers[0].End();

        var interrupted = JsonDocument.Parse(await run.NextAsync()).RootElement;
        Assert.Equal("a", interrupted.GetProperty("id").GetString());
        Assert.Equal(Relay.Interrupted, interrupted.GetProperty("error").GetProperty("message").GetString());

        run.Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_inbox"}}""");
        Assert.Equal("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""", await run.NextAsync());
        Assert.Equal("""{"jsonrpc":"2.0","id":3,"result":{"server":2}}""", await run.NextAsync());
        Assert.Equal(2, servers.Count);
        var replayed = JsonDocument.Parse(servers[1].Received[0]).RootElement;
        Assert.Equal("agent-bridge-mcp-replay-1", replayed.GetProperty("id").GetString());
        Assert.Equal("initialize", replayed.GetProperty("method").GetString());
        Assert.Equal("2025-03-26", replayed.GetProperty("params").GetProperty("protocolVersion").GetString());
        Assert.Equal(["""{"jsonrpc":"2.0","method":"notifications/initialized"}""", """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_inbox"}}"""], servers[1].Received.Skip(1));

        // A client id that happens to match the spent replay id is the client's own.
        run.Send("""{"jsonrpc":"2.0","id":"agent-bridge-mcp-replay-1","method":"tools/list"}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":"agent-bridge-mcp-replay-1","result":{"server":2}}""", await run.NextAsync());
    }

    [Fact]
    public async Task A_line_that_finds_no_server_is_answered_as_updating_and_never_sent_and_the_next_line_tries_again()
    {
        var attempts = 0;
        var log = new StringWriter();
        var server = new FakeServer(1);
        await using var run = new Run(_ => ++attempts <= 2 ? throw new HostImageException("no host pointer yet") : server, log);

        run.Send("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""");
        var updating = JsonDocument.Parse(await run.NextAsync()).RootElement;
        Assert.Equal(7, updating.GetProperty("id").GetInt32());
        Assert.Equal(Relay.Updating, updating.GetProperty("error").GetProperty("message").GetString());
        Assert.Contains("did not start: no host pointer yet", log.ToString());

        run.Send("""{"jsonrpc":"2.0","id":8,"method":"tools/list"}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":8,"result":{"server":1}}""", await run.NextAsync());
        Assert.Equal(["""{"jsonrpc":"2.0","id":8,"method":"tools/list"}"""], server.Received);
    }

    [Fact]
    public async Task An_answered_call_is_not_answered_again_when_its_server_ends_however_its_string_id_was_escaped()
    {
        var server = new FakeServer(1);
        await using var run = new Run(_ => server);
        run.Send("""{"jsonrpc":"2.0","id":"é","method":"tools/list"}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":"\u00E9","result":{"server":1}}""", await run.NextAsync());

        server.End();
        await run.EndAsync();

        Assert.Equal(1, run.Written);
    }

    [Fact]
    public async Task A_call_whose_write_failed_after_the_server_may_have_read_it_is_answered_as_interrupted_once_and_never_sent_again()
    {
        var servers = new List<FakeServer>();
        await using var run = new Run(_ => { var s = new FakeServer(servers.Count + 1) { BreaksOn = servers.Count == 0 ? "tools/call" : null }; servers.Add(s); return s; });
        run.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        await run.NextAsync();
        const string send = """{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"send_to_agent_session"}}""";
        run.Send(send);

        var interrupted = JsonDocument.Parse(await run.NextAsync()).RootElement;
        Assert.Equal("a", interrupted.GetProperty("id").GetString());
        Assert.Equal(Relay.Interrupted, interrupted.GetProperty("error").GetProperty("message").GetString());

        run.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":2,"result":{"server":2}}""", await run.NextAsync());
        await run.EndAsync();
        Assert.Equal(1, servers.Sum(s => s.Received.Count(r => r == send)));
        Assert.Equal(3, run.Written);
    }

    [Fact]
    public async Task A_call_whose_write_failed_is_interrupted_not_updating_when_no_server_can_start_after_it()
    {
        var starts = 0;
        var server = new FakeServer(1) { BreaksOn = "tools/call" };
        await using var run = new Run(_ => ++starts == 1 ? server : throw new HostImageException("no host"));
        run.Send("""{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"launch_agent_session"}}""");

        var answer = JsonDocument.Parse(await run.NextAsync()).RootElement;
        Assert.Equal(Relay.Interrupted, answer.GetProperty("error").GetProperty("message").GetString());
        await run.EndAsync();
        Assert.Equal(1, starts);
        Assert.Equal(1, run.Written);
    }

    [Fact]
    public async Task A_call_whose_write_failed_is_answered_once_even_when_the_server_answers_it_as_its_pipe_breaks()
    {
        var server = new FakeServer(1) { BreaksOn = "tools/call", AnswersAfterBreaking = true };
        await using var run = new Run(_ => server);
        run.Send("""{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"end_agent_session"}}""");

        Assert.Equal("a", JsonDocument.Parse(await run.NextAsync()).RootElement.GetProperty("id").GetString());
        await run.EndAsync();
        Assert.Equal(1, run.Written);
    }

    sealed class Run : IAsyncDisposable
    {
        readonly Channel<string?> input = Channel.CreateUnbounded<string?>();
        readonly ClientOut output = new();
        readonly Task running;

        public Run(Func<CancellationToken, IMcpChild> start, TextWriter? log = null) =>
            running = new Relay(ct => Task.FromResult(start(ct)), output, log, Quick).RunAsync(new ClientIn(input.Reader));

        public int Written => output.Count;

        public void Send(string line) => input.Writer.TryWrite(line);

        public async Task<string> NextAsync() => await output.Lines.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public async Task EndAsync()
        {
            input.Writer.TryComplete();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync() => await EndAsync();
    }

    sealed class ClientIn(ChannelReader<string?> lines) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken ct) =>
            await lines.WaitToReadAsync(ct) && lines.TryRead(out var line) ? line : null;
    }

    sealed class ClientOut : TextWriter
    {
        public readonly Channel<string> Lines = Channel.CreateUnbounded<string>();
        int count;

        public int Count => count;

        public override Encoding Encoding => Encoding.UTF8;

        public override Task WriteLineAsync(string? value)
        {
            Interlocked.Increment(ref count);
            Lines.Writer.TryWrite(value!);
            return Task.CompletedTask;
        }

        public override Task FlushAsync() => Task.CompletedTask;
    }

    // Answers every request with its own number, except the method it holds; End is what Update.exe does to it.
    sealed class FakeServer(int number) : IMcpChild
    {
        readonly Channel<string> output = Channel.CreateUnbounded<string>();
        readonly List<string> received = [];
        volatile bool ended;

        public string? Holds { get; init; }

        // The server reads this method's line, then its pipe breaks before the write completes.
        public string? BreaksOn { get; init; }

        // ...and its answer is already on the way out when it does.
        public bool AnswersAfterBreaking { get; init; }

        public bool Disposed { get; private set; }

        public IReadOnlyList<string> Received { get { lock (received) { return [.. received]; } } }

        public async Task ReceivedAsync(int count)
        {
            for (var i = 0; i < 1000 && Received.Count < count; i++) { await Task.Delay(10); }
            Assert.Equal(count, Received.Count);
        }

        public void End()
        {
            ended = true;
            output.Writer.TryComplete();
        }

        public Task WriteLineAsync(string line, CancellationToken ct)
        {
            if (ended) { throw new IOException("The pipe has been ended."); }
            lock (received) { received.Add(line); }
            var message = JsonDocument.Parse(line).RootElement;
            if (BreaksOn is not null && message.TryGetProperty("method", out var m) && m.GetString() == BreaksOn)
            {
                if (AnswersAfterBreaking) { output.Writer.TryWrite($$$"""{"jsonrpc":"2.0","id":{{{message.GetProperty("id").GetRawText()}}},"result":{"late":true}}"""); }
                End();
                throw new IOException("The pipe is being closed.");
            }
            if (message.TryGetProperty("id", out var id) && message.GetProperty("method").GetString() is { } method && method != Holds)
            {
                var written = id.ValueKind == JsonValueKind.String ? "\"" + JsonEncodedText.Encode(id.GetString()!) + "\"" : id.GetRawText();
                output.Writer.TryWrite($$$"""{"jsonrpc":"2.0","id":{{{written}}},"result":{"server":{{{number}}}}}""");
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct) =>
            await output.Reader.WaitToReadAsync(ct) && output.Reader.TryRead(out var line) ? line : null;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            End();
            return ValueTask.CompletedTask;
        }
    }
}
