using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentBridge.Host.Tests;

// Eng audit-cost slice B: the full verify runs at host start and in the background, never inside a launch, which needs its
// verdict Intact plus the same verify over only what changed since.
// Eng audit-cost slice B1 (condition 5): readers work on a snapshot taken under the shared lock and read once it is released,
// so a slow read never makes a writer wait out its lock deadline, and a reader returns exactly the state it started from.
// Its append bound is wall-clock, so the class runs alone (#8981).
[Collection(WallClockTimingCollection.Name)]
public sealed class AuditVerifiedStateTests(ITestOutputHelper output) : IDisposable
{
    const string Principal = "agent:fixture/worker";
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    readonly string root = Directory.CreateTempSubdirectory("audit-verified-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly List<string> logged = [];
    readonly DateTimeOffset today = new(DateTime.UtcNow.Date, TimeSpan.Zero);
    string Profile => Path.Combine(root, "selected");
    string Audit => Path.Combine(Profile, AgentAuditLog.FolderName);
    public void Dispose() { key.Dispose(); Directory.Delete(root, true); }
    AgentAuditLog Log(long budget = AgentAuditLog.MaxBytes) => new(Profile, null, line => { lock (logged) { logged.Add(line); } }, budget) { DeviceKey = key };
    long Seed(int days = 3, int pairsPerDay = 4, int padPerDay = 20, int pad = 40) =>
        AuditIncrementalReadTests.Seed(Audit, today, days, pairsPerDay, padPerDay, pad);
    static string Hash(string line) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(line)));
    string[] Days(string stream) => Directory.GetFiles(Audit, stream + "-*.jsonl").Order(StringComparer.Ordinal).ToArray();
    static AgentAuditEntry Reply() => new("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered");

    sealed record Result(int Code, string Error, string[] Rows);
    Result Read(Action? atFirstRow = null)
    {
        var rows = new List<string>();
        var error = new StringWriter();
        var code = AuditCommands.Read(["audit", "--profile", "selected"], root, TextWriter.Null, error, row =>
        {
            if (rows.Count == 0) { atFirstRow?.Invoke(); }
            rows.Add(JsonSerializer.Serialize(row, Web));
        });
        return new(code, error.ToString(), [.. rows]);
    }

    // A reader that stops at its first row until released: what it returns, once let go.
    (Task<Result> Done, ManualResetEventSlim Release) Paused()
    {
        var paused = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var done = Task.Run(() => Read(() => { paused.Set(); release.Wait(TimeSpan.FromSeconds(30)); }));
        Assert.True(paused.Wait(TimeSpan.FromSeconds(10)));
        return (done, release);
    }

    static void FlipByte(string file, string from, string to)
    {
        var text = File.ReadAllText(file);
        var at = text.IndexOf(from, StringComparison.Ordinal);
        File.WriteAllText(file, text[..at] + to + text[(at + from.Length)..]);
    }

    // What someone without the device key can do: change a row, re-link every later row of its day and rewrite the head.
    void Forge(string file, Func<string, bool> which, Action<JsonObject> edit)
    {
        var lines = File.ReadAllLines(file);
        var index = Array.FindIndex(lines, l => which(l));
        var row = JsonNode.Parse(lines[index])!.AsObject();
        edit(row);
        lines[index] = row.ToJsonString();
        for (var i = index + 1; i < lines.Length; i++)
        {
            row = JsonNode.Parse(lines[i])!.AsObject();
            row["previousSha256"] = Hash(lines[i - 1]);
            lines[i] = row.ToJsonString();
        }
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        Rehead(file);
    }
    void Rehead(string file)
    {
        var name = Path.GetFileName(file);
        var headFile = Path.Combine(Audit, name.StartsWith("launches-", StringComparison.Ordinal) ? "launches.head" : "agents.head");
        var head = JsonNode.Parse(File.ReadAllText(headFile))!;
        var lines = File.ReadAllLines(file);
        if ((string?)head["root"] == name) { head["rootSha256"] = Hash(lines[0]); }
        if ((string?)head["tail"] == name) { head["length"] = new FileInfo(file).Length; head["tailSha256"] = Hash(lines[^1]); }
        File.WriteAllText(headFile, head.ToJsonString());
    }
    static void FlipMac(JsonNode node) { var mac = (string)node["mac"]!; node["mac"] = (mac[0] == '0' ? "1" : "0") + mac[1..]; }
    string Continuity(bool launch) => AgentAuditLog.Continuity(Profile, launch, _ => { });

    sealed class Launcher : ISessionLauncher
    {
        internal readonly Stopwatch Clock = new();
        internal long ChecksMs = -1, IntentMs = -1;
        public bool Available => true;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare, CancellationToken cancellationToken = default)
        {
            ChecksMs = Clock.ElapsedMilliseconds;
            var started = prepare(Guid.NewGuid());
            IntentMs = Clock.ElapsedMilliseconds - ChecksMs;
            if (started is null) { return Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "intent refused")); }
            var session = Guid.NewGuid().ToString("D");
            started(session);
            return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = session });
        }
    }
    static async Task<(LaunchResult Result, Launcher Launcher, long TotalMs)> Launch(AgentAuditLog audit)
    {
        var launcher = new Launcher();
        var request = JsonSerializer.Deserialize<LaunchRequest>(JsonSerializer.SerializeToElement(new
        { request = Guid.NewGuid(), agent = "copilot", workspace = "App", prompt = "fixture prompt" }), ProtocolJson.Options)!;
        launcher.Clock.Start();
        var result = await GateLaunchAudit.LaunchAsync(launcher, request, "fixture", audit, new("local", "agent", Principal, null));
        return (result, launcher, launcher.Clock.ElapsedMilliseconds);
    }

    [Fact]
    public async Task On_a_41_MB_history_a_warm_launch_checks_and_appends_its_intent_in_under_a_second_each()
    {
        AuditIncrementalReadTests.Seed(Audit, today, days: 27, pairsPerDay: 113, padPerDay: 1500);
        var bytes = Directory.GetFiles(Audit, "*.jsonl").Sum(f => new FileInfo(f).Length);
        Assert.InRange(bytes, 38_000_000, 46_000_000);
        var audit = Log();
        var clock = Stopwatch.StartNew();
        Assert.True(audit.Verify().Intact && audit.Verify(launch: true).Intact);
        var fullMs = clock.ElapsedMilliseconds;
        clock.Restart();
        audit.VerifyInBackground();
        var backgroundMs = clock.ElapsedMilliseconds;
        Assert.Equal((true, false), audit.Verdict(false));
        Assert.Equal((true, false), audit.Verdict(true));
        // The first launch reads the history cold; the second is the warm path every later launch takes.
        var cold = await Launch(audit);
        Assert.Equal(LaunchOutcome.Started, cold.Result.Outcome);
        // The best of three: other tests running alongside share the process-wide memos (64 folders each) and the CPU.
        var warm = cold;
        for (var i = 0; i < 3; i++)
        {
            var next = await Launch(audit);
            Assert.Equal(LaunchOutcome.Started, next.Result.Outcome);
            if (i == 0 || next.TotalMs < warm.TotalMs) { warm = next; }
        }
        clock.Restart();
        Assert.True(audit.ActionVerified());
        var checkMs = clock.ElapsedMilliseconds;
        clock.Restart();
        var (rows, complete) = GateAuditProjection.Load(Profile);
        var loadMs = clock.ElapsedMilliseconds;
        clock.Restart();
        // A new request's projection: every run-less operation, once quadratic in history.
        Assert.DoesNotContain("sequence-break", GateAuditProjection.Project(rows, complete, Guid.Empty).IncompleteReasons);
        var projectMs = clock.ElapsedMilliseconds;
        output.WriteLine($"{bytes:N0} bytes: inline full verify (the old per-launch check) {fullMs} ms, background full verify {backgroundMs} ms, "
            + $"cold launch checks {cold.Launcher.ChecksMs} ms, warm launch checks {warm.Launcher.ChecksMs} ms, warm intent append {warm.Launcher.IntentMs} ms, "
            + $"warm launch total {warm.TotalMs} ms; alone: verified-state check {checkMs} ms, Load {loadMs} ms, Project {projectMs} ms");
        Assert.InRange(warm.Launcher.ChecksMs, 0, 999);
        Assert.InRange(warm.Launcher.IntentMs, 0, 999);
        Assert.InRange(projectMs, 0, 999);
    }

    [Fact]
    public async Task A_reader_paused_mid_read_never_blocks_an_append_and_returns_the_state_it_started_from()
    {
        Seed();
        var audit = Log();
        var before = Read();
        Assert.Equal((0, ""), (before.Code, before.Error));
        var (done, release) = Paused();
        var clock = Stopwatch.StartNew();
        Assert.True(audit.Append(Reply()));
        // An intent re-reads the whole projection under the writer's lock.
        var op = Guid.NewGuid();
        Assert.True(audit.Append(new("local", op.ToString(), Principal, [], "session.stop", op.ToString(), "reserved",
            Gate: new(1, op, Guid.Empty, 0, "intent", "local", "agent", op, "none"))));
        var appendMs = clock.ElapsedMilliseconds;
        release.Set();
        var paused = await done.WaitAsync(TimeSpan.FromSeconds(30));
        output.WriteLine($"two appends behind a paused reader: {appendMs} ms");
        Assert.InRange(appendMs, 0, 1999);
        Assert.Equal(before.Rows, paused.Rows);
        Assert.Equal(before.Rows.Length + 2, Read().Rows.Length);
    }

    [Theory]
    [InlineData("old")]
    [InlineData("tail")]
    public void A_byte_changed_after_the_verified_state_is_warm_refuses_the_next_launch_check(string where)
    {
        Seed();
        var audit = Log();
        audit.VerifyInBackground();
        Assert.True(audit.ActionVerified());
        if (where == "tail")
        {
            Assert.True(audit.Append(Reply() with { Reason = "tail-marker" }));
            Assert.True(audit.ActionVerified());
            FlipByte(Days("agents")[^1], "tail-marker", "tail-markes");
        }
        else { FlipByte(Days("agents")[0], "xxxx", "y"); }
        Assert.False(audit.VerifyForAction(false).Intact);
        Assert.Equal(false, audit.Verdict(false)?.Intact);
        Assert.False(audit.ActionVerified());
    }

    // A full verify that fails while an action's warm check runs on an older snapshot stays failed: the action's pass lands
    // after it and must not publish over it.
    [Fact]
    public void A_warm_check_that_passes_after_a_failed_full_verify_does_not_clear_it()
    {
        Seed();
        var audit = Log();
        audit.VerifyInBackground();
        Assert.True(audit.Append(Reply() with { Reason = "tail-marker" }));
        Assert.True(audit.ActionVerified());
        audit.BeforeActionRecord = () =>
        {
            audit.BeforeActionRecord = null;
            FlipByte(Days("agents")[^1], "tail-marker", "tail-markes");
            Assert.Equal(false, audit.VerifyFull(false)?.Intact);
        };
        Assert.False(audit.VerifyForAction(false).Intact);
        Assert.Equal(false, audit.Verdict(false)?.Intact);
        Assert.False(audit.ActionVerified());
    }

    // #9336 a: a full verify that passes on a snapshot taken before a newer failure was recorded must not clear it.
    [Fact]
    public void A_full_verify_of_an_older_snapshot_does_not_clear_a_newer_failure()
    {
        Seed();
        var audit = Log();
        audit.VerifyInBackground();
        Assert.True(audit.Append(Reply() with { Reason = "tail-marker" }));
        Assert.True(audit.ActionVerified());
        audit.BeforeFullRecord = () =>
        {
            audit.BeforeFullRecord = null;
            FlipByte(Days("agents")[^1], "tail-marker", "tail-markes");
            Assert.False(audit.VerifyForAction(false).Intact);
        };
        Assert.Equal(false, audit.VerifyFull(false)?.Intact);
        Assert.Equal(false, audit.Verdict(false)?.Intact);
        Assert.False(audit.ActionVerified());
    }

    [Fact]
    public async Task A_refused_launch_check_refuses_exactly_as_before()
    {
        Seed();
        var audit = Log();
        audit.VerifyInBackground();
        FlipByte(Days("launches")[0], "\"started\"", "\"stopped\"");
        var refused = await Launch(audit);
        Assert.Equal((LaunchOutcome.Refused, "the launch audit is incomplete; check for an existing launch at the machine"),
            (refused.Result.Outcome, refused.Result.Reason));
    }

    // A tail check that trusted any chained row would accept a new coverage proof that no key ever made.
    [Fact]
    public void A_new_coverage_record_in_the_tail_is_checked_with_the_key()
    {
        Seed();
        var audit = Log();
        audit.VerifyInBackground();
        Assert.True(audit.ActionVerified());
        var file = Days("agents")[^1];
        var lines = File.ReadAllLines(file);
        var forged = JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.UtcNow, direction = "local", request = Guid.NewGuid().ToString(), principal = "host:local", chain = Array.Empty<string>(),
            action = "audit.checkpoint", target = "profile", outcome = "compacted", reason = "", v = 1, previousSha256 = Hash(lines[^1]),
            coverage = new { root = Hash(File.ReadLines(Days("agents")[0]).First()), sourceSha256 = new string('a', 64), previousSha256 = Hash(lines[^1]), mac = new string('B', 64) },
        }, Web);
        File.AppendAllText(file, forged + "\n");
        Rehead(file);
        Assert.Equal("none", Continuity(false));
        Assert.False(audit.VerifyForAction(false).Intact);
    }

    [Fact]
    public void A_forged_coverage_proof_in_compacted_history_is_caught()
    {
        var audit = Log(budget: 18000);
        var op = Guid.NewGuid();
        Assert.True(audit.Append(new("local", op.ToString(), "person:local", [], "session.stop", op.ToString(), "reserved",
            Gate: new(1, op, Guid.NewGuid(), 0, "intent", "local", "person-client", op, "none"))));
        for (var i = 0; i < 10 && !File.ReadAllText(Days("agents")[^1]).Contains("\"coverage\"", StringComparison.Ordinal); i++)
        { Assert.True(audit.Append(new("local", "request", Principal, Enumerable.Repeat(new string('c', 256), 16).ToArray(), "agent.send", "target", "sent"))); }
        var file = Assert.Single(Days("agents"));
        Assert.Contains("\"coverage\"", File.ReadAllText(file));
        audit.VerifyInBackground();
        Assert.True(audit.ActionVerified());
        Forge(file, l => l.Contains("\"coverage\"", StringComparison.Ordinal), row => FlipMac(row["coverage"]!));
        Assert.Equal("none", Continuity(false));
        Assert.False(audit.VerifyForAction(false).Intact);
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("genesis")]
    public void A_changed_rotation_record_or_retired_stream_is_caught(string what)
    {
        Seed();
        var audit = Log();
        Assert.Null(audit.RotateForFirstGrant(key, Guid.NewGuid()));
        Assert.True(audit.Append(Reply()));
        audit.VerifyInBackground();
        Assert.True(audit.ActionVerified());
        if (what == "retired") { FlipByte(Assert.Single(Directory.GetFiles(Path.Combine(Audit, "retired"), "agents-*.jsonl")), "xxxx", "xxxy"); }
        else { Forge(Days("agents")[0], l => l.Contains("\"rotation\"", StringComparison.Ordinal), row => FlipMac(row["rotation"]!["record"]!)); }
        Assert.Equal("none", Continuity(false));
        Assert.False(audit.VerifyForAction(false).Intact);
    }

    // A reader holds each day open at the length it saw, so retention, rotation and compaction proceed while it reads, and it
    // returns exactly the state it started from: never a mix of before and after.
    [Theory]
    [InlineData("retention")]
    [InlineData("rotation")]
    [InlineData("compaction")]
    public async Task A_rewrite_during_a_read_neither_waits_for_it_nor_mixes_into_what_it_returns(string rewrite)
    {
        var audit = Log(budget: rewrite == "compaction" ? 18000 : AgentAuditLog.MaxBytes);
        if (rewrite == "compaction")
        {
            var op = Guid.NewGuid();
            Assert.True(audit.Append(new("local", op.ToString(), "person:local", [], "session.stop", op.ToString(), "reserved",
                Gate: new(1, op, Guid.NewGuid(), 0, "intent", "local", "person-client", op, "none"))));
            Assert.True(audit.Append(new("local", "request", Principal, ["parent"], "agent.send", "target", "sent")));
        }
        else { Seed(days: rewrite == "retention" ? 35 : 3); }
        var before = Read();
        Assert.Equal((0, ""), (before.Code, before.Error));
        var (done, release) = Paused();
        var changed = rewrite switch
        {
            "retention" => audit.Archive(DateTimeOffset.UtcNow) > 0,
            "rotation" => audit.RotateForFirstGrant(key, Guid.NewGuid()) is null,
            _ => Enumerable.Range(0, 10).Select(_ => audit.Append(new("local", "request", Principal,
                    Enumerable.Repeat(new string('c', 256), 16).ToArray(), "agent.send", "target", "sent"))
                    && File.ReadAllText(Days("agents")[^1]).Contains("\"coverage\"", StringComparison.Ordinal)).Any(c => c),
        };
        Assert.True(changed, string.Join("\n", logged));
        release.Set();
        var paused = await done.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((before.Code, before.Error), (paused.Code, paused.Error));
        Assert.Equal(before.Rows, paused.Rows);
        var after = Read();
        Assert.NotEqual(before.Rows, after.Rows);
        audit.VerifyInBackground();
        Assert.True(audit.ActionVerified());
    }

    [Fact]
    public async Task Host_start_runs_the_full_verify_and_a_failed_background_verify_refuses_launches_until_one_passes()
    {
        Seed();
        var audit = Log();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var stop = new CancellationTokenSource();
        Assert.Null(audit.Verdict(false));
        audit.StartVerification(stop.Token, clock);
        Assert.Equal((true, false), audit.Verdict(false));
        Assert.Equal((true, false), audit.Verdict(true));

        var file = Days("agents")[0];
        var intact = File.ReadAllBytes(file);
        FlipByte(file, "xxxx", "y");
        clock.Advance(AgentAuditLog.VerifyEvery);
        Assert.Equal(false, audit.Verdict(false)?.Intact);
        Assert.Contains(logged, l => l.Contains("full verification failed for the agent stream", StringComparison.Ordinal));
        // The bytes are whole again, but no full verify has said so: launches still refuse.
        File.WriteAllBytes(file, intact);
        Assert.False(audit.ActionVerified());
        Assert.Equal(LaunchOutcome.Refused, (await Launch(audit)).Result.Outcome);
        clock.Advance(AgentAuditLog.VerifyRetry);
        Assert.Equal((true, false), audit.Verdict(false));
        Assert.True(audit.ActionVerified());
        Assert.Equal(LaunchOutcome.Started, (await Launch(audit)).Result.Outcome);
    }

    // A failed first verify at host start is retried after VerifyRetry, not the full interval.
    [Fact]
    public void A_failed_verify_at_host_start_is_retried_a_minute_later()
    {
        Seed();
        var file = Days("agents")[0];
        var intact = File.ReadAllBytes(file);
        FlipByte(file, "xxxx", "y");
        var audit = Log();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var stop = new CancellationTokenSource();
        audit.StartVerification(stop.Token, clock);
        Assert.Equal(false, audit.Verdict(false)?.Intact);
        File.WriteAllBytes(file, intact);
        clock.Advance(AgentAuditLog.VerifyRetry);
        Assert.Equal((true, false), audit.Verdict(false));
    }

    [Fact]
    public void With_no_verdict_yet_an_action_runs_the_full_verify_itself_once_and_keeps_a_failure()
    {
        Seed();
        var file = Days("agents")[0];
        var intact = File.ReadAllBytes(file);
        FlipByte(file, "xxxx", "y");
        var audit = Log();
        Assert.False(audit.ActionVerified());
        Assert.Equal(false, audit.Verdict(false)?.Intact);
        File.WriteAllBytes(file, intact);
        Assert.False(audit.ActionVerified());
        audit.VerifyInBackground();
        Assert.True(audit.ActionVerified());
    }
}
