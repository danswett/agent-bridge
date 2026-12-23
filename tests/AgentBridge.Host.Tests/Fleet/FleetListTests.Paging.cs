using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetListTests
{
    // Four full machines: more than one message can carry in one unpaged reply.
    static IReadOnlyList<FleetMachine> BigFleet(string label = "session") => Enumerable.Range(0, 4).Select(m => new FleetMachine(new string((char)('a' + m), 32), true,
        Enumerable.Range(0, 64).Select(s => new FleetSession($"agent_bridge_{m:x8}{s:x8}", $"{label} {m} {s}".PadRight(64, 'x'), "working", Started)).ToList(),
        Name: $"fixture-{m}")).ToList();

    static int MessageBytes(JsonElement reply) => ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result = reply });

    FleetList PagingOp(TimeProvider? time = null) => new(store, roster, time ?? new FixedTime(Started.AddSeconds(90)), new AgentAuditLog(root)) { AuditFleetList = audited.Add };

    static async Task<JsonElement> List(FleetList op, Chan chan, string body) =>
        JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body(body)), ProtocolJson.Options);

    static string Next(string cursor) => JsonSerializer.Serialize(new { include = "content", page = new { cursor } });

    const string First = """{"include":"content","page":{}}""";

    // Another live agent's credential, accepted on the given connection.
    Chan Second(Chan chan)
    {
        var token = store.Mint("sess-2", "launch-2", 100, Started, AgentProtocol.ScopeRead);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    static async Task Refused(FleetList op, Chan chan, string body) =>
        Assert.StartsWith("refused: fleet.list page", (await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(chan, Body(body)))).Message);

    [Theory, InlineData(false), InlineData(true)]
    public async Task Every_page_fits_one_message_and_the_pages_together_equal_the_unchanged_unpaged_reply(bool stamped)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        if (stamped)
        {
            var stamp = "2026-11-07T12:00:00.0000000Z";
            var hash = new string('a', 64);
            var evidence = SessionEvidence.Read(JsonSerializer.SerializeToElement(new
            {
                stale = false, attention = new { kind = "permission" }, openAsks = int.MaxValue, unsentLength = int.MaxValue, unsentHash = hash,
                observedAt = stamp, lastReplyAt = stamp, startedAt = "2026-11-07T12:00:00Z", provenance = new { source = "host-observed", sendMarker = false, unsentHash = hash }, senderVerified = false,
                owner = new { state = "known", principal = new string('"', 128) }, pr = new { state = "known", number = int.MaxValue }, finished = new { state = "known", value = false },
            }));
            roster.Machines = roster.Machines.Select(m => m with { Name = new string('"', 64), Sessions = m.Sessions.Select(s => s with
            { Name = new string('"', 64), Evidence = evidence, SessionRole = "one-shot", DisplayRole = "reviewer", FieldObservedAt = new(Started, Started, Started, Started) }).ToList() }).ToList();
        }
        var op = PagingOp(); var chan = Hello(AgentProtocol.ScopeRead);
        var whole = await List(op, chan, """{"include":"content"}""");
        Assert.True(MessageBytes(whole) > SecureChannel.MaxMessageBytes);
        Assert.Equal(["sessions", "machines"], whole.EnumerateObject().Select(p => p.Name));
        var pages = new List<JsonElement> { await List(op, chan, First) };
        while (pages[^1].GetProperty("page").GetProperty("next").GetString() is { } next) { pages.Add(await List(op, chan, Next(next))); }
        Assert.True(pages.Count > 1);
        var snapshot = pages[0].GetProperty("page").GetProperty("snapshot").GetString();
        Assert.All(pages.Select((p, i) => (p, i)), x =>
        {
            Assert.True(MessageBytes(x.p) <= 60_000);
            var page = x.p.GetProperty("page");
            Assert.Equal(["snapshot", "index", "count", "rows", "next"], page.EnumerateObject().Select(p => p.Name));
            Assert.Equal(snapshot, page.GetProperty("snapshot").GetString());
            Assert.Equal(x.i, page.GetProperty("index").GetInt32());
            Assert.Equal(pages.Count, page.GetProperty("count").GetInt32());
            Assert.Equal(256, page.GetProperty("rows").GetInt32());
            Assert.Equal(whole.GetProperty("machines").GetRawText(), x.p.GetProperty("machines").GetRawText());
        });
        Assert.Equal(whole.GetProperty("sessions").EnumerateArray().Select(s => s.GetRawText()),
            pages.SelectMany(p => p.GetProperty("sessions").EnumerateArray()).Select(s => s.GetRawText()));
        // Fitting machines stay whole; maximum stamped machines must split.
        var owners = pages.SelectMany(p => p.GetProperty("sessions").EnumerateArray().Select(s => s.GetProperty("machine").GetString()).Distinct()).ToList();
        if (stamped) { Assert.True(owners.Count > 4); } else { Assert.Equal(4, owners.Count); }
        Assert.Equal(4, owners.Distinct().Count());
    }

    [Fact]
    public async Task A_change_between_pages_is_invisible_and_each_page_is_audited()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        var op = PagingOp(); var chan = Hello(AgentProtocol.ScopeRead);
        var first = await List(op, chan, First);
        roster.Machines = BigFleet("changed");
        var next = first.GetProperty("page").GetProperty("next").GetString()!;
        var second = await List(op, chan, Next(next));
        Assert.DoesNotContain("changed", second.GetRawText());
        Assert.Equal(second.GetRawText(), (await List(op, chan, Next(next))).GetRawText());
        Assert.Single(roster.SeenFresh);
        Assert.Equal(3, audited.Count);
        Assert.Equal(3, Directory.EnumerateFiles(Path.Combine(root, "audit"), "agents-*.jsonl").SelectMany(File.ReadAllLines).Count(l => l.Contains("fleet.list")));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Bounded_pages_keep_the_original_rows_when_sessions_are_inserted_or_removed(bool insert)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var sessions = Enumerable.Range(0, 7).Select(i => new FleetSession($"node-{i}", $"session {i}", "working", Started)).ToList();
        roster.Machines = [new FleetMachine(Device, true, sessions)];
        var expected = sessions.Select(s => s.Node).ToArray();
        var op = PagingOp(); var chan = Hello(AgentProtocol.ScopeRead);
        var first = await List(op, chan, """{"include":"content","page":{"size":2}}""");
        Assert.Equal(2, first.GetProperty("sessions").GetArrayLength());
        var cursor = first.GetProperty("page").GetProperty("next").GetString()!;
        if (insert)
        {
            sessions.Insert(0, new FleetSession("inserted-before", "new", "idle", Started));
            sessions.Insert(5, new FleetSession("inserted-after", "new", "idle", Started));
        }
        else
        {
            sessions.RemoveAt(0);
            sessions.RemoveAt(3);
        }
        var pages = new List<JsonElement> { first };
        while (pages[^1].GetProperty("page").GetProperty("next").GetString() is { } next)
        {
            pages.Add(await List(op, chan, Next(next)));
        }
        Assert.Equal(4, pages.Count);
        Assert.All(pages, p =>
        {
            Assert.InRange(p.GetProperty("sessions").GetArrayLength(), 1, 2);
            Assert.InRange(MessageBytes(p), 1, 60_000);
            Assert.Equal(7, p.GetProperty("page").GetProperty("rows").GetInt32());
            Assert.Equal(first.GetProperty("page").GetProperty("snapshot").GetString(), p.GetProperty("page").GetProperty("snapshot").GetString());
        });
        Assert.Equal(expected, pages.SelectMany(p => p.GetProperty("sessions").EnumerateArray()).Select(s => s.GetProperty("node").GetString()));
        Assert.Equal(pages[1].GetRawText(), (await List(op, chan, Next(cursor))).GetRawText());
        Assert.Single(roster.SeenFresh);
    }

    [Theory, InlineData("0"), InlineData("-1"), InlineData("257"), InlineData("1.5"), InlineData("\"2\""), InlineData("null")]
    public async Task An_invalid_page_size_is_refused_before_reading_the_roster(string size)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Refused(PagingOp(), Hello(AgentProtocol.ScopeRead), """{"page":{"size":""" + size + "}}");
        Assert.Empty(roster.SeenFresh);
    }

    [Fact]
    public async Task A_cursor_cannot_change_the_held_page_size()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        var op = PagingOp(); var chan = Hello(AgentProtocol.ScopeRead);
        var first = await List(op, chan, """{"page":{"size":1}}""");
        var cursor = first.GetProperty("page").GetProperty("next").GetString()!;
        await Refused(op, chan, JsonSerializer.Serialize(new { page = new { cursor, size = 2 } }));
        Assert.Single((await List(op, chan, Next(cursor))).GetProperty("sessions").EnumerateArray());
    }

    [Fact]
    public void The_default_page_bound_splits_a_machine_even_when_its_rows_fit_the_byte_budget()
    {
        var sessions = Enumerable.Range(0, 257).Select(i => new FleetSession($"node-{i}", null, "idle", Started)).ToList();
        var pages = FleetList.Pack("fixture", [new FleetMachine(Device, true, sessions)], false, Started);
        Assert.Equal([256, 1], pages.Select(p => p.Sessions.Count));
        Assert.Equal(sessions.Select(s => s.Node), pages.SelectMany(p => p.Sessions).Select(s => s.Node));
        Assert.All(pages, p => Assert.InRange(ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result = p }), 1, 60_000));
    }

    [Fact]
    public void Whole_machine_groups_cannot_exceed_the_remaining_row_budget()
    {
        var sessions = Enumerable.Range(0, 4).Select(i => new FleetSession($"node-{i}", null, "idle", Started)).ToList();
        var pages = FleetList.Pack("fixture", [
            new FleetMachine(Device, true, sessions.Take(2).ToList()),
            new FleetMachine(OtherDevice, true, sessions.Skip(2).ToList()),
        ], false, Started, pageSize: 3);
        Assert.Equal([2, 2], pages.Select(p => p.Sessions.Count));
        Assert.Equal(sessions.Select(s => s.Node), pages.SelectMany(p => p.Sessions).Select(s => s.Node));
    }

    [Fact]
    public async Task A_cursor_expires_fifteen_seconds_after_the_first_page()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        var time = new StepTime(); var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var next = (await List(op, chan, First)).GetProperty("page").GetProperty("next").GetString()!;
        time.Elapsed = TimeSpan.FromSeconds(14.9);
        await List(op, chan, Next(next));
        time.Elapsed = TimeSpan.FromSeconds(15);
        await Refused(op, chan, Next(next));
    }

    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task A_cursor_expiring_while_entering_its_completion_fence_is_refused()
    {
        roster.Machines = BigFleet();
        var time = new StepTime();
        var expire = false;
        roster.Completion = build =>
        {
            if (expire) { time.Elapsed = TimeSpan.FromSeconds(15); }
            return build();
        };
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var next = (await List(op, chan, First)).GetProperty("page").GetProperty("next").GetString()!;
        time.Elapsed = TimeSpan.FromSeconds(14.9);
        expire = true;

        await Refused(op, chan, Next(next));
    }

    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task A_fresh_cursor_refuses_a_changed_local_view_and_discards_the_held_snapshot()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        var frame = JsonSerializer.SerializeToElement(new
        {
            machine = "M",
            online = true,
            record = new
            {
                epoch = "0123456789abcdef",
                seq = 1,
                at = Started,
                sessions = Enumerable.Range(0, 2).Select(i => new
                {
                    node = $"node-{i}",
                    state = "idle",
                    since = Started,
                }),
            },
        });
        var connection = new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [frame]),
            Snapshot = new([new("M", "machine", "host", Started)], []),
        };
        var local = new RelayFleetRoster(time: time);
        local.AttachRegistry(connection);
        var op = new FleetList(store, local, time, new AgentAuditLog(root));
        var chan = Hello(AgentProtocol.ScopeRead);
        var first = await List(op, chan, """{"page":{"size":1}}""");
        var next = first.GetProperty("page").GetProperty("next").GetString()!;
        connection.RegistrySnapshot = new("0123456789abcdef", 2, [frame]);
        connection.Registry();
        await List(op, chan, Next(next));

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            op.HandleAsync(chan, Body(JsonSerializer.Serialize(new { fresh = true, page = new { cursor = next } }))));
        Assert.Contains("still being published", refusal.Message);
        await Refused(op, chan, Next(next));
        Assert.Equal(1, (await List(op, chan, """{"fresh":true,"page":{"size":1}}"""))
            .GetProperty("sessions").GetArrayLength());
    }

    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public void An_expired_snapshot_releases_roster_and_projected_rows_without_another_request()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var (_, machines, sessions) = TakeHeldSnapshot(op, chan);
        CollectHeldData();
        Assert.True(machines.IsAlive);
        Assert.True(sessions.IsAlive);
        time.Advance(TimeSpan.FromSeconds(15));
        CollectHeldData();
        Assert.False(machines.IsAlive);
        Assert.False(sessions.IsAlive);
        GC.KeepAlive(op);
        GC.KeepAlive(chan);
    }

    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task Replacing_a_snapshot_releases_it_without_expiring_the_new_snapshot_at_the_old_deadline()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var (_, oldMachines, oldSessions) = TakeHeldSnapshot(op, chan);
        time.Advance(TimeSpan.FromSeconds(10));
        var (cursor, machines, sessions) = TakeHeldSnapshot(op, chan);
        CollectHeldData();
        Assert.False(oldMachines.IsAlive);
        Assert.False(oldSessions.IsAlive);
        time.Advance(TimeSpan.FromSeconds(5));
        await List(op, chan, Next(cursor));
        CollectHeldData();
        Assert.True(machines.IsAlive);
        Assert.True(sessions.IsAlive);
        time.Advance(TimeSpan.FromSeconds(10));
        CollectHeldData();
        Assert.False(machines.IsAlive);
        Assert.False(sessions.IsAlive);
        await Refused(op, chan, Next(cursor));
        GC.KeepAlive(op);
        GC.KeepAlive(chan);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    (string Cursor, WeakReference Machines, WeakReference Sessions) TakeHeldSnapshot(FleetList op, Chan chan)
    {
        roster.Machines = BigFleet();
        var machines = new WeakReference(roster.Machines);
        var page = Assert.IsType<FleetList.Page>(op.HandleAsync(chan, Body(First)).GetAwaiter().GetResult());
        var sessions = new WeakReference(page.Sessions);
        roster.Machines = [];
        return (page.Info.Next!, machines, sessions);
    }

    static void CollectHeldData()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public async Task A_bad_foreign_or_superseded_cursor_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        var op = PagingOp(); var chan = Hello(AgentProtocol.ScopeRead);
        await Refused(op, chan, Next("0123456789abcdef.1"));
        var next = (await List(op, chan, First)).GetProperty("page").GetProperty("next").GetString()!;
        var id = next[..next.IndexOf('.')];
        foreach (var bad in new[] { "", "x", id, id + ".0", id + ".-1", id + ".99", id + ".01", id + ".+1", "0" + next })
        {
            await Refused(op, chan, Next(bad));
        }
        foreach (var body in new[] { """{"page":null}""", """{"page":true}""", """{"page":{"cursor":1}}""", """{"page":{"cursor":null}}""" }) { await Refused(op, chan, body); }
        await Refused(op, Second(new Chan()), Next(next));
        await List(op, chan, Next(next));
        await List(op, chan, First);
        await Refused(op, chan, Next(next));
    }

    [Fact]
    public async Task A_new_credential_on_the_same_connection_cannot_continue_an_earlier_snapshot()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        var op = PagingOp(); var chan = Hello(AgentProtocol.ScopeRead);
        var next = (await List(op, chan, First)).GetProperty("page").GetProperty("next").GetString()!;
        await Refused(op, Second(chan), Next(next));
    }

    [Fact]
    public async Task Each_later_page_passes_the_same_completion_fence_as_the_first_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = BigFleet();
        var time = new StepTime();
        var open = true;
        roster.Completion = build => { Assert.True(time.Reads > 0); return open ? build() : throw new InvalidOperationException("refused: notSameAccount: changed"); };
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var next = (await List(op, chan, First)).GetProperty("page").GetProperty("next").GetString()!;
        open = false;
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(chan, Body(Next(next))));
        Assert.Contains("notSameAccount", refusal.Message);
        open = true;
        await Refused(op, chan, Next(next));
    }

    [Fact]
    public async Task Held_pages_recheck_health_record_and_observation_age_without_changing_sessions()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started.AddSeconds(59));
        roster.Machines = BigFleet().Select((m, i) => m with
        {
            HasRegistryRecord = true, Order = ("0123456789abcdef", 1, i == 0 ? Started : time.GetUtcNow()),
            Health = new(new("0.1.0", i == 0 ? time.GetUtcNow() : Started), i == 3 ? new("current", Started.AddSeconds(120)) : null),
        }).ToList();
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var first = await List(op, chan, First);
        Assert.All(first.GetProperty("machines").EnumerateArray(), m => Assert.True(m.TryGetProperty("health", out _)));
        var cursor = first.GetProperty("page").GetProperty("next").GetString()!;
        var before = await List(op, chan, Next(cursor));
        time.Advance(TimeSpan.FromSeconds(10));
        var after = await List(op, chan, Next(cursor));
        Assert.All(after.GetProperty("machines").EnumerateArray(), m => Assert.False(m.TryGetProperty("health", out _)));
        Assert.Equal(before.GetProperty("sessions").GetRawText(), after.GetProperty("sessions").GetRawText());
    }

    // #9050 review: a later page recomputes lastKnown in its fence, gaining it when live health expires and losing it once the
    // signed health no longer verifies; and a stale field keeps its last-known value while the other field is still live.
    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task Held_pages_recompute_last_known_and_each_field_falls_back_on_its_own()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started.AddSeconds(59));
        var verified = true;
        roster.Machines = BigFleet().Select((m, i) =>
        {
            var health = new MachineHealth(new("0.1.0", time.GetUtcNow().AddSeconds(-55)), null);
            return m with { HasRegistryRecord = true, Order = ("0123456789abcdef", 1, time.GetUtcNow()), HealthReader = () => verified ? health : null };
        }).ToList();
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var first = await List(op, chan, First);
        Assert.All(first.GetProperty("machines").EnumerateArray(), m => Assert.False(m.TryGetProperty("lastKnown", out _)));
        var cursor = first.GetProperty("page").GetProperty("next").GetString()!;
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.All((await List(op, chan, Next(cursor))).GetProperty("machines").EnumerateArray(), m =>
            Assert.Equal("0.1.0", m.GetProperty("lastKnown").GetProperty("hostVersion").GetProperty("value").GetString()));
        verified = false;
        Assert.All((await List(op, chan, Next(cursor))).GetProperty("machines").EnumerateArray(), m => Assert.False(m.TryGetProperty("lastKnown", out _)));

        var now = time.GetUtcNow();
        var mixed = FleetList.ProjectMachines([BigFleet()[0] with { HasRegistryRecord = true, Order = ("0123456789abcdef", 1, now),
            Health = new(new("0.1.0", now.AddSeconds(-120)), new("current", now)) }], now)[0];
        Assert.Equal(("current", new FleetLastKnown(new("0.1.0", now.AddSeconds(-120)), null)), (mixed.Health!.UpdateState!.Value, mixed.LastKnown));
    }

    // #9050 review: a later page recomputes lastKnown from the health the snapshot held, using the current read only as a gate,
    // so a different record seen between pages cannot change it.
    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task Held_pages_keep_the_snapshot_last_known_when_a_different_record_verifies_later()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started.AddSeconds(59));
        var health = new MachineHealth(new("0.1.0", time.GetUtcNow().AddSeconds(-55)), null);
        roster.Machines = BigFleet().Select(m => m with
        { HasRegistryRecord = true, Order = ("0123456789abcdef", 1, time.GetUtcNow()), HealthReader = () => health }).ToList();
        var op = PagingOp(time); var chan = Hello(AgentProtocol.ScopeRead);
        var cursor = (await List(op, chan, First)).GetProperty("page").GetProperty("next").GetString()!;
        health = new MachineHealth(new("0.2.0-a-much-longer-version-than-the-page-was-sized-for", time.GetUtcNow().AddSeconds(-58)), null);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.All((await List(op, chan, Next(cursor))).GetProperty("machines").EnumerateArray(), m =>
            Assert.Equal("0.1.0", m.GetProperty("lastKnown").GetProperty("hostVersion").GetProperty("value").GetString()));
    }

    [Fact]
    public async Task An_empty_fleet_is_one_page_with_no_cursor()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = [];
        var page = (await List(PagingOp(), Hello(AgentProtocol.ScopeRead), First)).GetProperty("page");
        Assert.Equal(1, page.GetProperty("count").GetInt32());
        Assert.Equal(0, page.GetProperty("rows").GetInt32());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);
    }

    sealed class StepTime : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public int Reads { get; private set; }
        public override DateTimeOffset GetUtcNow() { Reads++; return Started; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}
