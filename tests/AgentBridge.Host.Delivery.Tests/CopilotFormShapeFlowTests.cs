using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed class CopilotFormShapeFlowTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    static readonly string[] Titles = ["Plan", "Notes", "Mode"];
    static readonly object Fields = new { plan = "second-value", notes = "Keep it small", mode = "third-value" };

    static JsonElement Arguments(string message) => JsonSerializer.SerializeToElement(new
    {
        message,
        requestedSchema = new
        {
            properties = new
            {
                plan = new { type = "string", title = Titles[0], oneOf = Choices() },
                notes = new { type = "string", title = Titles[1] },
                mode = new { type = "string", title = Titles[2], oneOf = Choices() },
            },
            required = new[] { "plan", "notes", "mode" },
        },
    });

    static object[] Choices() =>
    [
        new { @const = "first-value", title = "first" },
        new { @const = "second-value", title = "second" },
        new { @const = "third-value", title = "third" },
    ];

    [Theory]
    [InlineData("three-field")]
    [InlineData("tall")]
    [InlineData("narrow")]
    [InlineData("markdown-source")]
    public async Task A_choice_text_choice_form_records_all_three_answers_for_each_screen_shape(string shape)
    {
        var (result, replay) = await RunAsync(shape);

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(3, replay.Entered);
        Assert.Equal(Fields, replay.Recorded);
        Assert.Equal([KeyPlan.Up + KeyPlan.Up + KeyPlan.Down, "Keep it small",
            KeyPlan.Up + KeyPlan.Up + KeyPlan.Down + KeyPlan.Down],
            replay.Sends.Where(s => s.Text.Length > 0).Select(s => s.Text));
        Assert.All(replay.Sends, s => Assert.NotEmpty(s.Expect!));
        Assert.All(replay.Sends.Where(s => s.Enter), s => Assert.Equal("", s.Text));
    }

    [Fact]
    public async Task A_markdown_message_with_rendered_markers_is_currently_refused_before_any_key()
    {
        // Current matching compares source markdown, not the renderer's plain text.
        var (result, replay) = await RunAsync("markdown");

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Empty(replay.Sends);
        Assert.Equal(0, replay.Entered);
        Assert.Null(replay.Recorded);
    }

    [Theory]
    [InlineData("three-field")]
    [InlineData("tall")]
    [InlineData("narrow")]
    public async Task A_record_that_changes_only_the_last_choice_never_confirms_the_form(string shape)
    {
        var (result, replay) = await RunAsync(shape, changeRecord: true);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal(3, replay.Entered);
        Assert.Equal(new { plan = "second-value", notes = "Keep it small", mode = "first-value" }, replay.Recorded);
    }

    static async Task<(AnswerResult Result, Replay Replay)> RunAsync(string shape, bool changeRecord = false)
    {
        using var f = new Fixture();
        var message = shape.StartsWith("markdown", StringComparison.Ordinal) ? "Choose **a plan** and `mode`."
            : shape == "tall" ? string.Join("\n", Enumerable.Repeat("This paragraph makes the question taller than the window.", 24))
            : "Choose a plan.";
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2),
            Copilot.ToolStart("q1", "ask_user", Arguments(message), 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var replay = new Replay(events, message, shape, changeRecord);
        var service = new AnswerService(source, f.Processes, replay, replay, replay, new AnswerOptions
        {
            CopilotHome = f.CopilotHome,
            AttemptLedgerPath = Path.Combine(f.Root, "attempts.json"),
            PlatformSupported = true,
            ResumeWait = TimeSpan.Zero,
            FormRecheck = TimeSpan.Zero,
            ConfirmTimeout = TimeSpan.FromSeconds(2),
            PollInterval = TimeSpan.FromMilliseconds(1),
        });
        var request = CopilotPlannerTests.Answer(Fields) with { Id = Id, Question = "q1" };

        return (await service.AnswerAsync(request, sender: "phone"), replay);
    }

    sealed class Replay(string events, string message, string shape, bool changeRecord) : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard
    {
        public readonly List<KeySend> Sends = [];
        public int Entered;
        public object? Recorded;
        readonly string[] values = new string[3];
        string words = "";
        int cursor = 2;
        public string? Active() => null;
        public string? Refuse(int processId) => null;

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            if (Entered == 3) { return Task.FromResult(new ConsoleScreen(["(sent)"], null)); }
            var columns = shape == "narrow" ? 32 : 80;
            var rule = new string('\u2500', columns - 2);
            var drawnMessage = shape == "markdown" ? message.Replace("**", "").Replace("`", "") : message;
            List<string> rows =
            [
                rule, " Copilot needs information.",
                .. drawnMessage.Split('\n').SelectMany(line => Wrap(line, columns - 4).Select(r => " " + r)), "",
                " " + string.Join(" ", Titles.Select((t, i) => i == Entered ? $"[{t}]" : $" {t} ")), "",
                " " + Titles[Entered] + (Entered == 1 ? "" : ":"),
            ];
            var barIndex = rows.Count - 3;
            if (Entered == 1)
            {
                var edge = " " + new string('\u2500', columns - 4);
                rows.AddRange([edge, " \u276F" + (words.Length > 0 ? " " + words : ""), edge]);
            }
            else
            {
                string[] options = ["first", "second", "third"];
                rows.AddRange(options.Select((option, i) => (i == cursor ? " \u276F " : "   ") + option));
            }
            var hints = "enter accept" + (Entered < 2 ? " \u00B7 tab next" : "")
                + (Entered > 0 ? " \u00B7 shift+tab prev" : "") + " \u00B7 ctrl+d decline \u00B7 esc cancel";
            rows.Add("");
            rows.AddRange(Wrap(hints, columns - 4).Select(r => " " + r));
            rows.Add(rule);
            if (shape == "tall") { rows = [" " + message.Split('\n')[^1], "", .. rows.Skip(barIndex)]; }
            return Task.FromResult(new ConsoleScreen(rows, null));
        }

        static IEnumerable<string> Wrap(string text, int width)
        {
            while (text.Length > width)
            {
                var cut = text.LastIndexOf(' ', width);
                yield return text[..cut];
                text = text[(cut + 1)..];
            }
            yield return text;
        }

        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Assert.Null(plan.Proceed?.Invoke());
            foreach (var send in plan.Sends)
            {
                var screen = (await ReadScreenAsync(processId, cancellationToken)).Rows!;
                Assert.All(send.Expect!, row => Assert.Equal(screen[row.Row], row.Text));
                Assert.All(send.Checks ?? [], check => Assert.True(check.Passes(screen)));
                Sends.Add(send);
                if (Entered == 1) { words += send.Text; }
                else
                {
                    var up = (send.Text.Length - send.Text.Replace(KeyPlan.Up, "").Length) / KeyPlan.Up.Length;
                    var down = (send.Text.Length - send.Text.Replace(KeyPlan.Down, "").Length) / KeyPlan.Down.Length;
                    cursor = Math.Min(2, Math.Max(0, cursor - up) + down);
                }
                if (send.Enter)
                {
                    values[Entered] = Entered == 1 ? words : new[] { "first-value", "second-value", "third-value" }[cursor];
                    Entered++;
                    cursor = 2;
                }
            }
            if (Entered == 3)
            {
                Recorded = new { plan = values[0], notes = values[1], mode = changeRecord ? "first-value" : values[2] };
                Fixture.Append(events, Copilot.Event("human_response.recorded", new
                {
                    toolCallId = "q1",
                    response = new { content = Recorded },
                }, 4));
            }
            return new InjectionResult(InjectionStatus.Typed, "ok");
        }
    }
}
