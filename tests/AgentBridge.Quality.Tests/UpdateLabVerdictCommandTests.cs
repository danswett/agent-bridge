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
    [InlineData("--out and --summary name the same file.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--summary", "o")]
    [InlineData("--out and --run name the same file.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "r")]
    [InlineData("--summary and --samples name the same file.", "--run", "r", "--samples", "s", "--mode", "gate", "--out", "o", "--summary", "s")]
    public void Arguments_are_refused_before_anything_is_read_or_written(string expected, params string[] args)
    {
        // Were a bad value ever let through, whatever it wrote would land in the scratch folder.
        args = [.. args.Select(a => a is "r" or "s" or "o" ? Path.Combine(scratch, a) : a)];
        using var output = new StringWriter();
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() => Program.Run(["update-lab-verdict", .. args], output)).Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
    }

    // A link is another name for the receipt: writing --out or --summary through it would rewrite the run record.
    [Theory]
    [InlineData("hard", "out")]
    [InlineData("hard", "summary")]
    [InlineData("symbolic", "out")]
    [InlineData("case", "out")]
    public void An_output_that_is_a_link_to_a_receipt_is_refused_and_the_receipt_kept(string link, string output)
    {
        var run = Path.Combine(scratch, "run.json");
        File.WriteAllText(run, "receipt");
        var alias = Path.Combine(scratch, link == "case" ? "RUN.JSON" : "alias.json");
        if (link == "hard" && (!OperatingSystem.IsWindows() || !CreateHardLink(alias, run, IntPtr.Zero))) return;
        if (link == "symbolic")
            try { File.CreateSymbolicLink(alias, run); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        string[] args = ["update-lab-verdict", "--run", run, "--samples", Path.Combine(scratch, "s"), "--mode", "gate",
            "--out", output == "out" ? alias : Path.Combine(scratch, "o"), .. output == "summary" ? new[] { "--summary", alias } : []];
        using var writer = new StringWriter();
        Assert.Equal($"--{output} and --run name the same file.", Assert.Throws<ArgumentException>(() => Program.Run(args, writer)).Message);
        Assert.Equal("receipt", File.ReadAllText(run));
    }

    // A folder junction is another name for the folder: an output not yet written, named through it, is the other output.
    [Fact]
    public void Outputs_not_yet_written_that_meet_through_a_junctioned_folder_are_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        var lab = Directory.CreateDirectory(Path.Combine(scratch, "lab")).FullName;
        var alias = Path.Combine(scratch, "alias");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{alias}\" \"{lab}\"") { UseShellExecute = false, RedirectStandardOutput = true }))
        {
            mklink!.WaitForExit();
            if (mklink.ExitCode != 0) return;
        }
        File.WriteAllText(Path.Combine(scratch, "run.json"), "receipt");
        string[] args = ["update-lab-verdict", "--run", Path.Combine(scratch, "run.json"), "--samples", Path.Combine(scratch, "s"), "--mode", "gate",
            "--out", Path.Combine(lab, "sub", "result.md"), "--summary", Path.Combine(alias, "SUB", "result.md")];
        try
        {
            using var writer = new StringWriter();
            Assert.Equal("--out and --summary name the same file.", Assert.Throws<ArgumentException>(() => Program.Run(args, writer)).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(lab));
        }
        finally { Directory.Delete(alias); } // The link alone, before the scratch folder is swept.
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    (int Exit, string Summary, JsonElement Result) Verdict(string mode, string? run, string? samples, params string[] more)
    {
        var (runFile, samplesFile, resultFile) = (Path.Combine(scratch, "run.json"), Path.Combine(scratch, "samples.jsonl"), Path.Combine(scratch, "result.json"));
        foreach (var file in new[] { runFile, samplesFile, resultFile }) File.Delete(file);
        if (run is not null) File.WriteAllText(runFile, run);
        if (samples is not null) File.WriteAllText(samplesFile, samples);
        using var output = new StringWriter();
        var summaryFile = Path.Combine(scratch, "summary.md");
        File.WriteAllText(summaryFile, "before\n");
        var exit = Program.Run(["update-lab-verdict", "--run", runFile, "--samples", samplesFile, "--mode", mode, "--out", resultFile, "--summary", summaryFile, .. more], output);
        Assert.Equal("before\n" + output, File.ReadAllText(summaryFile));
        using var document = JsonDocument.Parse(File.ReadAllText(resultFile));
        return (exit, output.ToString(), document.RootElement.Clone());
    }

    // Host away for 300 ms after the offer at 200 ms, as the harness and the probe would write it.
    const string Run = """
        {"schemaVersion":1,"arch":"x64","versions":{"published":"0.1.1","candidate":"abc123"},"notes":{"sessions":"not-run: needs credentials"},
         "setup":[{"name":"install","outcome":"pass","detail":"0.1.1"}],
         "updates":[{"name":"n","target":"0.1.2","offeredUtc":"2026-12-18T09:00:00.2000000Z","reachedUtc":"2026-12-18T09:00:00.7000000Z","waitSeconds":1200,"appAfter":"0.1.2","hostAfter":"0.1.2"}],
         "after":[{"name":"uninstall","outcome":"pass","detail":""}]}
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
    [InlineData("""{"setup":null,"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[null],"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[{"name":null,"outcome":"pass"}],"updates":[],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[null],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[{"name":"n","target":null,"offeredUtc":"2026-12-18T09:00:00Z","waitSeconds":1,"appAfter":"","hostAfter":""}],"after":[]}""", "", "the harness left no run record that can be read")]
    [InlineData("""{"setup":[],"updates":[],"after":[{"name":"u","outcome":"pass","detail":null}]}""", "", "the harness left no run record that can be read")]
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
    }
}
