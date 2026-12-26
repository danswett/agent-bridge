using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

public class LaunchTests
{
    const string Uuid = "6f1c2a9e-4b7d-4f0a-9b8e-2d1c3e4f5a6b";

    static LaunchRequest Launch(string? agent = null, string? workspace = null, string? resume = null, string? model = null, string? permissions = null,
        string? prompt = null, IReadOnlyList<AttachmentRef>? attachments = null) =>
        new() { Request = Uuid, Agent = agent, Workspace = workspace, Resume = resume, Model = model, Permissions = permissions, Prompt = prompt, Attachments = attachments };

    [Fact]
    public void A_launch_may_leave_every_setting_to_the_machine()
    {
        Assert.Null(LaunchProtocol.Check(Launch()));
        Assert.Null(LaunchProtocol.Check(Launch(agent: "agency", workspace: "Bridge", model: "claude-opus-5.5", permissions: "allowAll", prompt: "Review the open PR")));
        // An empty model is the agent's own default, over the machine's.
        Assert.Null(LaunchProtocol.Check(Launch(model: "")));
    }

    [Theory, InlineData("\"fleet-ado\""), InlineData("[null]"), InlineData("[3]")]
    public void Task_profile_selection_cannot_be_lossily_read_as_default(string value)
    {
        var data = JsonSerializer.Deserialize<JsonElement>($$"""{"request":"{{Uuid}}","agent":"agency","mcpProfiles":{{value}}}""");
        Assert.Throws<MalformedRecordException>(() => Received.Read<LaunchRequest>(data));
    }

    [Fact]
    public void A_claim_is_opaque_but_bounded_and_watch_inputs_are_strict()
    {
        Assert.Null(LaunchProtocol.Check(Launch() with { Claim = new string('x', 200), DisplayRole = "builder", EndWhenIdle = true }));
        Assert.Equal("claim must be 1 to 200 characters without control characters",
            LaunchProtocol.Check(Launch() with { Claim = new string('x', 201), DisplayRole = "builder" }));
        foreach (var json in new[] { "{}", """{"request":"REQ","deadline":"tomorrow"}""",
            """{"request":"REQ","deadline":"2026-12-04T07:00:00Z","other":true}""",
            """{"request":"REQ","request":"REQ"}""" })
        { Assert.Throws<ArgumentException>(() => LaunchWatch.Read(JsonSerializer.Deserialize<JsonElement>(json.Replace("REQ", Uuid)))); }
    }

    [Fact]
    public void A_claim_requires_a_display_role_but_a_display_role_needs_no_claim()
    {
        Assert.Equal("claim requires displayRole", LaunchProtocol.Check(Launch() with { Claim = "assigned-slice" }));
        Assert.Null(LaunchProtocol.Check(Launch() with { DisplayRole = "builder" }));
    }

    // #9062: the committed claim's ids, typed, so no host parses the opaque claim.
    [Fact]
    public void An_assignment_is_ids_only_and_needs_a_claim()
    {
        var assignment = new LaunchAssignment { Project = "slipgates", Repository = "danswett/agent-bridge", WorkItems = [9062], Prs = [9657] };
        var launch = Launch() with { Claim = "agent-bridge#9062|builder", DisplayRole = "builder", Assignment = assignment };
        Assert.Null(LaunchProtocol.Check(launch));
        var json = JsonSerializer.Serialize(launch, ProtocolJson.Options);
        Assert.Contains("""
            "assignment":{"project":"slipgates","repository":"danswett/agent-bridge","workItems":[9062],"prs":[9657]}
            """, json);
        Assert.Equal(launch, JsonSerializer.Deserialize<LaunchRequest>(json, ProtocolJson.Options));
        Assert.Null(LaunchProtocol.Check(launch with { Assignment = new LaunchAssignment { Project = "slipgates", Repository = "o/r" } }));

        Assert.Equal("assignment requires claim", LaunchProtocol.Check(Launch() with { DisplayRole = "builder", Assignment = assignment }));
        const string IdsOnly = "assignment holds ids only: a project, an owner/name repository and at most 4 distinct positive work item and PR numbers";
        foreach (var bad in new LaunchAssignment[]
        {
            assignment with { Project = "slip gates" }, assignment with { Project = null }, assignment with { Repository = "agent-bridge" },
            assignment with { Repository = "o/r/x" }, assignment with { WorkItems = [0] }, assignment with { Prs = [9657, 9657] },
            assignment with { WorkItems = [1, 2, 3], Prs = [4, 5] },
        })
        { Assert.Equal(IdsOnly, LaunchProtocol.Check(launch with { Assignment = bad })); }
    }

    [Fact]
    public void A_launch_names_only_launchers_and_permissions_the_protocol_knows()
    {
        Assert.StartsWith("unknown agent 'gemini'", LaunchProtocol.Check(Launch(agent: "gemini")));
        Assert.StartsWith("unknown permissions 'yolo'", LaunchProtocol.Check(Launch(permissions: "yolo")));
    }

    [Fact]
    public void End_when_idle_is_only_for_a_new_session_that_is_not_a_lead()
    {
        Assert.Null(LaunchProtocol.CheckEndWhenIdle(Launch(resume: "s") with { EndWhenIdle = false, CoordinatorRole = "lead" }));
        Assert.Null(LaunchProtocol.CheckEndWhenIdle(Launch() with { EndWhenIdle = true, DisplayRole = "reviewer" }));
        Assert.Equal("endWhenIdle is only for a new session", LaunchProtocol.CheckEndWhenIdle(Launch(resume: "s") with { EndWhenIdle = true }));
        Assert.Equal("endWhenIdle is only for a new session", LaunchProtocol.CheckEndWhenIdle(Launch() with
        { EndWhenIdle = true, Transfer = new LaunchTransfer { From = "device", Session = "s" } }));
        Assert.Equal("endWhenIdle is refused for a lead", LaunchProtocol.CheckEndWhenIdle(Launch() with { EndWhenIdle = true, CoordinatorRole = "quality" }));
        Assert.Equal("endWhenIdle is refused for a lead", LaunchProtocol.CheckEndWhenIdle(Launch() with { EndWhenIdle = true, DisplayRole = "lead" }));
    }

    [Fact]
    public void A_role_is_letters_digits_and_hyphens_only_and_may_be_left_out()
    {
        Assert.Null(LaunchProtocol.Check(new LaunchRequest { Request = Uuid, Role = "review-2" }));
        foreach (var bad in new[] { "", "-lead", "a b", "a_b", "a.b", "a;b", "--disable-mcp-server", new string('a', 65) })
        {
            Assert.Contains("is not a role name", LaunchProtocol.Check(new LaunchRequest { Request = Uuid, Role = bad }));
        }
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("gpt 6")]
    [InlineData("a\"b")]
    [InlineData("x;rm")]
    public void A_model_that_could_be_read_as_an_option_or_split_on_a_command_line_is_refused(string model) =>
        Assert.EndsWith("is not a model any agent offers", LaunchProtocol.Check(Launch(model: model)));

    [Fact]
    public void A_resume_reopens_in_its_own_folder_so_naming_a_workspace_too_is_refused()
    {
        Assert.Equal("a resumed session reopens in its own folder; name a workspace or a session to resume, not both",
            LaunchProtocol.Check(Launch(resume: "0f3c", workspace: "Bridge")));
        Assert.Null(LaunchProtocol.Check(Launch(resume: "0f3c")));
    }

    [Fact]
    public void A_prompt_is_bounded_and_may_not_start_a_command()
    {
        Assert.Null(LaunchProtocol.Check(Launch(prompt: new string('a', LaunchProtocol.MaxPrompt))));
        Assert.StartsWith("the prompt is longer than 16 KiB", LaunchProtocol.Check(Launch(prompt: new string('a', LaunchProtocol.MaxPrompt + 1))));
        Assert.StartsWith("a prompt cannot start with /", LaunchProtocol.Check(Launch(prompt: " \n/help")));
        Assert.StartsWith("a prompt cannot start with !", LaunchProtocol.Check(Launch(prompt: "!rm -rf .")));
    }

    [Fact]
    public void Attachments_are_uuids_sent_first_at_most_ten_and_each_once()
    {
        var a = new AttachmentRef { Id = "4c1d7e2a-9b3f-4e6a-8c5d-0f1e2d3c4b5a" };
        Assert.Null(LaunchProtocol.Check(Launch(attachments: [a])));
        Assert.Equal("the same attachment is in the launch twice", LaunchProtocol.Check(Launch(attachments: [a, a])));
        Assert.StartsWith("each attachment must be the UUID", LaunchProtocol.Check(Launch(attachments: [new AttachmentRef { Id = "x" }])));
        Assert.StartsWith("a launch carries at most 10", LaunchProtocol.Check(Launch(attachments: [.. Enumerable.Range(0, 11).Select(_ => new AttachmentRef { Id = Guid.NewGuid().ToString() })])));
    }

    [Fact]
    public void A_prompt_reaches_the_agent_as_one_line()
    {
        Assert.Equal("Fix the build   and open a PR", LaunchProtocol.Flatten("  Fix the build\r\n and open\ta PR\n"));
        Assert.Equal("one two", LaunchProtocol.Flatten("one\u2028two"));
        Assert.Equal("", LaunchProtocol.Flatten(null));
        Assert.DoesNotContain(LaunchProtocol.Flatten("a\tb\u0007c\u2029d"), c => char.IsControl(c) || c is '\u2028' or '\u2029');
    }

    [Fact]
    public void A_launch_reads_from_and_writes_to_the_contract_json_and_an_unknown_outcome_is_unconfirmed()
    {
        var read = JsonSerializer.Deserialize<LaunchRequest>($$"""{"request":"{{Uuid}}","agent":"copilot","workspace":"Bridge","effort":"high","permissions":"ask","prompt":"go","future":true}""", ProtocolJson.Options)!;
        Assert.Equal(("copilot", "Bridge", "high", "ask", "go"), (read.Agent, read.Workspace, read.Effort, read.Permissions, read.Prompt));
        Assert.Equal("""{"outcome":"started","session":"0f3c","launched":{"agent":"copilot","workspace":"Bridge","cwd":"C:\\w","worktree":true,"permissions":"allowAll"}}""",
            JsonSerializer.Serialize(new LaunchResult(LaunchOutcome.Started)
            {
                Session = "0f3c",
                Launched = new LaunchedWith { Agent = "copilot", Workspace = "Bridge", Cwd = @"C:\w", Worktree = true, Permissions = "allowAll" },
            }, ProtocolJson.Options));
        Assert.Equal("""{"outcome":"busy","reason":"why"}""", JsonSerializer.Serialize(new LaunchResult(LaunchOutcome.Busy, "why"), ProtocolJson.Options));
        // Something may have started: never read as refused.
        Assert.Equal(LaunchOutcome.Unconfirmed, JsonSerializer.Deserialize<LaunchResult>("""{"outcome":"queued"}""", ProtocolJson.Options)!.Outcome);
    }

    [Fact]
    public void Launch_options_name_each_agent_by_kind_and_leave_out_what_is_unset()
    {
        var options = new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "agency", Label = "Agency", Kind = AgentKind.Copilot, Models = ["auto"], Profiles = ["home"], Defaults = new LaunchTuning { Profile = "home" } }],
            Workspaces = [new LaunchWorkspace { Label = "Bridge", Path = @"C:\repos\bridge", Isolate = true }],
            Defaults = new LaunchDefaults { Agent = "agency", Workspace = "Bridge", Permissions = "ask" },
        };
        Assert.Equal("""{"agents":[{"id":"agency","label":"Agency","kind":"copilot","models":["auto"],"efforts":[],"contexts":[],"profiles":["home"],"defaults":{"profile":"home"}}],"workspaces":[{"label":"Bridge","path":"C:\\repos\\bridge","isolate":true}],"resumable":[],"defaults":{"agent":"agency","workspace":"Bridge","permissions":"ask"}}""",
            JsonSerializer.Serialize(options, ProtocolJson.Options));
    }

    [Fact]
    public void Launch_options_say_when_resumable_sessions_were_left_out_and_say_nothing_otherwise()
    {
        var defaults = new LaunchDefaults { Permissions = "ask" };
        Assert.DoesNotContain("resumableIncomplete", JsonSerializer.Serialize(new LaunchOptions { Defaults = defaults }, ProtocolJson.Options));
        var partial = JsonSerializer.Serialize(new LaunchOptions { Defaults = defaults, ResumableIncomplete = new ResumableIncomplete(2, "deadline") }, ProtocolJson.Options);
        Assert.Contains("""
            "resumableIncomplete":{"omitted":2,"reason":"deadline"}
            """.Trim(), partial);
        var read = JsonSerializer.Deserialize<LaunchOptions>(partial, ProtocolJson.Options)!;
        Assert.Equal(new ResumableIncomplete(2, "deadline"), read.ResumableIncomplete);
    }

    // L1b contract (Eng R5): headlessForms is additive and optional. Absent it is not written and reads as null (on); present it round-trips;
    // a client built before it, reading the same answer, ignores it and keeps the rest.
    [Fact]
    public void Headless_forms_is_additive_absent_present_and_ignored_by_an_old_client()
    {
        var defaults = new LaunchDefaults { Permissions = "ask" };
        var absent = JsonSerializer.Serialize(new LaunchOptions { Defaults = defaults, Headless = true }, ProtocolJson.Options);
        Assert.DoesNotContain("headlessForms", absent);
        Assert.Null(JsonSerializer.Deserialize<LaunchOptions>(absent, ProtocolJson.Options)!.HeadlessForms);

        var present = JsonSerializer.Serialize(new LaunchOptions { Defaults = defaults, Headless = true, HeadlessForms = false }, ProtocolJson.Options);
        Assert.Contains("\"headlessForms\":false", present);
        Assert.False(JsonSerializer.Deserialize<LaunchOptions>(present, ProtocolJson.Options)!.HeadlessForms);
        Assert.False(Received.Read<LaunchOptions>(JsonSerializer.Deserialize<JsonElement>(present), out _).HeadlessForms);

        var old = JsonSerializer.Deserialize<OldLaunchOptions>(present, ProtocolJson.Options)!;
        Assert.Equal((true, "ask"), (old.Headless, old.Defaults?.Permissions));
    }

    // The launch.options shape as a client built before L1b knew it.
    sealed record OldLaunchOptions
    {
        public LaunchDefaults? Defaults { get; init; }
        public bool? Headless { get; init; }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void A_count_left_out_of_less_than_one_is_not_a_resumable_incomplete(int omitted)
    {
        var json = $$"""{"omitted":{{omitted}},"reason":"deadline"}""";
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<ResumableIncomplete>(json, ProtocolJson.Options));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResumableIncomplete(omitted, "deadline"));
        // Inside the options it is read as absent: the rest of the answer is still good.
        var options = $$"""{"defaults":{"permissions":"ask"},"resumableIncomplete":{{json}}}""";
        Assert.Null(Received.Read<LaunchOptions>(JsonSerializer.Deserialize<JsonElement>(options), out _).ResumableIncomplete);
    }}
