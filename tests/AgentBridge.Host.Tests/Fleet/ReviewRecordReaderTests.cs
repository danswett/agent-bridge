using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Transport;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

// review-records.md S1b: the host's review.read asks the relay's review-read as the caller's own session, never one it names.
public sealed class ReviewRecordReaderTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abreview-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    static readonly string Head = new('a', 40);
    readonly AgentCredentials store;
    readonly List<JsonElement> sent = [];

    public ReviewRecordReaderTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    Chan Hello(string scope = AgentProtocol.ScopeRead)
    {
        var chan = new Chan();
        var token = store.Mint("sess-quality", "launch-1", 100, Started, scope);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    ReviewRecordReader Reader(object? reply) => new(store, (message, _) =>
    {
        var frame = JsonSerializer.SerializeToElement(message(7));
        sent.Add(frame);
        return Task.FromResult(reply is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(reply));
    });

    JsonElement Ask(object data) => JsonSerializer.SerializeToElement(data);

    AgentAuditLog Audit => new(root);

    static JsonElement Result(object? reply) => JsonSerializer.SerializeToElement(reply, ProtocolJson.Options);

    [Fact]
    public async Task It_reads_as_the_callers_own_session_and_passes_the_records_on()
    {
        var records = new object[] { new { family = "gpt", state = "final", verdict = "CLEAN", model = "gpt-6.1-sol" }, new { family = "claude", state = "claimed" } };
        var reply = Result(await Reader(new { t = "review-result", id = 7, error = (string?)null, head = Head, at = Started, records })
            .HandleAsync(Hello(), Ask(new { repository = "danswett/agent-bridge", pr = 7300, head = Head }), Audit));

        var frame = Assert.Single(sent);
        Assert.Equal("review-read", frame.GetProperty("t").GetString());
        Assert.Equal("sess-quality", frame.GetProperty("readerSession").GetString());
        Assert.Equal(7300, frame.GetProperty("pr").GetInt32());
        Assert.False(reply.TryGetProperty("error", out _));
        Assert.Equal("final", reply.GetProperty("records")[0].GetProperty("state").GetString());
        Assert.Equal(2, reply.GetProperty("records").GetArrayLength());
    }

    [Fact]
    public async Task A_caller_without_a_session_credential_or_naming_a_reader_session_is_refused_before_the_relay()
    {
        var reader = Reader(new { t = "review-result", id = 7, error = (string?)null, head = Head, records = Array.Empty<object>() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.HandleAsync(new Chan(), Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.HandleAsync(Hello(), Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, readerSession = "other" }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.HandleAsync(Hello(), Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head[..8] }), Audit));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_credential_without_read_scope_or_an_unwritable_audit_is_refused_before_the_relay()
    {
        var reader = Reader(new { t = "review-result", id = 7, error = (string?)null, head = Head, records = Array.Empty<object>() });
        var ask = Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head });
        var low = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.HandleAsync(Hello(AgentProtocol.ScopeNone), ask, Audit));
        Assert.Contains("needs at least 'read'", low.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => reader.HandleAsync(Hello(), ask, audit: null));
        Assert.Empty(sent);
    }

    [Theory]
    [InlineData(null, "unavailable")]
    [InlineData("not-allowed", "not-allowed")]
    [InlineData("wrong-head", "unavailable")]
    public async Task A_relay_refusal_or_an_answer_that_is_not_for_this_head_is_an_error(string? relayError, string expected)
    {
        object? relay = relayError switch
        {
            null => null,
            "wrong-head" => new { t = "review-result", id = 7, error = (string?)null, head = new string('b', 40), records = Array.Empty<object>() },
            _ => new { t = "review-result", id = 7, error = relayError },
        };
        var reply = Result(await Reader(relay).HandleAsync(Hello(), Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head }), Audit));
        Assert.Equal(expected, reply.GetProperty("error").GetString());
    }

    [Fact]
    public void The_command_line_needs_repo_pr_and_head()
    {
        Assert.Equal(new ReviewReadCommands.Options("o/r", 5, Head, "default"), ReviewReadCommands.Parse(["review", "read", "--repo", "o/r", "--pr", "5", "--head", Head]));
        Assert.Null(ReviewReadCommands.Parse(["review", "read", "--repo", "o/r", "--pr", "0", "--head", Head]));
        Assert.Null(ReviewReadCommands.Parse(["review", "read", "--repo", "o/r", "--head", Head]));
        Assert.Null(ReviewReadCommands.Parse(["review", "read", "--repo", "o/r", "--pr", "5", "--head", Head, "--pr", "6"]));
        Assert.Null(ReviewReadCommands.Parse(["review", "read", "--repo", "o", "--pr", "5", "--head", Head]));
        Assert.Null(ReviewReadCommands.Parse(["review", "read", "--repo", "o/r", "--pr", "5", "--head", Head.ToUpperInvariant()]));
        Assert.Null(ReviewReadCommands.Parse(["review", "read", "--repo", "o/r", "--pr", "5", "--head", "abc"]));
    }

    // Through the real pipe (whose JSON drops nulls): records are exit 0, an error code is exit 1, and the hello comes first.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_command_line_prints_the_hosts_answer_and_fails_on_an_error(bool refused)
    {
        var profile = Path.Combine(root, "default");
        Directory.CreateDirectory(profile);
        var ops = new List<string>();
        await using var server = LocalServer.Start(LocalEndpoint.For(profile), (_, op, _) =>
        {
            lock (ops) { ops.Add(op); }
            return Task.FromResult<object?>(op == ReviewRecordReader.Op
                ? refused ? new { error = "not-allowed" } : new { head = Head, at = (object?)null, records = new[] { new { family = "gpt", state = "needed" } } }
                : new { });
        });
        using var output = new StringWriter(); using var error = new StringWriter();
        var code = await ReviewReadCommands.RunAsync(["review", "read", "--repo", "o/r", "--pr", "5", "--head", Head], root, output, error,
            endpoint => LocalClient.ConnectAsync(endpoint), "fixture-token");
        Assert.Equal(refused ? 1 : 0, code);
        Assert.Equal([AgentProtocol.Hello, ReviewRecordReader.Op], ops.Where(o => o != Ops.Hello));
        using var answer = JsonDocument.Parse(output.ToString());
        Assert.Equal(refused, answer.RootElement.TryGetProperty("error", out _));
    }

    // The relay's review-result comes back to the request that sent it, as a seat-result does.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_relays_review_result_answers_the_request()
    {
        await using var relay = await TestRelay.StartWithReviewRecordsAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
        Assert.Contains(ReviewRecordReader.Capability, host.Relay.Capabilities);
        var reply = await host.Relay.SeatRequestAsync(id => new { t = "review-read", id, repository = "danswett/agent-bridge", pr = 1, head = Head, readerSession = "unpublished" })
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("review-result", reply.GetProperty("t").GetString());
        Assert.Equal(JsonValueKind.String, reply.GetProperty("error").ValueKind);
    }
}
