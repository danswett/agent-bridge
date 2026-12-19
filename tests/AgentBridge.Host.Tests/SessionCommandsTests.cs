using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class SessionCommandsTests
{
    const string Request = "12345678-1234-4234-8234-123456789abc";
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, ProtocolJson.Options);

    [Theory]
    [InlineData("sessions", Ops.SessionsList)]
    [InlineData("get", Ops.SessionGet)]
    [InlineData("usage", UsageProtocol.Get)]
    [InlineData("history", HistoryProtocol.Op)]
    [InlineData("reply", Ops.SessionReply)]
    public async Task Each_verb_uses_hello_then_its_pipe_op_and_preserves_the_host_result(string verb, string op)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = new FakeChannel { Result = Json(verb == "reply" ? new { outcome = "delivered" } : (object)new { fromHost = true, next = "page" }) };
        string[] args = verb switch
        {
            "get" => [verb, "session"],
            "history" => [verb, "session", "--before", "cursor", "--limit", "3"],
            "reply" => [verb, "session", Request, "hello there"],
            "sessions" => [verb, "--cursor", "cursor", "--compact"],
            _ => [verb],
        };
        var root = Path.Combine(Path.GetTempPath(), "cli-session-fixture");
        var code = await SessionCommands.TryRunAsync([.. args, "--profile", "fixture"], root, output, error,
            connect: (endpoint, _) =>
            {
                Assert.Equal(LocalEndpoint.For(Path.Combine(root, "fixture")), endpoint);
                return Task.FromResult<IClientChannel>(host);
            });
        Assert.Equal(0, code);
        Assert.Equal(new[] { Ops.Hello, op }, host.Calls.Select(c => c.Op));
        Assert.True(JsonElement.DeepEquals(host.Result, JsonDocument.Parse(output.ToString()).RootElement));
        var data = host.Calls[1].Data;
        if (verb is "get" or "history" or "reply") { Assert.Equal("session", data.GetProperty("id").GetString()); }
        if (verb == "sessions") { Assert.Equal("cursor", data.GetProperty("cursor").GetString()); }
        if (verb == "history") { Assert.Equal("cursor", data.GetProperty("before").GetString()); Assert.Equal(3, data.GetProperty("limit").GetInt32()); }
        if (verb == "reply") { Assert.Equal(Request, data.GetProperty("request").GetString()); Assert.Equal("hello there", data.GetProperty("text").GetString()); }
        Assert.True(host.Disposed);
        Assert.Empty(error.ToString());
    }

    // Eng R6 on #8481: this command line's JSON carries an approval's Input as its length only, wherever a question sits.
    [Theory]
    [InlineData("sessions")]
    [InlineData("get")]
    [InlineData("history")]
    [InlineData("watch")]
    public async Task Json_output_carries_a_questions_input_as_its_length_only(string verb)
    {
        const string Secret = "git push https://sk-FAKE-SECRET-cli@example.test";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var session = FleetPublisherTests.NewSession(1) with
        {
            Status = SessionStatus.Waiting,
            Question = FleetPublisherTests.Ask(QuestionKind.Approval) with { Input = Secret },
        };
        var host = new FakeChannel { EventsBefore = 0 };
        if (verb == "watch")
        {
            host.Result = Json(new { revision = 1 });
            host.Feed.Writer.TryWrite(new(Events.SessionUpsert, 1, Json(session)));
            host.Feed.Writer.TryComplete();
        }
        else { host.Result = Json(new { sessions = new[] { session }, turns = new[] { new { parts = new[] { new { question = session.Question } } } } }); }
        string[] args = verb switch { "get" or "history" => [verb, "s1"], "watch" => [verb, "--json"], _ => [verb] };
        await SessionCommands.TryRunAsync(args, "fixture", output, error, connect: (_, _) => Task.FromResult<IClientChannel>(host));
        var text = output.ToString();
        Assert.DoesNotContain("FAKE-SECRET", text);
        var lengths = System.Text.RegularExpressions.Regex.Matches(text, "\"inputLength\":\\s*(\\d+)").Select(m => int.Parse(m.Groups[1].Value));
        Assert.Equal(Enumerable.Repeat(Secret.Length, verb == "watch" ? 1 : 2), lengths);
        Assert.Contains(session.Question!.Message, text);
    }

    [Fact]
    public async Task Watch_streams_only_post_subscribe_session_events_and_reports_a_disconnection()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = new FakeChannel { Result = Json(new { revision = 2, count = 0 }), EventsBefore = 1 };
        host.Feed.Writer.TryWrite(new("session.remove", 1, Json(new { id = "old" })));
        host.Feed.Writer.TryWrite(new("sessions.synced", 2, Json(new { revision = 2 })));
        host.Feed.Writer.TryWrite(new("discovery.changed", 3, Json(new { discoveryHeld = new { } })));
        host.Feed.Writer.TryWrite(new("session.remove", 4, Json(new { id = "gone" })));
        host.Feed.Writer.TryComplete();
        Assert.Equal(1, await SessionCommands.TryRunAsync(["watch", "--json"], "fixture", output, error,
            connect: (_, _) => Task.FromResult<IClientChannel>(host)));
        Assert.Equal(new[] { Ops.Hello, Ops.SessionsSubscribe }, host.Calls.Select(c => c.Op));
        var events = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("ev").GetString()).ToArray();
        Assert.Equal(new[] { "sessions.synced", "discovery.changed", "session.remove" }, events);
        Assert.DoesNotContain("old", output.ToString());
        Assert.NotEmpty(error.ToString());
    }

    [Theory, InlineData(-1), InlineData(2)]
    public async Task Watch_accepts_the_first_snapshot_event_after_none_or_an_earlier_event(long before)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = new FakeChannel { EventsBefore = before };
        host.Feed.Writer.TryWrite(new("sessions.synced", Math.Max(before, 0) + 1, Json(new { revision = 2 })));
        host.Feed.Writer.TryComplete();
        Assert.Equal(1, await SessionCommands.TryRunAsync(["watch"], "fixture", output, error,
            connect: (_, _) => Task.FromResult<IClientChannel>(host)));
        Assert.Contains("synced revision 2", output.ToString());
        Assert.Contains("host disconnected", error.ToString());
    }

    [Theory]
    [InlineData("absent", true)]
    [InlineData("refused", false)]
    [InlineData("dropped", false)]
    public async Task Only_a_host_absent_at_connect_allows_existing_offline_reads(string failure, bool fallback)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await SessionCommands.TryRunAsync(["sessions"], "fixture", output, error,
            connect: (_, _) => throw failure switch
            {
                "absent" => new HostNotRunningException("absent"),
                "refused" => new LocalRefusedException("private detail"),
                _ => new IOException("private detail"),
            });
        Assert.Equal(fallback ? null : (int?)1, code);
        Assert.Empty(output.ToString());
        if (!fallback) { Assert.NotEmpty(error.ToString()); }
        Assert.DoesNotContain("private detail", error.ToString());
    }

    [Theory]
    [InlineData("get", "{\"missing\":true}", 1)]
    [InlineData("history", "{\"unavailable\":\"not available\"}", 1)]
    [InlineData("history", "{\"stale\":true}", 1)]
    [InlineData("reply", "{\"outcome\":\"refused\"}", 4)]
    [InlineData("reply", "{\"outcome\":\"unconfirmed\"}", 3)]
    [InlineData("reply", "{}", 3)]
    public async Task Negative_host_results_never_become_success_or_offline_fallback(string verb, string response, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = new FakeChannel { Result = JsonDocument.Parse(response).RootElement.Clone() };
        string[] args = verb == "reply" ? [verb, "session", Request, "hello"] : [verb, "session"];
        Assert.Equal(expected, await SessionCommands.TryRunAsync(args, "fixture", output, error,
            connect: (_, _) => Task.FromResult<IClientChannel>(host)));
        Assert.Equal(2, host.Calls.Count);
        Assert.NotEmpty(error.ToString());
    }

    [Theory]
    [InlineData("get")]
    [InlineData("history", "session", "--limit", "51")]
    [InlineData("reply", "session", "not-a-uuid", "hello")]
    [InlineData("sessions", "--profile", "..")]
    [InlineData("usage", "--profile")]
    [InlineData("sessions", "--unknown")]
    public async Task Invalid_arguments_never_connect(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SessionCommands.TryRunAsync(args, "fixture", output, error,
            connect: (_, _) => throw new InvalidOperationException("must not connect")));
        Assert.NotEmpty(error.ToString());
    }

    [Theory]
    [InlineData("history")]
    [InlineData("reply")]
    [InlineData("sessions")]
    public async Task Host_required_operations_never_fall_back(string verb)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = verb switch { "reply" => [verb, "session", Request, "hello"], "history" => [verb, "session"], _ => [verb, "--cursor", "page"] };
        Assert.Equal(1, await SessionCommands.TryRunAsync(args, "fixture", output, error,
            connect: (_, _) => throw new HostNotRunningException("absent")));
        Assert.NotEmpty(error.ToString());
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("request")]
    [InlineData("gap")]
    [InlineData("cancel")]
    public async Task A_connected_host_never_falls_back_and_watch_cancellation_is_clean(string condition)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var stop = new CancellationTokenSource();
        var host = new FakeChannel { FailAt = condition == "hello" ? Ops.Hello : condition == "request" ? Ops.SessionsSubscribe : null };
        if (condition == "gap") { host.Feed.Writer.TryWrite(new("session.remove", 3, Json(new { id = "lost" }))); }
        if (condition == "cancel") { stop.Cancel(); }
        var code = await SessionCommands.TryRunAsync(["watch"], "fixture", output, error, stop.Token,
            connect: (_, _) => Task.FromResult<IClientChannel>(host));
        Assert.Equal(condition == "cancel" ? 0 : 1, code);
        Assert.Empty(output.ToString());
        Assert.True(host.Disposed);
    }

    sealed class FakeChannel : IClientChannel
    {
        public JsonElement Result = Json(new { });
        public string? FailAt;
        public long EventsBefore = -1;
        public readonly List<(string Op, JsonElement Data)> Calls = [];
        public readonly Channel<ChannelEvent> Feed = Channel.CreateUnbounded<ChannelEvent>();
        public bool Disposed;
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Exception? CloseReason => null;
        public ChannelReader<ChannelEvent> Events => Feed.Reader;
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            Calls.Add((op, Json(data ?? new { })));
            if (op == FailAt) { throw new HostNotRunningException("private detail"); }
            return Task.FromResult(Json(new { ok = true, result = op == Ops.Hello
                ? Json(new HelloResult(1, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), [HistoryProtocol.Capability])) : Result }));
        }
        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            (await RequestAsync(op, data, timeout, ct, progress), EventsBefore);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
