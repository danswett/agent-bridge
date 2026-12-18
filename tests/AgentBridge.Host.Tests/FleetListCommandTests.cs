using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetListCommandTests
{
    const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    static object Machine(string id, bool complete = true) => new { machine = id, state = "online", machineName = "VM", complete };
    static object Session(string id, string? name = "SG Lead", string state = "idle", bool online = true, bool stale = false) =>
        name is null ? new { machine = id, node = "agent_bridge_1234567890abcdef", state, machineOnline = online, stale } :
        new { machine = id, node = "agent_bridge_1234567890abcdef", name, state, machineOnline = online, stale };
    static JsonElement Page(object[] sessions, object[] machines, int index = 0, int count = 1, int? rows = null, string snapshot = "fixture") =>
        Json(new { sessions, machines, page = new { snapshot, index, count, rows = rows ?? sessions.Length, next = index + 1 < count ? "next" : null } });

    [Theory, InlineData(false), InlineData(true)]
    public async Task Listing_reads_all_pages_once_and_keeps_empty_machines(bool json)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var calls = new List<string>();
        var pages = 0;
        var args = json ? new[] { "fleet", "list", "--json" } : ["fleet", "list"];
        var code = await FleetListCommands.ExecuteAsync(args, output, error, "fixture-token", (op, data) =>
        {
            calls.Add(op);
            if (op != "fleet.list") { return Task.FromResult(Json(new { })); }
            var body = Json(data!);
            Assert.Equal("content", body.GetProperty("include").GetString());
            var page = body.GetProperty("page");
            if (pages++ == 0) { Assert.False(page.TryGetProperty("cursor", out _)); }
            else { Assert.Equal("next", page.GetProperty("cursor").GetString()); }
            return Task.FromResult(Page([Session(A, name: null)], [Machine(A), Machine(B)], pages - 1, 2, 2));
        });
        Assert.Equal(0, code); Assert.Empty(error.ToString());
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.list", "fleet.list" }, calls);
        Assert.Contains(B, output.ToString());
        if (json)
        {
            var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, lines.Length);
            using var first = JsonDocument.Parse(lines[0]); using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal(2, first.RootElement.GetProperty("sessions").GetArrayLength());
            Assert.Empty(second.RootElement.GetProperty("sessions").EnumerateArray());
        }
    }

    [Theory]
    [InlineData(false, false), InlineData(true, false)]
    [InlineData(false, true), InlineData(true, true)]
    public async Task Only_the_first_fleet_response_may_omit_page_metadata(bool find, bool later)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var pages = 0;
        Task<JsonElement> Request(string op, object? _)
        {
            if (op != "fleet.list") { return Task.FromResult(Json(new { })); }
            pages++;
            return Task.FromResult(later && pages == 1 ? Page([], [Machine(A)], count: 2, rows: 1)
                : Json(new { sessions = new[] { Session(A) }, machines = new[] { Machine(A) } }));
        }
        var code = find
            ? await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--name", "SG Lead", "--json"], output, error, "fixture-token", Request)
            : await FleetListCommands.ExecuteAsync(["fleet", "list", "--json"], output, error, "fixture-token", Request);
        Assert.Equal(later ? 6 : 0, code);
        Assert.Equal(later ? 2 : 1, pages);
        if (later)
        {
            Assert.Equal("error", JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("result").GetString());
            Assert.DoesNotContain("SG Lead", output.ToString()); Assert.NotEmpty(error.ToString());
        }
        else { Assert.Contains("SG Lead", output.ToString()); Assert.Contains(A, output.ToString()); Assert.Empty(error.ToString()); }
    }

    [Theory]
    [InlineData("SG Lead", null, 4, 2)]
    [InlineData("SG Lead", A, 0, 1)]
    [InlineData("sg lead", null, 3, 0)]
    [InlineData("SG L", null, 3, 0)]
    public async Task Names_are_exact_and_ambiguity_lists_all_live_candidates(string name, string? machine, int expected, int matches)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var args = new List<string> { "sessions", "find", "--name", name, "--json" };
        if (machine is not null) { args.AddRange(["--machine", machine]); }
        var pages = 0;
        var code = await SessionsFindCommands.ExecuteAsync(args, output, error, "fixture-token", (op, _) =>
        {
            Assert.Contains(op, new[] { "hello", "agent.hello", "fleet.list" });
            return Task.FromResult(op == "fleet.list"
                ? Page(pages++ == 0 ? [Session(A, state: "errored"), Session(A, state: "dead"), Session(A, stale: true), Session(A, online: false), Session(A, name: null)] : [Session(B)],
                    [Machine(A), Machine(B)], pages - 1, 2, 6) : Json(new { }));
        });
        Assert.Equal(expected, code);
        using var document = JsonDocument.Parse(output.ToString());
        var result = document.RootElement;
        Assert.Equal(expected switch { 0 => "found", 3 => "notFound", _ => "ambiguous" }, result.GetProperty("result").GetString());
        var candidates = expected switch
        {
            0 => new[] { result.GetProperty("session") },
            4 => result.GetProperty("candidates").EnumerateArray().ToArray(),
            _ => []
        };
        Assert.Equal(matches, candidates.Length);
        foreach (var candidate in candidates) { Assert.Equal(name, candidate.GetProperty("name").GetString()); }
        if (expected == 4) { Assert.Contains(A, output.ToString()); Assert.Contains(B, output.ToString()); Assert.Contains("ambiguous", error.ToString()); }
    }

    [Theory, InlineData(false, 5), InlineData(true, 6)]
    public async Task Incomplete_or_changed_snapshots_never_emit_a_unique_name(bool changed, int expected)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var pages = 0;
        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--name", "SG Lead"], output, error, "fixture-token",
            (op, _) => Task.FromResult(op == "fleet.list" ? Page([Session(A)], [Machine(A, complete: changed)],
                pages++, changed ? 2 : 1, changed ? 2 : 1, changed && pages == 2 ? "other" : "fixture") : Json(new { })));
        Assert.Equal(expected, code); Assert.Empty(output.ToString()); Assert.NotEmpty(error.ToString());
    }

    [Theory, Trait("Category", "Network")]
    [InlineData("0.1.10000.0", true)]
    [InlineData("0.1.10000.0", true, true, true)]
    [InlineData("0.1.10000.0", true, false, true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("invalid", true)]
    [InlineData(42, true)]
    [InlineData("999999999999.0.0", true)]
    [InlineData(null, false)]
    public async Task Listing_uses_the_connected_fake_hosts_build_through_the_real_hello_adapter(object? version, bool json, bool sourceDev = false, bool releaseCli = false)
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.Combine(f.Root, "default"));
        using var output = new StringWriter(); using var error = new StringWriter();
        var known = version is "0.1.10000.0";
        var machine = new Dictionary<string, object> { ["id"] = A, ["dev"] = sourceDev };
        if (version is not null) { machine["hostVersion"] = version; }
        await using var server = LocalServer.Start(LocalEndpoint.For(Path.Combine(f.Root, "default")), (_, op, _) =>
            Task.FromResult<object?>(op switch
            {
                Ops.Hello => new { protocol = ProtocolJson.Version, machine },
                "fleet.list" => Page([], [new { machine = B, state = "online", complete = true,
                    health = new { hostVersion = new { value = "0.1.9999.0", observedAt = DateTimeOffset.UtcNow } } }]),
                _ => new { }
            }));
        Assert.Equal(0, await FleetListCommands.RunAsync(json ? ["fleet", "list", "--json"] : ["fleet", "list"], f.Root, output, error,
            endpoint => LocalClient.ConnectAsync(endpoint), "fixture-token", localMinimum: releaseCli ? "0.1.0" : null));
        var dev = sourceDev || !releaseCli && AgentBridge.Host.Fleet.FleetHostBuild.LocalDev;
        var minimum = dev ? "unknown" : known ? "0.1.10000.0" : AgentBridge.Host.Fleet.FleetHostBuild.LocalVersion;
        if (json)
        {
            using var row = JsonDocument.Parse(output.ToString());
            Assert.Equal(dev ? "unknown" : known ? "outdated" : "compatible", row.RootElement.GetProperty("buildStatus").GetString());
            Assert.Equal(minimum, row.RootElement.GetProperty("minimumHostVersion").GetString());
        }
        else { Assert.Contains("minimum=" + minimum, output.ToString()); Assert.Contains(B, output.ToString()); }
        if (dev) { Assert.Contains("release build baseline unknown", error.ToString()); }
        else if (known) { Assert.Empty(error.ToString()); }
        if (!known) { Assert.Contains("source host build unknown", error.ToString()); Assert.Contains(minimum, error.ToString()); }
        if (dev || !known) { Assert.Contains($"host={A}; observed={(version is string { Length: > 0 } ? version : "unknown")}; minimum={minimum}", error.ToString()); }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Listing_marks_old_current_and_unknown_host_builds_in_text_and_json(bool dev)
    {
        foreach (var json in new[] { false, true })
        {
            using var output = new StringWriter(); using var error = new StringWriter();
            var now = DateTimeOffset.UtcNow;
            object Row(string id, string? version) => new
            {
                machine = id,
                machineName = "fake-host",
                state = "online",
                complete = true,
                health = version is null ? null : new { hostVersion = new { value = version, observedAt = now } }
            };
            var code = await FleetListCommands.ExecuteAsync(json ? ["fleet", "list", "--json"] : ["fleet", "list"],
                output, error, "fixture-token", (op, _) => Task.FromResult(op switch
                {
                    "hello" => Json(new { machine = new { id = A, hostVersion = "0.1.10000.0", dev } }),
                    "fleet.list" => Page([], [Row(A, "0.1.9999.0"), Row(B, "0.1.10000.0"), Row(new string('c', 32), null)]),
                    _ => Json(new { })
                }), localMinimum: "0.1.0");
            Assert.Equal(0, code);
            if (dev) { Assert.Contains($"release build baseline unknown (development source host or CLI); host={A}; observed=0.1.10000.0; minimum=unknown", error.ToString()); }
            else { Assert.Empty(error.ToString()); }
            if (json)
            {
                var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line)).ToArray();
                try
                {
                    Assert.Equal(dev ? "unknown" : "outdated", rows[0].RootElement.GetProperty("buildStatus").GetString());
                    Assert.Equal("0.1.9999.0", rows[0].RootElement.GetProperty("hostVersion").GetString());
                    Assert.Equal(dev ? "unknown" : "0.1.10000.0", rows[0].RootElement.GetProperty("minimumHostVersion").GetString());
                    Assert.Equal(dev ? "unknown" : "compatible", rows[1].RootElement.GetProperty("buildStatus").GetString());
                    Assert.Equal("unknown", rows[2].RootElement.GetProperty("buildStatus").GetString());
                }
                finally { foreach (var row in rows) { row.Dispose(); } }
            }
            else
            {
                Assert.Contains("0.1.9999.0\t" + (dev ? "unknown" : "outdated"), output.ToString());
                Assert.Contains("0.1.10000.0\t" + (dev ? "unknown" : "compatible"), output.ToString());
                Assert.Contains("unknown\tunknown", output.ToString());
                Assert.Contains("minimum=" + (dev ? "unknown" : "0.1.10000.0"), output.ToString());
            }
        }
    }

    // #7660 follow-up: FleetHostBuild.Read's online check applies to the CLI too; an offline row's health shows no build or channel/arch.
    [Fact]
    public async Task Listing_shows_build_channel_and_arch_only_for_an_online_machine()
    {
        foreach (var json in new[] { false, true })
        {
            using var output = new StringWriter(); using var error = new StringWriter();
            var now = DateTimeOffset.UtcNow;
            object Row(string id, string state) => new
            {
                machine = id, state, complete = state == "online",
                health = new
                {
                    hostVersion = new { value = "0.1.10000.0", observedAt = now },
                    hostChannel = new { value = "release", observedAt = now },
                    hostArch = new { value = "arm64", observedAt = now },
                }
            };
            Assert.Equal(0, await FleetListCommands.ExecuteAsync(json ? ["fleet", "list", "--json"] : ["fleet", "list"],
                output, error, "fixture-token", (op, _) => Task.FromResult(op switch
                {
                    "hello" => Json(new { machine = new { id = A, hostVersion = "0.1.10000.0", dev = false } }),
                    "fleet.list" => Page([], [Row(A, "online"), Row(B, "offline")]),
                    _ => Json(new { })
                }), localMinimum: "0.1.0"));
            var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            if (json)
            {
                using var on = JsonDocument.Parse(lines[0]); using var off = JsonDocument.Parse(lines[1]);
                Assert.Equal(("0.1.10000.0", "compatible"), (on.RootElement.GetProperty("hostVersion").GetString(), on.RootElement.GetProperty("buildStatus").GetString()));
                Assert.Equal("unknown", off.RootElement.GetProperty("buildStatus").GetString());
                Assert.False(off.RootElement.TryGetProperty("hostVersion", out var v) && v.ValueKind == JsonValueKind.String);
            }
            else
            {
                Assert.EndsWith("\t0.1.10000.0\tcompatible\tminimum=0.1.10000.0\trelease/arm64", lines[0]);
                Assert.EndsWith("\toffline\tunknown\tunknown\tminimum=0.1.10000.0", lines[1]);
            }
        }
    }

    [Fact]
    public async Task Listing_reports_refusals_and_rejects_bad_flags_before_connecting()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(5, await FleetListCommands.ExecuteAsync(["fleet", "list", "--json"], output, error, "fixture-token",
            (op, _) => op == "fleet.list" ? throw new HostErrorException("refused: off: killed") : Task.FromResult(Json(new { }))));
        Assert.Contains("killed", error.ToString());
        Assert.Equal(2, await FleetListCommands.RunAsync(["fleet", "list", "--json", "--json"], Path.GetTempPath(), output, error,
            _ => throw new Exception("must not connect")));
    }
}
