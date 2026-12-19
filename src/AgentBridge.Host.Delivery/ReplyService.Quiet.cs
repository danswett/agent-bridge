using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// #8504 item 3: agent mail is typed into a box a person may be using. A lane handoff is typed in chunks over a
// second or more, and on Dec 18 the owner's own words were typed on the end of a stopped one, twice. The host has no
// keystroke signal for the console, so before anything is reserved a handoff looks at the box a second time,
// QuietLook later: a box that is no longer the same empty box (someone began typing, or it moved) types nothing,
// and the lane keeps the mail queued to try again.
public sealed partial class ReplyService
{
    // Null when the box was the same on the second look; otherwise the check that differed.
    async Task<string?> QuietAsync(AgentKind agent, int pid, Composer first, Composer pinned)
    {
        if (options.QuietLook <= TimeSpan.Zero) { return null; }
        await Task.Delay(options.QuietLook, options.Time);
        var screen = await injector.ReadScreenAsync(pid);
        if (screen.Rows is not { } rows) { return "unreadable"; }
        var box = Find(agent, rows, cursor: screen.Cursor);
        if (box is null) { return "find"; }
        if (!box.Empty || box.Content != first.Content) { return "typed"; }
        if (!box.Rows.SequenceEqual(first.Rows)) { return "moved"; }
        return pinned.Checks?.Any(c => !c.Passes(rows, screen.Cursor)) == true ? "changed" : null;
    }
}
