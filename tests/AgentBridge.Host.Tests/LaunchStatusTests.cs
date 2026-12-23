using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
public sealed class LaunchStatusTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-launch-status-" + Guid.NewGuid().ToString("N"));
    static readonly string Request = Guid.NewGuid().ToString("D");
    const string Session = "0123456789abcdef";
    static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-21T17:00:00Z");
    readonly StringWriter output = new(), error = new();
    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    [Theory]
    [InlineData("started", true, 0)]
    [InlineData("started", false, 7)]
    [InlineData("starting", false, 7)]
    [InlineData("unconfirmed", true, 7)]
    [InlineData("unknown", false, 3)]
    [InlineData("failed", false, 5)]
    [InlineData("refused", false, 5)]
    [InlineData("busy", false, 7)]
    public async Task Status_has_explicit_exit_codes_without_submitting_a_launch(string outcome, bool registered, int expected)
    {
        var row = new LaunchStatus(Request, outcome, outcome == "started" || registered ? Session : null, "allowAll", registered, At);
        var code = await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--json"], root, output, error,
            (_, op, data) =>
            {
                Assert.Equal("launches.status", op);
                Assert.Equal(Request, JsonSerializer.SerializeToElement(data).GetProperty("request").GetString());
                return Task.FromResult(JsonSerializer.SerializeToElement(row, ProtocolJson.Options));
            });
        Assert.Equal(expected, code);
        Assert.Equal(outcome, JsonDocument.Parse(output.ToString()).RootElement.GetProperty("outcome").GetString());
    }
    [Theory]
    [InlineData("launched", true, 0)]
    [InlineData("launched", false, 7)]
    [InlineData("queued", false, 7)]
    [InlineData("starting", false, 7)]
    [InlineData("following", false, 7)]
    [InlineData("waiting-on-person", false, 8)]
    [InlineData("failed", false, 9)]
    [InlineData("refused", false, 5)]
    public async Task Status_wait_attaches_once_and_requires_fresh_matching_registration_for_success(
        string state, bool registered, int expected)
    {
        var operations = new List<string>();
        var fullSession = "01234567-89ab-cdef-0123-456789abcdef";
        var time = new FakeTimeProvider(At);
        var exit = await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--wait", "2", "--json"],
            root, output, error, (_, op, data) =>
            {
                operations.Add(op);
                if (op == LaunchWatch.Op)
                {
                    var (request, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                    Assert.Equal(Request, request);
                    Assert.Equal(At.AddSeconds(2), deadline);
                    return Task.FromResult(JsonSerializer.SerializeToElement(new AgentLaunchStatus(Request, state,
                        state is "launched" or "waiting-on-person" ? fullSession : null,
                        state == "failed" ? "process-exited" : null, At, At, null), ProtocolJson.Options));
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == "launches.status"
                    ? (object)new LaunchStatus(Request, "started", Session, "ask", registered, At) : new { }, ProtocolJson.Options));
            }, token: "fixture", time: time);
        Assert.Equal(expected, exit);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchWatch.Op }
            .Concat(state == "launched" ? ["launches.status"] : []), operations);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(expected == 0 ? "started" : expected == 7 ? "pending" : state,
            json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(expected == 0, json.RootElement.GetProperty("registered").GetBoolean());
    }
    [Theory]
    [InlineData("wrong-request")]
    [InlineData("unknown-state")]
    [InlineData("stale-session")]
    public async Task Status_wait_never_confirms_a_mismatched_record_or_registration(string damage)
    {
        var exit = await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--wait", "--json"],
            root, output, error, (_, op, _) =>
            {
                object reply = op == LaunchWatch.Op ? new AgentLaunchStatus(
                    damage == "wrong-request" ? Guid.NewGuid().ToString("D") : Request,
                    damage == "unknown-state" ? "invalid" : "launched",
                    "01234567-89ab-cdef-0123-456789abcdef", null, At, At, null)
                    : op == "launches.status" ? new LaunchStatus(Request, "started", "fedcba9876543210", "ask", true, At)
                    : new { };
                return Task.FromResult(JsonSerializer.SerializeToElement(reply, ProtocolJson.Options));
            }, token: "fixture");
        Assert.Equal(6, exit);
        Assert.Empty(output.ToString());
        Assert.Contains("stage=response", error.ToString());
    }
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("--wait")]
    public async Task Status_wait_rejects_invalid_durations_before_connecting(string duration)
    {
        Assert.Equal(2, await LaunchStatusCommands.RunAsync(
            ["launches", "status", "--request", Request, "--wait", duration], root, output, error,
            (_, _, _) => throw new Exception("must not connect")));
    }
    [Fact]
    public async Task Status_wait_requires_its_own_credential_and_never_uses_the_ledger_as_a_fallback()
    {
        Assert.Equal(4, await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--wait"],
            root, output, error, (_, _, _) => throw new Exception("must not connect")));
        Assert.Empty(output.ToString());
    }
    [Fact]
    public async Task Status_wait_reports_an_unknown_request_without_retrying_or_printing_host_details()
    {
        var watches = 0;
        var exit = await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--wait"],
            root, output, error, (_, op, _) =>
            {
                if (op == LaunchWatch.Op) { watches++; throw new HostErrorException("refused: no launch request fixture-private"); }
                Assert.Contains(op, new[] { Ops.Hello, AgentProtocol.Hello });
                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            }, token: "fixture");
        Assert.Equal(6, exit);
        Assert.Equal(1, watches);
        Assert.Empty(output.ToString());
        Assert.Contains("reason=HostErrorException", error.ToString());
        Assert.DoesNotContain("fixture-private", error.ToString());
    }
    [Theory]
    [InlineData(LaunchWatch.Op)]
    [InlineData("launches.status")]
    public async Task Status_wait_keeps_a_lost_answer_pending_without_retrying_or_leaking_transport_details(string lostAt)
    {
        var operations = new List<string>();
        var exit = await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--wait", "--json"],
            root, output, error, (_, op, _) =>
            {
                operations.Add(op);
                if (op == lostAt) { throw new IOException("fixture-private"); }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchWatch.Op
                    ? (object)new AgentLaunchStatus(Request, "launched", "01234567-89ab-cdef-0123-456789abcdef", null, At, At, null)
                    : new { }, ProtocolJson.Options));
            }, token: "fixture");
        Assert.Equal(7, exit);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchWatch.Op }
            .Concat(lostAt == "launches.status" ? ["launches.status"] : []), operations);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("pending", json.RootElement.GetProperty("outcome").GetString());
        Assert.False(json.RootElement.GetProperty("registered").GetBoolean());
        Assert.Contains("reason=IOException", error.ToString());
        Assert.DoesNotContain("fixture-private", error.ToString());
    }
    [Theory]
    [InlineData(false, 8)]
    [InlineData(true, 7)]
    public async Task Status_wait_uses_the_watch_deadline_instead_of_the_default_pipe_timeout(bool expire, int expected)
    {
        var time = new FakeTimeProvider();
        await using var channel = new StatusWatchChannel(time, expire ? 1 : 600);
        var running = LaunchStatusCommands.RunAsync(
            ["launches", "status", "--request", Request, "--wait", .. expire ? new[] { "1" } : [], "--json"],
            root, output, error, null, "fixture", time, _ => Task.FromResult<IClientChannel>(channel));
        time.Advance(expire ? TimeSpan.FromSeconds(1) + LaunchWatch.ReplyMargin : TimeSpan.FromSeconds(20));
        try
        {
            if (!expire)
            {
                Assert.False(running.IsCompleted);
                channel.Response.SetResult(JsonSerializer.SerializeToElement(new { ok = true,
                    result = new AgentLaunchStatus(Request, "waiting-on-person", null, null, At, At, null) }, ProtocolJson.Options));
            }
            Assert.Equal(expected, await running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, channel.Watches);
        }
        finally { channel.Response.TrySetResult(JsonSerializer.SerializeToElement(new { })); }
    }
    sealed class StatusWatchChannel(FakeTimeProvider time, int seconds) : IClientChannel
    {
        public readonly TaskCompletionSource<JsonElement> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Watches { get; private set; }
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => throw new NotSupportedException();
        public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<ChannelEvent> Events => throw new NotSupportedException();
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (op == LaunchWatch.Op)
            {
                var (request, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                Assert.Equal(Request, request);
                Assert.Equal(time.GetUtcNow().AddSeconds(seconds), deadline);
                Watches++;
                return Response.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15), time, ct);
            }
            object result = op == Ops.Hello ? new HelloResult(1, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), []) : new { };
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options));
        }
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => throw new NotSupportedException();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    [Fact]
    public async Task Malformed_request_never_connects_and_host_down_reports_stage_and_reason()
    {
        Assert.Equal(2, await LaunchStatusCommands.RunAsync(["launches", "status", "--request", "not-a-guid"], root, output, error,
            (_, _, _) => throw new InvalidOperationException("must not connect")));
        Assert.Equal(6, await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request], root, output, error));
        Assert.Contains("stage=", error.ToString());
        Assert.Contains("reason=", error.ToString());
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"request\":\"wrong\",\"outcome\":\"started\",\"registered\":true}")]
    public async Task Invalid_response_is_not_success(string json)
    {
        Assert.Equal(6, await LaunchStatusCommands.RunAsync(["launches", "status", "--request", Request, "--json"], root, output, error,
            (_, _, _) => Task.FromResult(JsonDocument.Parse(json).RootElement.Clone())));
        Assert.Empty(output.ToString());
    }
    [Fact]
    public async Task List_reads_once_with_since_and_empty_list_is_success()
    {
        Assert.Equal(0, await LaunchStatusCommands.RunAsync(["launches", "list", "--since", "30", "--json"], root, output, error,
            (_, op, data) =>
            {
                Assert.Equal("launches.list", op);
                Assert.Equal(30, JsonSerializer.SerializeToElement(data).GetProperty("since").GetInt32());
                return Task.FromResult(JsonSerializer.SerializeToElement(Array.Empty<LaunchStatus>()));
            }));
        Assert.Equal("[]", output.ToString().Trim());
    }
    [Fact]
    public void Corrupt_ledger_is_empty_and_alias_keeps_late_success()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "results.json");
        File.WriteAllText(path, "corrupt");
        var logs = new List<string>();
        var ledger = new LaunchStatusLedger(root, logs.Add);
        Assert.Empty(ledger.Read());
        Assert.Single(logs);
        var source = Guid.NewGuid().ToString("D");
        ledger.Publish(new(Request, "unconfirmed", null, "allowAll", false, At) { SourceRequest = source });
        ledger = new LaunchStatusLedger(root, logs.Add);
        ledger.Publish(new(source, "started", Guid.NewGuid().ToString("D"), "allowAll", false, At.AddMinutes(5)));
        Assert.Equal(Request, Assert.Single(ledger.Read()).Request);
        Assert.Equal("started", Assert.Single(ledger.Read()).Outcome);
    }
    [Fact]
    public void Capacity_preserves_unexpired_outcomes_and_only_evicts_expired_rows()
    {
        var logs = new List<string>();
        var ledger = new LaunchStatusLedger(root, logs.Add);
        var first = Guid.NewGuid().ToString("D");
        ledger.Publish(new(first, "refused", null, null, false, At));
        for (var i = 1; i < LaunchStatusLedger.Capacity; i++)
        { ledger.Publish(new(Guid.NewGuid().ToString("D"), "refused", null, null, false, At.AddSeconds(i))); }
        var next = new LaunchStatus(Guid.NewGuid().ToString("D"), "starting", null, null, false, At.AddSeconds(128)) { Principal = "restore" };
        Assert.False(ledger.Publish(next));
        ledger = new LaunchStatusLedger(root, logs.Add);
        Assert.Contains(ledger.Read(), r => r.Request == first);
        Assert.DoesNotContain(ledger.Read(), r => r.Request == next.Request);
        Assert.Contains(logs, line => line.Contains("capacity"));
        ledger.Publish(next with { Time = At.AddMinutes(15).AddSeconds(1) });
        Assert.DoesNotContain(ledger.Read(), r => r.Request == first);
        Assert.Contains(new LaunchStatusLedger(root, logs.Add).Read(), r => r.Request == next.Request);
    }
    [Fact]
    public void Reused_request_UUID_does_not_inherit_another_principals_outcome_or_session()
    {
        var ledger = new LaunchStatusLedger(root, _ => { });
        ledger.Publish(new(Request, "started", Guid.NewGuid().ToString("D"), "allowAll", false, At) { Principal = "first" });
        ledger.Publish(new(Request, "unconfirmed", null, null, false, At.AddSeconds(1)) { Principal = "second" });
        var second = new LaunchStatusLedger(root, _ => { }).Read().Single(r => r.Principal == "second");
        Assert.Equal("unconfirmed", second.Outcome);
        Assert.Null(second.Session);
        Assert.Null(second.Permissions);
        ledger.Publish(new(Request, "unconfirmed", null, null, false, At.AddMinutes(16)) { Principal = "first" });
        Assert.Null(Assert.Single(ledger.Read()).Session);
    }
    // #9570: each fact keeps the account it was first recorded under across a restart, so its launch index row returns with it.
    [Fact]
    public void A_fact_keeps_the_account_it_was_first_recorded_under_across_a_restart()
    {
        var account = "account-a";
        var ledger = new LaunchStatusLedger(root, _ => { }) { Account = () => account };
        ledger.Publish(new(Request, "starting", null, "allowAll", false, At) { Principal = "agent:x/one" });
        account = "account-b";
        ledger.Publish(new(Request, "started", Guid.NewGuid().ToString("D"), null, false, At.AddSeconds(1)) { Principal = "agent:x/one" });
        ledger.Publish(new(Guid.NewGuid().ToString("D"), "starting", null, null, false, At.AddSeconds(2)) { Principal = "agent:x/two" });
        var read = new LaunchStatusLedger(root, _ => { }).Read();
        Assert.Equal(("started", "account-a"), (read.Single(r => r.Principal == "agent:x/one").Outcome, read.Single(r => r.Principal == "agent:x/one").Account));
        Assert.Equal("account-b", read.Single(r => r.Principal == "agent:x/two").Account);
    }
    [Fact]
    public void Non_GUID_session_status_is_logged_without_interrupting_launch_completion()
    {
        var logs = new List<string>();
        var ledger = new LaunchStatusLedger(root, logs.Add);
        Assert.False(ledger.Publish(new(Request, "started", "native-session", "allowAll", false, At)));
        Assert.Empty(ledger.Read());
        Assert.Contains(logs, line => line.Contains("invalid"));
    }
}
