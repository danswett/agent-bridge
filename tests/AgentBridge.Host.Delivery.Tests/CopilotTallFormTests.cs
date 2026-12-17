using System.Text.Json;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;
using Xunit;

public sealed class CopilotTallFormTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    static List<string> Screen() =>
        [.. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "screens", "copilot-tall-form.txt"))];

    static JsonElement Arguments() => JsonSerializer.SerializeToElement(new
    {
        message = string.Join("\n", Enumerable.Range(1, 12).Select(n => $"{n}. This is a long question drawn the way an agent asks one when it explains its reasoning at length before it asks, so that the form grows taller than the console window that shows it.")),
        requestedSchema = new { properties = new
        {
            approach = new { type = "string", title = "Which approach", oneOf = new[]
            {
                new { @const = "first-value", title = "first" },
                new { @const = "second-value", title = "second" },
                new { @const = "third-value", title = "third" },
            } },
            proceed = new { type = "boolean", title = "Proceed now" },
            notes = new { type = "string", title = "Notes" },
        } },
    });

    static CopilotForm Verified(JsonElement arguments)
    {
        var question = QuestionMapper.FromCopilotAskUser("q1", arguments, Fixture.T0);
        return CopilotForm.Read(arguments).Form!.VerifiedFor(question)!;
    }

    [Fact]
    public async Task A_phone_answer_to_the_recorded_30_row_form_is_recorded_after_value_based_keys()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", Arguments(), 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new Replay(events);
        var service = new AnswerService(source, f.Processes, injector, injector, injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome, PlatformSupported = true, ResumeWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1), FormRecheck = TimeSpan.Zero,
        });
        var answer = CopilotPlannerTests.Answer(new { approach = "second-value", proceed = true, notes = "Go" }) with { Id = Id, Question = "q1" };

        var result = await service.AnswerAsync(answer, sender: "phone");

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(3, injector.Entered);
        Assert.Equal(KeyPlan.Up + KeyPlan.Up + KeyPlan.Down, injector.Sends[0].Text);
        Assert.All(injector.Sends, s => Assert.NotEmpty(s.Expect!));
    }

    [Fact]
    public void Clipped_screen_checks_require_event_verified_question_text_names_and_values()
    {
        var args = Arguments();
        var question = QuestionMapper.FromCopilotAskUser("q1", args, Fixture.T0);
        var form = CopilotForm.Read(args).Form!;
        Assert.Equal(30, Screen().Count);
        Assert.NotNull(CopilotFormScreen.Showing(Screen(), form, 0));
        Assert.Null(CopilotFormScreen.Showing(Screen(), Verified(args), 0));
        Assert.Null(form.VerifiedFor(question with { Message = "Another question" }));
        Assert.Null(form.VerifiedFor(question with { Fields = [question.Fields[0] with { Name = "other" }, .. question.Fields.Skip(1)] }));
        Assert.Null(form.VerifiedFor(question with { Fields = [question.Fields[0] with
            { Options = [new Option("other", "second")] }, .. question.Fields.Skip(1)] }));
    }

    [Theory]
    [InlineData("wrong field")]
    [InlineData("permission")]
    [InlineData("MCP")]
    [InlineData("MCP clipped border")]
    [InlineData("under")]
    public void A_clipped_form_never_overrides_a_conflicting_focus_or_prompt(string change)
    {
        var rows = Screen();
        if (change == "wrong field") { rows[23] = " Proceed now:"; }
        if (change == "permission") { rows = ["Run command", " \u276F 1. Yes", " 2. No (Esc)"]; }
        if (change == "MCP") { rows = [rows[^1], " github needs information.", .. rows]; }
        if (change == "MCP clipped border") { rows = [" github needs information.", .. rows]; }
        if (change == "under") { rows.Add("Another input"); }
        Assert.NotNull(CopilotFormScreen.Showing(rows, Verified(Arguments()), 0));
    }

    [Theory]
    [InlineData("github needs", "information.")]
    [InlineData("github needs", " information.")]
    [InlineData("github", "needs information.")]
    [InlineData("github needs informa", "tion.")]
    [InlineData("github-", "Copilot needs information.")]
    public void A_wrapped_other_tool_heading_with_a_clipped_border_refuses_all_form_keys(string first, string second)
    {
        List<string> rows = [" " + first, " " + second, .. Screen()];
        var form = Verified(Arguments());

        Assert.Equal(FormCheck.Heading, CopilotFormScreen.Diagnose(rows, form, 0).Check);
        Assert.False(CopilotFormScreen.Untouched(rows, form, 0));
        Assert.Null(CopilotFormScreen.Input(rows, form, 0));
        Assert.False(CopilotFormScreen.Cancels(rows, form, 0));
    }

    [Theory]
    [InlineData("Copilot needs", "information.")]
    [InlineData("Copilot needs", " information.")]
    [InlineData("Copilot", "needs information.")]
    public void A_wrapped_Copilot_heading_with_a_clipped_border_keeps_the_verified_form(string first, string second)
    {
        List<string> rows = [" " + first, " " + second, .. Screen()];
        var form = Verified(Arguments());

        Assert.Null(CopilotFormScreen.Showing(rows, form, 0));
        Assert.True(CopilotFormScreen.Untouched(rows, form, 0));
    }

    [Fact]
    public async Task A_wrapped_other_tool_heading_stops_the_answer_service_before_any_key_is_sent()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", Arguments(), 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new Replay(events, (_, rows) => [" " + new string('g', 105) + " needs", " information.", .. rows]);
        var service = new AnswerService(source, f.Processes, injector, injector, injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome, PlatformSupported = true, ResumeWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1), FormRecheck = TimeSpan.Zero,
        });
        var answer = CopilotPlannerTests.Answer(new { approach = "second-value", proceed = true, notes = "Go" }) with { Id = Id, Question = "q1" };

        var result = await service.AnswerAsync(answer, sender: "phone");

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Empty(injector.Sends);
        Assert.Equal(0, injector.Entered);
    }

    [Fact]
    public void An_option_list_whose_heading_is_also_offscreen_uses_the_verified_keyboard_field()
    {
        var form = Verified(Arguments());
        var rows = Screen().Skip(24).ToList();
        Assert.Null(CopilotFormScreen.Showing(rows, form, 0));
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, 1));
    }

    const string MiddleHints = " enter accept \u00B7 tab next \u00B7 shift+tab prev \u00B7 ctrl+d decline \u00B7 esc cancel";

    static JsonElement FourFields() => JsonSerializer.SerializeToElement(new
    {
        message = Arguments().GetProperty("message").GetString(),
        requestedSchema = new { properties = new
        {
            approach = Arguments().GetProperty("requestedSchema").GetProperty("properties").GetProperty("approach"),
            proceed = new { type = "boolean", title = "Proceed now" },
            another = new { type = "boolean", title = "Another decision" },
            notes = new { type = "string", title = "Notes" },
        } },
    });

    static List<string> HeadinglessMiddle() =>
        [" \u276F Yes", "   No", "", MiddleHints, new string('\u2500', 120)];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_headingless_list_cannot_identify_either_of_two_middle_fields(int index)
    {
        var form = Verified(FourFields());
        var rows = HeadinglessMiddle();

        Assert.Equal(FormCheck.FieldHeading, CopilotFormScreen.Diagnose(rows, form, index).Check);
        Assert.False(CopilotFormScreen.Untouched(rows, form, index));
        Assert.Null(CopilotFormScreen.Input(rows, form, index));
        Assert.False(CopilotFormScreen.Cancels(rows, form, index));
    }

    [Theory]
    [InlineData(1, "Proceed now:")]
    [InlineData(2, "Another decision:")]
    public void A_visible_heading_identifies_the_middle_field_even_when_the_hints_are_shared(int index, string heading)
    {
        var form = Verified(FourFields());
        List<string> rows = [" " + heading, .. HeadinglessMiddle()];

        Assert.Null(CopilotFormScreen.Showing(rows, form, index));
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, index == 1 ? 2 : 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conflicting_tool_and_ambiguous_middle_focus_stop_before_any_keys_for_that_field(bool middle)
    {
        using var f = new Fixture();
        var args = middle ? FourFields() : Arguments();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", args, 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new Replay(events, (entered, rows) => middle
            ? entered == 0 ? rows : HeadinglessMiddle()
            : [" github needs information.", .. rows]);
        var service = new AnswerService(source, f.Processes, injector, injector, injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome, PlatformSupported = true, ResumeWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1), FormRecheck = TimeSpan.Zero,
        });
        var answer = CopilotPlannerTests.Answer(new { approach = "second-value", proceed = true, another = true, notes = "Go" });
        if (!middle) { answer = CopilotPlannerTests.Answer(new { approach = "second-value", proceed = true, notes = "Go" }); }

        var result = await service.AnswerAsync(answer with { Id = Id, Question = "q1" }, sender: "phone");

        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(middle ? 1 : 0, injector.Entered);
        Assert.Equal(middle ? 2 : 0, injector.Sends.Count);
        Assert.DoesNotContain(injector.Sends, send => send.Text.Contains('\t') || send.Submit == SubmitKey.Tab);
        if (!middle) { Assert.Equal(AnswerOutcome.Refused, result.Outcome); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_permission_above_a_clipped_form_stops_the_answer(bool framed, bool headingVisible)
    {
        List<string> prompt = ["Allow Copilot to run this command?", " \u276F 1. Yes", "   2. No (Esc)", "",
            " \u2191\u2193 to navigate \u00B7 enter to select \u00B7 esc to cancel"];
        if (framed) { prompt = ["\u256D\u2500\u2500\u2500\u256E", .. prompt.Select(r => "\u2502 " + r + " \u2502"), "\u2570\u2500\u2500\u2500\u256F"]; }
        List<string> rows = [.. prompt, "", .. (headingVisible ? Screen() : Screen().Skip(24))];
        var form = Verified(Arguments());

        Assert.Equal(FormCheck.Prompted, CopilotFormScreen.Diagnose(rows, form, 0).Check);
        Assert.False(CopilotFormScreen.Untouched(rows, form, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_middle_fields_colon_option_cannot_impersonate_another_middle_heading(bool selected)
    {
        var form = Verified(JsonSerializer.SerializeToElement(new { message = "Four decisions.", requestedSchema = new { properties = new
        {
            first = new { type = "boolean", title = "First" }, expected = new { type = "boolean", title = "Expected" },
            actual = new { type = "string", title = "Actual", @enum = new[] { "Expected:", "Other value" } },
            last = new { type = "boolean", title = "Last" },
        } } }));
        List<string> rows = [" Actual:", (selected ? " \u276F " : "   ") + "Expected:",
            (selected ? "   " : " \u276F ") + "Other value", MiddleHints, new string('\u2500', 120)];

        Assert.Null(CopilotFormScreen.Showing(rows, form, 2));
        Assert.True(CopilotFormScreen.Untouched(rows, form, 2));
        Assert.Equal(FormCheck.FieldHeading, CopilotFormScreen.Diagnose(rows, form, 1).Check);
        Assert.False(CopilotFormScreen.Untouched(rows, form, 1));
        Assert.Equal(FormCheck.FieldHeading, CopilotFormScreen.Diagnose(rows.Skip(1).ToList(), form, 2).Check);
        rows.Insert(0, " Expected:");
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, 1));
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, 2));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_clipped_list_keeps_numbered_options_and_an_offscreen_pointer(bool numbered, bool pointerVisible)
    {
        string[] labels = numbered ? ["1. Small", "2. Large", "3. Huge"] : ["Small", "Large", "Huge"];
        var form = Verified(JsonSerializer.SerializeToElement(new { message = "Pick a size.", requestedSchema = new { properties = new
        {
            pick = new { type = "string", title = "Pick", @enum = labels },
        } } }));
        List<string> rows = [" Pick:", " \u276F " + labels[0], "   " + labels[1], "   " + labels[2], "",
            " enter accept \u00B7 ctrl+d decline \u00B7 esc cancel", new string('\u2500', 120)];
        if (!pointerVisible) { rows = [.. rows.Skip(2)]; }

        Assert.Null(CopilotFormScreen.Showing(rows, form, 0));
        Assert.True(CopilotFormScreen.Untouched(rows, form, 0));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public void A_clipped_middle_heading_must_identify_one_field_under_the_actual_wrap_matching(int index, bool wrapped)
    {
        var prefix = new string('A', 69) + "-";
        var suffix = new string('B', 20);
        string[] labels = ["First", prefix + suffix, prefix + " " + suffix, "Last"];
        var form = Verified(JsonSerializer.SerializeToElement(new { message = "Four decisions.", requestedSchema = new
            { properties = labels.Select((title, i) => (title, i)).ToDictionary(x => $"f{x.i}", x => new { type = "boolean", x.title }) } }));
        List<string> rows = [.. (wrapped ? new[] { prefix, suffix + ":" } : [labels[index] + ":"]).Select(r => " " + r),
            " \u276F Yes", "   No", "", MiddleHints, new string('\u2500', wrapped ? 78 : 118)];

        if (wrapped) { Assert.NotNull(CopilotFormScreen.Showing(rows, form, index)); }
        else { Assert.Null(CopilotFormScreen.Showing(rows, form, index)); }
    }

    static List<string> ClippedBox(string heading, bool framed) =>
        [heading, " " + new string(framed ? '\u2584' : '\u2500', 116), framed ? "  \u276F" : " \u276F",
            " " + new string(framed ? '\u2580' : '\u2500', 116), MiddleHints, new string('\u2500', 120)];

    [Theory]
    [InlineData("string", false, false)]
    [InlineData("string", false, true)]
    [InlineData("string", true, false)]
    [InlineData("string", true, true)]
    [InlineData("number", false, false)]
    [InlineData("number", false, true)]
    [InlineData("number", true, false)]
    [InlineData("number", true, true)]
    public void A_verified_typed_field_title_is_not_a_conflicting_elicitation_heading(string type, bool clipped, bool wrapped)
    {
        var title = wrapped ? new string('D', 105) + " needs information." : "Deployment needs information.";
        var form = Verified(JsonSerializer.SerializeToElement(new { message = "Describe deployment.", requestedSchema = new
        {
            properties = new { deployment = new { type, title } },
        } }));
        var rows = ClippedBox(" " + title, framed: false);
        rows[^2] = " enter accept \u00B7 ctrl+d decline \u00B7 esc cancel";
        if (wrapped) { rows[0] = " " + new string('D', 105) + " needs"; rows.Insert(1, " information."); }
        if (!clipped) { rows = [rows[^1], " Copilot needs information.", " Describe deployment.", "", .. rows]; }

        Assert.Equal(FormCheck.Shown, CopilotFormScreen.Diagnose(rows, form, 0).Check);
        Assert.True(CopilotFormScreen.Untouched(rows, form, 0));
        Assert.NotNull(CopilotFormScreen.Input(rows, form, 0));
        Assert.True(CopilotFormScreen.Cancels(rows, form, 0));
        if (!clipped) { return; }

        rows = [" " + title, "", .. rows];
        Assert.Equal(FormCheck.Heading, CopilotFormScreen.Diagnose(rows, form, 0).Check);
        Assert.False(CopilotFormScreen.Untouched(rows, form, 0));
        Assert.Null(CopilotFormScreen.Input(rows, form, 0));
        Assert.False(CopilotFormScreen.Cancels(rows, form, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clipped_headingless_list_must_not_accept_a_text_box(bool framed)
    {
        var form = Verified(Arguments());
        var rows = ClippedBox(" Notes", framed);
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, 1));
        Assert.False(CopilotFormScreen.Untouched(rows, form, 1));
        Assert.NotNull(CopilotFormScreen.Showing(rows.Skip(2).ToList(), form, 1));
        rows.RemoveAt(3);
        rows.RemoveAt(1);
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clipped_typed_heading_must_be_immediately_above_its_input(bool framed)
    {
        var form = Verified(Arguments());
        var rows = ClippedBox(" Notes", framed);
        rows[^2] = rows[^2].Replace(" \u00B7 tab next", "");
        Assert.Null(CopilotFormScreen.Showing(rows, form, 2));
        Assert.True(CopilotFormScreen.Untouched(rows, form, 2));
        rows.Insert(1, " Password");
        Assert.NotNull(CopilotFormScreen.Showing(rows, form, 2));
        Assert.False(CopilotFormScreen.Untouched(rows, form, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_question_separator_above_the_focused_field_is_not_an_input_box(bool typed)
    {
        var form = Verified(Arguments());
        List<string> rows = typed ? ClippedBox(" Notes", false)
            : [" Proceed now:", " \u276F Yes", "   No", MiddleHints, new string('\u2500', 120)];
        if (typed) { rows[^2] = rows[^2].Replace(" \u00B7 tab next", ""); }
        rows = [" Question remainder", new string('\u2500', 40), "", .. rows];
        Assert.Null(CopilotFormScreen.Showing(rows, form, typed ? 2 : 1));
        Assert.True(CopilotFormScreen.Untouched(rows, form, typed ? 2 : 1));
    }

    [Fact]
    public void A_clipped_option_named_like_a_text_field_is_not_a_box_heading()
    {
        var form = Verified(JsonSerializer.SerializeToElement(new { message = "Three fields.", requestedSchema = new { properties = new
        {
            first = new { type = "boolean" }, pick = new { type = "string", @enum = new[] { "Notes", "Other" } },
            notes = new { type = "string", title = "Notes" },
        } } }));
        List<string> rows = [" pick:", "   Notes", " \u276F Other", MiddleHints, new string('\u2500', 120)];
        Assert.Null(CopilotFormScreen.Showing(rows, form, 1));
        Assert.True(CopilotFormScreen.Untouched(rows, form, 1));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("\u00E9")]
    public void Event_message_verification_compares_the_same_eight_KiB_the_client_was_shown(string letter)
    {
        var args = JsonSerializer.SerializeToElement(new { message = new string('x', Limits.QuestionMessage - 1) + letter + "tail",
            requestedSchema = Arguments().GetProperty("requestedSchema") });
        var question = QuestionMapper.FromCopilotAskUser("q1", args, Fixture.T0);
        var form = CopilotForm.Read(args).Form!;
        Assert.True(question.Truncated);
        Assert.NotNull(form.VerifiedFor(question));
        Assert.Null(form.VerifiedFor(question with { Message = "different" + question.Message[9..] }));
    }

    sealed class Replay(string events, Func<int, List<string>, List<string>>? screen = null) : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard
    {
        public readonly List<KeySend> Sends = [];
        public int Entered;
        string words = "";
        int cursor;
        string choice = "";
        bool proceed;
        public string? Active() => null;
        public string? Refuse(int processId) => null;

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var rows = Screen();
            if (Entered == 0)
            {
                string[] labels = ["first", "second", "third"];
                for (var i = 0; i < labels.Length; i++) { rows[24 + i] = (i == cursor ? " \u276F " : "   ") + labels[i]; }
            }
            if (Entered == 1) { rows = [.. rows.Take(21), " Proceed now:", " \u276F Yes", "   No", "", " enter accept \u00B7 tab next \u00B7 shift+tab prev \u00B7 ctrl+d decline \u00B7 esc cancel", rows[^1]]; }
            if (Entered == 2) { rows = [.. rows.Take(21), " Notes", new string('\u2500', 118), " \u276F" + (words.Length > 0 ? " " + words : ""), new string('\u2500', 118), " enter accept \u00B7 shift+tab prev \u00B7 ctrl+d decline \u00B7 esc cancel", rows[^1]]; }
            if (screen is not null) { rows = screen(Entered, rows); }
            return Task.FromResult(new ConsoleScreen(Entered < 3 ? rows : ["(sent)"], null));
        }

        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Assert.Null(plan.Proceed?.Invoke());
            var screen = (await ReadScreenAsync(processId, cancellationToken)).Rows!;
            foreach (var send in plan.Sends)
            {
                Assert.All(send.Expect!, row => Assert.Equal(screen[row.Row], row.Text));
                Sends.Add(send);
                if (Entered < 2)
                {
                    var up = (send.Text.Length - send.Text.Replace(KeyPlan.Up, "").Length) / KeyPlan.Up.Length;
                    var down = (send.Text.Length - send.Text.Replace(KeyPlan.Down, "").Length) / KeyPlan.Down.Length;
                    cursor = Math.Min(Entered == 0 ? 2 : 1, Math.Max(0, cursor - up) + down);
                    if (send.Enter && Entered == 0) { choice = new[] { "first-value", "second-value", "third-value" }[cursor]; }
                    if (send.Enter && Entered == 1) { proceed = cursor == 0; }
                }
                if (Entered == 2) { words += send.Text; }
                if (send.Enter) { Entered++; cursor = 0; }
            }
            if (Entered == 3)
            {
                Fixture.Append(events, Copilot.Event("human_response.recorded", new
                {
                    toolCallId = "q1", response = new { content = new { approach = choice, proceed, notes = words } },
                }, 4));
            }
            return new InjectionResult(InjectionStatus.Typed, "ok");
        }
    }
}
