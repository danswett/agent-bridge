using System.Text.Json;
using AgentBridge.Host;
using Xunit;

// #6862: role definitions live in host config (fleet.roles), not in a script or repo pack.
public sealed class FleetRoleCatalogTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "role-catalog-" + Guid.NewGuid().ToString("N"));
    string Folder => Path.Combine(root, "default");

    public FleetRoleCatalogTests() => Directory.CreateDirectory(Folder);
    public void Dispose() => Directory.Delete(root, true);

    const string Catalog = """
        { "version": 1, "fleet": { "share": true, "roles": {
          "builder": { "kind": "builder", "agent": "copilot", "models": [ { "model": "claude-opus-5.5", "effort": "medium", "context": "long_context" } ],
            "handover": { "transcriptMB": 30 }, "brief": "Work your lane.\nOne PR at a time." },
          "reviewer": { "kind": "reviewer", "briefRole": "reviewer", "models": [ { "model": "gpt-6.1-sol", "effort": "high" }, { "model": "claude-sonnet-5.5", "effort": "medium" } ] },
          "chief": { "kind": "lead", "models": [ { "model": "claude-opus-5.5" } ], "handover": { "tokens": 250000, "transcriptMB": 20, "compactions": 15 } }
        } } }
        """;

    void Write(string text) => File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), text);

    [Fact]
    public void A_catalog_reads_every_role_in_file_order()
    {
        Write(Catalog);
        var (roles, problem) = FleetRoleCatalog.Current(Folder);
        Assert.Null(problem);
        Assert.Equal(["builder", "reviewer", "chief"], roles.Select(r => r.Name));
        var builder = roles[0];
        Assert.Equal(("builder", "copilot", new FleetRoleHandover(30, null, null), "Work your lane.\nOne PR at a time."),
            (builder.Kind, builder.Agent, builder.Handover, builder.Brief));
        Assert.Equal([new FleetRoleModel("claude-opus-5.5", "medium", "long_context")], builder.Models);
        Assert.Equal(["gpt-6.1-sol", "claude-sonnet-5.5"], roles[1].Models.Select(m => m.Model));
        Assert.Equal((null, null, "reviewer", null), (roles[1].Agent, roles[1].Brief, roles[1].BriefRole, builder.BriefRole));
        Assert.Equal(new FleetRoleHandover(20, 15, 250000), roles[2].Handover);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{ "version": 1 }""")]
    [InlineData("""{ "fleet": { "share": true } }""")]
    public void No_catalog_is_an_empty_catalog_and_not_a_problem(string? text)
    {
        if (text is not null) { Write(text); }
        Assert.Equal(([], null), (FleetRoleCatalog.Current(Folder).Roles.ToArray(), FleetRoleCatalog.Current(Folder).Problem));
    }

    [Theory]
    [InlineData("\"SG Builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"chief\", \"models\": [ { \"model\": \"m\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"extra\": 1 }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ {\"model\":\"a\"}, {\"model\":\"b\"}, {\"model\":\"c\"}, {\"model\":\"d\"}, {\"model\":\"e\"} ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"-rf now\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\", \"effort\": \"\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" }, { \"model\": \"m\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"agent\": \"bash\", \"models\": [ { \"model\": \"m\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"handover\": {} }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"handover\": { \"transcriptMB\": 0 } }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"handover\": { \"minutes\": 5 } }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"brief\": 7 }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ] }, \"builder\": { \"kind\": \"helper\", \"models\": [ { \"model\": \"m\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"kind\": \"helper\", \"models\": [ { \"model\": \"m\" } ] }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"brief\": \"\\uD800\" }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"briefRole\": \"tester\" }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"briefRole\": \"Builder\" }")]
    [InlineData("\"builder\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ], \"briefRole\": \"builder\", \"brief\": \"Work.\" }")]
    [InlineData("\"builder\\n\": { \"kind\": \"builder\", \"models\": [ { \"model\": \"m\" } ] }")]
    public void One_bad_entry_leaves_the_whole_catalog_unavailable_and_no_other_setting(string roles)
    {
        Write("{ \"fleet\": { \"share\": true, \"roles\": { " + roles + " } } }");
        var (found, problem) = FleetRoleCatalog.Current(Folder);
        Assert.Empty(found);
        Assert.StartsWith("fleet.roles", problem);
        var (settings, fileProblem) = HostSettings.Load(Folder);
        Assert.Equal((null, true), (fileProblem, settings.FleetShare));
        Assert.Empty(settings.SectionProblems);
    }

    [Fact]
    public void A_brief_over_the_prompt_limit_is_refused()
    {
        Write(JsonSerializer.Serialize(new { fleet = new { roles = new { builder = new
            { kind = "builder", models = new[] { new { model = "m" } }, brief = new string('é', 8193) } } } }));
        Assert.StartsWith("fleet.roles", FleetRoleCatalog.Current(Folder).Problem);
    }

    [Theory]
    [InlineData("""{ "version": 2, "fleet": { "roles": {} } }""")]
    [InlineData("""{ "fleet": { "roles": [] } }""")]
    [InlineData("""{ "fleet": """)]
    [InlineData("""{ "fleet": { "roles": { "broken": {} }, "roles": {} } }""")]
    [InlineData("""{ "fleet": { "roles": { "broken": {} } }, "fleet": {} }""")]
    [InlineData("""{ "version": 2, "version": 1, "fleet": { "roles": {} } }""")]
    public void An_unreadable_or_newer_file_is_a_problem_not_an_empty_catalog(string text)
    {
        Write(text);
        Assert.NotNull(FleetRoleCatalog.Current(Folder).Problem);
    }

    // N8c: a launch naming a role class takes its settings from the catalog; a stated value may only agree or fill what it leaves unset.
    [Theory]
    [InlineData("builder", "copilot", null, null, null, null, "claude-opus-5.5/medium/long_context/builder")]
    [InlineData("builder", null, "claude-opus-5.5", "medium", "long_context", "builder", "claude-opus-5.5/medium/long_context/builder")]
    [InlineData("reviewer", "claude", "claude-sonnet-5.5", null, "long_context", null, "claude-sonnet-5.5/medium/long_context/reviewer")]
    [InlineData("reviewer", null, null, null, null, null, "gpt-6.1-sol/high//reviewer")]
    [InlineData("builder", "claude", null, null, null, null, "role builder launches with agent copilot, not claude")]
    [InlineData("reviewer", null, "claude-opus-5.5", null, null, null, "role reviewer launches with model gpt-6.1-sol or claude-sonnet-5.5, not claude-opus-5.5")]
    [InlineData("builder", null, null, "high", null, null, "role builder launches with effort medium, not high")]
    [InlineData("builder", null, null, null, "", null, "role builder launches with context long_context, not ")]
    [InlineData("chief", null, null, null, null, null, "claude-opus-5.5///lead")]
    [InlineData("chief", null, null, null, null, "helper", "role chief launches with display role lead, not helper")]
    [InlineData("tester", null, null, null, null, null, "role tester is not in the role catalog (fleet.roles)")]
    public void A_role_launch_takes_the_catalogs_settings_and_refuses_a_conflict_or_an_unknown_class(string role, string? agent,
        string? model, string? effort, string? context, string? kind, string expected)
    {
        Write(Catalog);
        var (launch, problem) = FleetRoleCatalog.ForLaunch(Folder, role, agent, model, effort, context, kind);
        Assert.Equal(expected, problem ?? $"{launch!.Model}/{launch.Effort}/{launch.Context}/{launch.Kind}");
        Assert.True(launch is null != (problem is null));
        // Owner S54: of these classes only the lead chief takes its role seat.
        Assert.Equal(role == "chief" && launch is not null ? "chief" : null, launch?.Seat);
    }

    // #6071 (N9): the class's brief goes first, then a blank line and the caller's prompt; a class with no brief leaves the prompt as
    // given; the two together over the prompt limit refuse.
    [Fact]
    public void A_role_brief_goes_ahead_of_the_prompt_and_both_must_fit_the_prompt_limit()
    {
        Write(Catalog);
        var builder = FleetRoleCatalog.ForLaunch(Folder, "builder", null, null, null, null, null).Launch!;
        var reviewer = FleetRoleCatalog.ForLaunch(Folder, "reviewer", null, null, null, null, null).Launch!;
        Assert.Equal(("Work your lane.\nOne PR at a time.\n\nFix #42.", null), FleetRoleCatalog.WithBrief(builder, "Fix #42."));
        Assert.Equal(("Work your lane.\nOne PR at a time.", null), FleetRoleCatalog.WithBrief(builder, null));
        Assert.Equal(("Fix #42.", null), FleetRoleCatalog.WithBrief(reviewer, "Fix #42."));
        Assert.Equal((null, "reviewer"), (builder.BriefRole, reviewer.BriefRole));
        Assert.Equal((null, null), FleetRoleCatalog.WithBrief(null, null));
        var (composed, problem) = FleetRoleCatalog.WithBrief(builder, new string('x', AgentBridge.Protocol.LaunchProtocol.MaxPrompt - 20));
        Assert.Null(composed);
        Assert.Equal($"role brief and prompt together are over {AgentBridge.Protocol.LaunchProtocol.MaxPrompt} bytes", problem);
    }

    [Fact]
    public void A_role_launch_fails_closed_when_the_catalog_is_unavailable()
    {
        Write("""{ "fleet": { "roles": { "builder": {} } } }""");
        Assert.StartsWith("role catalog unavailable: fleet.roles", FleetRoleCatalog.ForLaunch(Folder, "builder", null, null, null, null, null).Problem);
        Assert.StartsWith("role catalog unavailable", FleetRoleCatalog.ForLaunch("", "builder", null, null, null, null, null).Problem);
    }

    async Task<(int Exit, string Output, string Error)> Cli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetRoleCatalog.RunAsync(["fleet", "roles", .. args], root, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Fleet_roles_lists_the_catalog_as_json_and_text()
    {
        Write(Catalog);
        var json = await Cli("--json");
        Assert.Equal((0, ""), (json.Exit, json.Error));
        var roles = JsonSerializer.Deserialize<JsonElement>(json.Output).GetProperty("roles");
        Assert.Equal(["builder", "reviewer", "chief"], roles.EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        Assert.Equal("Work your lane.\nOne PR at a time.", roles[0].GetProperty("brief").GetString());
        var text = await Cli("--profile", "default");
        Assert.Equal(0, text.Exit);
        Assert.Contains("reviewer (reviewer): gpt-6.1-sol/high, claude-sonnet-5.5/medium", text.Output);
    }

    [Fact]
    public async Task Fleet_roles_reports_an_unavailable_catalog_and_refuses_bad_arguments()
    {
        Write("""{ "fleet": { "roles": { "builder": {} } } }""");
        var result = await Cli("--json");
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("fleet.roles", JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("problem").GetString());
        Assert.Equal(2, (await Cli("--json", "--json")).Exit);
        Assert.Equal(2, (await Cli("--profile", "..")).Exit);
        Assert.Equal(2, (await Cli("--role", "builder")).Exit);
    }
}
