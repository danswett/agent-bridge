using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Transport;
using Xunit;
using Xunit.Abstractions;

namespace AgentBridge.Host.Tests;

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
        Assert.True(audit.Verify().Intact && audit.Verify(launch: true).Intact);
    }
}
