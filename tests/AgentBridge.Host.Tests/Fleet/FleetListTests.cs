using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetListTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abfleet-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    readonly AgentCredentials store;
    readonly Roster roster = new();
    readonly List<string> audited = [];
    const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", OtherDevice = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", Node = "agent_bridge_1234567890abcdef";

    public FleetListTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    Chan Hello(string scope)
    {
        var chan = new Chan();
        var token = store.Mint("sess-1", "launch-1", 100, Started, scope);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    FleetList Op(Func<string, bool>? launchReadReady = null) => new(store, roster, new FixedTime(Started.AddSeconds(90)), new AgentAuditLog(root))
    { AuditFleetList = audited.Add, LaunchReadReady = launchReadReady, LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };

    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    static JsonElement Body(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public async Task Listing_before_agent_hello_is_refused_and_not_audited()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Op().HandleAsync(new Chan(), Body("{}")));
        Assert.Empty(audited);
    }

    [Fact]
    public async Task A_credential_without_the_read_scope_is_refused_with_a_readable_reason()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Op().HandleAsync(Hello(AgentProtocol.ScopeNone), Body("{}")));
        Assert.Contains("needs at least 'read'", e.Message);
        Assert.Empty(audited);
    }

    [Fact]
    public async Task The_reply_carries_only_the_allow_listed_fields_and_no_name_unless_asked()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = Frames("build-box");
        var chan = Hello(AgentProtocol.ScopeRead);
        var op = Op();
        var plain = JsonSerializer.Serialize(await op.HandleAsync(chan, Body("""{"prompt":"secret prompt","account":"other"}""")), Web);
        Assert.Equal(["machine", "machineName", "machineOnline", "node", "secondsInState", "since", "state"], Names(plain));
        Assert.DoesNotContain("my project", plain);
        Assert.DoesNotContain("secret", plain);
        Assert.Contains("\"secondsInState\":90", plain);
        var named = JsonSerializer.Serialize(await op.HandleAsync(chan, Body("""{"include":"content"}""")), Web);
        Assert.Equal(["machine", "machineName", "machineOnline", "name", "node", "secondsInState", "since", "state"], Names(named));
        Assert.Contains("my project", named);
    }

    // RosterStats (owner, Dec 15): every listing counts, refused ones included, so a slow or failed call is a rate.
    [Fact]
    public async Task Every_listing_and_find_is_counted_with_its_outcome()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = Frames("build-box");
        var stats = new RosterStats(TimeProvider.System);
        var op = Op();
        op.Stats = stats;
        await op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(Hello(AgentProtocol.ScopeNone), Body("{}")));
        // A find refused before any lookup (here, its credential's scope) counts too.
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(Hello(AgentProtocol.ScopeNone), Body("""{"sessionId":"agent_bridge_aaaaaaaaaaaaaaaa"}""")));
        var view = stats.Read(new RosterReadMetrics(_ => { }), null);
        Assert.Equal((2L, 1L), (view.FleetList.Total, view.FleetList.Ok));
        Assert.Equal((1L, 1L), (view.FleetFind.Total, view.FleetFind.Outcomes["refused"]));
    }

    static IReadOnlyList<FleetMachine> Frames(object? name, bool includeName = true)
    {
        var frame = new Dictionary<string, object?>
        {
            ["machine"] = "m2", ["online"] = true,
            ["record"] = new { sessions = new[] { new { id = "s1", node = "n1", name = "my project", state = "working", since = Started } } }
        };
        if (includeName) { frame["name"] = name; }
        return RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(frame)]);
    }

    static IReadOnlyList<FleetMachine> RoutingFrames(object? name) => Frames(name).Select(m => m with { Id = Device, Sessions = m.Sessions.Select(s => s with { Node = Node }).ToList() }).ToList();

    [Theory]
    [InlineData("")]
    [InlineData(",\"state\":null")]
    [InlineData(",\"state\":false")]
    public void Missing_or_partial_session_state_reads_unknown_instead_of_idle(string state)
    {
        var frame = Body($$$"""
            {"machine":"m2","online":true,"record":{"sessions":[
              {"node":"n1","since":"2026-11-07T12:00:00Z"{{{state}}}}
            ]}}
            """);
        Assert.Equal("unknown", Assert.Single(Assert.Single(RelayFleetRoster.Parse([frame])).Sessions).State);
    }

    [AgentBridge.Transport.Tests.WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Legacy_idle_and_unrecognised_states_are_unknown_capacity_not_idle_slots()
    {
        roster.Machines = [new FleetMachine("m2", true,
            [new("n1", null, "idle", Started), new("n2", null, "future-state", Started)],
            HasRegistryRecord: true, Order: ("aaaaaaaaaaaaaaaa", 1, Started.AddSeconds(90)))];
        var reply = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}")), Web);
        var counts = Assert.Single(reply.GetProperty("machines").EnumerateArray()).GetProperty("sessionsByState");
        Assert.Equal(0, counts.GetProperty("idle").GetInt32());
        Assert.Equal(2, counts.GetProperty("unknown").GetInt32());
        Assert.Equal(2, counts.EnumerateObject().Sum(p => p.Value.GetInt32()));
    }

    // #6646, #6397 slice 6: a durable-v1 row from a widened-stamp publisher needs no observations envelope; the reader builds
    // one from its stamps, so it counts as its state. A row without durable support stays unknown, and so does a stale stamp.
    [AgentBridge.Transport.Tests.WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task SessionsByState_counts_a_durable_v1_row_as_its_state()
    {
        string Stamp(int seconds) => Started.AddSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        string Row(string node, string state, string error, int seconds = 89, bool durable = true)
        {
            var at = Stamp(seconds);
            var stamps = durable ? $"{{\"state\":\"{at}\",\"since\":\"{at}\",\"activationId\":\"{at}\",\"errorSupport\":\"{at}\",\"error\":\"{at}\"}}" : $"{{\"state\":\"{at}\"}}";
            var support = durable ? $",\"activationId\":\"{new string('a', 32)}\",\"errorSupport\":\"durable-v1\",\"error\":{error}" : "";
            return $"{{\"node\":\"{node}\",\"state\":\"{state}\",\"since\":\"2026-11-07T12:00:00Z\"{support},\"fieldObservedAt\":{stamps}}}";
        }
        var failure = $"{{\"kind\":\"error\",\"category\":\"rate\",\"code\":\"rate\",\"since\":\"{Stamp(60)}\"}}";
        var rows = string.Join(",", Row("n1", "working", "null"), Row("n2", "idle", failure), Row("n3", "idle", "null", durable: false),
            Row("n4", "working", "null", seconds: 20), Row("n5", "awaitingAnswer", "null"),
            Row("n6", "waiting", "null").Replace(",\"fieldObservedAt\"", $",\"wait\":{{\"kind\":\"form\",\"since\":\"{Stamp(80)}\"}},\"fieldObservedAt\""));
        roster.Machines = RelayFleetRoster.Parse([Body($"{{\"machine\":\"m2\",\"online\":true,\"record\":{{\"epoch\":\"aaaaaaaaaaaaaaaa\",\"seq\":3,\"at\":\"{Stamp(90)}\",\"truncated\":false,\"sessions\":[{rows}]}}}}")]);
        var reply = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}")), Web);
        var counts = Assert.Single(reply.GetProperty("machines").EnumerateArray()).GetProperty("sessionsByState");
        Assert.Equal(1, counts.GetProperty("working").GetInt32());
        // Decision 4: the legacy alias counts exactly as the waiting row with a form wait.
        Assert.Equal(2, counts.GetProperty("waiting").GetInt32());
        Assert.Equal(1, counts.GetProperty("errored").GetInt32());
        Assert.Equal(2, counts.GetProperty("unknown").GetInt32());
        Assert.Equal(0, counts.GetProperty("idle").GetInt32());
    }

    // A far-future stamp is no observation: the row counts unknown and the read never fails.
    [AgentBridge.Transport.Tests.WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task A_stamp_too_late_to_carry_its_lifetime_counts_unknown_without_failing_the_read()
    {
        const string far = "9999-12-31T23:59:59.999Z";
        var row = $"{{\"node\":\"n1\",\"state\":\"idle\",\"since\":\"2026-11-07T12:00:00Z\",\"activationId\":\"{new string('a', 32)}\",\"errorSupport\":\"durable-v1\",\"error\":null,"
            + $"\"fieldObservedAt\":{{\"state\":\"{far}\",\"since\":\"{far}\",\"activationId\":\"{far}\",\"errorSupport\":\"{far}\",\"error\":\"{far}\"}}}}";
        roster.Machines = RelayFleetRoster.Parse([Body($"{{\"machine\":\"m2\",\"online\":true,\"record\":{{\"epoch\":\"aaaaaaaaaaaaaaaa\",\"seq\":3,\"at\":\"2026-11-07T12:01:30.000Z\",\"truncated\":false,\"sessions\":[{row}]}}}}")]);
        var reply = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}")), Web);
        var counts = Assert.Single(reply.GetProperty("machines").EnumerateArray()).GetProperty("sessionsByState");
        Assert.Equal(1, counts.GetProperty("unknown").GetInt32());
    }

    static JsonElement DecisionRow(string state = "idle", string quality = "known", int age = 0,
        string error = "null", bool support = true, string extra = "", string? stateQuality = null, int expiresIn = 60, string errorSource = "host-observed")
    {
        var observed = new { quality, revision = 1, source = "host-observed",
            observedAt = Started.AddSeconds(90 - age).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            expiresAt = Started.AddSeconds(90 + expiresIn).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") };
        var observations = JsonSerializer.Serialize(new { state = observed with { quality = stateQuality ?? quality }, errorSupport = observed, error = observed with { source = errorSource },
            finished = observed, unsentLength = observed, senderVerified = observed });
        return Body($$"""
            {"node":"{{Node}}","since":"2026-11-07T12:00:00Z","stale":false,"state":{{JsonSerializer.Serialize(state)}},"errorSupport":{{(support ? "\"durable-v1\"" : "\"unknown\"")}},
             "error":{{error}},"finished":{"state":"known","value":false},"unsentLength":0,"senderVerified":false,
             "observations":{{observations}}{{extra}}}
            """);
    }

    sealed class CountingSessions(IReadOnlyList<FleetSession> inner) : IReadOnlyList<FleetSession>
    {
        public int Scans;
        public FleetSession this[int index] => inner[index];
        public int Count => inner.Count;
        public IEnumerator<FleetSession> GetEnumerator() { Scans++; return inner.GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // #5704 (roster cut 10): the header counts come from a cache, rescanned once per roster change or decision edge, never per call.
    [Fact]
    public void SessionsByState_scans_once_per_roster_change_and_again_only_when_a_decision_can_change()
    {
        var sessions = new CountingSessions([new FleetSession(Node, null, "idle", Started) { Decisions = DecisionFields(age: 55) }]);
        var machine = new FleetMachine("m2", true, sessions, HasRegistryRecord: true, Order: ("aaaaaaaaaaaaaaaa", 1, Started.AddSeconds(90)));
        int Idle(FleetMachine m, int at) => FleetList.ProjectMachines([m], Started.AddSeconds(at)).Single().SessionsByState!["idle"];
        Assert.Equal([1, 1, 1], new[] { 90, 91, 94 }.Select(at => Idle(machine, at)));
        Assert.Equal(1, sessions.Scans);
        // The state observation (at +35s) ages past 60 s at +95s: the row counts unknown, from one fresh scan.
        Assert.Equal(0, Idle(machine, 96));
        Assert.Equal(1, FleetList.ProjectMachines([machine], Started.AddSeconds(97)).Single().SessionsByState!["unknown"]);
        Assert.Equal(2, sessions.Scans);
        // A republished roster is a new machine: one scan for the change.
        var republished = machine with { };
        Assert.Equal(0, Idle(republished, 97));
        Assert.Equal(0, Idle(republished, 98));
        Assert.Equal(3, sessions.Scans);
    }

    // #8242 review: a paged read projects with no decision time and then with the page's observedAt; both inside the same
    // decision interval share one scan instead of replacing each other's cache entry.
    [Fact]
    public void SessionsByState_shares_one_scan_between_a_pages_first_read_and_its_recheck()
    {
        var sessions = new CountingSessions([new FleetSession(Node, null, "idle", Started) { Decisions = DecisionFields(age: 55) }]);
        var machine = new FleetMachine("m3", true, sessions, HasRegistryRecord: true, Order: ("aaaaaaaaaaaaaaaa", 1, Started.AddSeconds(90)));
        int Idle(int at, int? observed) =>
            FleetList.ProjectMachines([machine], Started.AddSeconds(at), observed is { } o ? Started.AddSeconds(o) : null).Single().SessionsByState!["idle"];
        Assert.Equal([1, 1, 1, 1], new[] { Idle(90, null), Idle(91, 90), Idle(92, null), Idle(93, 90) });
        Assert.Equal(1, sessions.Scans);
        // A decision time before the last edge still counts the row unknown, from its own scan.
        Assert.Equal(0, Idle(96, 94));
        Assert.Equal(2, sessions.Scans);
    }

    static FleetDecisionFields DecisionFields(string state = "idle", string quality = "known", int age = 0,
        string error = "null", bool support = true, string extra = "", string? stateQuality = null) =>
        FleetDecisionFields.Read(DecisionRow(state, quality, age, error, support, extra, stateQuality));

    [Theory]
    [InlineData("host-observed", "idle")]
    [InlineData("relay-supplied", "unknown")]
    [InlineData("person-verified", "unknown")]
    [InlineData("provider-verified", "unknown")]
    public void No_error_must_be_host_observed_before_a_session_counts_as_idle(string source, string expected)
    {
        var now = Started.AddSeconds(90);
        var fields = FleetDecisionFields.Read(DecisionRow(errorSource: source));
        Assert.Equal(expected, fields.State(now));
        Assert.Equal(source == "host-observed", fields.Get("error", now).HasValue);
        var error = """{"kind":"error","category":"quota","code":"quota","since":"2026-11-07T12:00:00Z"}""";
        Assert.Equal("errored", FleetDecisionFields.Read(DecisionRow(error: error, errorSource: source)).State(now));
    }

    [Theory]
    [InlineData(true, "idle")]
    [InlineData(false, "unknown")]
    public void Declared_decision_error_support_is_parsed_without_legacy_error_validation(bool support, string expected)
    {
        var frame = JsonSerializer.SerializeToElement(new
        { machine = "m2", online = true, record = new { sessions = new[] { DecisionRow(support: support) } } });
        var session = Assert.Single(Assert.Single(RelayFleetRoster.Parse([frame])).Sessions);
        Assert.Equal(expected, session.Decisions!.State(Started.AddSeconds(90)));
        Assert.False(session.Evidence!.Copy().ContainsKey("error"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"errorSupport\":\"future-v2\"")]
    public void Undeclared_decision_error_support_preserves_legacy_error_validation(string support)
    {
        var frame = Body($$$"""
            {"machine":"m2","online":true,"record":{"sessions":[
              {"node":"n1","since":"2026-11-07T12:00:00Z","error":null{{{support}}}}
            ]}}
            """);
        Assert.Throws<InvalidDataException>(() => RelayFleetRoster.Parse([frame]));
    }

    [Theory]
    [InlineData("known", 0, true)]
    [InlineData("partial", 0, false)]
    [InlineData("unknown", 0, false)]
    [InlineData("known", 60, false)]
    [InlineData("known", -1, false)]
    public void Decision_fields_preserve_known_false_and_zero_but_never_default_unknown_fields(string quality, int age, bool known)
    {
        var fields = DecisionFields(quality: quality, age: age);
        var now = Started.AddSeconds(90);
        Assert.Equal(known, fields.Get("finished", now).HasValue);
        if (known)
        {
            Assert.False(fields.Get("finished", now)!.Value.GetProperty("value").GetBoolean());
            Assert.Equal(0, fields.Get("unsentLength", now)!.Value.GetInt32());
            Assert.False(fields.Get("senderVerified", now)!.Value.GetBoolean());
        }
        Assert.Null(fields.Get("owner", now));
        Assert.Null(fields.Get("not-a-roster-field", now));
        Assert.Equal(known ? "idle" : "unknown", fields.State(now));
        Assert.Equal(known, fields.Get("unsentLength", now).HasValue);
        Assert.Equal(known, fields.Get("senderVerified", now).HasValue);
    }

    [Fact]
    public void Duplicate_expired_missing_and_short_lived_field_observations_stay_unknown()
    {
        var now = Started.AddSeconds(90);
        Assert.Null(DecisionFields(extra: ",\"finished\":{\"state\":\"known\",\"value\":true}").Get("finished", now));
        Assert.Null(DecisionFields(extra: ",\"stale\":true").Get("finished", now));
        Assert.Null(FleetDecisionFields.Read(Body("""{"stale":false,"finished":{"state":"known","value":false}}""")).Get("finished", now));
        Assert.Null(DecisionFields().Get("finished", Started.AddSeconds(150)));
        Assert.Null(DecisionFields(age: 3).Get("unsentLength", now));
        Assert.Null(DecisionFields(age: 3).Get("senderVerified", now));
        Assert.Equal("unknown", DecisionFields(support: false).State(now));
        Assert.Equal("unknown", DecisionFields(extra: ",\"error\":null").State(now));
        Assert.Equal("unknown", DecisionFields(state: "future-state").State(now));
    }

    [Fact]
    public void An_explicit_early_expiry_makes_young_decision_evidence_unknown()
    {
        var fields = FleetDecisionFields.Read(DecisionRow(expiresIn: 10));
        Assert.True(fields.Get("finished", Started.AddSeconds(99)).HasValue);
        Assert.Equal("idle", fields.State(Started.AddSeconds(99)));
        Assert.Null(fields.Get("finished", Started.AddSeconds(100)));
        Assert.Equal("unknown", fields.State(Started.AddSeconds(100)));
        Assert.Null(fields.Get("finished", Started.AddSeconds(120)));
        Assert.Equal("unknown", fields.State(Started.AddSeconds(120)));
    }

    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task Decision_counts_separate_errored_unknown_and_idle_and_recheck_held_pages()
    {
        var error = """{"kind":"error","category":"quota","code":"quota","since":"2026-11-07T12:00:00Z"}""";
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started.AddSeconds(90));
        var rows = new[]
        { DecisionRow(age: 55), DecisionRow(age: 55, error: error), DecisionRow(quality: "partial"), DecisionRow(age: -5) }
            .Select((row, i) =>
            {
                var fields = row.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                fields["node"] = JsonSerializer.SerializeToElement($"n{i}");
                fields["name"] = JsonSerializer.SerializeToElement(i < 2 ? new string('a', 30_000) : null);
                return JsonSerializer.SerializeToElement(fields);
            }).ToArray();
        roster.Machines = [.. RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new
        {
            machine = "m2", online = true,
            record = new { epoch = "aaaaaaaaaaaaaaaa", seq = 1, at = clock.GetUtcNow(), sessions = rows },
        })]), new FleetMachine("zfuture", true, [], HasRegistryRecord: true,
            Order: ("aaaaaaaaaaaaaaaa", 1, clock.GetUtcNow().AddSeconds(65)))];
        var op = new FleetList(store, roster, clock, new AgentAuditLog(root));
        var chan = Hello(AgentProtocol.ScopeRead);
        var first = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body("""{"page":{"size":1},"include":"content"}""")), Web);
        Assert.Single(first.GetProperty("sessions").EnumerateArray());
        var counts = first.GetProperty("machines")[0].GetProperty("sessionsByState");
        Assert.Equal(1, counts.GetProperty("idle").GetInt32());
        Assert.Equal(1, counts.GetProperty("errored").GetInt32());
        Assert.Equal(2, counts.GetProperty("unknown").GetInt32());
        Assert.False(first.GetProperty("machines")[1].TryGetProperty("sessionsByState", out _));
        Assert.DoesNotContain("\"error\":", first.GetRawText());
        Assert.Equal("errored", DecisionFields(error: error, stateQuality: "partial").State(clock.GetUtcNow()));
        Assert.Equal("unknown", DecisionFields(error: error.Replace("\"quota\",\"since\"", "\"auth\",\"since\"", StringComparison.Ordinal)).State(clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(10));
        var cursor = first.GetProperty("page").GetProperty("next").GetString();
        Assert.NotNull(cursor);
        var next = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body(JsonSerializer.Serialize(new { page = new { cursor } }))), Web);
        Assert.Single(next.GetProperty("sessions").EnumerateArray());
        var expired = next.GetProperty("machines")[0].GetProperty("sessionsByState");
        Assert.Equal(0, expired.GetProperty("idle").GetInt32());
        Assert.Equal(0, expired.GetProperty("errored").GetInt32());
        Assert.Equal(4, expired.GetProperty("unknown").GetInt32());
        Assert.False(next.GetProperty("machines")[1].TryGetProperty("sessionsByState", out _));
        Assert.True(MessageBytes(next) <= 60_000);
        roster.Machines = roster.Machines.Select(m => m with { Truncated = true }).ToList();
        var incomplete = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body("{}")), Web);
        Assert.False(incomplete.GetProperty("machines")[0].TryGetProperty("sessionsByState", out _));
    }

    [Theory]
    [InlineData("build-box", "build-box")]
    [InlineData("  build box  ", "build box")]
    [InlineData("build-\u00e9", "build-\u00e9")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("line\nbreak", null)]
    [InlineData(42, null)]
    public void Parsing_preserves_only_valid_machine_names(object? input, string? expected)
    {
        var machine = JsonSerializer.SerializeToElement(Assert.Single(Frames(input)), Web);
        Assert.Equal(expected, machine.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("build\\u202Ebox", null)]
    [InlineData("build\\u200Bbox", null)]
    [InlineData("build\\uD800box", null)]
    [InlineData("build\\uDC00box", null)]
    [InlineData("\\u2028build-box", null)]
    [InlineData("build-box\\u2029", null)]
    [InlineData("build\\uD83D\\uDE80box", "build\U0001F680box")]
    public async Task Parsing_rejects_hidden_or_invalid_Unicode_but_keeps_valid_emoji_pairs(string escaped, string? expected)
    {
        var frame = Body($$$"""
            {"machine":"m2","name":"{{{escaped}}}","online":true,
             "record":{"sessions":[{"id":"s1","node":"n1","name":"my project","state":"working","since":"2026-11-07T12:00:00Z"}]}}
            """);
        roster.Machines = RelayFleetRoster.Parse([frame]).Select(m => m with { Id = Device, Sessions = m.Sessions.Select(s => s with { Node = Node }).ToList() }).ToList();
        var machine = JsonSerializer.SerializeToElement(Assert.Single(roster.Machines), Web);
        Assert.Equal(expected, machine.GetProperty("name").GetString());
        if (!OperatingSystem.IsWindows()) { return; }
        var chan = Hello(AgentProtocol.ScopeRead);
        var listed = JsonSerializer.SerializeToElement(await Op().HandleAsync(chan, Body("{}")), Web).GetProperty("sessions")[0];
        var found = JsonSerializer.SerializeToElement(await Op().FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node, machine = Device }))), Web).GetProperty("machines")[0];
        foreach (var projection in new[] { listed, found })
        {
            if (expected is null) { Assert.False(projection.TryGetProperty("machineName", out _)); }
            else { Assert.Equal(expected, projection.GetProperty("machineName").GetString()); }
        }
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void Parsing_accepts_the_machine_name_cap_but_never_truncates_an_overlong_name(int length, bool valid)
    {
        var name = new string('x', length);
        var machine = JsonSerializer.SerializeToElement(Assert.Single(Frames(name)), Web);
        Assert.Equal(valid ? name : null, machine.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("build-box", true, true)]
    [InlineData("build-box", false, false)]
    [InlineData(null, true, false)]
    [InlineData("", true, false)]
    [InlineData("line\nbreak", true, false)]
    [InlineData(42, true, false)]
    public async Task Listing_adds_only_machineName_from_the_registry_and_never_guesses_it(object? input, bool includeName, bool hasName)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = Frames(input, includeName);
        var reply = JsonSerializer.Serialize(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}")), Web);
        Assert.Equal(hasName
            ? ["machine", "machineName", "machineOnline", "node", "secondsInState", "since", "state"]
            : ["machine", "machineOnline", "node", "secondsInState", "since", "state"], Names(reply));
        if (hasName) { Assert.Contains("\"machineName\":\"build-box\"", reply); }
    }

    [Fact]
    public async Task Finding_carries_the_machine_display_name_without_changing_verification_or_optional_machine_filtering()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = RoutingFrames("build-box");
        var chan = Hello(AgentProtocol.ScopeRead);
        async Task<JsonElement> Find(string? machine) => JsonSerializer.SerializeToElement(
            await Op().FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node, machine }))), Web);
        var unsigned = await Find(Device);
        Assert.Equal("unverified", unsigned.GetProperty("result").GetString());
        Assert.Equal("build-box", unsigned.GetProperty("machines")[0].GetProperty("machineName").GetString());
        Assert.DoesNotContain("node", unsigned.GetRawText());
        roster.Machines = roster.Machines.Select(m => m with { Verified = true }).ToList();
        var verified = await Find(Device);
        Assert.Equal("found", verified.GetProperty("result").GetString());
        Assert.Equal("build-box", verified.GetProperty("session").GetProperty("machineName").GetString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find("build-box"));
        var named = await Find(null);
        Assert.Equal("found", named.GetProperty("result").GetString());
        Assert.Equal("build-box", named.GetProperty("session").GetProperty("machineName").GetString());
        var machine = roster.Machines[0];
        roster.Machines = [machine, machine with { Id = OtherDevice }];
        var ambiguous = await Find(null);
        Assert.Equal("ambiguous", ambiguous.GetProperty("result").GetString());
        Assert.All(ambiguous.GetProperty("candidates").EnumerateArray(), c => Assert.Equal("build-box", c.GetProperty("machineName").GetString()));
        roster.Machines = [machine with { Online = false }];
        Assert.Equal("refused: targetUnreachable", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Device))).Message);
        roster.Machines = RoutingFrames(null);
        Assert.False((await Find(Device)).GetProperty("machines")[0].TryGetProperty("machineName", out _));
    }

    [Fact]
    public async Task Duplicate_machine_display_names_do_not_merge_machines_or_change_find_pins_or_match_session_names()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var first = RoutingFrames("build-box")[0] with { Verified = true };
        roster.Machines = [first, first with { Id = OtherDevice, Sessions = [new FleetSession("agent_bridge_fedcba0987654321", "my project", "working", Started)] }];
        var chan = Hello(AgentProtocol.ScopeRead);
        var listed = JsonSerializer.SerializeToElement(await Op().HandleAsync(chan, Body("{}")), Web).GetProperty("sessions").EnumerateArray().ToList();
        Assert.Equal([Device, OtherDevice], listed.Select(s => s.GetProperty("machine").GetString()));
        Assert.All(listed, s => Assert.Equal("build-box", s.GetProperty("machineName").GetString()));
        foreach (var (pin, node) in new[] { (Device, Node), (OtherDevice, "agent_bridge_fedcba0987654321") })
        {
            var found = JsonSerializer.SerializeToElement(await Op().FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = node, machine = pin }))), Web);
            Assert.Equal("found", found.GetProperty("result").GetString());
            Assert.Equal(pin, found.GetProperty("session").GetProperty("machine").GetString());
            Assert.Equal(node, found.GetProperty("session").GetProperty("node").GetString());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Op().FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = "build-box", machine = Device }))));
    }

    [Fact]
    public async Task Each_accepted_call_is_audited_with_the_agents_principal()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}"));
        Assert.Equal([AgentProtocol.Principal("machine1", "sess-1")], audited);
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    public async Task A_machine_list_is_complete_only_when_online_and_untruncated(bool online, bool truncated, bool hasSessions, bool complete)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new
        {
            machine = "m2", online,
            record = new
            {
                truncated,
                sessions = hasSessions ? new[] { new { node = "n1", state = "idle", since = Started } } : [],
            },
        })]);
        var reply = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}")), Web);
        var machine = Assert.Single(reply.GetProperty("machines").EnumerateArray());
        Assert.True(machine.TryGetProperty("complete", out var value), "fleet.list machines must report complete");
        Assert.Equal(complete, value.GetBoolean());
        Assert.Equal(["complete", "machine", "state"], machine.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_online_machine_is_incomplete_until_a_registry_snapshot_arrives(bool knownFirst)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var known = Body("""{"known":[{"machine":"m2","name":"build-box","online":true}]}""");
        var pending = Body("""{"machine":"m2","online":true,"record":null}""");
        var chan = Hello(AgentProtocol.ScopeRead);
        var op = Op();
        async Task<JsonElement> List() => JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body("{}")), Web);
        foreach (var frames in new[] { new[] { known }, new[] { pending, known } })
        {
            roster.Machines = RelayFleetRoster.Parse(frames);
            var reply = await List();
            var machine = Assert.Single(reply.GetProperty("machines").EnumerateArray());
            Assert.Equal("online", machine.GetProperty("state").GetString());
            Assert.False(machine.GetProperty("complete").GetBoolean());
            Assert.Empty(reply.GetProperty("sessions").EnumerateArray());
        }
        var snapshot = Body("""{"machine":"m2","online":true,"record":{"truncated":false,"sessions":[]}}""");
        roster.Machines = RelayFleetRoster.Parse(knownFirst ? [known, snapshot] : [snapshot, known]);
        var received = await List();
        Assert.True(Assert.Single(received.GetProperty("machines").EnumerateArray()).GetProperty("complete").GetBoolean());
        Assert.Empty(received.GetProperty("sessions").EnumerateArray());
    }

    [Fact]
    public async Task A_read_reply_credential_is_accepted_and_the_local_api_routes_fleet_list()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var handler = LocalApi.Handler(null!, null!, null!, null, null, store, null, Op());
        var json = JsonSerializer.Serialize(await handler(Hello(AgentProtocol.ScopeReadReply), FleetList.Op, Body("{}")), Web);
        Assert.Contains("\"node\":\"n1\"", json);
        var bare = LocalApi.Handler(null!, null!, null!, null, null, store, null);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => bare(Hello(AgentProtocol.ScopeRead), FleetList.Op, Body("{}")));
        Assert.StartsWith("refused:", e.Message);
    }

    [Fact]
    public void Parsing_skips_a_frame_without_a_machine_and_lists_no_sessions_for_an_offline_machine()
    {
        var frames = new[]
        {
            """{"t":"registry","id":2,"name":"x","online":true,"record":null}""",
            """{"t":"registry","id":2,"machine":"off","online":false,"record":null}""",
            """{"t":"registry","id":2,"machine":"on","online":true,"record":{"sessions":[{"id":"a","node":"n","name":"p","state":"idle","since":"2026-11-07T12:00:00Z"}]}}""",
        }.Select(Body).ToList();
        var parsed = RelayFleetRoster.Parse(frames);
        Assert.Equal(["off", "on"], parsed.Select(m => m.Id));
        Assert.Empty(parsed[0].Sessions);
        Assert.Equal("idle", Assert.Single(parsed[1].Sessions).State);
    }

    [Fact]
    public async Task A_roster_with_no_relay_refuses_at_once()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => new RelayFleetRoster().ReadAsync(default));
        Assert.Contains("isn't connected to the relay", e.Message);
    }

    static IReadOnlyList<FleetMachine> ExpiredFrames(bool knownFirst = false)
    {
        var frames = new[]
        {
            """
            {"machine":"live","name":"build-box","online":true,"lastSeen":"2026-11-07T12:01:00Z",
             "record":{"sessions":[{"id":"s1","node":"n1","name":"my project","state":"working","since":"2026-11-07T12:00:00Z"}]}}
            """,
            """{"machine":"expired","online":false,"lastSeen":"2026-11-07T11:59:00Z","record":null}""",
            """
            {"known":[
              {"machine":"live","name":"old-name","online":true,"lastSeen":"2026-11-07T11:00:00Z"},
              {"machine":"expired","name":"quiet-box","online":true,"lastSeen":"2026-11-07T11:58:00Z"},
              {"machine":"gone","name":"offline-box","lastSeen":"2026-11-06T12:00:00Z"}]}
            """,
        }.Select(Body);
        return RelayFleetRoster.Parse(knownFirst ? frames.Reverse() : frames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Known_machines_without_registry_records_use_supplied_socket_liveness(bool online)
    {
        var frame = Body($$"""{"known":[{"machine":"connected","online":{{online.ToString().ToLowerInvariant()}}}]}""");
        var machine = Assert.Single(RelayFleetRoster.Parse([frame]));
        Assert.Equal(online, machine.Online);
        Assert.Empty(machine.Sessions);
        Assert.Null(machine.LastSeen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parsing_keeps_known_machines_without_duplicating_or_overriding_registry_liveness(bool knownFirst)
    {
        var parsed = ExpiredFrames(knownFirst).ToDictionary(m => m.Id);
        Assert.Equal(3, parsed.Count);
        Assert.True(parsed["live"].Online);
        Assert.Equal("build-box", parsed["live"].Name);
        Assert.Single(parsed["live"].Sessions);
        Assert.False(parsed["expired"].Online);
        Assert.Equal("quiet-box", parsed["expired"].Name);
        Assert.Empty(parsed["expired"].Sessions);
        Assert.False(parsed["gone"].Online);
        Assert.Empty(parsed["gone"].Sessions);
        Assert.All(parsed.Values, m => Assert.False(m.Verified));
        var expired = JsonSerializer.SerializeToElement(parsed["expired"], Web);
        Assert.Equal(Started.AddMinutes(-1), expired.GetProperty("lastSeen").GetDateTimeOffset());
        var gone = JsonSerializer.SerializeToElement(parsed["gone"], Web);
        Assert.Equal(Started.AddDays(-1), gone.GetProperty("lastSeen").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("\"not-a-time\"", typeof(FormatException))]
    [InlineData("42", typeof(InvalidOperationException))]
    public void Invalid_last_seen_is_refused_instead_of_inventing_machine_freshness(string value, Type error)
    {
        var frame = Body($$"""{"machine":"expired","online":false,"record":null,"lastSeen":{{value}}}""");
        Assert.Throws(error, () => RelayFleetRoster.Parse([frame]));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"include":"content","account":"other"}""")]
    public async Task Listing_retains_expired_machines_as_offline_with_last_seen_and_leaves_live_sessions_unchanged(string request)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = ExpiredFrames();
        var reply = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body(request)), Web);
        var machines = reply.GetProperty("machines").EnumerateArray().ToDictionary(m => m.GetProperty("machine").GetString()!);
        Assert.Equal(3, machines.Count);
        foreach (var id in new[] { "expired", "gone" })
        {
            var machine = machines[id];
            Assert.Equal("offline", machine.GetProperty("state").GetString());
            Assert.Equal(["complete", "lastSeen", "machine", "machineName", "state"], machine.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.False(machine.TryGetProperty("node", out _));
        }
        Assert.Equal(Started.AddMinutes(-1), machines["expired"].GetProperty("lastSeen").GetDateTimeOffset());
        Assert.Equal("quiet-box", machines["expired"].GetProperty("machineName").GetString());
        Assert.Equal("online", machines["live"].GetProperty("state").GetString());
        Assert.Equal(Started.AddMinutes(1), machines["live"].GetProperty("lastSeen").GetDateTimeOffset());
        var session = Assert.Single(reply.GetProperty("sessions").EnumerateArray());
        Assert.Equal("live", session.GetProperty("machine").GetString());
        Assert.Equal("working", session.GetProperty("state").GetString());
        Assert.True(session.GetProperty("machineOnline").GetBoolean());
        Assert.Equal(90, session.GetProperty("secondsInState").GetInt64());
        Assert.Equal(request.Contains("content"), session.TryGetProperty("name", out _));
        Assert.DoesNotContain("other", reply.GetRawText());
        roster.Machines = ExpiredFrames(knownFirst: true);
        var reordered = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body(request)), Web);
        Assert.Equal(reply.GetProperty("machines").GetRawText(), reordered.GetProperty("machines").GetRawText());
    }

    [Fact]
    public async Task Listing_a_machine_without_last_seen_never_invents_a_time_or_changes_find_results()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = RoutingFrames("build-box");
        var chan = Hello(AgentProtocol.ScopeRead);
        var op = Op();
        var before = JsonSerializer.Serialize(await op.FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node }))), Web);
        var reply = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body("{}")), Web);
        Assert.False(Assert.Single(reply.GetProperty("machines").EnumerateArray()).TryGetProperty("lastSeen", out _));
        Assert.Equal(before, JsonSerializer.Serialize(await op.FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node }))), Web));
        roster.Machines = ExpiredFrames();
        Assert.Equal("refused: coverageUnknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node }))))).Message);
    }

    [Theory]
    [InlineData("{}",
        """[{"machine":"m2","node":"n1","state":"working","since":"2026-11-07T12:00:00+00:00","secondsInState":90,"machineOnline":true,"machineName":"build-box"}]""")]
    [InlineData("""{"include":"content"}""",
        """[{"machine":"m2","node":"n1","state":"working","since":"2026-11-07T12:00:00+00:00","secondsInState":90,"machineOnline":true,"name":"my project","machineName":"build-box"}]""")]
    public async Task Adding_machine_rows_keeps_the_legacy_sessions_bytes_unchanged(string request, string legacy)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = Frames("build-box");
        var reply = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body(request)), Web);
        Assert.Equal(legacy, reply.GetProperty("sessions").GetRawText());
    }

    [Theory]
    [InlineData(true, "unverified")]
    [InlineData(false, "offline")]
    public async Task Known_metadata_never_fills_a_missing_display_name_in_legacy_session_or_find_replies(bool online, string result)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = RelayFleetRoster.Parse(new[]
        {
            JsonSerializer.SerializeToElement(new
            {
                machine = Device, online,
                record = new { sessions = new[] { new { node = Node, name = "my project", state = "working", since = Started } } },
            }),
            Body(JsonSerializer.Serialize(new { known = new[] { new { machine = Device, name = "old-name", lastSeen = Started.AddHours(-1) } } })),
        });
        var chan = Hello(AgentProtocol.ScopeRead);
        var op = Op();
        var reply = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body("{}")), Web);
        var legacy = $$"""[{"machine":"{{Device}}","node":"{{Node}}","state":"working","since":"2026-11-07T12:00:00+00:00","secondsInState":90,"machineOnline":{{online.ToString().ToLowerInvariant()}}{{(online ? "" : ",\"stale\":true")}}}]""";
        Assert.Equal(legacy, reply.GetProperty("sessions").GetRawText());
        if (!online) { Assert.DoesNotContain("old-name", (await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node }))))).Message); return; }
        var found = JsonSerializer.SerializeToElement(await op.FindAsync(chan, Body(JsonSerializer.Serialize(new { sessionId = Node }))), Web);
        Assert.Equal(result, found.GetProperty("result").GetString());
        Assert.False(found.GetProperty("machines")[0].TryGetProperty("machineName", out _));
    }

    static string[] Names(string json) =>
        JsonDocument.Parse(json).RootElement.GetProperty("sessions")[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Fleet_list_asks_the_roster_for_a_fresh_read_only_when_the_caller_says_fresh_and_never_leaves_it_set()
    {
        if (!OperatingSystem.IsWindows()) { return; } // the op is Windows-only, as in every test here
        var op = Op(); var chan = Hello(AgentProtocol.ScopeRead);
        await op.HandleAsync(chan, Body("{}"));
        await op.HandleAsync(chan, Body("""{"fresh":true}"""));
        await op.HandleAsync(chan, Body("""{"fresh":"yes"}"""));
        await op.HandleAsync(chan, Body("{}"));
        Assert.Equal([false, true, false, false], roster.SeenFresh);
        Assert.False(RegistryReads.FreshRequested);
    }

    sealed class Roster : IScopedFleetRoster
    {
        public IReadOnlyList<FleetMachine>? Machines { get; set; }
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) =>
            Task.FromResult(Machines ?? [new FleetMachine("m2", true, [new FleetSession("n1", "my project", "working", Started)])]);
        public List<bool> SeenFresh { get; } = [];
        public Func<Func<object>, object>? Completion { get; set; }
        public async Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) { SeenFresh.Add(RegistryReads.FreshRequested); return new("account-a", await ReadAsync(ct)) { Completion = Completion }; }
    }

    sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Every timestamp read moves the clock one step, so each stage of a call takes a known time.
    sealed class SteppingTime(DateTimeOffset now, TimeSpan step) : TimeProvider
    {
        long ticks;
        public override DateTimeOffset GetUtcNow() => now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks += step.Ticks;
    }

    [Fact]
    public async Task A_roster_read_writes_no_audit_row_and_needs_no_writable_audit()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = Frames("build-box");
        var op = new FleetList(store, roster, new FixedTime(Started.AddSeconds(90)), new AgentAuditLog(root, maxBytes: 0))
        { AuditFleetList = audited.Add, LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };
        var chan = Hello(AgentProtocol.ScopeRead);
        Assert.NotNull(await op.HandleAsync(chan, Body("{}")));
        try { await op.FindAsync(chan, Body("""{"sessionId":"agent_bridge_0123456789abcdef"}""")); }
        catch (InvalidOperationException e) { Assert.DoesNotContain("audit", e.Message, StringComparison.OrdinalIgnoreCase); }
        Assert.Equal(2, audited.Count);
        var folder = Path.Combine(root, AgentAuditLog.FolderName);
        Assert.Empty(Directory.Exists(folder) ? Directory.GetFiles(folder, "*.jsonl", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task A_slow_listing_logs_its_stage_timings_once_per_window_and_no_identity_or_content()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = Frames("build-box");
        var said = new List<string>();
        var op = new FleetList(store, roster, new SteppingTime(Started.AddSeconds(90), TimeSpan.FromMilliseconds(100)), new AgentAuditLog(root, log: said.Add));
        var chan = Hello(AgentProtocol.ScopeRead);
        await op.HandleAsync(chan, Body("""{"include":"content"}"""));
        await op.HandleAsync(chan, Body("""{"page":{}}"""));
        var line = Assert.Single(said, l => l.StartsWith("fleet.list slow:", StringComparison.Ordinal));
        Assert.Matches(@"^fleet\.list slow: total=\d+ms authorize=100ms read=100ms project=100ms complete=100ms mode=list ok held=0$", line);
        foreach (var secret in new[] { "build-box", "my project", "sess-1", "launch-1", "machine1" }) { Assert.DoesNotContain(secret, line); }
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public TaskCompletionSource Gone { get; } = new();
        public Task Closed => Gone.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
