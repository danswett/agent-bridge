using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

public sealed class AutomaticTurnPresentationTests
{
    static readonly DateTimeOffset At = Make.T0;
    const string Prompt = "Check the build.\nReport the complete result.";

    static HistoryTurn Turn(string id, TurnKind kind, string response, UserMessageFrom? from = null, string? prompt = Prompt) => new()
    {
        Id = id, At = At, Kind = kind,
        Prompt = prompt is null ? null : new HistoryPrompt { Text = prompt, From = from },
        Parts = [new HistoryPart { Id = $"{id}:reply", Kind = HistoryPartKind.Response, At = At, Text = response }],
    };

    [Theory]
    [InlineData(TurnKind.Notification, UserMessageFrom.Notification, "Notification")]
    [InlineData(TurnKind.Notification, null, "Notification")]
    [InlineData(TurnKind.Scheduled, UserMessageFrom.Schedule, "Scheduled")]
    [InlineData(TurnKind.Scheduled, null, "Scheduled")]
    public void Automatic_history_prompts_start_collapsed_without_collapsing_any_assistant_text(TurnKind kind, UserMessageFrom? from, string label)
    {
        var answer = new string('a', 800);
        var turns = new[]
        {
            Turn("owner", TurnKind.User, answer, UserMessageFrom.Person, "My question"),
            Turn("automatic", kind, "First automatic reply", from) with
            {
                At = At.AddSeconds(3),
                Parts =
                [
                    new HistoryPart { Id = "first", At = At.AddSeconds(3), Kind = HistoryPartKind.Response, Text = "First automatic reply" },
                    new HistoryPart { Id = "second", At = At.AddSeconds(4), Kind = HistoryPartKind.Response, Text = "Second automatic reply" },
                ],
            },
            Turn("next", TurnKind.Notification, "Later notification reply", UserMessageFrom.Notification) with { At = At.AddSeconds(8) },
        };
        var kept = new Dictionary<string, HistoryDisclosure>();
        var rows = HistoryDraw.Rows(turns, null, kept);

        Assert.Equal(["owner", "automatic", "next"], rows.Select(r => r.Id));
        Assert.Null(rows[0].Disclosure);
        Assert.Equal("My question", rows[0].Prompt);
        Assert.Equal(answer, Assert.Single(rows[0].Blocks).Text);
        var disclosure = Assert.IsType<HistoryDisclosure>(rows[1].Disclosure);
        Assert.Null(rows[1].Prompt);
        Assert.False(disclosure.Open);
        Assert.Equal(label, disclosure.Origin.Label);
        Assert.Equal($"{label}, Show prompt", disclosure.ToggleName);
        Assert.Equal(Prompt, disclosure.Origin.Text);
        Assert.Equal(["First automatic reply", "Second automatic reply"], rows[1].Blocks.Where(b => !b.IsEnd).Select(b => b.Text));
        Assert.Equal("Later notification reply", Assert.Single(rows[2].Blocks).Text);

        disclosure.Open = true;
        rows = HistoryDraw.Rows(turns, null, kept);
        Assert.Same(disclosure, rows[1].Disclosure);
        Assert.True(disclosure.Open);
        Assert.Equal($"{label}, Hide prompt", disclosure.ToggleName);
        Assert.Equal(answer, Assert.Single(rows[0].Blocks).Text);
        Assert.Equal(["First automatic reply", "Second automatic reply"], rows[1].Blocks.Where(b => !b.IsEnd).Select(b => b.Text));
        disclosure.Open = false;
        Assert.Equal(["First automatic reply", "Second automatic reply"], rows[1].Blocks.Where(b => !b.IsEnd).Select(b => b.Text));
    }

    [Theory]
    [InlineData(TurnKind.Notification, "Notification")]
    [InlineData(TurnKind.Scheduled, "Scheduled")]
    public void An_automatic_turn_without_prompt_text_still_labels_its_reply(TurnKind kind, string label)
    {
        var row = Assert.Single(HistoryDraw.Rows([Turn("automatic", kind, "Complete reply", prompt: null)], null));

        Assert.Equal(label, row.Disclosure?.Origin.Label);
        Assert.Equal("", row.Disclosure?.Origin.Text);
        Assert.False(row.Disclosure!.Origin.HasText);
        Assert.False(row.Disclosure.HasPreview);
        Assert.Equal("Complete reply", Assert.Single(row.Blocks).Text);
    }

    [Theory]
    [InlineData(TurnKind.Notification, UserMessageFrom.Notification, "Notification")]
    [InlineData(TurnKind.Notification, null, "Notification")]
    [InlineData(TurnKind.Scheduled, UserMessageFrom.Schedule, "Scheduled")]
    [InlineData(TurnKind.Scheduled, null, "Scheduled")]
    public async Task The_live_card_uses_the_same_origin_and_a_new_turn_starts_collapsed(TurnKind kind, UserMessageFrom? from, string label)
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var card = new SessionCardViewModel(Make.Session(), new CardContext
        {
            Host = connection, Deliveries = new Deliveries(connection, new LockedDispatcher()), Folds = new FoldStore(null),
            Capabilities = () => [],
        });
        try
        {
            Session Automatic(string turn) => card.Session with
            {
                Activity = new Activity
                {
                    Turn = turn, ResponseTurn = turn, Kind = kind, UserMessageFrom = from,
                    UserMessage = Prompt, Response = "Complete automatic reply",
                },
            };
            card.Update(Automatic("first"));
            Assert.True(card.HasPrompt);
            Assert.False(card.HasUserMessage);
            Assert.False(card.PromptOpen);
            Assert.Equal(label, card.PromptLabel);
            Assert.Equal(Prompt, card.PromptText);
            Assert.Equal("Complete automatic reply", card.Response);
            card.PromptOpen = true;
            card.Update(Automatic("first"));
            Assert.True(card.PromptOpen);
            card.Update(Automatic("second"));
            Assert.False(card.PromptOpen);
            Assert.Equal("Complete automatic reply", card.Response);
            var stored = Assert.Single(HistoryDraw.Rows(card.Stored!.Turns, null, liveTurn: "second"));
            Assert.Equal(label, stored.Disclosure?.Origin.Label);
            Assert.Equal("Complete automatic reply", Assert.Single(stored.Blocks).Text);
        }
        finally { card.Detach(); }
    }

    [Fact]
    public void Explicit_owner_provenance_is_not_changed_by_an_automatic_kind()
    {
        var row = Assert.Single(HistoryDraw.Rows(
            [Turn("owner", TurnKind.Notification, "Owner answer", UserMessageFrom.Person, "Owner text")], null));

        Assert.Null(row.Disclosure);
        Assert.Equal("Owner text", row.Prompt);
        Assert.Equal("Owner answer", Assert.Single(row.Blocks).Text);
    }

    [Fact]
    public void Prompt_disclosures_do_not_contain_the_assistant_response_and_empty_prompts_offer_no_toggle()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "AgentBridge.App", "SessionView.xaml"))) { root = root.Parent; }
        var document = System.Xml.Linq.XDocument.Load(Path.Combine(root!.FullName, "src", "AgentBridge.App", "SessionView.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var history = document.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "HistoryPrompt");
        var live = document.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "PromptLine");
        foreach (var prompt in new[] { history, live })
        {
            var toggle = Assert.Single(prompt.Descendants(), e => e.Name.LocalName == "DisclosureButton");
            Assert.Contains(prompt == history ? "Origin.HasText" : "HasPromptText", (string?)toggle.Attribute("Visibility") ?? "");
            Assert.DoesNotContain(prompt.Descendants().SelectMany(e => e.Attributes()), a => a.Value.Contains("Response", StringComparison.Ordinal));
        }
    }
}
