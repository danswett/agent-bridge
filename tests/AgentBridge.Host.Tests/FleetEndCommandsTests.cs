using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BatchRequest = AgentBridge.Host.FleetEndBatchRequest;
using BatchReceipt = AgentBridge.Host.FleetEndBatchReceipt;
using BatchResult = AgentBridge.Host.FleetEndBatchResult;

public sealed class FleetEndCommandsTests
{
    readonly Guid request = Guid.NewGuid(), grant = Guid.NewGuid();
    static readonly string[] Ids = Enumerable.Range(1, 200).Select(i => $"{i:x8}-1234-4567-89ab-0123456789ab").ToArray();
    readonly List<(string Op, object? Data)> calls = [];

    async Task<(int Exit, string Output, string Error)> Run(string[] args, Func<BatchRequest, JsonElement>? reply = null,
        string? token = "fixture-token")
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(),
            "--grant", grant.ToString(), .. args], "unused", output, error, token, (op, data) =>
        {
            calls.Add((op, data));
            if (op is Ops.Hello or AgentProtocol.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            Assert.Equal("fleet.end.batch", op);
            var batch = Assert.IsType<BatchRequest>(data);
            return Task.FromResult(reply?.Invoke(batch) ?? JsonSerializer.SerializeToElement(
                new BatchReceipt(batch.Request, batch.Sessions.Select(s => new BatchResult(s, "ended", null)).ToArray()), ProtocolJson.Options));
        });
        return (exit, output.ToString(), error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeated_ids_send_one_authenticated_request_and_mixed_results_are_successful(bool json)
    {
        string[] ids = [.. Ids.Take(3), Ids[3].Replace("-", "")[..16]];
        var result = await Run([.. ids.SelectMany(s => new[] { "--session-id", s }),
            "--profile", "fixture", "--target", new string('a', 32), .. json ? new[] { "--json" } : []], b =>
            JsonSerializer.SerializeToElement(new BatchReceipt(b.Request,
                [new(Ids[0], "ended", null), new(Ids[1], "already-ended", null),
                    new(Ids[2], "refused", "scope"), new(ids[3], "unproved", "still-running")]), ProtocolJson.Options));
        Assert.Equal(0, result.Exit);
        // A completed batch exits 0, so only the refused row gets a next step, prefixed with its session.
        Assert.Equal($"fleet end: {Ids[2]}: {FleetEndCommands.Hint("scope")}", Assert.Single(result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('\r'));
        Assert.Equal([Ops.Hello, AgentProtocol.Hello, "fleet.end.batch"], calls.Select(c => c.Op));
        var input = Assert.IsType<BatchRequest>(calls[^1].Data);
        Assert.Equal((request, grant), (input.Request, input.Grant));
        Assert.Equal(ids, input.Sessions);
        Assert.Equal(new string('a', 32), input.Target);
        if (json)
        {
            var data = JsonSerializer.Deserialize<JsonElement>(result.Output);
            Assert.True(data.GetProperty("uncertain").GetBoolean());
            Assert.Equal(["ended", "already-ended", "refused", "unproved"],
                data.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("outcome").GetString()));
        }
        else { Assert.Contains("refused:scope", result.Output); Assert.Contains("unproved:still-running", result.Output); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_newline_file_accepts_the_maximum_batch_and_prints_each_result(bool json)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, Ids);
            var result = await Run(["--session-ids-file", file, .. json ? new[] { "--json" } : []]);
            Assert.Equal(0, result.Exit);
            Assert.Empty(result.Error);
            Assert.Equal(Ids, Assert.IsType<BatchRequest>(calls[^1].Data).Sessions);
            if (json) { Assert.Equal(200, JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("results").GetArrayLength()); }
            else { Assert.Equal(200, result.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length); }
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("--session-id")]
    [InlineData("--session-id", "invalid")]
    [InlineData("--session-id", "0000000000000000")]
    [InlineData("--session-id", "0000000112344567", "--session-id", "0000000112344567")]
    [InlineData("--session-id", "00000001-1234-4567-89ab-0123456789ab", "--session-id", "0000000112344567")]
    [InlineData("--session-id", "0000000112344567", "--session", "0000000212344567")]
    [InlineData("--session-id", "0000000112344567", "--session-ids-file", "unused")]
    [InlineData("--session-id", "0000000112344567", "--json", "--json")]
    public async Task Invalid_or_ambiguous_selectors_refuse_before_authentication(params string[] args)
    {
        var result = await Run([.. args, "--json"]);
        Assert.Equal(2, result.Exit);
        Assert.Empty(calls);
        Assert.Contains("bad-argument", result.Error);
    }

    // #9072: a refusal before the send names its argument on stderr, as fleet launch does; the reason and exit stay bad-argument / 2.
    [Theory]
    [InlineData("fleet end: unknown argument --sesion", "--sesion", "0000000112344567")]
    [InlineData("fleet end: --target is given twice", "--session", "0000000112344567", "--target", "x", "--target", "y")]
    [InlineData("fleet end: --session needs a value", "--session")]
    [InlineData("fleet end: --session cannot be combined with --session-id or --session-ids-file",
        "--session-id", "0000000112344567", "--session", "0000000212344567")]
    [InlineData("fleet end: --session-id cannot be combined with --session-ids-file",
        "--session-id", "0000000112344567", "--session-ids-file", "unused")]
    [InlineData("fleet end: --force takes no --grant", "--session", "0000000112344567", "--force")]
    [InlineData("fleet end: --chief-override takes no --grant", "--session", "0000000112344567", "--chief-override")]
    [InlineData("fleet end: missing --session (or --session-id / --session-ids-file)", "--json")]
    [InlineData("fleet end: --session must be a canonical session id or a 16-hex id", "--session", "bogus")]
    [InlineData("fleet end: --target must be a 32-hex device id or an agent_bridge_<16 hex> node id", "--session", "0000000112344567", "--target", "nope")]
    [InlineData("fleet end: --profile is not a valid profile name", "--session", "0000000112344567", "--profile", "../x")]
    public async Task Each_refusal_before_the_send_names_its_argument(string expected, params string[] args)
    {
        var result = await Run(args);
        Assert.Equal(2, result.Exit);
        Assert.Empty(calls);
        Assert.Contains(expected, result.Error);
        Assert.Contains("reason=bad-argument", result.Error);
    }

    [Fact]
    public async Task Request_grant_and_grantless_id_refusals_are_named()
    {
        async Task<string> Refusal(params string[] args)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(2, await FleetEndCommands.RunAsync(["fleet", "end", .. args], "unused", output, error, "fixture-token",
                (_, _) => throw new InvalidOperationException("sent")));
            return error.ToString();
        }
        Assert.Contains("fleet end: missing --request", await Refusal("--session", Ids[0]));
        Assert.Contains("fleet end: --request must be a non-zero uuid", await Refusal("--request", Guid.Empty.ToString(), "--session", Ids[0]));
        Assert.Contains("fleet end: --grant must be a uuid", await Refusal("--request", request.ToString(), "--grant", "x", "--session", Ids[0]));
        Assert.Contains("fleet end: --session needs the canonical (full) session id without --grant",
            await Refusal("--request", request.ToString(), "--session", "0000000112344567"));
        Assert.Contains("fleet end: --force ends one session",
            await Refusal("--request", request.ToString(), "--force", "--session-id", Ids[0], "--session-id", Ids[1]));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Help_prints_the_usage_and_sends_nothing(string flag)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await FleetEndCommands.RunAsync(["fleet", "end", flag], "unused", output, error, "fixture-token",
            (_, _) => throw new InvalidOperationException("sent")));
        Assert.StartsWith("usage: fleet end ", output.ToString());
        Assert.Contains("--session-ids-file", output.ToString());
        Assert.Empty(error.ToString());
    }

    // #9072: --force with a single --session-id is that session's single end (fleet.stop), not a refused batch.
    [Fact]
    public async Task Force_with_one_session_id_is_the_single_end()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(), "--force", "--session-id", Ids[0]],
            "unused", output, error, "fixture-token", (op, data) =>
            {
                calls.Add((op, data));
                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            });
        Assert.Equal([Ops.Hello, AgentProtocol.Hello, FleetStopCommands.Op], calls.Select(c => c.Op));
        var input = Assert.IsType<FleetStopInput>(calls[^1].Data);
        Assert.Equal((Ids[0], true), (input.Session, input.Force));
        Assert.NotEqual(2, exit);
    }

    // Phase 1 (#6409): the all-zero grant reaches the host's record-backed end (host-launch.md, Stopping), single and batch; no --grant is that grant.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task The_all_zero_grant_sends_a_record_backed_end_for_canonical_ids(bool batch, bool named)
    {
        using var output = new StringWriter();
        string[] grant = named ? ["--grant", Guid.Empty.ToString()] : [];
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(), .. grant,
            batch ? "--session-id" : "--session", Ids[0], "--json"], "unused", output, new StringWriter(), "fixture-token", (op, data) =>
        {
            calls.Add((op, data));
            if (op is Ops.Hello or AgentProtocol.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            object receipt = batch ? new BatchReceipt(request, [new(Ids[0], "ended", null)])
                : new FleetStopReceipt(request, Guid.Empty, 0, "ended", null, SessionId: Ids[0]);
            return Task.FromResult(JsonSerializer.SerializeToElement(receipt, ProtocolJson.Options));
        });
        Assert.Equal(0, exit);
        Assert.Equal(Guid.Empty, batch ? Assert.IsType<BatchRequest>(calls[^1].Data).Grant : Assert.IsType<FleetStopInput>(calls[^1].Data).Grant);
        Assert.Equal(batch ? "completed" : "ended", JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("outcome").GetString());
    }

    // N4 (#6860): an agent has no --include-standing (an unknown argument, exit 2); "standing" is a known refusal, single and batch.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task There_is_no_include_standing_and_a_standing_refusal_is_a_known_refusal(bool batch)
    {
        string[] selector = batch ? ["--session-id", Ids[0]] : ["--session", Ids[0]];
        Assert.Equal(2, (await Run([.. selector, "--include-standing", "--json"])).Exit);
        Assert.Empty(calls);
        using var output = new StringWriter();
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(), "--grant", Guid.Empty.ToString(),
            .. selector, "--json"], "unused", output, new StringWriter(), "fixture-token", (op, data) =>
        {
            calls.Add((op, data));
            if (op is Ops.Hello or AgentProtocol.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            object receipt = batch ? new BatchReceipt(request, [new(Ids[0], "refused", "standing")])
                : new FleetStopReceipt(request, Guid.Empty, 0, "refused", "standing");
            return Task.FromResult(JsonSerializer.SerializeToElement(receipt, ProtocolJson.Options));
        });
        Assert.Equal(batch ? 0 : 5, exit);
        Assert.Contains("standing", output.ToString());
    }

    // #6860: --chief-override is sent as chiefOverride (the host decides who is the Chief); only with the all-zero grant, and only once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_chief_override_is_sent_once_with_the_all_zero_grant_only(bool batch)
    {
        string[] selector = batch ? ["--session-id", Ids[0]] : ["--session", Ids[0]];
        Assert.Equal(2, (await Run([.. selector, "--chief-override", "--json"])).Exit);
        Assert.Empty(calls);
        string[] zero = ["fleet", "end", "--request", request.ToString(), "--grant", Guid.Empty.ToString(), .. selector];
        Assert.Equal(2, await FleetEndCommands.RunAsync([.. zero, "--chief-override", "--chief-override"], "unused", new StringWriter(), new StringWriter(), "fixture-token", null));
        await FleetEndCommands.RunAsync([.. zero, "--chief-override", "--json"], "unused", new StringWriter(), new StringWriter(), "fixture-token", (op, data) =>
        {
            calls.Add((op, data));
            return Task.FromResult(op is Ops.Hello or AgentProtocol.Hello ? JsonSerializer.SerializeToElement(new { })
                : JsonSerializer.SerializeToElement(new FleetStopReceipt(request, Guid.Empty, 0, "refused", "person-required"), ProtocolJson.Options));
        });
        Assert.True(batch ? Assert.IsType<BatchRequest>(calls[^1].Data).ChiefOverride : Assert.IsType<FleetStopInput>(calls[^1].Data).ChiefOverride);
    }

    // The host ends by record only by exact canonical id, so a 16-hex alias with the all-zero grant refuses before authentication.
    [Theory]
    [InlineData("--session", "0000000112344567")]
    [InlineData("--session-id", "00000001-1234-4567-89ab-0123456789ab", "--session-id", "0000000212344567")]
    public async Task The_all_zero_grant_with_a_derived_id_refuses_before_authentication(params string[] selectors)
    {
        using var error = new StringWriter();
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(), "--grant", Guid.Empty.ToString(),
            .. selectors, "--json"], "unused", new StringWriter(), error, "fixture-token",
            (op, data) => { calls.Add((op, data)); return Task.FromResult(default(JsonElement)); });
        Assert.Equal(2, exit);
        Assert.Empty(calls);
        Assert.Contains("bad-argument", error.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    [InlineData(17000)]
    public async Task Empty_excessive_or_oversized_files_refuse_without_sending(int lines)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, Enumerable.Repeat(Ids[0], lines));
            Assert.Equal(2, (await Run(["--session-ids-file", file, "--json"])).Exit);
            Assert.Empty(calls);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task An_unreadable_ids_file_is_a_sanitized_argument_failure()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "ids.txt");
        var result = await Run(["--session-ids-file", file, "--json"]);
        Assert.Equal(2, result.Exit);
        Assert.Empty(calls);
        Assert.DoesNotContain(file, result.Output + result.Error);
        Assert.Contains("fleet end: --session-ids-file could not be read", result.Error);
        Assert.Contains("error=ArgumentRefused", result.Error);
    }

    // #9080 review: batch validation names the selector that carried the ids, never the file path.
    [Theory]
    [InlineData("fleet end: --session-ids-file needs 1 to 200 session ids", "")]
    [InlineData("fleet end: --session-ids-file has an invalid session id", "bogus")]
    [InlineData("fleet end: --session-ids-file has duplicate or ambiguous session ids", "0000000112344567\n0000000112344567")]
    public async Task Ids_file_validation_failures_name_the_file_flag(string expected, string content)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, content);
            var result = await Run(["--session-ids-file", file, "--json"]);
            Assert.Equal(2, result.Exit);
            Assert.Empty(calls);
            Assert.Contains(expected, result.Error);
            Assert.DoesNotContain(file, result.Output + result.Error);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("fleet end: --session-id has an invalid session id", "--session-id", "invalid")]
    [InlineData("fleet end: --session-id has duplicate or ambiguous session ids",
        "--session-id", "0000000112344567", "--session-id", "0000000112344567")]
    public async Task Session_id_validation_failures_name_the_flag(string expected, params string[] args)
    {
        var result = await Run([.. args, "--json"]);
        Assert.Equal(2, result.Exit);
        Assert.Contains(expected, result.Error);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("proof-reason")]
    [InlineData("whole-and-results")]
    public async Task Malformed_receipts_are_whole_request_uncertainty_and_never_retried(string fault)
    {
        var result = await Run(["--session-id", Ids[0], "--session-id", Ids[1], "--json"], b =>
            JsonSerializer.SerializeToElement(new BatchReceipt(fault == "request" ? Guid.NewGuid() : b.Request,
                fault == "missing" ? [] : [new(Ids[0], fault == "unknown" ? "started" : "ended",
                    fault == "proof-reason" ? "scope" : null), new(Ids[fault == "duplicate" ? 0 : 1], "ended", null)],
                fault == "whole-and-results" ? "scope" : null), ProtocolJson.Options));
        Assert.Equal(7, result.Exit);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("uncertain").GetBoolean());
        Assert.Single(calls, c => c.Op == "fleet.end.batch");
    }

    [Theory]
    [InlineData("grant-revoked", 5)]
    [InlineData("audit-unavailable", 6)]
    public async Task Whole_request_refusals_exit_nonzero(string reason, int exit)
    {
        var result = await Run(["--session-id", Ids[0], "--json"], b =>
            JsonSerializer.SerializeToElement(new BatchReceipt(b.Request, [], reason), ProtocolJson.Options));
        Assert.Equal(exit, result.Exit);
        Assert.Equal(reason, JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Missing_credentials_and_lost_replies_never_retry_or_expose_exception_text()
    {
        Assert.Equal(4, (await Run(["--session-id", Ids[0], "--json"], token: null)).Exit);
        Assert.Empty(calls);
        var result = await Run(["--session-id", Ids[0], "--json"], _ => throw new IOException("private fixture text"));
        Assert.Equal(7, result.Exit);
        Assert.DoesNotContain("private fixture text", result.Output + result.Error);
        Assert.Single(calls, c => c.Op == "fleet.end.batch");
    }

    [Theory]
    [InlineData(true, 20, 0)]
    [InlineData(false, 20, 0)]
    [InlineData(true, 46, 0)]
    [InlineData(false, 46, 7)]
    public async Task End_waits_for_queued_graceful_stops_but_single_end_still_has_a_receipt_deadline(bool batch, int seconds, int exit)
    {
        var time = new FakeTimeProvider();
        await using var channel = new SlowEndChannel(time);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var running = FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(), "--grant", grant.ToString(),
            batch ? "--session-id" : "--session", Ids[0], "--json"], "unused", output, error, "fixture", null,
            connect: _ => Task.FromResult<IClientChannel>(channel));
        time.Advance(TimeSpan.FromSeconds(seconds));
        object receipt = batch ? new BatchReceipt(request, [new(Ids[0], "ended")])
            : new FleetStopReceipt(request, grant, 1, "ended", null, SessionId: Ids[0]);
        channel.Response.SetResult(JsonSerializer.SerializeToElement(new { ok = true, result = receipt }, ProtocolJson.Options));
        Assert.Equal(exit, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(batch ? "completed" : exit == 0 ? "ended" : "unconfirmed",
            JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("outcome").GetString());
    }

    sealed class SlowEndChannel(FakeTimeProvider time) : IClientChannel
    {
        public readonly TaskCompletionSource<JsonElement> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => throw new NotSupportedException();
        public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<ChannelEvent> Events => throw new NotSupportedException();
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (op is "fleet.end" or "fleet.end.batch") { return Response.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15), time, ct); }
            object result = op == Ops.Hello ? new HelloResult(1, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), []) : new { };
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options));
        }
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => throw new NotSupportedException();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
