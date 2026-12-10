using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using Xunit;

// #6412: a pointer wider than the console's one composer row is never rung; the refusal is named and logged once per pointer, not silent.
public sealed partial class MailboxActivationTests
{
    [Theory, InlineData(120, false), InlineData(180, true)]
    public void The_Copilot_composer_says_whether_the_pointer_fits_the_one_composer_row(int columns, bool fits)
    {
        console.Rows = Box(cells: columns);
        Assert.Equal(fits, Composer().Fits(S, Ring));
        Assert.Equal(fits, Composer().CanType(S, Ring));
        source.Process = new(42, null);
        Assert.Null(Composer().Fits(S, Ring)); // an unbound incarnation is unknown, not narrow
    }

    [Fact]
    public async Task A_narrow_console_refuses_the_doorbell_with_a_logged_width_reason_once_per_pointer()
    {
        if (!OperatingSystem.IsWindows()) { return; } // the queue store keeps items under DPAPI
        console.Rows = Box(cells: 120); console.Next = (117, null);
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
