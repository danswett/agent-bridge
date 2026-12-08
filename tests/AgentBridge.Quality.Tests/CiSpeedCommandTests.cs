using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

[Collection("CI speed console")]
public sealed class CiSpeedCommandTests
{
    const string Runs = """
        {"workflow_runs":[
          {"id":1,"status":"completed","conclusion":"failure","run_attempt":2,
           "created_at":"2026-11-24T07:59:00Z","run_started_at":"2026-11-24T08:01:00Z","updated_at":"2026-11-24T08:29:00Z"},
          {"id":2,"status":"queued","conclusion":null,"created_at":"2026-11-24T08:30:00Z","run_started_at":null,"updated_at":null}
        ]}
        """;
    const string Jobs = """
        {"1":[
          {"name":"product (ubuntu-latest)","created_at":"2026-11-24T08:01:00Z","started_at":"2026-11-24T08:04:00Z","completed_at":"2026-11-24T08:19:00Z"},
          {"name":"quality-gate","created_at":"2026-11-24T08:19:00Z","started_at":"2026-11-24T08:19:00Z","completed_at":"2026-11-24T08:20:00Z"}
        ]}
        """;

    [Fact]
    public void Offline_command_reuses_both_clocks_queue_attempt_and_Pacific_day()
    {
        var result = Report();
        Assert.Equal(2, result["sampledRuns"]!.GetValue<int>());
        Assert.Equal(1, result["running"]!.GetValue<int>());
        Assert.Equal(1, result["red"]!.GetValue<int>());
        Assert.Equal(1, result["reruns"]!.GetValue<int>());
        var row = Assert.Single(result["rows"]!.AsArray())!;
        Assert.Equal(21, row["gateFromCreated"]!.GetValue<double>());
        Assert.Equal(19, row["gateFromStarted"]!.GetValue<double>());
        Assert.Equal(28, row["full"]!.GetValue<double>());
        Assert.Equal(3, row["queue"]!.GetValue<double>());
        Assert.Equal("2026-11-23", row["day"]!.GetValue<string>());
        Assert.Equal(2, row["attempt"]!.GetValue<int>());
        Assert.Equal(100, result["redPercent"]!.GetValue<double>());
    }

    [Fact]
    public void Window_and_custom_gate_are_forwarded_to_the_evaluator()
    {
        var window = Report(extra: ["--runs", "1"]);
        Assert.Equal(1, window["sampledRuns"]!.GetValue<int>());
        Assert.Empty(window["rows"]!.AsArray());
        var product = Report(extra: ["--gate-pattern", "^product"]);
        Assert.Equal(20, product["gateFromCreated"]!["median"]!.GetValue<double>());
        Assert.Equal(18, product["gateFromStarted"]!["p90"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"1":null}""")]
    public void Missing_or_null_jobs_remain_unread_not_known_empty(string jobs)
    {
        var result = Report(jobs: jobs);
        Assert.Equal(1, result["unread"]!.GetValue<int>());
        Assert.Empty(result["rows"]!.AsArray());
        Assert.Null(result["gateFromCreated"]);
    }

    [Fact]
    public void Known_empty_and_unfinished_jobs_keep_null_measurements()
    {
        Assert.Equal(0, Report(jobs: """{"1":[]}""")["unread"]!.GetValue<int>());
        var jobs = JsonNode.Parse(Jobs)!;
        jobs["1"]![0]!["completed_at"] = null;
        var row = Assert.Single(Report(jobs: jobs.ToJsonString())["rows"]!.AsArray())!;
        Assert.Null(row["gateFromCreated"]);
        Assert.Null(row["gateFromStarted"]);
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("^(product|quality-gate)( \\(|$)", 100, "pinned")]
    [InlineData("^absent$", 1, "pinned")]
    [InlineData("^(product|quality-gate)( \\(|$)", 100, "full")]
    [InlineData("^product", 100, "full")]
    [InlineData("^product", 100, "midpoint")]
    public async Task Summary_and_both_CSV_files_match_the_pinned_legacy_fixture(string pattern, int count, string fixture)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var runs = Path.Combine(folder, "runs.json");
            var jobs = Path.Combine(folder, "jobs.json");
            // One red in sixteen is 6.25%: the script prints the raw overall ratio (6.3%) but rounded days (6.2%).
            var midpoint = Enumerable.Range(1, 16).ToArray();
            if (fixture == "midpoint")
            {
                File.WriteAllText(runs, JsonSerializer.Serialize(new
                {
                    workflow_runs = midpoint.Select(i => new
                    {
                        id = i,
                        status = "completed",
                        conclusion = i == 1 ? "failure" : "success",
                        created_at = $"2026-11-24T20:{i:00}:00Z",
                        run_started_at = $"2026-11-24T20:{i:00}:00Z",
                        updated_at = $"2026-11-24T20:{i:00}:00Z"
                    })
                }));
                File.WriteAllText(jobs, JsonSerializer.Serialize(midpoint.ToDictionary(i => i.ToString(), _ => Array.Empty<object>())));
            }
            else
            {
                var full = fixture == "full";
                File.WriteAllText(runs, full ? JsonSerializer.Serialize(new
                {
                    workflow_runs = CiSpeedTests.Runs.Select(r => new
                    {
                        id = r.Id,
                        status = r.Status,
                        conclusion = r.Conclusion,
                        created_at = r.Created,
                        run_started_at = r.Started,
                        updated_at = r.Updated,
                        run_attempt = r.Attempt
                    })
                }) : Runs);
                File.WriteAllText(jobs, full ? JsonSerializer.Serialize(CiSpeedTests.Jobs.ToDictionary(
                    p => p.Key.ToString(), p => p.Value.Select(j => new
                    {
                        name = j.Name,
                        created_at = j.Created,
                        started_at = j.Started,
                        completed_at = j.Completed
                    }))) : Jobs);
            }
            var script = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "ci-speed.ps1");
            var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-File", script,
                "-RunsFile", runs, "-JobsFile", jobs, "-GatePattern", pattern,
                "-Runs", count.ToString(), "-Csv", Path.Combine(folder, "legacy.csv"),
                "-DaysCsv", Path.Combine(folder, "legacy-days.csv")])
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var legacy = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                throw;
            }
            Assert.True(process.ExitCode == 0, await error);
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["ci-speed", "--runs-file", runs, "--jobs-file", jobs,
                "--format", "summary", "--gate-pattern", pattern, "--runs", count.ToString(),
                "--csv", Path.Combine(folder, "native.csv"), "--days-csv", Path.Combine(folder, "native-days.csv")], output));
            Assert.Equal(await legacy, output.ToString());
            foreach (var suffix in new[] { ".csv", "-days.csv" })
                Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "legacy" + suffix)),
                    File.ReadAllBytes(Path.Combine(folder, "native" + suffix)));
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void CSV_preserves_nulls_and_quotes_without_changing_default_JSON()
        => WithFiles(Runs, """{"1":[{"name":"product \"quoted\", name"}]}""", (r, j) =>
        {
            var csv = Path.Combine(Path.GetDirectoryName(r)!, "runs.csv");
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j,
                "--gate-pattern", "^product", "--csv", csv], output));
            Assert.Equal(1, JsonNode.Parse(output.ToString())!["red"]!.GetValue<int>());
            var lines = File.ReadAllLines(csv);
            Assert.Equal("\"run_id\",\"created_at\",\"day\",\"conclusion\",\"attempt\",\"gate_jobs\",\"gate_names\","
                + "\"gate_from_created_min\",\"gate_from_started_min\",\"full_min\",\"queue_min\"", lines[0]);
            Assert.Equal("\"1\",\"2026-11-24T07:59:00Z\",\"2026-11-23\",\"failure\",\"2\",\"1\","
                + "\"product \"\"quoted\"\", name\",,,\"28\",", lines[1]);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CSV_destinations_cannot_overwrite_snapshots_or_each_other(bool sameOutput)
        => WithFiles(Runs, Jobs, (r, j) =>
        {
            using var output = new StringWriter();
            var csv = sameOutput ? Path.Combine(Path.GetDirectoryName(r)!, "runs.csv") : r;
            Assert.Throws<ArgumentException>(() => Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j,
                "--csv", csv, "--days-csv", csv], output));
            Assert.Equal(Runs, File.ReadAllText(r));
            Assert.Equal(Jobs, File.ReadAllText(j));
            Assert.Equal("", output.ToString());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Linked_or_existing_CSV_destinations_are_refused_not_overwritten(bool linkSnapshot)
        => WithFiles(Runs, Jobs, (r, j) =>
        {
            var folder = Path.GetDirectoryName(r)!;
            var first = Path.Combine(folder, "a.csv");
            var second = Path.Combine(folder, "b.csv");
            if (linkSnapshot) first = r;
            else File.WriteAllText(first, "retained");
            HardLink(first, second);
            var original = File.ReadAllText(first);
            using var output = new StringWriter();
            var error = Assert.Throws<IOException>(() => Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j,
                "--format", "summary", .. linkSnapshot ? new[] { "--csv", second } : ["--csv", first, "--days-csv", second]], output));
            Assert.StartsWith("Cannot write CI-speed CSV", error.Message);
            Assert.Equal(original, File.ReadAllText(first));
            Assert.Equal(original, File.ReadAllText(second));
            Assert.Equal("", output.ToString());
        });

    static void HardLink(string target, string link)
    {
        if (!(OperatingSystem.IsWindows() ? CreateHardLinkW(link, target, 0) : HardLinkUnix(target, link) == 0))
            throw new IOException($"Cannot create hard link '{link}': {Marshal.GetLastPInvokeError()}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLinkW(string link, string target, nint security);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    static extern int HardLinkUnix(string target, string link);

    [Fact]
    public void Invalid_evidence_leaves_requested_CSV_files_untouched()
        => WithFiles("{", Jobs, (r, j) =>
        {
            var csv = Path.Combine(Path.GetDirectoryName(r)!, "runs.csv");
            File.WriteAllText(csv, "retained");
            using var output = new StringWriter();
            Assert.Throws<FormatException>(() => Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j, "--csv", csv], output));
            Assert.Equal("retained", File.ReadAllText(csv));
            Assert.Equal("", output.ToString());
        });

    [Fact]
    public void CSV_write_failure_does_not_emit_a_successful_report()
        => WithFiles(Runs, Jobs, (r, j) =>
        {
            using var output = new StringWriter();
            var error = Assert.Throws<IOException>(() => Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j,
                "--format", "summary", "--csv", Path.GetDirectoryName(r)!], output));
            Assert.StartsWith("Cannot write CI-speed CSV", error.Message);
            Assert.Equal("", output.ToString());
        });

    [Theory]
    [InlineData("{", "{}")]
    [InlineData("[]", "{}")]
    [InlineData("""{"workflow_runs":null}""", "{}")]
    [InlineData("""{"workflow_runs":[null]}""", "{}")]
    [InlineData(Runs, "[]")]
    [InlineData(Runs, """{"1":{}}""")]
    [InlineData(Runs, """{"1":[null]}""")]
    [InlineData(Runs, """{"1":[{"name":42}]}""")]
    [InlineData(Runs, """{"1":[{"name":"product","completed_at":"bad"}]}""")]
    public void Malformed_evidence_is_refused_without_partial_report(string runs, string jobs)
        => WithFiles(runs, jobs, (r, j) =>
        {
            using var output = new StringWriter();
            Assert.Throws<FormatException>(() => Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j], output));
            Assert.Equal("", output.ToString());
        });

    [Theory]
    [InlineData("""{"1":{}}""", "Each known jobs entry must be an array.", false)]
    [InlineData("""{"1":[{"name":"quality-gate","completed_at":"bad"}]}""", "completed_at must be an ISO8601 timestamp with UTC or an offset.", false)]
    [InlineData("""{"1":[{"name":"quality-gate","started_at":"2026-11-24T08:19:00"}]}""", "started_at must be an ISO8601 timestamp with UTC or an offset.", false)]
    [InlineData("""{"3":[{"name":"quality-gate","completed_at":"bad"}]}""", "completed_at must be an ISO8601 timestamp with UTC or an offset.", false)]
    [InlineData("""{"jobs":[]}""", "Each jobs key must be a positive numeric run ID.", false)]
    [InlineData("""{"0":[]}""", "Each jobs key must be a positive numeric run ID.", false)]
    [InlineData("""{"-1":[]}""", "Each jobs key must be a positive numeric run ID.", false)]
    [InlineData("""{"9223372036854775808":[]}""", "Each jobs key must be a positive numeric run ID.", false)]
    [InlineData("""{"01":[]}""", "Each jobs key must be a positive numeric run ID.", false)]
    [InlineData("""{"1":[{"name":"quality-gate"}],"01":[]}""", "Each jobs key must be a positive numeric run ID.", false)]
    [InlineData(Jobs, "Invalid CI-speed snapshot JSON.", true)]
    [InlineData("""{"1":[{"name":"quality-gate"}],"1":[]}""", "Invalid CI-speed snapshot JSON.", false)]
    [InlineData("""{"1":[{"name":"quality-gate"}],"1":null}""", "Invalid CI-speed snapshot JSON.", false)]
    [InlineData("""{"1":[{"name":"quality-gate","name":"other"}]}""", "Invalid CI-speed snapshot JSON.", false)]
    [InlineData("""{"1":[{"name":"quality-gate"}],"\u0031":[]}""", "Invalid CI-speed snapshot JSON.", false)]
    public void Invalid_supplied_evidence_exit_two_without_output_regardless_of_window(string jobs, string diagnostic, bool duplicateConclusion)
        => WithFiles(duplicateConclusion
            ? Runs.Replace("\"conclusion\":\"failure\"", "\"conclusion\":\"failure\",\"conclusion\":\"success\"")
            : Runs, jobs, (r, j) =>
        {
            var savedError = Console.Error;
            var savedOutput = Console.Out;
            try
            {
                foreach (var count in new[] { "1", "2" })
                {
                    using var output = new StringWriter();
                    using var error = new StringWriter();
                    Console.SetOut(output);
                    Console.SetError(error);
                    Assert.Equal(2, Program.Main(["ci-speed", "--runs-file", r, "--jobs-file", j, "--runs", count]));
                    Assert.Equal("agent-bridge-quality: " + diagnostic + Environment.NewLine, error.ToString());
                    Assert.Equal("", output.ToString());
                }
            }
            finally
            {
                Console.SetError(savedError);
                Console.SetOut(savedOutput);
            }
        });

    [Theory]
    [InlineData("id", "0")]
    [InlineData("id", "\"1\"")]
    [InlineData("status", "null")]
    [InlineData("conclusion", "42")]
    [InlineData("created_at", "\"bad\"")]
    [InlineData("run_started_at", "null")]
    [InlineData("updated_at", "\"2026-11-24T08:29:00\"")]
    [InlineData("run_attempt", "\"2\"")]
    public void Invalid_measured_run_fields_are_not_defaulted(string field, string json)
    {
        var runs = JsonNode.Parse(Runs)!;
        runs["workflow_runs"]![0]![field] = JsonNode.Parse(json);
        Assert.Throws<FormatException>(() => Report(runs: runs.ToJsonString()));
    }

    [Theory]
    [InlineData()]
    [InlineData("--runs-file")]
    [InlineData("--runs", "0")]
    [InlineData("--runs", "bad")]
    [InlineData("--unknown", "value")]
    public void Required_and_valid_options_are_enforced(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() => Program.Run(["ci-speed", .. args], output));
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("--runs", "0")]
    [InlineData("--runs", "2147483648")]
    [InlineData("--runs-file", "duplicate")]
    [InlineData("--unknown", "value")]
    [InlineData("--gate-pattern", "[")]
    [InlineData("--format", "xml")]
    public void Invalid_or_duplicate_options_fail_even_with_valid_files(params string[] extra)
        => Assert.ThrowsAny<ArgumentException>(() => Report(extra: extra));

    [Theory]
    [InlineData("--gate-pattern")]
    [InlineData("--gate-pattern", "--unknown")]
    [InlineData("--gate-pattern", " ")]
    public void Missing_blank_or_flag_option_values_are_refused(params string[] extra)
        => Assert.Equal("Expected unique ci-speed options with values.",
            Assert.Throws<ArgumentException>(() => Report(extra: extra)).Message);

    [Fact]
    public void Gate_pattern_timeout_is_refused_without_partial_report()
    {
        var jobs = JsonNode.Parse(Jobs)!;
        jobs["1"]![0]!["name"] = new string('a', 100) + "!";
        WithFiles(Runs, jobs.ToJsonString(), (r, j) =>
        {
            using var output = new StringWriter();
            var error = Assert.Throws<ArgumentException>(() => Program.Run(
                ["ci-speed", "--runs-file", r, "--jobs-file", j, "--gate-pattern", "^(a+)+$"], output));
            Assert.Equal("--gate-pattern exceeded its match timeout.", error.Message);
            Assert.Equal("", output.ToString());
        });
    }

    [Theory]
    [InlineData(false, 100)]
    [InlineData(true, 100)]
    [InlineData(false, 1)]
    public void Duplicate_run_ids_are_refused_before_windowing(bool differentAttempt, int count)
    {
        var runs = JsonNode.Parse(Runs)!;
        var array = runs["workflow_runs"]!.AsArray();
        array[0]!["conclusion"] = "success";
        var duplicate = array[0]!.DeepClone();
        if (differentAttempt) duplicate["run_attempt"] = 3;
        array.Add(duplicate);
        WithFiles(runs.ToJsonString(), Jobs, (r, j) =>
        {
            using var output = new StringWriter();
            var error = Assert.Throws<FormatException>(() => Program.Run(
                ["ci-speed", "--runs-file", r, "--jobs-file", j, "--runs", count.ToString()], output));
            Assert.Equal("Duplicate run id: 1.", error.Message);
            Assert.Equal("", output.ToString());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Directory_snapshot_paths_return_a_diagnostic_and_exit_two(bool runsPath)
        => WithFiles(Runs, Jobs, (r, j) =>
        {
            var directory = Path.GetDirectoryName(r)!;
            AssertReadFailure(runsPath ? directory : r, runsPath ? j : directory);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unreadable_snapshot_files_return_a_diagnostic_and_exit_two(bool runsPath)
        => WithFiles(Runs, Jobs, (r, j) =>
        {
            using var locked = File.Open(runsPath ? r : j, FileMode.Open, FileAccess.Read, FileShare.None);
            AssertReadFailure(r, j);
        });

    static void AssertReadFailure(string runs, string jobs)
    {
        string[] args = ["ci-speed", "--runs-file", runs, "--jobs-file", jobs];
        using var output = new StringWriter();
        var failure = Assert.Throws<IOException>(() => Program.Run(args, output));
        Assert.Contains("Cannot read CI-speed snapshot", failure.Message);
        Assert.Equal("", output.ToString());
        using var error = new StringWriter();
        var savedError = Console.Error;
        var savedOutput = Console.Out;
        try
        {
            Console.SetError(error);
            Console.SetOut(output);
            Assert.Equal(2, Program.Main(args));
            Assert.StartsWith("agent-bridge-quality: Cannot read CI-speed snapshot", error.ToString());
            Assert.Equal("", output.ToString());
        }
        finally
        {
            Console.SetError(savedError);
            Console.SetOut(savedOutput);
        }
    }

    static JsonObject Report(string runs = Runs, string jobs = Jobs, string[]? extra = null)
    {
        JsonObject? result = null;
        WithFiles(runs, jobs, (r, j) =>
        {
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["ci-speed", "--runs-file", r, "--jobs-file", j, .. extra ?? []], output));
            result = JsonNode.Parse(output.ToString())!.AsObject();
        });
        return result!;
    }

    static void WithFiles(string runs, string jobs, Action<string, string> action)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var r = Path.Combine(folder, "runs.json");
            var j = Path.Combine(folder, "jobs.json");
            File.WriteAllText(r, runs);
            File.WriteAllText(j, jobs);
            action(r, j);
        }
        finally { Fixture.Delete(folder); }
    }

    [CollectionDefinition("CI speed console", DisableParallelization = true)]
    public sealed class ConsoleCollection;
}
