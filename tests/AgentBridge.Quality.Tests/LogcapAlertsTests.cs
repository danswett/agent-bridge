namespace AgentBridge.Quality.Tests;

public sealed class LogcapAlertsTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    const string Kql = "// ==== logcap-80: warning\n// ==== logcap-overquota: stopped\n";
    const string Monitoring = """
        loadTextContent('../../ops/queries/relay.kql')
        'logcap-80:' 'logcap-overquota:'
        Microsoft.Insights/scheduledQueryRules
        Microsoft.Insights/scheduledQueryRules
        Microsoft.Insights/scheduledQueryRules
        A-LOGCAP 80 percent
        severity: 2
        autoMitigate: true
        A-LOGCAP collection stopped
        severity: 2
        autoMitigate: true
        ops/runbooks/log-cap.md ops/runbooks/log-cap.md
        """;
    const string Main = "logDailyCapGb: logDailyCapGb";
    const string Alerts = "| A-LOGCAP | 2 | Built |\n";

    public LogcapAlertsTests()
    {
        Write("ops/queries/relay.kql", Kql);
        Write("infra/modules/monitoring.bicep", Monitoring);
        Write("infra/main.bicep", Main);
        Write("ops/alerts.md", Alerts);
    }

    public void Dispose() => Fixture.Delete(root);

    void Write(string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    (int Code, string Text) Run(string? repo = null)
    {
        using var output = new StringWriter();
        var code = Program.Run(["logcap-alerts", "--repo", repo ?? root], output);
        return (code, output.ToString());
    }

    [Fact]
    public void The_real_logcap_alerts_keep_every_original_wiring_check()
    {
        var result = Run(ChangedFiles.RepoRoot(AppContext.BaseDirectory));
        Assert.Equal(0, result.Code);
        Assert.Equal("A-LOGCAP checks passed" + Environment.NewLine, result.Text);
    }

    [Theory]
    [InlineData("ops/queries/relay.kql")]
    [InlineData("infra/modules/monitoring.bicep")]
    [InlineData("infra/main.bicep")]
    [InlineData("ops/alerts.md")]
    public void Changes_to_checked_inputs_select_the_native_tests_in_ci(string file)
    {
        var repo = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var selector = new Selector(Catalog.Load(Path.Combine(repo, "quality", "catalog.yml")), ProjectGraph.Load(repo));
        Assert.Contains("quality-tool", Fixture.Ids(selector.Select([file], ring: 1)));
    }

    [Fact]
    public void Passing_inputs_keep_the_original_success_line_and_exit_code()
    {
        Assert.Equal((0, "A-LOGCAP checks passed" + Environment.NewLine), Run());
    }

    [Theory]
    [InlineData("kql", "logcap-80:", "missing:", "relay.kql has no '// ==== logcap-80' query")]
    [InlineData("kql", "logcap-overquota:", "missing:", "relay.kql has no '// ==== logcap-overquota' query")]
    [InlineData("kql", "// ====", "prefix // ====", "relay.kql has no '// ==== logcap-80' query")]
    [InlineData("monitoring", "'logcap-80:'", "'LOGCAP-80:'", "monitoring.bicep does not load the 'logcap-80' query from relay.kql")]
    [InlineData("monitoring", "'logcap-overquota:'", "'missing:'", "monitoring.bicep does not load the 'logcap-overquota' query from relay.kql")]
    [InlineData("monitoring", "loadTextContent", "missing", "monitoring.bicep does not read ops/queries/relay.kql")]
    [InlineData("monitoring", "Microsoft.Insights/scheduledQueryRules", "missing", "monitoring.bicep needs two new scheduledQueryRules")]
    [InlineData("monitoring", "A-LOGCAP 80 percent", "missing", "the 80% rule must be severity 2 with autoMitigate")]
    [InlineData("monitoring", "A-LOGCAP collection stopped", "missing", "the stopped rule must be severity 2 with autoMitigate")]
    [InlineData("monitoring", "severity: 2", "severity: 1", "the 80% rule must be severity 2 with autoMitigate")]
    [InlineData("monitoring", "autoMitigate: true", "autoMitigate: false", "the stopped rule must be severity 2 with autoMitigate")]
    [InlineData("monitoring", "ops/runbooks/log-cap.md", "missing", "both rule descriptions must name ops/runbooks/log-cap.md")]
    [InlineData("main", "logDailyCapGb:", "missing:", "main.bicep does not pass logDailyCapGb to the monitoring module")]
    [InlineData("alerts", "Built", "Planned", "ops/alerts.md does not list A-LOGCAP as Built")]
    public void Each_original_assertion_reports_its_original_failure(string input, string before, string after, string failure)
    {
        var (path, text) = input switch
        {
            "kql" => ("ops/queries/relay.kql", Kql),
            "monitoring" => ("infra/modules/monitoring.bicep", Monitoring),
            "main" => ("infra/main.bicep", Main),
            _ => ("ops/alerts.md", Alerts),
        };
        Write(path, text.Replace(before, after, StringComparison.Ordinal));
        var result = Run();
        Assert.Equal(1, result.Code);
        Assert.Contains("FAIL: " + failure + Environment.NewLine, result.Text);
        Assert.DoesNotContain("checks passed", result.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Alerts + Alerts)]
    [InlineData("prefix " + Alerts)]
    public void Exactly_one_built_row_must_start_at_the_beginning_of_a_line(string alerts)
    {
        Write("ops/alerts.md", alerts);
        Assert.Equal((1, "FAIL: ops/alerts.md does not list A-LOGCAP as Built" + Environment.NewLine), Run());
    }

    [Theory]
    [InlineData("Microsoft.Insights/scheduledQueryRules", 2, "monitoring.bicep needs two new scheduledQueryRules")]
    [InlineData("ops/runbooks/log-cap.md", 1, "both rule descriptions must name ops/runbooks/log-cap.md")]
    public void One_fewer_than_the_required_rules_or_runbook_references_fails(string marker, int count, string failure)
    {
        Write("infra/modules/monitoring.bicep", Monitoring.Replace(marker, "", StringComparison.Ordinal)
            + string.Concat(Enumerable.Repeat(marker + "\n", count)));
        Assert.Equal((1, "FAIL: " + failure + Environment.NewLine), Run());
    }

    [Fact]
    public void Regex_checks_remain_case_insensitive_but_literal_and_count_checks_do_not()
    {
        Write("ops/queries/relay.kql", Kql.ToUpperInvariant().Replace("\n", "\r\n"));
        Write("infra/main.bicep", Main.ToUpperInvariant());
        Write("ops/alerts.md", Alerts.ToUpperInvariant());
        Write("infra/modules/monitoring.bicep", Monitoring
            .Replace("loadTextContent", "LOADTEXTCONTENT", StringComparison.Ordinal)
            .Replace("severity", "SEVERITY", StringComparison.Ordinal)
            .Replace("autoMitigate", "AUTOMITIGATE", StringComparison.Ordinal));
        Assert.Equal(0, Run().Code);
        Write("infra/modules/monitoring.bicep", Monitoring.Replace("scheduledQueryRules", "SCHEDULEDQUERYRULES", StringComparison.Ordinal));
        Assert.Equal((1, "FAIL: monitoring.bicep needs two new scheduledQueryRules" + Environment.NewLine), Run());
    }

    [Fact]
    public void All_failures_are_reported_in_the_original_order_without_a_success_line()
    {
        Write("ops/queries/relay.kql", "");
        Write("infra/modules/monitoring.bicep", "");
        Write("infra/main.bicep", "");
        Write("ops/alerts.md", "");
        string[] failures =
        [
            "relay.kql has no '// ==== logcap-80' query",
            "monitoring.bicep does not load the 'logcap-80' query from relay.kql",
            "relay.kql has no '// ==== logcap-overquota' query",
            "monitoring.bicep does not load the 'logcap-overquota' query from relay.kql",
            "monitoring.bicep does not read ops/queries/relay.kql",
            "monitoring.bicep needs two new scheduledQueryRules",
            "the 80% rule must be severity 2 with autoMitigate",
            "the stopped rule must be severity 2 with autoMitigate",
            "both rule descriptions must name ops/runbooks/log-cap.md",
            "main.bicep does not pass logDailyCapGb to the monitoring module",
            "ops/alerts.md does not list A-LOGCAP as Built",
        ];
        Assert.Equal((1, string.Concat(failures.Select(f => "FAIL: " + f + Environment.NewLine))), Run());
    }

    [Fact]
    public void Missing_input_is_an_explicit_io_error_not_a_pass()
    {
        File.Delete(Path.Combine(root, "ops", "queries", "relay.kql"));
        var result = Run();
        Assert.Equal(1, result.Code);
        Assert.StartsWith("FAIL: ", result.Text);
        Assert.Contains("relay.kql", result.Text);
        Assert.DoesNotContain("checks passed", result.Text);
    }
}
