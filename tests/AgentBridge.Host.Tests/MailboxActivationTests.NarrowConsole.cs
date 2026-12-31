using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Transport.Tests;
using Xunit;

// #6412: a pointer wider than the console's one composer row is never rung; the refusal is named and logged once per pointer, not silent.
public sealed partial class MailboxActivationTests
{
    // The short-id pointer fits a 120-column console (the full-id one did not, Dec 13); a 100-column one refuses it (and rings the compact one, #10113).
    [Theory, InlineData(100, false), InlineData(120, true), InlineData(180, true)]
    public void The_Copilot_composer_says_whether_the_pointer_fits_the_one_composer_row(int columns, bool fits)
    {
        console.Rows = Box(cells: columns);
        Assert.Equal(fits, Composer().Fits(S, Ring));
        Assert.Equal(fits, Composer().CanType(S, Ring));
        source.Process = new(42, null);
        Assert.Null(Composer().Fits(S, Ring)); // an unbound incarnation is unknown, not narrow
    }

    [WindowsFact("the queue store keeps items under DPAPI")]
    public async Task A_narrow_console_refuses_the_doorbell_with_a_logged_width_reason_once_per_pointer()
    {
        console.Rows = Box(cells: 80); console.Next = (77, null); // #10113: too narrow for the compact pointer too
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        for (var pass = 0; pass < 3; pass++) { time.Advance(TimeSpan.FromSeconds(2)); source.Change(); await pump.WhenIdleAsync(); }
        Assert.Empty(console.Sent); Assert.Empty(journal!.Rings(S));
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Single(logs, l => l.StartsWith("doorbell refused: reason=width", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.Contains("private words", StringComparison.Ordinal));
        await Send(lane, pump, "more words"); // a new pointer is logged again
        Assert.Equal(2, logs.Count(l => l.StartsWith("doorbell refused: reason=width", StringComparison.Ordinal)));
        Assert.Empty(console.Sent);
        Assert.Contains("private words", opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true)).Text);
    }
}
