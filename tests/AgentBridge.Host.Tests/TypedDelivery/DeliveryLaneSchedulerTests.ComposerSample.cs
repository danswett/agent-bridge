using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6307 requirement 3: LaneScreens keeps a sample of a Copilot box it could not check. The sample is evidence only, so the
    // typed delivery behind it must come out exactly as it does with no sampling, even when the sample cannot be written or the
    // session's transcript cannot be read for its CLI version.
    [Theory]
    [InlineData("kept")]
    [InlineData("unwritable")]
    [InlineData("odd-transcript")]
    public async Task TypedDelivery_A_Copilot_box_the_host_cannot_check_keeps_a_sample_and_the_typed_delivery_is_unchanged(string sample)
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Footer = " Interactive \u00B7 @ files \u00B7 # issues" };
        Assert.True(SubmitGuard.ReadCopilot((await console.ReadScreenAsync(100)).Rows!) is { Box: null, Seen: false });
        var folder = Path.Combine(fixture.Root, "composer-samples");
        if (sample == "unwritable") { File.WriteAllText(folder, "a file where the sample folder goes"); }
        // A first transcript line that is JSON but not an object (a torn or foreign write) throws from the CLI version probe.
        var home = Path.Combine(fixture.Root, "sample-home");
        if (sample == "odd-transcript") { File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(home, "session-state", id)).FullName, "events.jsonl"), "null\n"); }
        var log = new List<string>();

        async Task<((bool? Idle, bool? Empty) Reading, LaneResult Result, DeliveryOfferState State)> Deliver(ComposerSamples? samples)
        {
            var screens = LaneScreens.Create(source, console, fixture.Time, samples: samples);
            await screens.RefreshAsync(id);
            var reading = screens.Get(id);
            var gate = new DeliveryGate();
            var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
                new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero });
            using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
            var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(), _ => { }, fixture.Time)
            { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true };
            var sender = new DeliverySender("agent");
            var request = Guid.NewGuid();
            scheduler.Offer(request, id, sender, "one whole message", () => true);
            return (reading, await scheduler.DeliverNextAsync(id), scheduler.Query(request, id, sender).State);
        }

        var plain = await Deliver(null);
        var sampled = await Deliver(new ComposerSamples(folder, fixture.Time, home, log.Add));
        Assert.Equal(plain, sampled);
        Assert.Equal((LaneResult.Waiting, DeliveryOfferState.Pending), (sampled.Result, sampled.State));
        Assert.Empty(console.Text);
        Assert.Equal(0, console.Submits);
        if (sample == "unwritable")
        {
            Assert.True(File.Exists(folder));
            Assert.Contains("composer sample not kept: IOException", log);
        }
        else if (sample == "odd-transcript")
        {
            Assert.Contains("composer sample not kept: InvalidOperationException", log);
        }
        else
        {
            Assert.Contains("cli=unknown", File.ReadAllText(Assert.Single(Directory.GetFiles(folder))), StringComparison.Ordinal);
        }
    }

    // Dec 16: an idle Copilot box that drew its hint read 72 minutes as a draft, and its lane never typed. Under the idle
    // footer the hint is no words: the lane reads the box empty and keeps a sample of it, and a reply's words replace it,
    // its Enter sent once the box reads back exactly them, so a reply holding the hint's own words goes too (#8079 review).
    [Theory]
    [InlineData("one whole message")]
    [InlineData("Ask anything you like")]
    public async Task TypedDelivery_An_idle_Copilot_box_drawing_its_hint_reads_empty_keeps_a_sample_and_takes_the_reply(string text)
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999998";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(AgentKind.Copilot, events, ComposerFault.None) { Hint = "Ask anything" };
        var folder = Path.Combine(fixture.Root, "composer-samples");
        var screens = LaneScreens.Create(source, console, fixture.Time, samples: new ComposerSamples(folder, fixture.Time));
        await screens.RefreshAsync(id);
        Assert.Equal(((bool?)true, (bool?)true), screens.Get(id));
        Assert.Contains("\u2503 xxx xxxxxxxx", File.ReadAllText(Assert.Single(Directory.GetFiles(folder))), StringComparison.Ordinal);
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
            ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25), Time = clock,
        });

        var result = await replier.ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString("D"), Text = text, IntentSource = () => ReplyIntent.Steer });

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(text, Assert.Single(console.Recorded));
        Assert.Equal([SubmitKey.Enter], console.Submits);
    }
}
