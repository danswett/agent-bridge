using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

public sealed class StalePwaCommandTests : IDisposable
{
    const string NewestSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string ServedSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static readonly DateTimeOffset NewestAt = DateTimeOffset.Parse("2026-11-24T10:00:00Z", CultureInfo.InvariantCulture);
    readonly string root = Path.Combine(Path.GetTempPath(), "stale-pwa-" + Guid.NewGuid().ToString("N"));

    static string Config(string sha, string date) =>
        $"export const RELAY = \"https://relay.slipgates.com\";\nexport const APP_VERSION = \"{sha}\";\nexport const BUILT_AT = \"{date}\";\nexport const FEEDBACK_KEY_ID = \"\";\n";
    static string Newest(string sha = NewestSha, string? date = null) =>
        JsonSerializer.Serialize(new { sha, date = date ?? NewestAt.ToString("o") });
    static string Ago(double hours) => NewestAt.AddHours(-hours).ToString("o");

    [Fact]
    public void The_newest_PWA_commit_is_fresh_even_if_its_stamp_looks_old()
    {
        AssertResult(Run(Config(NewestSha, Ago(100)), Newest()), 0, "ok",
            "app.slipgates.com serves aaaaaaaa, main's newest PWA change");
    }

    [Theory]
    [InlineData(23.9, "23.9", 24, 0)]
    [InlineData(24, "24.0", 24, 0)]
    [InlineData(25, "25.0", 24, 1)]
    [InlineData(24 + 1.0 / 3600, "24.0", 24, 1)]
    [InlineData(-3, "-3.0", 24, 0)]
    [InlineData(2, "2.0", 1, 1)]
    [InlineData(292 + 2.0 / 60, "292.0", 24, 1)]
    public void Boundary_lag_custom_limit_and_incident_outputs_are_exact(double hours, string lag, int limit, int code)
    {
        var built = NewestAt.AddHours(-hours);
        AssertDecision(Run(Config(ServedSha, built.ToString("o")), Newest(), "--max-age-hours", limit.ToString(CultureInfo.InvariantCulture)),
            built, lag, limit, code);
    }

    [Fact]
    public void Offsets_are_compared_as_instants_not_as_local_clock_times()
    {
        var built = NewestAt.AddHours(-23).ToOffset(TimeSpan.FromHours(-8));
        AssertDecision(Run(Config(ServedSha, built.ToString("o")), Newest()), built, "23.0", 24, 0);
    }

    [Theory]
    [InlineData("2026-11-24T10:00:00")]
    [InlineData("2026-11-24T10:00:00+00")]
    [InlineData("2026-11-24T10:00:00+0000")]
    public void Newest_dates_auto_converted_by_PowerShell_remain_accepted(string date) =>
        AssertResult(Run(Config(NewestSha, Ago(0)), Newest(NewestSha, date)), 0, "ok",
            "app.slipgates.com serves aaaaaaaa, main's newest PWA change");

    static void AssertDecision((int Code, string Out, byte[] Summary) result, DateTimeOffset built, string lag, int limit, int code)
    {
        var line = $"app.slipgates.com serves bbbbbbbb (built {built.ToString("u", CultureInfo.InvariantCulture)}), {lag} h";
        line += code == 0
            ? $" behind main's newest PWA change aaaaaaaa: within the {limit} h limit"
            : $" older than main's newest PWA change aaaaaaaa (committed 2026-11-24 10:00:00Z); the limit is {limit} h. Pages may be held or failing: see the Pages workflow's gate and #4369";
        AssertResult(result, code, code == 0 ? "ok" : "**STALE**", line);
    }

    public static IEnumerable<object?[]> Unreadable()
    {
        var config = Config(ServedSha, Ago(1));
        yield return [null, Newest(), "config.js was not read (no file)"];
        yield return ["", Newest(), "config.js was empty"];
        yield return [" \n\t", Newest(), "config.js was empty"];
        foreach (var bad in new[] { "<html>404</html>\n", Config("dev", Ago(1)), Config("ABCDEF" + new string('a', 34), Ago(1)),
            Config(new string('a', 39), Ago(1)), Config(new string('a', 41), Ago(1)), Config(new string('g', 40), Ago(1)),
            Config("", Ago(1)), Config(NewestSha + "\n::error title=pwned::x", Ago(1)) })
            yield return [bad, Newest(), "config.js has no APP_VERSION that is a 40-hex commit (an unstamped or foreign build)"];
        foreach (var bad in new[] { "", "garbage", "2026-13-45T99:00:00Z", "yesterday", "2026-11-24T10:00:00", "2026-11-24T00:00:00Z\n::warning::x" })
            yield return [Config(ServedSha, bad), Newest(), "config.js has no BUILT_AT that is an ISO 8601 time"];
        yield return [config, null, "main's newest PWA-changing commit was not read (no file)"];
        yield return [config, "", "main's newest PWA-changing commit was empty"];
        yield return [config, "not json", "main's newest PWA-changing commit was not JSON"];
        foreach (var bad in new[] { "[]", "null", "true", "\"not an object\"" })
            yield return [config, bad, "main has no newest PWA-changing commit to compare with"];
        foreach (var bad in new[] { Newest(new string('a', 12)), "{}", Newest(NewestSha.ToUpperInvariant()) })
            yield return [config, bad, "main's newest PWA-changing commit has no 40-hex sha"];
        foreach (var bad in new[] { Newest(NewestSha, "soon"), $"{{\"sha\":\"{NewestSha}\",\"date\":42}}" })
            yield return [config, bad, "main's newest PWA-changing commit has no ISO 8601 date"];
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void Unreadable_inputs_fail_closed_with_exact_output_and_summary_without_echoing_input(string? config, string? newest, string reason) =>
        AssertResult(Run(config, newest), 1, "**unreadable**", reason,
            "; failing closed, because an unreadable site or history must never read as fresh (#4369)");

    [Fact]
    public void The_summary_appends_without_a_BOM_and_failure_to_write_it_still_fails_the_alarm()
    {
        Directory.CreateDirectory(root);
        var config = Path.Combine(root, "config.js");
        var newest = Path.Combine(root, "newest.json");
        var summary = Path.Combine(root, "summary.md");
        File.WriteAllText(config, Config(NewestSha, Ago(0)));
        File.WriteAllText(newest, Newest());
        File.WriteAllText(summary, "prior\n");
        using var output = new StringWriter();
        string[] args = ["--config-path", config, "--newest-path", newest];
        Assert.Equal(0, StalePwaCommand.Run(args, output, summary));
        Assert.Equal(Encoding.UTF8.GetBytes("prior\nstale-PWA alarm: ok, app.slipgates.com serves aaaaaaaa, main's newest PWA change" + Environment.NewLine),
            File.ReadAllBytes(summary));
        Assert.Equal(1, StalePwaCommand.Run(args, output, root));
        Assert.Contains("::error title=stale-PWA alarm::step summary could not be written", output.ToString());
    }

    [Theory]
    [InlineData("--max-age-hours", "soon")]
    [InlineData("--unknown", "pwned")]
    [InlineData("--config-path")]
    [InlineData("--newest-path", "one", "--newest-path", "two")]
    public void Invalid_arguments_are_explicit_errors_and_never_echoed(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, StalePwaCommand.Run(args, output));
        Assert.StartsWith("stale-pwa: expected ", output.ToString());
        Assert.DoesNotContain("pwned", output.ToString());
    }

    [Fact]
    public void Self_registered_dispatch_needs_no_catalog_and_the_command_has_no_process_network_or_token_dependency()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["stale-pwa", "--help"], output));
        Assert.Contains("stale-pwa --config-path FILE", output.ToString());
        var source = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "tools", "AgentBridge.Quality", "StalePwaCommand.cs"));
        Assert.DoesNotMatch(new Regex(@"\b(Process|HttpClient|WebRequest)\b|GH_TOKEN|GITHUB_TOKEN|pwsh|powershell", RegexOptions.IgnoreCase), source);
    }

    (int Code, string Out, byte[] Summary) Run(string? config, string? newest, params string[] more)
    {
        var work = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var c = Path.Combine(work, "config.js");
        var n = Path.Combine(work, "newest.json");
        var s = Path.Combine(work, "summary.md");
        if (config is not null) File.WriteAllText(c, config);
        if (newest is not null) File.WriteAllText(n, newest);
        using var output = new StringWriter();
        var code = StalePwaCommand.Run(["--config-path", c, "--newest-path", n, .. more], output, s);
        return (code, output.ToString(), File.ReadAllBytes(s));
    }

    static void AssertResult((int Code, string Out, byte[] Summary) result, int code, string state, string line, string suffix = "")
    {
        Assert.Equal(code, result.Code);
        Assert.Equal($"::{(code == 0 ? "notice" : "error")} title=stale-PWA alarm::{line}{suffix}{Environment.NewLine}", result.Out);
        Assert.Equal(Encoding.UTF8.GetBytes($"stale-PWA alarm: {state}, {line}{Environment.NewLine}"), result.Summary);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
