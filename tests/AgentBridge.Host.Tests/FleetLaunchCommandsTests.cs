using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Blueprint.Briefs;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetLaunchCommandsTests
{
    static readonly Guid Request = Guid.Parse("3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10");
    static readonly Guid Grant = Guid.Parse("b7e5a0de-4f3c-4a52-8e1f-2d9c6a1b7c33");
    static readonly Guid Session = Guid.Parse("e3d83a44-3d03-4e72-9f61-17d6b1cc897a");
    static FleetLaunchInput Input => new(1, Request, Grant, "SG Builder 266", "repo", "claude");
    static string[] Flags => ["fleet", "launch", "--request", Request.ToString(), "--grant", Grant.ToString(),
        "--name", Input.Name, "--workspace", "repo", "--agent", "claude"];
    static FleetLaunchReceipt Receipt(bool registered) => new(Request, Grant, 1,
        new(LaunchOutcome.Started) { Session = Session.ToString() }, "ask", registered, new(1, 2, 1), new(3, 10, 6));
    static MemoryStream PromptStream(string prompt, bool bom = false) =>
        new([.. bom ? Encoding.UTF8.GetPreamble() : [], .. Encoding.UTF8.GetBytes(prompt)]);
    internal static async Task<(int Exit, JsonElement Json, string Error)> Run(string[] args,
        Func<string, object?, Task<JsonElement>> call, string? token = "fixture", string input = "",
        Func<string, Stream>? openPromptFile = null, Func<Stream>? standardInput = null, TimeProvider? time = null, string root = "unused")
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetLaunchCommands.RunAsync(args, root, output, error, token, call, new StringReader(input),
            openPromptFile, standardInput, time: time);
        using var parsed = JsonDocument.Parse(output.ToString());
        return (exit, parsed.RootElement.Clone(), error.ToString());
    }

    [Theory]
    [InlineData("launched", 7)]
    [InlineData("queued", 7)]
    [InlineData("waiting-on-person", 8)]
    [InlineData("failed", 9)]
    [InlineData("refused", 5, "busy")]
    [InlineData("refused", 5, "refused")]
    public async Task Wait_returns_the_recorded_outcome_from_one_watch_without_resubmitting(string state, int exit, string? code = null)
    {
        var operations = new List<string>();
        var before = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var result = await Run([.. Flags, "--wait", "2"], (op, data) =>
        {
            operations.Add(op);
            if (op == LaunchWatch.Op)
            {
                var (request, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                Assert.Equal(Request.ToString("D"), request);
                Assert.InRange(deadline, before.AddSeconds(2), DateTimeOffset.UtcNow.AddSeconds(2));
                return Task.FromResult(JsonSerializer.SerializeToElement(new AgentLaunchStatus(request, state,
                    state is "launched" or "waiting-on-person" ? Session.ToString("D") : null,
                    state == "failed" ? "process-exited" : code, before, before, null), ProtocolJson.Options));
            }
            var pending = Receipt(false) with { Result = new(LaunchOutcome.Unconfirmed), Permissions = null, Usage = null };
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)pending : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch, LaunchWatch.Op }, operations);
        Assert.Equal(state is "launched" or "queued" ? "pending" : state,
            result.Json.GetProperty("outcome").GetString());
        Assert.Equal(state is "launched" or "queued", result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.GetProperty("registered").GetBoolean());
        Assert.Equal(state, result.Json.GetProperty("state").GetString());
        if (state is "launched" or "waiting-on-person")
        { Assert.Equal(Session.ToString("D"), result.Json.GetProperty("sessionId").GetString()); }
        if (code is not null) { Assert.Equal(code, result.Json.GetProperty("reason").GetString()); }
    }

    [Theory]
    [InlineData("ask", false, 0)]
    [InlineData("ask", true, 0)]
    [InlineData(null, true, 7)]
    [InlineData("invalid", true, 7)]
    [InlineData("allowAll", true, 7)]
    [InlineData("ask", true, 0, null, true)]
    [InlineData(null, true, 5, "recorded", true)]
    [InlineData(null, true, 7, "scope", true)]
    public async Task Phase1_wait_checks_permissions_and_preserves_placement_and_recorded_refusals(
        string? permissions, bool wait, int expected, string? refusal = null, bool auto = false)
    {
        var target = auto ? new string('a', 32) : null;
        string[] flags = [.. Flags, "--permissions", "ask", .. wait ? new[] { "--wait" } : [], .. auto ? new[] { "--target", "auto" } : []];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var operations = new List<string>();
        var result = await Run(flags, (op, data) =>
        {
            operations.Add(op);
            if (op == FleetLaunchCommands.WatchOp) { Assert.Equal(target, Assert.IsType<FleetLaunchInput>(data).Target); }
            var pending = op == LaunchProtocol.Launch && wait;
            var receipt = new FleetLaunchReceipt(Request, Guid.Empty, 0,
                new(pending ? LaunchOutcome.Unconfirmed : refusal is null ? LaunchOutcome.Started : LaunchOutcome.Refused) { Session = pending || refusal is not null ? null : Session.ToString("D") },
                pending ? null : permissions, !pending && refusal is null, null, null, pending || refusal == "recorded" ? null : refusal)
                { Target = target, PlacementReason = auto && op == LaunchProtocol.Launch ? "Recommendation only." : null };
            return Task.FromResult(JsonSerializer.SerializeToElement(op is LaunchProtocol.Launch or FleetLaunchCommands.WatchOp ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal((expected, expected == 0 ? "started" : refusal == "recorded" ? "refused" : "pending", expected == 0, expected == 7),
            (result.Exit, result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("registered").GetBoolean(), result.Json.GetProperty("uncertain").GetBoolean()));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch }.Concat(wait ? [FleetLaunchCommands.WatchOp] : []), operations);
        if (auto) { Assert.Equal((target, "Recommendation only."), (result.Json.GetProperty("target").GetString(), result.Json.GetProperty("placementReason").GetString())); }
    }

    // Chief (Dec 15): without --wait an ungranted launch the host answered unconfirmed is followed by its request id for FollowWait; a late
    // registration reports started, and one still unknown stays unconfirmed (never pending, never launched again).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_wait_an_unconfirmed_ungranted_launch_is_followed_and_a_late_start_is_started(bool late)
    {
        string[] flags = [.. Flags, "--permissions", "ask"];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var operations = new List<string>();
        DateTimeOffset? until = null;
        var result = await Run(flags, (op, data) =>
        {
            operations.Add(op);
            if (op == FleetLaunchCommands.WatchOp) { until = Assert.IsType<FleetLaunchInput>(data).WatchUntil; }
            var started = op == FleetLaunchCommands.WatchOp && late;
            var receipt = new FleetLaunchReceipt(Request, Guid.Empty, 0,
                new(started ? LaunchOutcome.Started : LaunchOutcome.Unconfirmed) { Session = started ? Session.ToString("D") : null },
                started ? "ask" : null, started, null, null, null);
            return Task.FromResult(JsonSerializer.SerializeToElement(op is LaunchProtocol.Launch or FleetLaunchCommands.WatchOp ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch, FleetLaunchCommands.WatchOp }, operations);
        Assert.InRange(until!.Value - DateTimeOffset.UtcNow, FleetLaunchCommands.FollowWait - TimeSpan.FromSeconds(30), FleetLaunchCommands.FollowWait);
        Assert.Equal(late ? (0, "started", true) : (7, "unconfirmed", false),
            (result.Exit, result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("registered").GetBoolean()));
    }

    // #7799: a launch its target still calls starting is followed again by its id until it settles, up to StartingFollow; one still
    // starting then says so, so the caller follows the same id instead of launching under a new one.
    [Theory]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public async Task Without_wait_a_launch_still_starting_is_followed_until_it_settles_or_the_follow_ends(int startingRounds)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        string[] flags = [.. Flags, "--permissions", "ask"];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var watches = 0;
        var result = await Run(flags, (op, data) =>
        {
            if (op == FleetLaunchCommands.WatchOp) { watches++; time.Advance(FleetLaunchCommands.FollowWait); }
            var started = op == FleetLaunchCommands.WatchOp && watches > startingRounds;
            var receipt = new FleetLaunchReceipt(Request, Guid.Empty, 0,
                new(started ? LaunchOutcome.Started : LaunchOutcome.Unconfirmed) { Session = started ? Session.ToString("D") : null },
                started ? "ask" : null, started, null, null, op == FleetLaunchCommands.WatchOp && !started ? "starting" : null);
            return Task.FromResult(JsonSerializer.SerializeToElement(op is LaunchProtocol.Launch or FleetLaunchCommands.WatchOp ? (object)receipt : new { }, ProtocolJson.Options));
        }, time: time);
        var settles = startingRounds == 2;
        var rounds = (int)Math.Ceiling(FleetLaunchCommands.StartingFollow / FleetLaunchCommands.FollowWait);
        Assert.Equal(settles ? (3, 0, "started", null) : (rounds, 7, "unconfirmed", "starting"),
            (watches, result.Exit, result.Json.GetProperty("outcome").GetString(), result.Json.TryGetProperty("reason", out var reason) ? reason.GetString() : null));
        Assert.Equal(!settles, result.Error.Contains("still starting", StringComparison.Ordinal));
    }

    // #7799: a target answering each watch at once (its clock ahead of this one) is not re-watched until the round's deadline passes.
    [Fact]
    public async Task A_starting_watch_answered_before_its_deadline_waits_it_out()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        string[] flags = [.. Flags, "--permissions", "ask"];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var watches = 0;
        var running = Task.Run(() => Run(flags, (op, data) =>
        {
            if (op == FleetLaunchCommands.WatchOp) { Interlocked.Increment(ref watches); }
            var receipt = new FleetLaunchReceipt(Request, Guid.Empty, 0, new(LaunchOutcome.Unconfirmed), null, false, null, null,
                op == FleetLaunchCommands.WatchOp ? "starting" : null);
            return Task.FromResult(JsonSerializer.SerializeToElement(op is LaunchProtocol.Launch or FleetLaunchCommands.WatchOp ? (object)receipt : new { }, ProtocolJson.Options));
        }, time: time));
        while (!running.IsCompleted) { await Task.Delay(20); time.Advance(FleetLaunchCommands.FollowWait); }
        var rounds = (int)Math.Ceiling(FleetLaunchCommands.StartingFollow / FleetLaunchCommands.FollowWait);
        Assert.InRange(Volatile.Read(ref watches), 1, rounds + 1);
        Assert.Equal((7, "starting"), ((await running).Exit, (await running).Json.GetProperty("reason").GetString()));
    }

    // The follow's pipe call outlasts its own deadline (now + FollowWait) by the reply budget, so a reply at the deadline is read.
    [Fact]
    public async Task Without_wait_the_follow_watch_pipe_call_is_held_past_its_deadline()
    {
        var time = new FakeTimeProvider();
        await using var channel = new SlowLaunchChannel(time);
        string[] flags = [.. Flags, "--permissions", "ask"];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var running = FleetLaunchCommands.RunAsync(flags, "unused", output, error, "fixture", null, new StringReader(""),
            connect: _ => Task.FromResult<IClientChannel>(channel));
        channel.Response.SetResult(JsonSerializer.SerializeToElement(new { ok = true, result = new FleetLaunchReceipt(Request, Guid.Empty, 0,
            new(LaunchOutcome.Unconfirmed), null, false, null, null, null) }, ProtocolJson.Options));
        Assert.Equal(7, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(FleetLaunchCommands.FollowWait + AgentBridge.Host.Lite.FleetRemoteLaunchSender.RequestWait, channel.Timeouts[FleetLaunchCommands.WatchOp]);
    }

    // Owner (Dec 15): --resume reopens a stored session in its own folder: no --workspace, and --name is optional (never a fleet name).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_sends_the_session_with_no_workspace_and_refuses_one_given(bool withWorkspace)
    {
        var resumed = Guid.NewGuid().ToString("D");
        string[] flags = ["fleet", "launch", "--request", Request.ToString(), "--agent", "claude", "--permissions", "ask", "--resume", resumed,
            .. withWorkspace ? new[] { "--workspace", "repo" } : []];
        FleetLaunchInput? sent = null;
        var result = await Run(flags, (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = Assert.IsType<FleetLaunchInput>(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)(Receipt(true) with { Grant = Guid.Empty, Generation = 0, Caps = null, Usage = null }) : new { }, ProtocolJson.Options));
        });
        if (withWorkspace)
        {
            Assert.Equal((2, (FleetLaunchInput?)null), (result.Exit, sent));
            // #8247 review: a resume-rule refusal names resume, as the equivalent JSON input does.
            Assert.Equal("resume", result.Json.GetProperty("field").GetString());
            Assert.Contains("fleet launch: bad field resume", result.Error);
            return;
        }
        Assert.Equal((resumed, "", "resume " + resumed), (sent!.Resume, sent.Workspace, sent.Name));
    }

    // shared-launch-brief.md: a resume is not a new assignment, so --resume refuses a launch brief before any host call.
    [Theory]
    [InlineData("--brief-role", "builder", "--provider", "github")]
    [InlineData("--provider", "github", "--prompt", "Fix #42.")]
    public async Task Resume_refuses_a_launch_brief(params string[] extra)
    {
        string[] flags = ["fleet", "launch", "--request", Request.ToString(), "--agent", "copilot", "--resume", Guid.NewGuid().ToString("D"), .. extra];
        var result = await Run(flags, (_, _) => throw new Exception("must not connect"));
        Assert.Equal((2, "bad-argument"), (result.Exit, result.Json.GetProperty("reason").GetString()));
        Assert.Contains("not a new assignment", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, 7)]
    [InlineData(false, 7)]
    public async Task A_slow_submission_uses_the_wait_deadline_only_when_requested(bool wait, int exit)
    {
        var time = new FakeTimeProvider();
        await using var channel = new SlowLaunchChannel(time);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var running = FleetLaunchCommands.RunAsync(wait ? [.. Flags, "--wait"] : Flags, "unused", output, error,
            "fixture", null, new StringReader(""), connect: _ => Task.FromResult<IClientChannel>(channel));
        time.Advance(TimeSpan.FromSeconds(20));
        channel.Response.SetResult(JsonSerializer.SerializeToElement(new { ok = true, result = Receipt(false) }, ProtocolJson.Options));
        Assert.Equal(exit, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(wait ? 1 : 0, channel.Watches);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(wait ? "pending" : "unconfirmed", json.RootElement.GetProperty("outcome").GetString());
    }

    // #6839: without --wait a remote launch is held past the sender's warm-up retries, not the 15-second pipe default.
    [Fact]
    public async Task A_remote_submission_without_wait_outlasts_the_senders_warm_up_retries()
    {
        var time = new FakeTimeProvider();
        await using var channel = new SlowLaunchChannel(time);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var running = FleetLaunchCommands.RunAsync([.. Flags, "--target", new string('b', 32)], "unused", output, error,
            "fixture", null, new StringReader(""), connect: _ => Task.FromResult<IClientChannel>(channel));
        time.Advance(AgentBridge.Host.Lite.FleetRemoteLaunchSender.WarmUpRetryBudget + TimeSpan.FromSeconds(60));
        channel.Response.SetResult(JsonSerializer.SerializeToElement(new { ok = true, result = Receipt(true) }, ProtocolJson.Options));
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("started", json.RootElement.GetProperty("outcome").GetString());
    }

    // Launch P0 (Chief m62): a local, auto or self-named launch waits for the host's real answer, not the 15-second pipe default, so a
    // start or refusal that takes longer (scan, ready and registration waits) is reported as what it was. A host that never answers is
    // still bounded.
    [Theory]
    [InlineData(null, true)]
    [InlineData("auto", true)]
    [InlineData("self", true)]
    [InlineData("node", true)]
    [InlineData(null, false)]
    public async Task A_launch_on_this_host_waits_for_the_hosts_answer_within_the_caller_bound(string? target, bool answers)
    {
        var self = new string('c', 32);
        var time = new FakeTimeProvider();
        await using var channel = new SlowLaunchChannel(time, self);
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = target switch { null => Flags, "auto" => [.. Flags, "--target", "auto"],
            "self" => [.. Flags, "--target", self], _ => [.. Flags, "--target", "agent_bridge_" + self[..16]] };
        var running = FleetLaunchCommands.RunAsync(args, "unused", output, error,
            "fixture", null, new StringReader(""), connect: _ => Task.FromResult<IClientChannel>(channel));
        time.Advance(TimeSpan.FromSeconds(90));
        Assert.False(running.IsCompleted);
        if (answers)
        {
            var receipt = target == "auto" ? Receipt(true) with { Target = self, PlacementReason = "Recommendation only." } : Receipt(true);
            channel.Response.SetResult(JsonSerializer.SerializeToElement(new { ok = true, result = receipt }, ProtocolJson.Options));
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(5)));
            using var json = JsonDocument.Parse(output.ToString());
            Assert.Equal("started", json.RootElement.GetProperty("outcome").GetString());
        }
        else
        {
            time.Advance(AgentBridge.Host.Lite.FleetRemoteLaunchSender.CallerWait);
            Assert.Equal(7, await running.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    // Eng m47 step 2: a launch whose answer is lost is resolved once by its request id, to what the host recorded; it is never launched
    // again, and a host that keeps no such request (or cannot be asked) leaves it uncertain.
    [Theory]
    [InlineData("started", 0, "started", null)]
    [InlineData("recorded", 5, "refused", "policy")]
    [InlineData("scope", 7, "unconfirmed", "unconfirmed")]
    [InlineData("lost", 7, "unconfirmed", "unavailable")]
    public async Task A_lost_launch_answer_is_resolved_by_request_id_without_relaunching(string recorded, int exit, string outcome, string? reason)
    {
        string[] flags = [.. Flags];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var operations = new List<string>();
        var result = await Run(flags, (op, data) =>
        {
            operations.Add(op);
            if (op == LaunchProtocol.Launch) { return Task.FromException<JsonElement>(new IOException("the peer closed the pipe")); }
            if (op == FleetLaunchCommands.WatchOp)
            {
                Assert.NotNull(Assert.IsType<FleetLaunchInput>(data).WatchUntil);
                if (recorded == "lost") { return Task.FromException<JsonElement>(new IOException("the pipe is closed")); }
                var started = recorded == "started";
                return Task.FromResult(JsonSerializer.SerializeToElement(new FleetLaunchReceipt(Request, Guid.Empty, 0,
                    new(started ? LaunchOutcome.Started : LaunchOutcome.Refused) { Session = started ? Session.ToString("D") : null },
                    started ? "ask" : null, started, null, null, recorded == "scope" ? "scope" : null), ProtocolJson.Options));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal((exit, outcome, exit == 7), (result.Exit, result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("uncertain").GetBoolean()));
        Assert.Equal(reason, result.Json.TryGetProperty("reason", out var said) ? said.GetString() : null);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch, FleetLaunchCommands.WatchOp }, operations);
    }

    [Fact]
    public async Task A_resolve_after_the_full_caller_wait_gets_its_own_reply_budget()
    {
        string[] flags = [.. Flags];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var time = new FakeTimeProvider();
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorded = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Run(flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { return answer.Task; }
            if (op == FleetLaunchCommands.WatchOp) { watched.TrySetResult(); return recorded.Task; }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }, time: time);
        time.Advance(AgentBridge.Host.Lite.FleetRemoteLaunchSender.CallerWait);
        answer.SetException(new TimeoutException());
        await watched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(running.IsCompleted);
        recorded.SetResult(JsonSerializer.SerializeToElement(new FleetLaunchReceipt(Request, Guid.Empty, 0,
            new(LaunchOutcome.Started) { Session = Session.ToString("D") }, "ask", true, null, null), ProtocolJson.Options));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((0, "started"), (result.Exit, result.Json.GetProperty("outcome").GetString()));
    }

    // The machine an auto launch chose came only in the lost answer: watching "auto" could not find it, so it stays uncertain.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_auto_launch_answer_stays_uncertain_without_a_watch(bool wait)
    {
        string[] flags = [.. Flags, "--target", "auto", .. wait ? new[] { "--wait" } : []];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var operations = new List<string>();
        var result = await Run(flags, (op, _) =>
        {
            operations.Add(op);
            return op == LaunchProtocol.Launch ? Task.FromException<JsonElement>(new IOException("the peer closed the pipe"))
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal((7, wait ? "pending" : "unconfirmed", "unavailable"),
            (result.Exit, result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("reason").GetString()));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch }, operations);
    }

    [Fact]
    public async Task A_launch_whose_pipe_breaks_reconnects_and_reads_its_outcome_once()
    {
        string[] flags = [.. Flags];
        flags[Array.IndexOf(flags, "--grant") + 1] = Guid.Empty.ToString();
        var channels = new List<LostReplyChannel>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetLaunchCommands.RunAsync(flags, "unused", output, error, "fixture", null, new StringReader(""),
            connect: _ => { var made = new LostReplyChannel(loses: channels.Count == 0); channels.Add(made); return Task.FromResult<IClientChannel>(made); });
        Assert.Equal(0, exit);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("started", json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, channels.Count);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch }, channels[0].Calls);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, FleetLaunchCommands.WatchOp }, channels[1].Calls);
        Assert.True(channels.All(c => c.Disposed));
        Assert.Contains("resolving by request id", error.ToString());
    }

    // #9072: fleet launch --help (or -h) prints the usage, exits 0 and sends nothing.
    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Help_prints_the_usage_and_sends_nothing(string flag)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await FleetLaunchCommands.RunAsync(["fleet", "launch", flag], "unused", output, error, "fixture",
            (_, _) => throw new InvalidOperationException("sent"), new StringReader("")));
        Assert.StartsWith("usage: fleet launch ", output.ToString());
        Assert.Contains("--request", output.ToString());
        // #9080 review: the exclusive modes are alternatives, not one combined synopsis.
        Assert.Contains("(--name <name> --workspace <name|path> | --resume <session id> [--name <name>])", output.ToString());
        Assert.Contains("or: fleet launch --json <file|-> [--profile <name>] [--wait [seconds]]", output.ToString());
        Assert.DoesNotContain("[--resume", output.ToString());
        Assert.Empty(error.ToString());
    }

    sealed class LostReplyChannel(bool loses) : IClientChannel
    {
        public readonly List<string> Calls = [];
        public bool Disposed { get; private set; }
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "host";
        public bool IsOpen { get; private set; } = true;
        public Task Closed => throw new NotSupportedException();
        public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<ChannelEvent> Events => throw new NotSupportedException();
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            Calls.Add(op);
            if (op == LaunchProtocol.Launch && loses) { IsOpen = false; return Task.FromException<JsonElement>(new IOException("the peer closed the pipe")); }
            object result = op == Ops.Hello ? new HelloResult(1, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), [])
                : op == FleetLaunchCommands.WatchOp ? new FleetLaunchReceipt(Request, Guid.Empty, 0,
                    new(LaunchOutcome.Started) { Session = Session.ToString("D") }, "ask", true, null, null) : new { };
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options));
        }
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => throw new NotSupportedException();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    sealed class SlowLaunchChannel(FakeTimeProvider time, string id = "fixture") : IClientChannel
    {
        public readonly TaskCompletionSource<JsonElement> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Watches { get; private set; }
        public readonly Dictionary<string, TimeSpan?> Timeouts = [];
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => throw new NotSupportedException();
        public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<ChannelEvent> Events => throw new NotSupportedException();
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            Timeouts[op] = timeout;
            if (op == LaunchProtocol.Launch) { return Response.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15), time, ct); }
            if (op == LaunchWatch.Op) { Watches++; }
            object result = op == Ops.Hello ? new HelloResult(1, new MachineInfo(id, "Fixture", "windows", "0.1.0"), [])
                : op == LaunchWatch.Op ? new AgentLaunchStatus(Request.ToString("D"), "launched", Session.ToString("D"), null,
                    time.GetUtcNow(), time.GetUtcNow(), null) : new { };
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options));
        }
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => throw new NotSupportedException();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Watch_reply_after_the_host_deadline_keeps_the_recorded_state_within_the_reply_margin()
    {
        var time = new FakeTimeProvider();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Run([.. Flags, "--wait", "1"], (op, data) =>
        {
            if (op == LaunchWatch.Op)
            {
                var (_, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                Assert.Equal(time.GetUtcNow().AddSeconds(1), deadline);
                return reply.Task;
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options));
        }, time: time);
        time.Advance(TimeSpan.FromSeconds(1.1));
        Assert.False(running.IsCompleted);
        reply.SetResult(JsonSerializer.SerializeToElement(new AgentLaunchStatus(Request.ToString("D"), "following",
            null, null, time.GetUtcNow(), time.GetUtcNow(), null), ProtocolJson.Options));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(7, result.Exit);
        Assert.Equal("following", result.Json.GetProperty("state").GetString());
        Assert.DoesNotContain("error=", result.Error);
    }

    [Fact]
    public async Task Wait_has_a_ten_minute_default_and_works_with_json_input()
    {
        var before = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var result = await Run(["fleet", "launch", "--wait", "--json", "-"], (op, data) =>
        {
            if (op == LaunchWatch.Op)
            {
                var (request, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                Assert.InRange(deadline, before.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(10));
                return Task.FromResult(JsonSerializer.SerializeToElement(new AgentLaunchStatus(request, "queued",
                    null, null, before, before, null), ProtocolJson.Options));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options));
        }, input: JsonSerializer.Serialize(Input, ProtocolJson.Options));
        Assert.Equal(7, result.Exit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wait_is_bounded_even_when_submission_or_status_never_answers(bool submission)
    {
        var time = new CountingTime();
        var start = time.GetUtcNow();
        var watches = 0;
        var launches = 0;
        var never = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timersAtWatch = int.MaxValue;
        var running = Run([.. Flags, "--wait", "1"], (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; if (submission) { return never.Task; } }
            if (op == LaunchWatch.Op) { timersAtWatch = Volatile.Read(ref time.Timers); Interlocked.Increment(ref watches); return never.Task; }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options));
        }, time: time);
        time.Advance(TimeSpan.FromSeconds(1) + (submission ? TimeSpan.Zero : LaunchWatch.ReplyMargin));
        // A submission with no answer by the deadline is resolved by one watch of its request id, held to the reply margin. Both deadlines
        // are absolute, so the clock is moved once, to the margin's end, once the watch is asked and its wait has its timer: never ahead of
        // the code (#7424, a main flake: a free-running clock overshot the bound under load). The wall clock only bounds that wait.
        if (submission)
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref watches) == 1 && Volatile.Read(ref time.Timers) > Volatile.Read(ref timersAtWatch)
                || running.IsCompleted, TimeSpan.FromSeconds(10)));
            time.Advance(LaunchWatch.ReplyMargin);
        }
        try
        {
            var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(7, result.Exit);
            Assert.Equal("pending", result.Json.GetProperty("outcome").GetString());
            Assert.True(result.Json.GetProperty("uncertain").GetBoolean());
            Assert.Equal(1, launches);
            Assert.Equal(1, watches);
            Assert.True(time.GetUtcNow() - start <= TimeSpan.FromSeconds(1) + LaunchWatch.ReplyMargin + TimeSpan.FromSeconds(1));
        }
        finally { never.TrySetResult(JsonSerializer.SerializeToElement(new { })); }
    }

    // A fake clock that counts the timers made on it, so a test moves it only once the code is waiting.
    sealed class CountingTime : FakeTimeProvider
    {
        public int Timers;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Timers);
            return timer;
        }
    }

    [Theory]
    [InlineData("policy", 5)]
    [InlineData("bad-argument", 2)]
    [InlineData("unavailable", 6)]
    public async Task Wait_preserves_admission_refusals_without_watching(string reason, int exit)
    {
        var result = await Run([.. Flags, "--wait"], (op, _) =>
        {
            Assert.NotEqual(LaunchWatch.Op, op);
            var refused = new FleetLaunchReceipt(Request, Grant, 0, new(LaunchOutcome.Refused),
                null, false, null, null, reason);
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)refused : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("wrong-request")]
    [InlineData("missing-state")]
    [InlineData("invalid-session")]
    [InlineData("unknown-state")]
    [InlineData("queuedAt")]
    [InlineData("changedAt")]
    [InlineData("keptUntil")]
    [InlineData("queuedAt", "2026-01-01")]
    [InlineData("changedAt", "2026-01-01")]
    [InlineData("keptUntil", "2026-01-01")]
    [InlineData("queuedAt", "2026-01-01T00:00:00")]
    [InlineData("changedAt", "2026-01-01T00:00:00")]
    [InlineData("keptUntil", "2026-01-01T00:00:00")]
    public async Task Wait_keeps_invalid_watch_responses_pending_and_does_not_leak_peer_errors(string damage, string? timestamp = null)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var result = await Run([.. Flags, "--wait"], (op, _) =>
        {
            if (op != LaunchWatch.Op)
            { return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options)); }
            var status = JsonSerializer.SerializeToNode(new AgentLaunchStatus(Request.ToString("D"), "launched",
                Session.ToString("D"), null, now, now, null), ProtocolJson.Options)!.AsObject();
            if (damage == "wrong-request") { status["request"] = Guid.NewGuid().ToString("D"); }
            else if (damage == "missing-state") { status.Remove("state"); }
            else if (damage == "invalid-session") { status["session"] = "fixture-secret-do-not-print"; }
            else if (damage is "queuedAt" or "changedAt" or "keptUntil") { status[damage] = timestamp ?? "fixture-secret-do-not-print"; }
            else { status["state"] = "fixture-secret-do-not-print"; }
            return Task.FromResult(JsonSerializer.SerializeToElement(status));
        });
        Assert.Equal(7, result.Exit);
        Assert.Equal("pending", result.Json.GetProperty("outcome").GetString());
        Assert.False(result.Json.GetProperty("registered").GetBoolean());
        Assert.Contains("error=JsonException", result.Error);
        if (timestamp is not null) { Assert.DoesNotContain(timestamp, result.Error); }
        Assert.DoesNotContain("fixture-secret-do-not-print", result.Error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("--wait")]
    public async Task Wait_rejects_invalid_durations_and_duplicate_switches_before_connecting(string value)
    {
        var result = await Run([.. Flags, "--wait", value], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 0)]
    public async Task Wait_returns_an_already_terminal_admission_without_an_extra_watch(bool started, int exit)
    {
        var result = await Run([.. Flags, "--wait"], (op, _) =>
        {
            Assert.NotEqual(LaunchWatch.Op, op);
            var receipt = started ? Receipt(true) : Receipt(false) with
            { Result = new(LaunchOutcome.Failed), Reason = "policy" };
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Prompt_file_or_stdin_sends_the_whole_text_at_the_utf8_limit(bool file, bool multibyte, bool bom)
    {
        var prompt = multibyte ? new string('\u00e9', 8192) : new string('a', 16384);
        Assert.Equal(16384, Encoding.UTF8.GetByteCount(prompt));
        var opened = 0;
        var launches = 0;
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(Input with { Prompt = prompt }, Assert.IsType<FleetLaunchInput>(data));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: "must not use console decoding", openPromptFile: path =>
        {
            opened++;
            Assert.Equal("fixture.txt", path);
            return PromptStream(prompt, bom);
        }, standardInput: () => PromptStream(prompt, bom));
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
        Assert.Equal(file ? 1 : 0, opened);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Prompt_input_one_utf8_byte_over_the_limit_refuses_before_any_host_call(bool file, bool multibyte, bool bom)
    {
        var prompt = (multibyte ? new string('\u00e9', 8192) : new string('a', 16384)) + "b";
        Assert.Equal(16385, Encoding.UTF8.GetByteCount(prompt));
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"],
            (_, _) => throw new Exception("must not connect"), input: "must not use console decoding",
            openPromptFile: _ => PromptStream(prompt, bom),
            standardInput: () => PromptStream(prompt, bom));
        Assert.Equal(2, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.Contains("stage=arguments reason=bad-argument", result.Error);
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
    }

    [Theory]
    [InlineData("--prompt", "inline")]
    [InlineData("--json", "-")]
    [InlineData("--prompt-file", "-")]
    public async Task Conflicting_prompt_sources_refuse_before_reading_or_connecting(string flag, string value)
    {
        string[] args = [.. flag == "--json" ? ["fleet", "launch"] : Flags, "--prompt-file", "fixture.txt", flag, value];
        var result = await Run(args,
            (_, _) => throw new Exception("must not connect"),
            openPromptFile: _ => throw new Exception("must not open"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    // Chief S52, Dec 12: every call without --grant or --workspace said only "error=JsonException". Phase 1 is grantless, so no --grant is
    // the all-zero grant; any other missing required flag is named, before a host call.
    [Theory]
    [InlineData("--grant", 0, null)]
    [InlineData("--workspace", 2, "missing --workspace")]
    [InlineData("--name", 2, "missing --name")]
    [InlineData("--request", 2, "missing --request")]
    [InlineData("--agent", 2, "missing --agent")]
    public async Task A_missing_required_flag_is_named_and_a_missing_grant_is_the_grantless_launch(string left, int exit, string? said)
    {
        var args = new List<string>(Flags);
        args.RemoveRange(args.IndexOf(left), 2);
        JsonElement? sent = null;
        var result = await Run([.. args], (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options); }
            return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)(Receipt(true) with { Grant = Guid.Empty }) : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
        if (said is null) { Assert.Equal(Guid.Empty, sent!.Value.GetProperty("grant").GetGuid()); }
        else { Assert.Null(sent); Assert.Contains($"fleet launch: {said}", result.Error); }
    }
    // #6862 N8c: --role takes the class's launch settings from fleet.roles; any refusal is before a host call.
    [Theory]
    [InlineData(new string[0], 0, "claude-opus-5.5/medium/long_context/builder")]
    [InlineData(new[] { "--model", "claude-opus-5.5", "--display-role", "builder" }, 0, "claude-opus-5.5/medium/long_context/builder")]
    [InlineData(new[] { "--effort", "high" }, 2, "role builder launches with effort medium, not high")]
    [InlineData(new[] { "--role", "tester" }, 2, "role tester is not in the role catalog (fleet.roles)")]
    [InlineData(new[] { "--role", "broken" }, 2, "role catalog unavailable: fleet.roles")]
    [InlineData(new[] { "--json", "-" }, 2, "stage=arguments reason=bad-argument")]
    public async Task Role_takes_the_catalogs_launch_settings_or_refuses_before_any_host_call(string[] extra, int exit, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-launch-role-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "default"));
        try
        {
            File.WriteAllText(Path.Combine(root, "default", HostSettings.FileName), extra.Contains("broken")
                ? """{ "fleet": { "roles": { "broken": {} } } }"""
                : """{ "fleet": { "roles": { "builder": { "kind": "builder", "models": [ { "model": "claude-opus-5.5", "effort": "medium", "context": "long_context" } ] } } } }""");
            JsonElement? sent = null;
            string[] args = extra.Contains("--json") ? ["fleet", "launch", "--role", "builder", .. extra]
                : [.. Flags, .. extra.Contains("--role") ? extra : ["--role", "builder", .. extra]];
            var result = await Run(args, (op, data) =>
            {
                if (op == LaunchProtocol.Launch) { sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options); }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
            }, root: root);
            Assert.Equal(exit, result.Exit);
            if (exit == 0)
            {
                Assert.Equal(expected, string.Join('/', new[] { "model", "effort", "context", "displayRole" }.Select(f => sent!.Value.GetProperty(f).GetString())));
                Assert.False(sent!.Value.TryGetProperty("role", out _));
            }
            else { Assert.Equal((null, "bad-argument"), (sent, result.Json.GetProperty("reason").GetString())); Assert.Contains(expected, result.Error); }
        }
        finally { Directory.Delete(root, true); }
    }

    // Owner S54: a lead class takes its seat on this host only; a --target host may predate seatRole, so none is sent there.
    [Theory]
    [InlineData(false, "chief")]
    [InlineData(true, null)]
    public async Task A_lead_role_takes_its_seat_on_this_host_only(bool targeted, string? seat)
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-launch-seat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "default"));
        try
        {
            File.WriteAllText(Path.Combine(root, "default", HostSettings.FileName),
                """{ "fleet": { "roles": { "chief": { "kind": "lead", "models": [ { "model": "m" } ] } } } }""");
            JsonElement? sent = null;
            string[] target = targeted ? ["--target", new string('a', 32)] : [];
            var result = await Run([.. Flags, "--role", "chief", .. target], (op, data) =>
            {
                if (op == LaunchProtocol.Launch) { sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options); }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
            }, root: root);
            Assert.Equal(0, result.Exit);
            Assert.Equal(seat, sent!.Value.TryGetProperty("seatRole", out var s) ? s.GetString() : null);
        }
        finally { Directory.Delete(root, true); }
    }

    // #6071 (N9): --role puts the class's brief ahead of the prompt the caller gives (inline or from a file); the two over the prompt
    // limit together refuse before any host call.
    [Theory]
    [InlineData("--prompt", "Fix #42.", 0, "Work your lane.\n\nFix #42.")]
    [InlineData("--prompt-file", "Fix #42.", 0, "Work your lane.\n\nFix #42.")]
    [InlineData(null, null, 0, "Work your lane.")]
    [InlineData("empty-brief", null, 0, null)]
    [InlineData("--prompt-file", "long", 2, "role brief and prompt together are over 16384 bytes")]
    public async Task Role_puts_the_class_brief_ahead_of_the_prompt(string? flag, string? prompt, int exit, string? expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-launch-brief-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "default"));
        try
        {
            File.WriteAllText(Path.Combine(root, "default", HostSettings.FileName),
                flag == "empty-brief" ? """{ "fleet": { "roles": { "builder": { "kind": "builder", "models": [ { "model": "m" } ], "brief": "" } } } }"""
                : """{ "fleet": { "roles": { "builder": { "kind": "builder", "models": [ { "model": "m" } ], "brief": "Work your lane." } } } }""");
            var text = prompt == "long" ? new string('a', LaunchProtocol.MaxPrompt - 4) : prompt;
            JsonElement? sent = null;
            string[] given = flag is null or "empty-brief" ? [] : flag == "--prompt" ? [flag, text!] : [flag, "fixture.txt"];
            string[] args = [.. Flags, "--role", "builder", .. given];
            var result = await Run(args, (op, data) =>
            {
                if (op == LaunchProtocol.Launch) { sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options); }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
            }, root: root, openPromptFile: _ => PromptStream(text!, false));
            Assert.Equal(exit, result.Exit);
            if (exit == 0) { Assert.Equal(expected, sent!.Value.TryGetProperty("prompt", out var p) ? p.GetString() : null); }
            else { Assert.Null(sent); Assert.Contains(expected!, result.Error); }
        }
        finally { Directory.Delete(root, true); }
    }

    // shared-launch-brief.md T2: --brief-role and --provider compose the standing brief ahead of the task once, before the request is
    // bound, and send its digest with it. Anything the composer cannot do refuses visibly before any host call, with no fallback.
    [Theory]
    [InlineData(new[] { "--brief-role", "builder", "--provider", "github", "--prompt", "Fix #42." }, 0, null)]
    [InlineData(new[] { "--brief-role", "reviewer", "--provider", "ado", "--prompt-file", "fixture.txt" }, 0, null)]
    [InlineData(new[] { "--brief-role", "builder", "--prompt", "Fix #42." }, 2, "a launch brief needs --provider")]
    [InlineData(new[] { "--provider", "github", "--prompt", "Fix #42." }, 2, "--provider goes with --brief-role")]
    [InlineData(new[] { "--brief-role", "tester", "--provider", "github", "--prompt", "Fix #42." }, 2, "role 'tester' is not one of")]
    [InlineData(new[] { "--brief-role", "builder", "--provider", "gitlab", "--prompt", "Fix #42." }, 2, "provider 'gitlab' is not one of")]
    [InlineData(new[] { "--brief-role", "builder", "--provider", "github" }, 2, "the assignment is empty")]
    [InlineData(new[] { "--brief-role", "builder", "--provider", "github", "--prompt", "x\n\n" + LaunchBrief.AssignmentHeading + "\ny" }, 2, "already holds a composed launch brief")]
    [InlineData(new[] { "--brief-role", "builder", "--provider", "github", "--prompt-file", "long" }, 2, "over 16384 bytes")]
    public async Task Brief_role_composes_the_launch_brief_once_or_refuses_before_any_host_call(string[] extra, int exit, string? expected)
    {
        var task = extra.Contains("long") ? new string('a', LaunchProtocol.MaxPrompt - 100) : "Fix #42.";
        JsonElement? sent = null;
        string[] args = [.. Flags, .. extra.Select(a => a == "long" ? "fixture.txt" : a)];
        var result = await Run(args, (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options); }
            return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, openPromptFile: _ => PromptStream(task, false));
        Assert.Equal(exit, result.Exit);
        if (exit != 0) { Assert.Equal((null, "bad-argument"), (sent, result.Json.GetProperty("reason").GetString())); Assert.Contains(expected!, result.Error); return; }
        var (role, provider) = (extra[1], extra[3]);
        var composed = LaunchBrief.Compose(role, provider, task).Brief!;
        Assert.Equal(composed.Prompt, sent!.Value.GetProperty("prompt").GetString());
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(composed.Prompt, System.Text.RegularExpressions.Regex.Escape(LaunchBrief.AssignmentHeading)));
        var brief = sent.Value.GetProperty("brief");
        Assert.Equal((role, provider, composed.Digest),
            (brief.GetProperty("role").GetString(), brief.GetProperty("provider").GetString(), brief.GetProperty("digest").GetString()));
        Assert.Equal(composed.Digest, result.Json.GetProperty("brief").GetProperty("digest").GetString());
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("json")]
    [InlineData("empty-catalog")]
    public async Task Brief_role_refuses_beside_a_catalog_brief_or_a_json_request(string beside)
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-launch-brief-role-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "default"));
        try
        {
            File.WriteAllText(Path.Combine(root, "default", HostSettings.FileName),
                """{ "fleet": { "roles": { "builder": { "kind": "builder", "models": [ { "model": "m" } ], "brief": """ + (beside == "empty-catalog" ? "\"\"" : "\"Work your lane.\"") + """ } } } }""");
            string[] brief = ["--brief-role", "builder", "--provider", "github"];
            string[] args = beside == "json" ? ["fleet", "launch", "--json", "-", .. brief] : [.. Flags, "--role", "builder", .. brief, "--prompt", "Fix #42."];
            var result = await Run(args, (_, _) => throw new Exception("must not connect"), root: root);
            Assert.Equal((2, "bad-argument"), (result.Exit, result.Json.GetProperty("reason").GetString()));
        }
        finally { Directory.Delete(root, true); }
    }

    // Eng R3 ruling (T2): a catalog class may name its briefRole as data, so --role alone selects that brief; an explicit --brief-role
    // must match it, the provider is always stated, and a class with no briefRole and no flag launches with no brief, as before.
    [Theory]
    [InlineData("lane", new[] { "--provider", "github" }, 0, "builder")]
    [InlineData("lane", new[] { "--brief-role", "builder", "--provider", "ado" }, 0, "builder")]
    [InlineData("lane", new[] { "--brief-role", "reviewer", "--provider", "github" }, 2, "role lane launches with brief role builder, not reviewer")]
    [InlineData("lane", new string[0], 2, "a launch brief needs --provider")]
    [InlineData("plain", new string[0], 0, null)]
    [InlineData("plain", new[] { "--provider", "github" }, 2, "--provider goes with --brief-role")]
    [InlineData("plain", new[] { "--brief-role", "quality", "--provider", "github" }, 0, "quality")]
    public async Task A_catalog_brief_role_selects_the_one_brief_or_refuses(string role, string[] extra, int exit, string? expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-launch-class-brief-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "default"));
        try
        {
            File.WriteAllText(Path.Combine(root, "default", HostSettings.FileName), 
                """{ "fleet": { "roles": { "lane": { "kind": "builder", "models": [ { "model": "m" } ], "briefRole": "builder" }, "plain": { "kind": "builder", "models": [ { "model": "m" } ] } } } }""");
            JsonElement? sent = null;
            var result = await Run([.. Flags, "--role", role, .. extra, "--prompt", "Fix #42."], (op, data) =>
            {
                if (op == LaunchProtocol.Launch) { sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options); }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
            }, root: root);
            Assert.Equal(exit, result.Exit);
            if (exit != 0) { Assert.Equal((null, "bad-argument"), (sent, result.Json.GetProperty("reason").GetString())); Assert.Contains(expected!, result.Error); return; }
            if (expected is null)
            {
                Assert.Equal("Fix #42.", sent!.Value.GetProperty("prompt").GetString());
                Assert.False(sent.Value.TryGetProperty("brief", out _));
                return;
            }
            var provider = extra[Array.IndexOf(extra, "--provider") + 1];
            var composed = LaunchBrief.Compose(expected, provider, "Fix #42.").Brief!;
            Assert.Equal(composed.Prompt, sent!.Value.GetProperty("prompt").GetString());
            Assert.Equal((expected, composed.Digest), (sent.Value.GetProperty("brief").GetProperty("role").GetString(), sent.Value.GetProperty("brief").GetProperty("digest").GetString()));
        }
        finally { Directory.Delete(root, true); }
    }

    // A composed prompt arriving in a request (a remote host's, or --json) is received as bound: its digest must match, it is never
    // composed again, and the brief is part of what the request id binds.
    [Fact]
    public void A_request_brief_is_received_as_bound_never_recomposed()
    {
        var composed = LaunchBrief.Compose("builder", "github", "Fix #42.").Brief!;
        JsonElement Request(string? prompt, object? brief) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["version"] = 1, ["request"] = Guid.NewGuid(), ["grant"] = Guid.Empty, ["name"] = "n", ["workspace"] = "w", ["agent"] = "copilot",
            ["prompt"] = prompt, ["brief"] = brief,
        }.Where(p => p.Value is not null).ToDictionary(), ProtocolJson.Options);
        var good = new { role = "builder", provider = "github", digest = composed.Digest };
        var input = FleetGrantLaunch.Parse(Request(composed.Prompt, good));
        Assert.Equal((composed.Prompt, new LaunchBriefDigest("builder", "github", composed.Digest)), (input.Prompt, input.Brief));
        Assert.NotEqual(FleetGrantLaunch.Bind(input), FleetGrantLaunch.Bind(input with { Brief = null }));
        Assert.Null(FleetGrantLaunch.Parse(Request("Fix #42.", null)).Brief);
        var at = composed.Prompt.IndexOf(LaunchBrief.AssignmentHeading, StringComparison.Ordinal);
        var other = composed.Prompt[..^"Fix #42.".Length] + "Fix #43.";
        Assert.Equal(other, FleetGrantLaunch.Parse(Request(other, good)).Prompt);
        foreach (var (prompt, brief) in new (string?, object)[]
        {
            ("x" + composed.Prompt, good),
            (composed.Prompt[..(at - 2)], good),
            ("Fix #42.", good),
            (null, good),
            (composed.Prompt, new { role = "tester", provider = "github", digest = composed.Digest }),
            (composed.Prompt, new { role = "builder", provider = "gitlab", digest = composed.Digest }),
            (composed.Prompt, new { role = "builder", provider = "github", digest = "sha256:00" }),
            // Valid role and provider, but not the ones the standing text was composed for.
            (composed.Prompt, new { role = "reviewer", provider = "github", digest = composed.Digest }),
            (composed.Prompt, new { role = "builder", provider = "ado", digest = composed.Digest }),
        })
        {
            Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(Request(prompt, brief)));
        }
        // A resume is not a new assignment: a request resuming a session carries no brief.
        JsonElement Resume(object? brief) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["version"] = 1, ["request"] = Guid.NewGuid(), ["grant"] = Guid.Empty, ["name"] = "n", ["workspace"] = "", ["agent"] = "copilot",
            ["resume"] = "abc", ["prompt"] = composed.Prompt, ["brief"] = brief,
        }.Where(p => p.Value is not null).ToDictionary(), ProtocolJson.Options);
        Assert.Equal("abc", FleetGrantLaunch.Parse(Resume(null)).Resume);
        Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(Resume(good)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0")]
    public async Task Invalid_prompt_paths_refuse_without_opening_the_file(string path)
    {
        var result = await Run([.. Flags, "--prompt-file", path],
            (_, _) => throw new Exception("must not connect"),
            openPromptFile: _ => throw new Exception("must not open"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_file_or_stdin_preserves_line_breaks_and_supplementary_characters(bool file)
    {
        const string prompt = "first line\r\nsecond line\t\U0001f600";
        var launches = 0;
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(prompt, Assert.IsType<FleetLaunchInput>(data).Prompt);
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: "must not use console decoding", openPromptFile: _ => PromptStream(prompt),
            standardInput: () => PromptStream(prompt));
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("builder")]
    public async Task The_end_when_idle_switch_is_sent_as_true_in_the_launch_input(string? role)
    {
        FleetLaunchInput? sent = null;
        var result = await Run([.. Flags, .. role is null ? [] : new[] { "--display-role", role }, "--end-when-idle"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = Assert.IsType<FleetLaunchInput>(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal(Input with { DisplayRole = role, EndWhenIdle = true }, sent);
    }

    [Theory]
    [InlineData("--display-role lead")]
    [InlineData("--end-when-idle")]
    public async Task End_when_idle_for_a_lead_or_given_twice_refuses_without_contacting_the_host(string extra)
    {
        var result = await Run([.. Flags, "--end-when-idle", .. extra.Split(' ')], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    static string[] HeadlessFlags => ["fleet", "launch", "--request", Request.ToString(), "--name", Input.Name,
        "--workspace", "repo", "--agent", "copilot", "--headless"];

    [Fact]
    public async Task The_headless_switch_is_sent_as_true_in_an_ungranted_copilot_launch()
    {
        FleetLaunchInput? sent = null;
        var result = await Run(HeadlessFlags, (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = Assert.IsType<FleetLaunchInput>(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)(Receipt(true) with { Grant = Guid.Empty }) : new { }, ProtocolJson.Options));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal(Input with { Grant = Guid.Empty, Agent = "copilot", Headless = true }, sent);
        Assert.Contains("\"headless\":true", JsonSerializer.Serialize(sent, ProtocolJson.Options));
        Assert.DoesNotContain("headless", JsonSerializer.Serialize(Input, ProtocolJson.Options));
    }

    // Owner (Dec 15): headless is the host's default where it can take it; --typed sends false (any agent, any workspace, effort or context
    // kept), and with --headless, or given twice, is a bad argument before the host is contacted.
    [Fact]
    public async Task The_typed_switch_is_sent_as_false_and_keeps_effort_and_context()
    {
        FleetLaunchInput? sent = null;
        var result = await Run(["fleet", "launch", "--request", Request.ToString(), "--name", Input.Name, "--workspace", "repo", "--agent", "copilot",
            "--typed", "--effort", "high"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = Assert.IsType<FleetLaunchInput>(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)(Receipt(true) with { Grant = Guid.Empty }) : new { }, ProtocolJson.Options));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal((false, "high"), (sent!.Headless, sent.Effort));
        Assert.Contains("\"headless\":false", JsonSerializer.Serialize(sent, ProtocolJson.Options));
    }

    [Fact]
    public async Task Typed_then_headless_refuses_naming_headless()
    {
        var result = await Run([.. HeadlessFlags[..^1], "--typed", "--headless"], (_, _) => throw new Exception("must not connect"));
        Assert.Equal((2, "headless"), (result.Exit, result.Json.GetProperty("field").GetString()));
        Assert.Contains("fleet launch: bad field headless", result.Error);
    }

    [Theory]
    [InlineData("--headless")]
    [InlineData("--typed")]
    [InlineData("--isolated")]
    [InlineData("--grant b7e5a0de-4f3c-4a52-8e1f-2d9c6a1b7c33")]
    public async Task Headless_given_twice_isolated_or_granted_refuses_without_contacting_the_host(string extra)
    {
        var result = await Run([.. HeadlessFlags, .. extra.Split(' ')], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        // #8247 review: the flag refusal names headless, as the equivalent JSON input does.
        if (extra.Split(' ')[0] is "--effort" or "--context" or "--typed")
        {
            Assert.Equal("headless", result.Json.GetProperty("field").GetString());
            Assert.Contains("fleet launch: bad field headless", result.Error);
        }
    }

    // Owner P1 (#8288 headless parity): --headless takes an effort and a context; the keeper's runtime applies them.
    [Fact]
    public async Task Headless_sends_its_effort_and_context()
    {
        FleetLaunchInput? sent = null;
        var result = await Run([.. HeadlessFlags, "--effort", "high", "--context", "long_context"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = Assert.IsType<FleetLaunchInput>(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)(Receipt(true) with { Grant = Guid.Empty }) : new { }, ProtocolJson.Options));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal((true, "high", "long_context"), (sent!.Headless, sent.Effort, sent.Context));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(sent, ProtocolJson.Options));
        Assert.Equal(("high", "long_context"), (FleetGrantLaunch.Parse(document.RootElement).Effort, FleetGrantLaunch.Parse(document.RootElement).Context));
    }

    [Theory]
    [InlineData("""{"version":1,"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","grant":"00000000-0000-0000-0000-000000000000","name":"n","workspace":"repo","agent":"claude","headless":true}""")]
    public void Headless_input_for_another_agent_is_a_bad_argument(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal("bad-argument", Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(document.RootElement)).Message);
    }

    // headless false (--typed) is a typed launch, for any agent, with effort and context.
    [Fact]
    public void Headless_false_input_parses_for_any_agent_with_effort_and_context()
    {
        using var document = JsonDocument.Parse("""{"version":1,"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","grant":"00000000-0000-0000-0000-000000000000","name":"n","workspace":"repo","agent":"claude","effort":"high","headless":false}""");
        Assert.False(FleetGrantLaunch.Parse(document.RootElement).Headless);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Invalid_utf8_prompt_input_refuses_without_contacting_the_host(bool file, bool bom)
    {
        byte[] bytes = [.. bom ? Encoding.UTF8.GetPreamble() : [], 0xff];
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"],
            (_, _) => throw new Exception("must not connect"),
            openPromptFile: _ => new MemoryStream(bytes), standardInput: () => new MemoryStream(bytes));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
    }

    [Theory]
    [InlineData("--request", "duplicate")]
    [InlineData("--unknown", "ignored")]
    public async Task Bad_flags_emit_one_object_without_contacting_the_host(string flag, string value)
    {
        var result = await Run([.. Flags, flag, value], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0")]
    public async Task Invalid_json_paths_emit_one_refusal_without_contacting_the_host(string path)
    {
        var calls = 0;
        var result = await Run(["fleet", "launch", "--json", path], (_, _) =>
        {
            calls++;
            throw new Exception("must not connect");
        });
        Assert.Equal(2, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
        Assert.Equal(0, calls);
        // #8247 review: a NUL path is refused as --json before File.OpenText, so the refusal names it.
        Assert.Equal("--json", result.Json.GetProperty("field").GetString());
        Assert.Contains("fleet launch: bad field --json", result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valid_json_from_stdin_or_file_submits_once(bool file)
    {
        using var fixture = new Fixture();
        var json = JsonSerializer.Serialize(Input, ProtocolJson.Options);
        var path = Path.Combine(fixture.Root, "launch.json");
        if (file) { File.WriteAllText(path, json); }
        var launches = 0;
        var result = await Run(["fleet", "launch", "--json", file ? path : "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(Input, Assert.IsType<FleetLaunchInput>(data));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: json);
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_and_display_role_flags_or_json_submit_the_metadata_once(bool json)
    {
        var input = Input with { Claim = "assigned-slice", DisplayRole = "builder" };
        var launches = 0;
        var result = await Run(json ? ["fleet", "launch", "--json", "-"]
            : [.. Flags, "--claim", input.Claim, "--display-role", input.DisplayRole], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(input, Assert.IsType<FleetLaunchInput>(data));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: JsonSerializer.Serialize(input, ProtocolJson.Options));
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_claim_without_a_display_role_refuses_before_contacting_the_host(bool json)
    {
        var result = await Run(json ? ["fleet", "launch", "--json", "-"] : [.. Flags, "--claim", "assigned-slice"],
            (_, _) => throw new Exception("must not connect"),
            input: JsonSerializer.Serialize(Input with { Claim = "assigned-slice" }, ProtocolJson.Options));
        Assert.Equal(2, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
    }

    [Theory]
    [InlineData("version")]
    [InlineData("permissions")]
    [InlineData("resume")]
    [InlineData("displayRole")]
    [InlineData("request")]
    public async Task Strict_json_refuses_quoted_versions_unknown_modes_fields_and_missing_uuid(string field)
    {
        var json = JsonSerializer.SerializeToNode(Input, ProtocolJson.Options)!.AsObject();
        if (field == "request") { json.Remove(field); }
        else { json[field] = field == "version" ? "1" : field == "permissions" ? "bogus" : "unsupported"; }
        var result = await Run(["fleet", "launch", "--json", "-"], (_, _) => throw new Exception("must not connect"),
            input: json.ToJsonString());
        Assert.Equal(2, result.Exit);
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.Equal(field, result.Json.GetProperty("field").GetString());
        Assert.Contains($"fleet launch: bad field {field}", result.Error);
    }

    [Theory]
    [InlineData("""{"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","workspace":"repo","agent":"claude"}""", "name")]
    [InlineData("""{"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","name":"n","workspace":"repo","agent":"claude","agent":"copilot"}""", "agent")]
    [InlineData("""{"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","name":"n","workspace":"repo","agent":"copilot","headless":true,"isolated":true}""", "headless")]
    [InlineData("""{"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","name":"n","workspace":"repo","agent":"claude","isolated":"yes"}""", "isolated")]
    [InlineData("""{"request":""", "--json")]
    [InlineData("""[1]""", "launch")]
    public async Task Bad_json_names_its_field_without_serializer_text(string json, string field)
    {
        var result = await Run(["fleet", "launch", "--json", "-"], (_, _) => throw new Exception("must not connect"), input: json);
        Assert.Equal((2, "bad-argument", field), (result.Exit, result.Json.GetProperty("reason").GetString(),
            result.Json.GetProperty("field").GetString()));
        Assert.Contains($"fleet launch: bad field {field}", result.Error);
        Assert.DoesNotContain("Path:", result.Error);
    }

    [Theory]
    [InlineData(new[] { "--wait", "0" }, "--wait")]
    [InlineData(new[] { "--bogus", "x" }, "--bogus")]
    [InlineData(new[] { "--target", "nowhere" }, "target")]
    // #8247 review: a known hyphenated flag is named by its trusted field name, which the sanitizer keeps.
    [InlineData(new[] { "--launch-profile", "a", "--launch-profile", "b" }, "launchProfile")]
    [InlineData(new[] { "--display-role", "a", "--display-role", "b" }, "displayRole")]
    [InlineData(new[] { "--prompt-file", "" }, "promptFile")]
    public async Task Bad_flags_name_their_flag(string[] extra, string field)
    {
        var result = await Run([.. Flags, .. extra], (_, _) => throw new Exception("must not connect"));
        Assert.Equal((2, field), (result.Exit, result.Json.GetProperty("field").GetString()));
        Assert.Contains($"fleet launch: bad field {field}", result.Error);
    }

    [Fact]
    public async Task A_field_name_from_input_is_kept_only_when_short_and_plain()
    {
        var result = await Run(["fleet", "launch", "--json", "-"], (_, _) => throw new Exception("must not connect"),
            input: """{"request":"3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10","name":"n","workspace":"repo","agent":"claude","bad field\n":1,"bad field\n":2}""");
        Assert.Equal(2, result.Exit);
        Assert.False(result.Json.TryGetProperty("field", out _));
        Assert.DoesNotContain("bad field", result.Error);
    }

    [Fact]
    public async Task Json_without_grant_or_version_launches_grantless_version_1()
    {
        var expected = Input with { Grant = Guid.Empty };
        var launches = 0;
        var result = await Run(["fleet", "launch", "--json", "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(expected, Assert.IsType<FleetLaunchInput>(data));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)(Receipt(true) with { Grant = Guid.Empty }) : new { }, ProtocolJson.Options));
        }, input: $$"""{"request":"{{Request}}","name":"{{Input.Name}}","workspace":"repo","agent":"claude"}""");
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
        Assert.False(result.Json.TryGetProperty("field", out _));
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(true, 0)]
    [InlineData(true, 0, true)]
    public async Task Only_started_and_registered_confirms_with_full_short_ids_and_durable_remaining(
        bool registered, int exit, bool zeroUsage = false)
    {
        var receipt = zeroUsage ? Receipt(registered) with { Usage = new(0, 0, 0) } : Receipt(registered);
        var result = await Run(Flags, (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
            op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options)));
        Assert.Equal(exit, result.Exit);
        Assert.Equal(Session.ToString(), result.Json.GetProperty("sessionId").GetString());
        Assert.Equal(Session.ToString("N")[..16], result.Json.GetProperty("session").GetString());
        Assert.Equal(registered ? "started" : "unconfirmed", result.Json.GetProperty("outcome").GetString());
        Assert.Equal(zeroUsage ? 3 : 2, result.Json.GetProperty("remaining").GetProperty("hour").GetInt32());
    }

    // #6382 Phase 1: a restrictions-off launch has no grant, so its registered receipt has generation 0 and no caps or usage.
    // The CLI confirms that shape only for the empty grant; a real grant's receipt missing the same proof stays unconfirmed.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 7)]
    public async Task A_registered_receipt_without_grant_counters_confirms_only_for_the_empty_grant(bool ungranted, int exit)
    {
        var grant = ungranted ? Guid.Empty : Grant;
        var receipt = Receipt(true) with { Grant = grant, Generation = 0, Caps = null, Usage = null };
        var result = await Run([.. Flags.Select(f => f == Grant.ToString() ? grant.ToString() : f)], (op, _) => Task.FromResult(
            JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options)));
        Assert.Equal(exit, result.Exit);
        Assert.Equal(ungranted ? "started" : "unconfirmed", result.Json.GetProperty("outcome").GetString());
        Assert.Equal(ungranted, result.Json.GetProperty("registered").GetBoolean());
        Assert.Equal(grant.ToString(), result.Json.GetProperty("grant").GetString());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("allowAll")]
    public async Task Legacy_started_replay_preserves_registration_and_permissions_without_inventing_remaining(string permissions)
    {
        var receipt = Receipt(true) with { Caps = null, Reason = "policy", Permissions = permissions };
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal("started", result.Json.GetProperty("outcome").GetString());
        Assert.True(result.Json.GetProperty("registered").GetBoolean());
        Assert.Equal(Session.ToString("D"), result.Json.GetProperty("sessionId").GetString());
        Assert.Equal(permissions, result.Json.GetProperty("permissions").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(null, "result")]
    [InlineData("result", "outcome")]
    [InlineData(null, "usage")]
    [InlineData("usage", "hourly")]
    [InlineData("usage", "daily")]
    [InlineData("usage", "live")]
    public async Task Receipt_fields_keep_protocol_case_insensitivity(string? parent, string field)
    {
        var receipt = JsonSerializer.SerializeToNode(Receipt(true), ProtocolJson.Options)!.AsObject();
        var fields = parent is null ? receipt : receipt[parent]!.AsObject();
        Assert.True(fields.Remove(field, out var value));
        fields.Add(field.ToUpperInvariant(), value);
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(op == LaunchProtocol.Launch
                ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal("started", result.Json.GetProperty("outcome").GetString());
        Assert.True(result.Json.GetProperty("registered").GetBoolean());
        Assert.Equal(2, result.Json.GetProperty("remaining").GetProperty("hour").GetInt32());
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_or_malformed_launch_response_is_uncertain_sanitized_and_never_retried(bool malformed)
    {
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                if (!malformed) { throw new IOException("fixture-secret-do-not-print"); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(7, result.Exit);
        Assert.Equal(1, launches);
        Assert.True(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.DoesNotContain("fixture-secret-do-not-print", result.Error);
    }

    [Theory]
    [InlineData("outcome")]
    [InlineData("usage")]
    [InlineData("empty-usage")]
    [InlineData("hourly")]
    [InlineData("daily")]
    [InlineData("live")]
    [InlineData("duplicate-outcome")]
    [InlineData("duplicate-usage")]
    public async Task Incomplete_receipts_after_submission_are_uncertain_without_invented_capacity(string missing)
    {
        var receipt = JsonNode.Parse(JsonSerializer.Serialize(Receipt(true), ProtocolJson.Options))!.AsObject();
        if (missing == "outcome") { receipt["result"]!.AsObject().Remove("outcome"); }
        else if (missing == "usage") { receipt.Remove("usage"); }
        else if (missing == "empty-usage") { receipt["usage"] = new JsonObject(); }
        else if (missing == "duplicate-outcome")
        {
            receipt["result"]!["outcome"] = "refused";
            receipt["result"]!["Outcome"] = "started";
        }
        else if (missing == "duplicate-usage") { receipt["usage"]!["Hourly"] = 0; }
        else { receipt["usage"]!.AsObject().Remove(missing); }
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(op == LaunchProtocol.Launch
                ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(1, launches);
        Assert.Equal(7, result.Exit);
        Assert.Equal("unconfirmed", result.Json.GetProperty("outcome").GetString());
        Assert.True(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.GetProperty("registered").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
    }

    [Theory]
    [InlineData("policy", 5)]
    [InlineData("bad-argument", 2)]
    [InlineData("unavailable", 6)]
    public async Task Explicit_host_refusals_without_usage_keep_their_exit_mapping(string reason, int exit)
    {
        var receipt = new FleetLaunchReceipt(Request, Grant, 0, new(LaunchOutcome.Refused),
            null, false, null, null, reason);
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal(1, launches);
        Assert.Equal(exit, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
    }

    [Theory]
    [InlineData(null, "unconfirmed")]
    [InlineData("target-not-ready", "target-not-ready")]
    [InlineData("target-not-registered", "target-not-registered")]
    public async Task An_unconfirmed_receipt_shows_its_own_code_never_policy(string? reason, string shown)
    {
        var receipt = new FleetLaunchReceipt(Request, Grant, 0, new(LaunchOutcome.Unconfirmed), null, false, null, null, reason);
        var result = await Run(Flags, (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
            op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options)));
        Assert.Equal(7, result.Exit);
        Assert.Equal(("unconfirmed", shown), (result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("reason").GetString()));
    }

    // #7524: a started, registered receipt whose target could not read its audit proof is a success with its audit pending.
    [Fact]
    public async Task A_started_receipt_with_its_audit_pending_exits_zero_and_says_so()
    {
        var receipt = Receipt(true) with { Reason = FleetGrantLaunch.AuditPending };
        var result = await Run(Flags, (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
            op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options)));
        Assert.Equal(0, result.Exit);
        Assert.Equal(("started", "pending"), (result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("audit").GetString()));
        Assert.False(result.Json.TryGetProperty("reason", out _));
        var plain = await Run(Flags, (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
            op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options)));
        Assert.False(plain.Json.TryGetProperty("audit", out _));
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("start-failed")]
    [InlineData("credential")]
    public async Task A_refused_receipt_with_a_launch_service_code_shows_that_code(string reason)
    {
        var receipt = new FleetLaunchReceipt(Request, Grant, 0, new(LaunchOutcome.Refused), null, false, null, null, reason);
        var result = await Run(Flags, (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
            op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options)));
        Assert.Equal(5, result.Exit);
        Assert.Equal(("refused", reason), (result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("reason").GetString()));
    }

    sealed class Rejecting(int status) : AgentBridge.Host.Core.Usage.IUsageHttp
    {
        public Task<AgentBridge.Host.Core.Usage.UsageHttpResponse> GetAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken ct) =>
            Task.FromResult(new AgentBridge.Host.Core.Usage.UsageHttpResponse(status, ""));
    }

    // #9088 (#9624's review): a target's rejected COPILOT_GITHUB_TOKEN reaches the fleet CLI with its cause beside the code: the
    // account check's text, through the target's receipt and the sending host, naming the credential, the machine and GitHub's 401.
    [Fact]
    public async Task A_rejected_copilot_token_reaches_the_cli_with_its_cause()
    {
        const string token = "ghp_0123456789abcdefghijklmnopqrstuvwxyzAB";
        var account = await new AgentBridge.Host.Delivery.CopilotLaunchAccount(new Rejecting(401), () => token, machine: "box-a").CheckAsync(null, CancellationToken.None);
        var refused = new LaunchResult(LaunchOutcome.Refused, account.Refusal) { Code = LaunchService.CopilotAccountCode };
        var result = await Run(Flags, (op, data) =>
        {
            if (op != LaunchProtocol.Launch) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            var input = Assert.IsType<FleetLaunchInput>(data);
            var sent = AgentBridge.Host.Lite.FleetRemoteLaunchSender.Normalize(FleetGrantLaunch.Receipt(null, refused, input, FleetGrantLaunch.Reason(refused)), input);
            return Task.FromResult(JsonSerializer.SerializeToElement(sent, ProtocolJson.Options));
        });
        Assert.Equal(5, result.Exit);
        Assert.Equal(("refused", "copilot-account"), (result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("reason").GetString()));
        Assert.StartsWith("COPILOT_GITHUB_TOKEN on box-a was rejected by GitHub (401)", result.Json.GetProperty("detail").GetString());
        Assert.DoesNotContain(token, result.Json.GetRawText());
    }

    // A detail is only a Copilot account refusal's, and never one that is long, multi-line or carries anything shaped like a token.
    [Theory]
    [InlineData("copilot-account", "the Copilot CLI's sign-in on box-a was rejected by GitHub (403)", true)]
    [InlineData("policy", "the Copilot CLI's sign-in on box-a was rejected by GitHub (403)", false)]
    [InlineData("copilot-account", "token ghp_0123456789abcdefghijklmnopqrstuvwxyzAB was rejected", false)]
    [InlineData("copilot-account", "token github_pat_11AAAAAAA was rejected", false)]
    [InlineData("copilot-account", "launch.agents.copilot.account names token 'sk-short1', which is not listed", false)]
    [InlineData("copilot-account", "line one\nline two", false)]
    public void A_receipt_detail_is_kept_only_when_bounded_and_token_free(string code, string text, bool kept)
    {
        Assert.Equal(kept ? text : null, FleetLaunchCommands.Detail(code, text));
        Assert.Null(FleetLaunchCommands.Detail(code, new string('a', 20) + " " + new string('b', 301)));
    }

    [Fact]
    public async Task Auto_target_returns_the_chosen_machine_and_placement_reason()
    {
        var target = new string('a', 32);
        var launches = 0;
        var result = await Run([.. Flags, "--target", "auto"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal("auto", Assert.IsType<FleetLaunchInput>(data).Target);
            }
            var receipt = JsonSerializer.SerializeToNode(Receipt(true), ProtocolJson.Options)!.AsObject();
            receipt["target"] = target;
            receipt["placementReason"] = "Recommendation only; eligibility and load must be rechecked before an effect.";
            return Task.FromResult(op == LaunchProtocol.Launch
                ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
        Assert.Equal(target, result.Json.GetProperty("target").GetString());
        Assert.Contains("Recommendation", result.Json.GetProperty("placementReason").GetString());
    }

    [Fact]
    public async Task Host_and_launch_profiles_stay_distinct_and_prompt_is_sent_whole()
    {
        const string prompt = "first line\nsecond line";
        var result = await Run([.. Flags, "--profile", "receiver", "--launch-profile", "default", "--prompt", prompt, "--display-role", "builder"],
            (op, data) =>
            {
                if (op == LaunchProtocol.Launch)
                {
                    var sent = Assert.IsType<FleetLaunchInput>(data);
                    Assert.Equal("default", sent.LaunchProfile);
                    Assert.Equal(prompt, sent.Prompt);
                    Assert.Equal("builder", sent.DisplayRole);
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch
                    ? (object)Receipt(true) : new { }, ProtocolJson.Options));
            });
        Assert.Equal(0, result.Exit);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("fixture", 6)]
    public async Task Missing_caller_or_unavailable_pipe_emits_one_object_without_claiming_uncertainty(string? token, int exit)
    {
        var result = await Run(Flags, (_, _) => throw new IOException("fixture-secret-do-not-print"), token);
        Assert.Equal(exit, result.Exit);
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
        Assert.DoesNotContain("fixture-secret-do-not-print", result.Error);
    }

    // Chief P0 (Dec 14): a fleet launch, targeted or local, the host's grant paths do not take (here a host CLI caller) comes back refused, read as a
    // receipt (no JsonException, exit 5), and nothing starts on the host it reached.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_fleet_launch_from_a_caller_the_grant_paths_skip_is_refused_and_starts_nothing_locally(bool grantless, bool targeted)
    {
        var launcher = new CountingLauncher();
        var host = LocalApi.Handler(new SessionService(null!, new MachineInfo("machine1", "Test", "windows", "0.1.0"), launcher: launcher),
            null!, new FixedCallerGuard(new Caller(CallerKind.HostCli, "fixture")));
        var flags = grantless ? Flags.Select(f => f == Grant.ToString() ? Guid.Empty.ToString() : f).ToArray() : Flags;
        var result = await Run(targeted ? [.. flags, "--target", new string('b', 32)] : flags, async (op, data) => op is Ops.Hello or AgentProtocol.Hello
            ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(await host(null!, op, JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options));

        Assert.Equal(5, result.Exit);
        Assert.Equal(("refused", "scope"), (result.Json.GetProperty("outcome").GetString(), result.Json.GetProperty("reason").GetString()));
        Assert.DoesNotContain("JsonException", result.Error);
        Assert.Equal(0, launcher.Calls);
    }

    sealed class CountingLauncher : ISessionLauncher
    {
        public int Calls;
        public bool Available => true;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new LaunchResult(LaunchOutcome.Started)); }
    }
}