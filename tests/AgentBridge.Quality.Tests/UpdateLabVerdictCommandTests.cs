using System.Text.Json;
using AgentBridge.Quality;

public sealed class UpdateLabVerdictCommandTests : IDisposable
{
    readonly string scratch = Directory.CreateTempSubdirectory("update-lab-").FullName;
    public void Dispose() => Directory.Delete(scratch, true);

    static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("update-lab-verdict needs --samples.", "--run", "r")]
    [InlineData("Unexpected argument '--other'.", "--other", "x")]
    [InlineData("Unexpected argument 'run'.", "run", "r")]
    [InlineData("--run needs a value.", "--run")]
    [InlineData("--run needs a value.", "--run", "--samples")]
    [InlineData("mode must be record or gate, not 'off'.", "--run", "r", "--samples", "s", "--mode", "off", "--out", "o")]
    [InlineData("--limit-ms must be a whole number above zero.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--limit-ms", "0")]
    [InlineData("--limit-ms must be a whole number above zero.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--limit-ms", "-5")]
    [InlineData("--baseline-readings must be a whole number above zero.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--baseline-readings", "0")]
    [InlineData("--settle-ms must be a whole number above zero.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--settle-ms", "x")]
    [InlineData("--attempt must be 1 or 2.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--attempt", "0")]
    [InlineData("--attempt must be 1 or 2.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--attempt", "3")]
    [InlineData("--attempt must be 1 or 2.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--attempt", "12")]
    [InlineData("case must be one of main, app-closed, host-killed, damaged-package, feed-away, in-tray, leftover-package, leftover-record, bad-release, not 'all'.",
        "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--case", "all")]
    public void Arguments_are_refused_before_anything_is_read_or_written(string expected, params string[] args)
    {
        // Were a bad value ever let through, whatever it wrote would land in the scratch folder.
        args = [.. args.Select(a => a is "r" or "s" or "o" ? Path.Combine(scratch, a) : a)];
        using var output = new StringWriter();
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() => Program.Run(["update-lab-verdict", .. args], output)).Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
    }

    (int Exit, string Summary, JsonElement Result) Verdict(string mode, string? run, string? samples, params string[] more)
    {
        var (runFile, samplesFile, resultFile) = (Path.Combine(scratch, "run.json"), Path.Combine(scratch, "samples.jsonl"), Path.Combine(scratch, "result.json"));
        foreach (var file in new[] { runFile, samplesFile, resultFile }) File.Delete(file);
        if (run is not null) File.WriteAllText(runFile, run);
        if (samples is not null) File.WriteAllText(samplesFile, samples);
        using var output = new StringWriter();
        var summaryFile = Path.Combine(scratch, "summary.md");
        File.WriteAllText(summaryFile, "before\n");
        // These short fixtures have two readings before their offer and end 200 ms after the arrival: the coverage a real run needs is asked for by name.
        string[] watched = more.Contains("--settle-ms") || more.Contains("--baseline-readings") ? [] : ["--baseline-readings", "2", "--settle-ms", "1"];
        var exit = Program.Run(["update-lab-verdict", "--run", runFile, "--samples", samplesFile, "--mode", mode, "--out", resultFile, "--summary", summaryFile, .. watched, .. more], output);
        // The job log gets what the summary gets, and after it only a warning for the run's page.
        var (said, summary) = (output.ToString(), File.ReadAllText(summaryFile)["before\n".Length..]);
        Assert.StartsWith(summary, said, StringComparison.Ordinal);
        Assert.True(said.Length == summary.Length || said[summary.Length..].StartsWith("::warning title=Update lab not run twice::", StringComparison.Ordinal), said);
        using var document = JsonDocument.Parse(File.ReadAllText(resultFile));
        return (exit, said, document.RootElement.Clone());
    }

    // Host away for 300 ms after the offer at 200 ms, as the harness and the probe would write it.
    const string Run = """
        {"schemaVersion":1,"arch":"x64","versions":{"published":"0.1.1","candidate":"abc123"},"notes":{"sessions":"not-run: needs credentials"},
         "setup":[{"name":"install","outcome":"pass","detail":"0.1.1"}],
         "updates":[{"name":"n","target":"0.1.2","offeredUtc":"2026-12-18T09:00:00.2000000Z","reachedUtc":"2026-12-18T09:00:00.7000000Z","waitSeconds":1200,"appAfter":"0.1.2","hostAfter":"0.1.2"}],
         "after":[{"name":"uninstall","outcome":"pass","detail":""}],"lab":[{"name":"probe-alive","outcome":"pass","detail":""}]}
        """;
    static string Readings(string states) => string.Join('\n', states.Select((c, i) =>
        UpdateLabProbe.Line(new(i * 100, Start.AddMilliseconds(i * 100), c != 'h', c != 'h', true))));

    [Fact]
    public void A_run_within_the_limit_passes_and_the_result_carries_the_gaps_and_the_harnesss_record()
    {
        var (exit, summary, result) = Verdict("gate", Run, Readings("...hh....."));
        Assert.Equal(0, exit);
        Assert.Equal(("pass", "pass", "gate", 5000, 10, 100), (result.GetProperty("verdict").GetString(), result.GetProperty("headline").GetString(),
            result.GetProperty("mode").GetString(), result.GetProperty("limitMs").GetInt32(), result.GetProperty("samples").GetInt32(), result.GetProperty("longestSpacingMs").GetInt32()));
        var update = Assert.Single(result.GetProperty("updates").EnumerateArray());
        Assert.Equal((300, 0, 500, true), (update.GetProperty("longestHostAwayMs").GetInt32(), update.GetProperty("longestWindowGoneMs").GetInt32(),
            update.GetProperty("tookMs").GetInt32(), update.GetProperty("reached").GetBoolean()));
        var gap = Assert.Single(update.GetProperty("gaps").EnumerateArray());
        Assert.Equal(("host-away", 300, 100, false), (gap.GetProperty("kind").GetString(), gap.GetProperty("lengthMs").GetInt32(), gap.GetProperty("seenMs").GetInt32(), gap.GetProperty("open").GetBoolean()));
        Assert.Equal("abc123", result.GetProperty("run").GetProperty("versions").GetProperty("candidate").GetString());
        Assert.Equal("### Update lab, x64: pass\n\nInstalled 0.1.1 from its published Setup; the candidate is abc123.\n\n"
            + "| Update | Target | Reached | Took | Longest host away | Longest window gone |\n|---|---|---|---|---|---|\n| n | 0.1.2 | yes | 0.5 s | 0.3 s | 0.0 s |\n\n"
            + "\n10 readings by the outside probe, at most 100 ms apart; the limit judged is 5.0 s for the host and for the window, each on its own.\n"
            + "Sessions: not-run: needs credentials.\n", summary);
    }

    [Fact]
    public void A_fail_fails_the_job_only_under_gate_and_says_what_it_saw()
    {
        var (gate, summary, result) = Verdict("gate", Run, Readings("...hh....."), "--limit-ms", "299");
        Assert.Equal((1, "fail", "fail: this candidate is blocked", 299), (gate, result.GetProperty("verdict").GetString(), result.GetProperty("headline").GetString(), result.GetProperty("limitMs").GetInt32()));
        Assert.Equal("n: the host was away 300 ms (limit 299 ms)", Assert.Single(result.GetProperty("reasons").EnumerateArray()).GetString());
        Assert.Contains("\n- n: the host was away 300 ms (limit 299 ms)\n", summary, StringComparison.Ordinal);
        Assert.Contains("the limit judged is 0.3 s", summary, StringComparison.Ordinal);
        var (record, recorded, _) = Verdict("record", Run, Readings("...hh....."), "--limit-ms", "299");
        Assert.Equal(0, record);
        Assert.StartsWith("### Update lab, x64: fail (recorded only: the lab is not gating)\n", recorded, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "", "the harness left no run record that can be read")]
    [InlineData("{", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("null", "", "the harness left no run record that can be read")]
    // JSON that says null where the record has a list or a text is no record either, and never an exception.
    [InlineData("""{"setup":null,"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":null,"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[],"after":null}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[null],"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[null],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[{"name":null,"outcome":"fail"}],"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[{"name":"install","outcome":null}],"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[],"after":[{"name":"uninstall","outcome":"fail","detail":null}]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[{"name":null,"target":"0.1.2","offeredUtc":"2026-12-18T09:00:00Z","reachedUtc":null,"waitSeconds":1,"appAfter":"","hostAfter":""}],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[{"name":"n","target":null,"offeredUtc":"2026-12-18T09:00:00Z","reachedUtc":null,"waitSeconds":1,"appAfter":"","hostAfter":""}],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[{"name":"n","target":"0.1.2","offeredUtc":"2026-12-18T09:00:00Z","reachedUtc":null,"waitSeconds":1,"appAfter":null,"hostAfter":""}],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[{"name":"n","target":"0.1.2","offeredUtc":"2026-12-18T09:00:00Z","reachedUtc":null,"waitSeconds":1,"appAfter":"","hostAfter":null}],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[{"name":"n","target":"0.1.2","offeredUtc":"2026-12-18T09:00:00Z","reachedUtc":null,"waitSeconds":1,"appAfter":"","hostAfter":"","from":null}],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("", null, "the outside probe recorded nothing")]
    [InlineData("", "{\n{\n", "line 1 of the probe's readings is not a reading")]
    [InlineData("", """{"t":5,"utc":"2026-12-18T09:00:00Z","hostProcess":true,"hostPipe":true,"window":true}""" + "\n"
        + """{"t":4,"utc":"2026-12-18T09:00:00Z","hostProcess":true,"hostPipe":true,"window":true}""" + "\n",
        "reading 2 is earlier than the one before it: the probe's clock is not monotonic")]
    public void A_record_or_readings_that_cannot_be_used_are_an_invalid_run_which_never_fails_the_job(string? run, string? samples, string reason)
    {
        var (exit, summary, result) = Verdict("gate", run == "" ? Run : run, samples);
        Assert.Equal((0, "invalid"), (exit, result.GetProperty("verdict").GetString()));
        Assert.Equal(reason, Assert.Single(result.GetProperty("reasons").EnumerateArray()).GetString());
        Assert.Contains(": lab not run (invalid: the candidate was not judged)\n", summary, StringComparison.Ordinal);
        Assert.DoesNotContain(scratch, File.ReadAllText(Path.Combine(scratch, "result.json")), StringComparison.OrdinalIgnoreCase);
        // A first attempt that judged nothing is not the last word, and is not yet a warning.
        Assert.Equal((1, false), (result.GetProperty("attempt").GetInt32(), result.GetProperty("final").GetBoolean()));
        Assert.EndsWith("\nNot final: the lab is run once more on a fresh runner, and that run's verdict is the final one.\n", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("::warning", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Judged_as_a_case_a_failure_expected_of_todays_product_is_a_known_gap_that_never_fails_the_job()
    {
        var (exit, summary, result) = Verdict("gate", Run, Readings("...hh....."), "--limit-ms", "299", "--case", "main");
        var main = UpdateLabCases.Find("main");
        Assert.Equal((0, "fail", "known-gap", "known gap (fails today as expected, until #8397 lands: not blocked)", "main", main.Today, main.Target),
            (exit, result.GetProperty("verdict").GetString(), result.GetProperty("standing").GetString(), result.GetProperty("headline").GetString(),
            result.GetProperty("case").GetString(), result.GetProperty("today").GetString(), result.GetProperty("target").GetString()));
        Assert.Equal(["n:host-away"], result.GetProperty("kinds").EnumerateArray().Select(k => k.GetString()));
        Assert.Equal(main.KnownGaps, result.GetProperty("knownGaps").EnumerateArray().Select(k => k.GetString()));
        Assert.StartsWith("### Update lab, x64, case main: known gap (fails today as expected, until #8397 lands: not blocked)\n\n"
            + $"Staged: {main.Stages}\nExpected today: {main.Today}\nTarget (#8397): {main.Target}\n\n", summary, StringComparison.Ordinal);
        Assert.Contains("\n- n: the host was away 300 ms (limit 299 ms) (known gap)\n\nKnown gaps this run did not show (closed, or not reached): n:window-gone, n+1:host-away, n+1:window-gone.\n", summary, StringComparison.Ordinal);
        // Without a case the same run is the plain fail it always was.
        var (plain, _, plainResult) = Verdict("gate", Run, Readings("...hh....."), "--limit-ms", "299");
        Assert.Equal((1, "fail", JsonValueKind.Undefined), (plain, plainResult.GetProperty("standing").GetString(), plainResult.TryGetProperty("case", out var none) ? none.ValueKind : JsonValueKind.Undefined));
    }

    [Fact]
    public void Judged_as_a_case_any_other_failure_is_a_fail_and_a_closed_gap_is_said_without_failing()
    {
        var never = Run.Replace("\"reachedUtc\":\"2026-12-18T09:00:00.7000000Z\"", "\"reachedUtc\":null", StringComparison.Ordinal).Replace("\"appAfter\":\"0.1.2\"", "\"appAfter\":\"0.1.1\"", StringComparison.Ordinal);
        var (exit, summary, result) = Verdict("gate", never, Readings("...hh....."), "--limit-ms", "299", "--case", "main");
        Assert.Equal((1, "fail", "fail", "fail: this candidate is blocked"), (exit, result.GetProperty("verdict").GetString(), result.GetProperty("standing").GetString(), result.GetProperty("headline").GetString()));
        Assert.Contains("\n- n: never reached 0.1.2 within 1200 s (last read: app 0.1.1, host 0.1.2) (NOT expected)\n- n: the host was away 300 ms (limit 299 ms) (known gap)\n", summary, StringComparison.Ordinal);
        Assert.Equal(0, Verdict("record", never, Readings("...hh....."), "--case", "main").Exit);
        // The same record judged as the case that expects an update never to arrive: a known gap, read without the closed app's version.
        var (closed, said, closedResult) = Verdict("gate", never, Readings("...hh....."), "--case", "app-closed");
        Assert.Equal((0, "fail", "known-gap"), (closed, closedResult.GetProperty("verdict").GetString(), closedResult.GetProperty("standing").GetString()));
        Assert.Contains("(last read: host 0.1.2, the app being closed) (known gap)\n", said, StringComparison.Ordinal);

        var (pass, passed, passResult) = Verdict("gate", Run, Readings("...hh....."), "--case", "main");
        Assert.Equal((0, "pass", "gap-closed"), (pass, passResult.GetProperty("verdict").GetString(), passResult.GetProperty("standing").GetString()));
        Assert.StartsWith("### Update lab, x64, case main: pass, and a known gap has closed: this case's expectation of today is out of date\n", passed, StringComparison.Ordinal);
        // An offer the case does not make is the harness's mistake: not run, and run again.
        var (other, _, otherResult) = Verdict("gate", Run, Readings("...hh....."), "--case", "bad-release");
        Assert.Equal((0, "invalid", "invalid", false), (other, otherResult.GetProperty("verdict").GetString(), otherResult.GetProperty("standing").GetString(), otherResult.GetProperty("final").GetBoolean()));
    }

    [Fact]
    public void A_fail_the_probes_stall_could_not_have_made_is_a_fail_with_the_stall_said_beside_it()
    {
        var never = Run.Replace("\"reachedUtc\":\"2026-12-18T09:00:00.7000000Z\"", "\"reachedUtc\":null", StringComparison.Ordinal).Replace("\"appAfter\":\"0.1.2\"", "\"appAfter\":\"0.1.1\"", StringComparison.Ordinal);
        var readings = string.Join('\n', new[] { 0, 100, 2600 }.Select(t => UpdateLabProbe.Line(new(t, Start.AddMilliseconds(t), true, true, true))));
        var (exit, summary, result) = Verdict("gate", never, readings);
        Assert.Equal((1, "fail", "fail", true, "the outside probe went 2500 ms without a reading (at most 2000 ms)"), (exit, result.GetProperty("verdict").GetString(),
            result.GetProperty("standing").GetString(), result.GetProperty("final").GetBoolean(), result.GetProperty("stalled").GetString()));
        Assert.Contains("\n- n: never reached 0.1.2 within 1200 s (last read: app 0.1.1, host 0.1.2)\n\nAlso: the outside probe went 2500 ms without a reading (at most 2000 ms). What it could not see is not judged; the failures above did not depend on it.\n", summary, StringComparison.Ordinal);
        // The same stall over a run with nothing else wrong is still "lab not run", and run again.
        var (again, _, undecided) = Verdict("gate", Run, readings);
        Assert.Equal((0, "invalid", false, JsonValueKind.Undefined), (again, undecided.GetProperty("verdict").GetString(), undecided.GetProperty("final").GetBoolean(),
            undecided.TryGetProperty("stalled", out var none) ? none.ValueKind : JsonValueKind.Undefined));
    }

    [Fact]
    public void A_run_the_probe_did_not_watch_whole_is_not_run_by_default_and_the_labs_own_troubles_are_said_beside_a_proved_fail()
    {
        // Left to the defaults, ten readings over one second are no watch of an update: twenty before the offer and thirty seconds after the arrival.
        var (exit, summary, result) = Verdict("gate", Run, Readings("...hh....."), "--settle-ms", "30000");
        Assert.Equal((0, "invalid", false), (exit, result.GetProperty("verdict").GetString(), result.GetProperty("final").GetBoolean()));
        Assert.Equal(["the lab did not watch the whole update: 2 readings before the first offer (at least 20)",
            "the lab did not watch the whole update: the readings stopped 200 ms after n arrived (at least 30000 ms)"], result.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        Assert.Contains("\n- the lab did not watch the whole update: 2 readings before the first offer (at least 20)\n", summary, StringComparison.Ordinal);
        Assert.Equal("the lab did not watch the whole update: the readings stopped 200 ms after n arrived (at least 30000 ms)",
            Assert.Single(Verdict("gate", Run, Readings("...hh....."), "--baseline-readings", "2").Result.GetProperty("reasons").EnumerateArray()).GetString());
        // The probe not seen alive at the end leaves the same run unwatched; a null list of the lab's phases is no record.
        var dead = Run.Replace("\"lab\":[{\"name\":\"probe-alive\",\"outcome\":\"pass\",\"detail\":\"\"}]", "\"lab\":[]", StringComparison.Ordinal);
        Assert.Equal("the lab did not watch the whole update: the probe was not seen alive at the end", Assert.Single(Verdict("gate", dead, Readings("...hh.....")).Result.GetProperty("reasons").EnumerateArray()).GetString());
        Assert.Equal("the harness left no run record that can be read", Assert.Single(Verdict("gate", Run.Replace("\"lab\":[{", "\"lab\":[null,{", StringComparison.Ordinal), Readings("...hh.....")).Result.GetProperty("reasons").EnumerateArray()).GetString());
        // A proved fail beside a lab that broke and a relay that was down: a fail, with both said as the lab's.
        var broke = dead.Replace("\"reachedUtc\":\"2026-12-18T09:00:00.7000000Z\"", "\"reachedUtc\":null", StringComparison.Ordinal)
            .Replace("\"lab\":[]", "\"lab\":[{\"name\":\"harness\",\"outcome\":\"fail\",\"detail\":\"command-failed\"}]", StringComparison.Ordinal)
            .Replace("{\"name\":\"uninstall\",\"outcome\":\"pass\",\"detail\":\"\"}", "{\"name\":\"relay-return\",\"outcome\":\"not-checked\",\"detail\":\"lab-relay-down\"}", StringComparison.Ordinal);
        var (failed, said, fail) = Verdict("gate", broke, Readings("...hh....."));
        Assert.Equal((1, "fail"), (failed, fail.GetProperty("verdict").GetString()));
        Assert.Equal(["lab: harness fail (command-failed)", "the lab did not watch the whole update: the probe was not seen alive at the end", "after: relay-return not checked (lab-relay-down)"],
            fail.GetProperty("beside").EnumerateArray().Select(b => b.GetString()));
        Assert.Contains("\n- n: never reached 0.1.2 within 1200 s (last read: app 0.1.2, host 0.1.2)\n\nBeside the verdict, the lab's own: lab: harness fail (command-failed).\n", said, StringComparison.Ordinal);
    }

    [Fact]
    public void The_plan_command_gives_the_harness_a_case_as_the_judge_holds_it()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["update-lab-plan", "--case", "in-tray"], output));
        using var plan = JsonDocument.Parse(output.ToString());
        var @case = UpdateLabCases.Find("in-tray");
        Assert.Equal(("in-tray", @case.Stages, @case.Today, @case.Target), (plan.RootElement.GetProperty("name").GetString(), plan.RootElement.GetProperty("stages").GetString(),
            plan.RootElement.GetProperty("today").GetString(), plan.RootElement.GetProperty("target").GetString()));
        Assert.Equal(["n n n reach True False True to-tray 0", "n+1 next next reach True False True  0"], plan.RootElement.GetProperty("offers").EnumerateArray().Select(o =>
            $"{o.GetProperty("name").GetString()} {o.GetProperty("feed").GetString()} {o.GetProperty("version").GetString()} {o.GetProperty("expect").GetString()} {o.GetProperty("app").GetBoolean()} "
            + $"{o.GetProperty("window").GetBoolean()} {o.GetProperty("timed").GetBoolean()} {(o.TryGetProperty("before", out var before) ? string.Join(',', before.EnumerateArray().Select(b => b.GetString())) : "")} {o.GetProperty("waitSeconds").GetInt32()}"));
        Assert.Equal("update-lab-plan needs --case.", Assert.Throws<ArgumentException>(() => Program.Run(["update-lab-plan"], output)).Message);
        Assert.StartsWith("case must be one of main, ", Assert.Throws<ArgumentException>(() => Program.Run(["update-lab-plan", "--case", "../x"], output)).Message, StringComparison.Ordinal);
        // Every case can be read back, and none carries a line break the harness's reader would split on.
        Assert.All(UpdateLabCases.All, c =>
        {
            using var one = new StringWriter();
            Assert.Equal(0, Program.Run(["update-lab-plan", "--case", c.Name], one));
            Assert.Equal(c.Offers.Count, JsonDocument.Parse(Assert.Single(one.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))).RootElement.GetProperty("offers").GetArrayLength());
        });
    }

    [Theory]
    [InlineData("gate", "lab not run twice (invalid again on a fresh runner): not judged, so not blocked, and not a pass")]
    [InlineData("record", "lab not run twice (invalid again on a fresh runner: the candidate was not judged)")]
    public void Invalid_again_on_the_retry_is_final_never_fails_the_job_and_warns_on_the_run(string mode, string headline)
    {
        var (exit, said, result) = Verdict(mode, Run, null, "--attempt", "2");
        Assert.Equal((0, "invalid", headline, 2, true), (exit, result.GetProperty("verdict").GetString(), result.GetProperty("headline").GetString(),
            result.GetProperty("attempt").GetInt32(), result.GetProperty("final").GetBoolean()));
        Assert.StartsWith($"### Update lab, x64: {headline}\n", said, StringComparison.Ordinal);
        Assert.EndsWith("\nThis is the retry on a fresh runner: its verdict is the final one.\n"
            + "::warning title=Update lab not run twice::The update lab was invalid on two fresh runners, so this candidate was not judged. It is not blocked and it has not passed."
            + Environment.NewLine, said, StringComparison.Ordinal);
    }

    [Fact]
    public void The_retrys_verdict_is_the_final_one_and_a_fail_on_it_still_blocks_under_gate()
    {
        var (pass, said, passed) = Verdict("gate", Run, Readings("...hh....."), "--attempt", "2");
        Assert.Equal((0, "pass", 2, true), (pass, passed.GetProperty("verdict").GetString(), passed.GetProperty("attempt").GetInt32(), passed.GetProperty("final").GetBoolean()));
        Assert.EndsWith("\nThis is the retry on a fresh runner: its verdict is the final one.\n", said, StringComparison.Ordinal);
        var (fail, _, failed) = Verdict("gate", Run, Readings("...hh....."), "--attempt", "2", "--limit-ms", "299");
        Assert.Equal((1, "fail", "fail: this candidate is blocked"), (fail, failed.GetProperty("verdict").GetString(), failed.GetProperty("headline").GetString()));
        var (first, firstSaid, firstResult) = Verdict("gate", Run, Readings("...hh....."));
        Assert.Equal((0, 1, true), (first, firstResult.GetProperty("attempt").GetInt32(), firstResult.GetProperty("final").GetBoolean()));
        Assert.DoesNotContain("retry", firstSaid, StringComparison.Ordinal);
    }
}
