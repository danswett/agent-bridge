using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6850 end to end: the person's app sends session.reply with a mode over the host's own pipe (LocalApi, as the host serves it),
    // and the mode decides the lane: queue goes into the working session's own queue (Ctrl+Q, #6805), steer or no mode steers now.
    [Theory]
    [InlineData("queue")]
    [InlineData("steer")]
    [InlineData("absent")]
    public async Task A_reply_mode_sent_by_the_app_over_the_host_pipe_picks_the_lane_it_is_delivered_in(string mode)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture();
        const string id = "55555555-5555-4555-8555-555555555555";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Width = 300, Footer = " Working \u00B7 Interactive \u00B7 esc interrupt" };
        console.AfterPaste = () => console.Footer = mode == "queue" ? " Working \u00B7 Interactive \u00B7 esc interrupt" : "redrawing";
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
                ConfirmTimeout = TimeSpan.Zero, Time = fixture.Time });
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true, gate, replier,
            LaneScreens.Create(source, console, fixture.Time), Path.Combine(fixture.Root, "profile"), _ => { }, fixture.Time);
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => true, () => null, _ => null);
        var service = new SessionService(source, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), replies: replier)
        {
            OwnerReplies = owner,
            OwnerAuthority = (_, intent) => intent == ReplyIntent.Steer ? new OwnerReplyAuthority("person", Local: true) : null,
        };
        var handler = LocalApi.Handler(service, null!, new FixedCallerGuard(new Caller(CallerKind.App, "fixture")));
        // Short: a Unix socket path must fit about 100 bytes.
        var pipe = Path.Combine(Path.GetTempPath(), "abr-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(pipe);
        try
        {
            await using var server = LocalServer.Start(LocalEndpoint.For(pipe), handler);
            await using var app = await LocalClient.ConnectAsync(LocalEndpoint.For(pipe), TimeSpan.FromSeconds(10));
            const string text = "owner words over the pipe";
            object data = mode == "absent"
                ? new { id, request = Guid.NewGuid().ToString(), text }
                : new { id, request = Guid.NewGuid().ToString(), text, mode };
            var response = await app.RequestAsync(Ops.SessionReply, data);
            Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
            var result = response.GetProperty("result");
            Assert.Equal(("queued", mode == "queue" ? "queue" : "steer"),
                (result.GetProperty("outcome").GetString(), result.TryGetProperty("mode", out var m) ? m.GetString() : null));

            var scheduler = lane.Resolve().Scheduler!;
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            if (mode != "queue")
            {
                Assert.Contains(text, console.Text);
                return;
            }
            // #6805, owner Dec 11 (supersedes #6850's wait): normal goes into the working session's own queue now, Ctrl+Q once, never Enter.
            Assert.Equal((text, 1, SubmitKey.Queue), (console.Text, console.Submits, console.LastSubmit));
            Fixture.Append(events, Copilot.TurnEnd(3));
            console.Footer = null; console.AfterPaste = null;
            await source.RefreshAsync();
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            Assert.Equal(1, console.Submits);
        }
        finally
        {
            try { Directory.Delete(pipe, recursive: true); } catch (IOException) { }
        }
    }
}
