namespace AgentBridge.Quality.Tests;

public sealed class PagesGateCommandTests
{
    static readonly string Head = new('a', 40);
    static readonly string Live = new('b', 40);

    [Theory]
    [InlineData("newer", "deploy", "newer-tested-sha")]
    [InlineData("older", "skip", "live-ancestry-unproven")]
    [InlineData("already-live", "skip", "already-live")]
    [InlineData("same-without-compare", "skip", "already-live")]
    [InlineData("diverged", "skip", "live-ancestry-unproven")]
    [InlineData("compare-failed", "skip", "live-ancestry-unproven")]
    [InlineData("unreadable-live", "skip", "live-sha-unavailable")]
    [InlineData("version-not-sha", "skip", "live-sha-unavailable")]
    public void The_original_gate_fixtures_keep_both_output_lines(string scenario, string decision, string reason)
    {
        var options = Options();
        switch (scenario)
        {
            case "older": options["--status"] = "behind"; break;
            case "already-live": options["--live"] = Head; options["--status"] = "identical"; break;
            case "same-without-compare": options["--live"] = Head; options.Remove("--status"); break;
            case "diverged": options["--status"] = "diverged"; break;
            case "compare-failed": options.Remove("--status"); break;
            case "unreadable-live": options["--live"] = ""; break;
            case "version-not-sha": options["--live"] = "dev"; options["--status"] = "behind"; break;
        }
        Check(options, ["pwa/index.html"], decision, reason);
    }

    [Theory]
    [InlineData("identical", "deploy", "newer-tested-sha")]
    [InlineData("ahead", "deploy", "newer-tested-sha")]
    [InlineData("behind", "skip", "main-ancestry-unproven")]
    [InlineData("diverged", "skip", "main-ancestry-unproven")]
    [InlineData("", "skip", "main-ancestry-unproven")]
    public void Only_proven_main_ancestry_can_deploy(string status, string decision, string reason)
    {
        var options = Options();
        options["--main-status"] = status;
        Check(options, ["pwa/index.html"], decision, reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("identical")]
    [InlineData("behind")]
    [InlineData("diverged")]
    public void Missing_or_held_rollback_evidence_cannot_deploy(string? status)
    {
        var options = Options();
        if (status is null) options.Remove("--rollback-status");
        else options["--rollback-status"] = status;
        Check(options, ["pwa/index.html"], "skip", "rollback-held");
    }

    [Theory]
    [InlineData("pwa/index.html", true)]
    [InlineData("design/fonts/font.woff2", true)]
    [InlineData("spikes/s2/web/index.html", true)]
    [InlineData("spikes/nested/example/web/index.html", true)]
    [InlineData(".github/workflows/pages.yml", true)]
    [InlineData("PWA/INDEX.HTML", true)]
    [InlineData("docs/status.md", false)]
    [InlineData("src/AgentBridge.Host/Program.cs", false)]
    [InlineData("pwa", false)]
    [InlineData("pwa-other/index.html", false)]
    [InlineData("design/fonts-other/font.woff2", false)]
    [InlineData("spikes/s2/website/index.html", false)]
    [InlineData(".github/workflows/pages.yml.bak", false)]
    [InlineData("nested/pwa/index.html", false)]
    [InlineData(@"pwa\index.html", false)]
    public void Only_the_existing_pages_path_pattern_counts(string path, bool deploy)
    {
        Check(Options(), [path], deploy ? "deploy" : "skip", deploy ? "newer-tested-sha" : "no-pages-change");
    }

    [Fact]
    public void Files_can_be_absent_empty_or_mixed_without_splitting_paths()
    {
        Check(Options(), null, "skip", "no-pages-change");
        Check(Options(), [], "skip", "no-pages-change");
        Check(Options(), ["docs/status.md", "pwa/a file,with commas.html"], "deploy", "newer-tested-sha");
    }

    [Theory]
    [InlineData("short")]
    [InlineData("nonhex")]
    [InlineData("leading-space")]
    public void An_invalid_live_version_never_counts_as_ancestry(string scenario)
    {
        var options = Options();
        options["--live"] = scenario switch
        {
            "short" => new string('b', 39),
            "nonhex" => new string('g', 40),
            _ => " " + Live
        };
        Check(options, ["pwa/index.html"], "skip", "live-sha-unavailable");
    }

    [Fact]
    public void PowerShell_case_matching_and_existing_sha_regex_semantics_are_preserved()
    {
        var options = Options();
        options["--live"] = Live.ToUpperInvariant();
        options["--status"] = "AHEAD";
        options["--main-status"] = "IDENTICAL";
        options["--rollback-status"] = "AHEAD";
        Check(options, ["DESIGN/FONTS/font.woff2"], "deploy", "newer-tested-sha");
        options["--head"] = Live;
        Check(options, [], "skip", "already-live");
        options["--head"] = "not-validated-by-the-script";
        options["--live"] = Live + "\n";
        Check(options, ["pwa/index.html"], "deploy", "newer-tested-sha");
    }

    [Fact]
    public void First_failed_guard_wins_even_when_later_evidence_also_fails()
    {
        var options = new Dictionary<string, string> { ["--head"] = Head };
        Check(options, null, "skip", "main-ancestry-unproven");
        options["--main-status"] = "ahead";
        Check(options, null, "skip", "rollback-held");
        options["--rollback-status"] = "ahead";
        options["--status"] = "identical";
        Check(options, null, "skip", "live-sha-unavailable");
        options["--live"] = Live;
        Check(options, null, "skip", "already-live");
        options["--status"] = "behind";
        Check(options, null, "skip", "live-ancestry-unproven");
        options["--status"] = "ahead";
        Check(options, null, "skip", "no-pages-change");
    }

    [Fact]
    public void PowerShell_string_comparisons_use_invariant_linguistic_matching()
    {
        var options = Options();
        options["--status"] = "a\0head";
        Check(options, ["pwa/index.html"], "deploy", "newer-tested-sha");
    }

    [Fact]
    public void PowerShell_path_regex_uses_current_culture_unlike_string_comparisons()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("tr-TR");
            var options = Options();
            options["--main-status"] = "IDENTICAL";
            Check(options, ["DESIGN/FONTS/font.woff2"], "skip", "no-pages-change");
            Check(options, ["design/fonts/font.woff2"], "deploy", "newer-tested-sha");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    public static TheoryData<string[]> MalformedArguments => new()
    {
        Array.Empty<string>(), new[] { "--head" }, new[] { "--head", "" },
        new[] { "--head", "a", "--unknown", "value" }, new[] { "--head", "a", "--live" },
        new[] { "--head", "a", "--head", "b" }, new[] { "--head", "a", "--files", "--files" },
        new[] { "--head", "a", "--help" }
    };

    [Theory]
    [MemberData(nameof(MalformedArguments))]
    public void Malformed_arguments_are_visible_refusals_not_gate_decisions(string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["pages-gate", .. args], output));
        Assert.StartsWith("pages-gate: expected --head SHA", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_dispatches_without_catalog_or_evidence(string flag)
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["pages-gate", flag], output));
        Assert.Contains("pages-gate --head SHA", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Files_stop_at_the_next_scalar_option()
    {
        using var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(0, Program.Run(["pages-gate", "--head", Head, "--files", "pwa/index.html",
            "--main-status", "ahead", "--live", Live, "--status", "ahead", "--rollback-status", "ahead"], output));
        Assert.Equal("deploy\nnewer-tested-sha\n", output.ToString());
    }

    static Dictionary<string, string> Options() => new()
    {
        ["--head"] = Head, ["--live"] = Live, ["--status"] = "ahead",
        ["--main-status"] = "ahead", ["--rollback-status"] = "ahead"
    };

    static void Check(Dictionary<string, string> options, string[]? files, string decision, string reason)
    {
        var args = new List<string> { "pages-gate" };
        foreach (var (key, value) in options) { args.Add(key); args.Add(value); }
        if (files is not null) { args.Add("--files"); args.AddRange(files); }
        using var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(0, Program.Run(args.ToArray(), output));
        Assert.Equal($"{decision}\n{reason}\n", output.ToString());
    }
}
