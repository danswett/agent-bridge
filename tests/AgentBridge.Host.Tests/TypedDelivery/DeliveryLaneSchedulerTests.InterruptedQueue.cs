using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData(false, "own")]
    [InlineData(true, "own")]
    [InlineData(true, "whole")]
    [InlineData(true, "foreign")]
    [InlineData(true, "attached")]
    [InlineData(true, "unknown")]
    [InlineData(true, "hash")]
    public async Task An_interrupted_handoff_clears_only_its_proven_text_without_submitting_a_prefix_or_blocking_the_next_person_reply(bool queue, string mode)
    {
        using var fixture = new Fixture(); const string id = "77777777-7777-4777-8777-777777777777";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        using var busyQueue = QueueSubmitPolicy.UseBusyQueue(true);
        if (queue) { Fixture.Append(events, Copilot.TurnStart(4)); await source.RefreshAsync(); }
        var current = true; const string words = "host message that must never be submitted as a prefix";
        var console = new BatchConsole(events, "", "")
        {
            InterruptPaste = mode != "whole", SubmitUnknown = mode == "unknown", FingerprintWrong = mode == "hash",
            Footer = queue ? " Working \u00B7 esc interrupt" : null,
        };
        if (mode == "whole") { console.AfterPaste = () => { current = false; console.AfterPaste = null; }; }
        var logs = new List<string>();
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, logs.Add);
        var result = await replier.ReplyAsync(new()
        {
            Id = id, Request = Guid.NewGuid().ToString(), Text = words, HandoffText = () => words,
            StillCurrent = () => current, QueueSubmit = queue,
        });
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        var resume = Assert.IsType<Func<Task<string?>>>(result.ResumeHandoff);
        var partial = console.Text; Assert.Equal(mode == "whole" ? words : words[..12], partial);
        Assert.Equal(0, console.Submits);
        current = true; console.Footer = null;
        if (queue) { Fixture.Append(events, Copilot.TurnEnd(5)); await source.RefreshAsync(); }
        if (mode == "foreign") { console.Text += " person's words"; }
        if (mode == "attached") { console.Attached = () => { console.Text += " person's words"; console.Attached = null; }; }
        await resume();
        var cleared = mode is "own" or "whole";
        Assert.Equal(cleared ? "" : mode is "foreign" or "attached" ? partial + " person's words" : partial, console.Text);
        Assert.Equal(cleared ? "\u001b[1;5F\u0015" : null, console.Cleared);
        Assert.Equal(0, console.Submits);
        Assert.DoesNotContain(logs, line => line.Contains(words, StringComparison.Ordinal) || line.Contains(partial, StringComparison.Ordinal));
        await resume();
        Assert.Equal(0, console.Submits);
        if (!cleared) { return; }
        Assert.Single(logs, line => line.EndsWith($"removed {partial.Length} owned characters", StringComparison.Ordinal));
        var person = await replier.ReplyAsync(new() { Id = id, Request = Guid.NewGuid().ToString(), Text = "person next" });
        Assert.Equal(AnswerOutcome.Delivered, person.Outcome);
        Assert.Equal(("person next", 1), (console.Text, console.Submits));
    }
}
