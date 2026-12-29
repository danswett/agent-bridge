namespace AgentBridge.Inbox.Adapters;

// #8493: the turn-silent bound (#8353 part 2) for the adapters whose turn ends on one event (Codex's turn/completed, Claude's result line,
// Copilot's session/prompt response), which a lost event would leave open for ever. A turn with no runtime activity for SilentHeld with prompts held behind it, or SilentAfter at
// all, faults turn-silent. Report-only (owner, Dec 19 08:30 PT): nothing is ended, cancelled or sent. Silence is summed over checks SilentCheck
// apart, each counting at most SilentGap, never read off the wall clock: a machine that slept, a paused VM or a clock step adds at most that.
public static class TurnSettle
{
    public static readonly TimeSpan SilentHeld = TimeSpan.FromMinutes(10), SilentAfter = TimeSpan.FromMinutes(30), SilentCheck = TimeSpan.FromSeconds(30),
        SilentGap = SilentCheck * 2;
    public const string TurnSilent = "turn-silent";
    // The silence one check adds: the time since the last, never below zero and never above SilentGap.
    public static TimeSpan Step(DateTimeOffset last, DateTimeOffset now) => now - last is var step && step < TimeSpan.Zero ? TimeSpan.Zero : step > SilentGap ? SilentGap : step;
    public static bool Silent(TimeSpan quiet, int held) => quiet >= (held > 0 ? SilentHeld : SilentAfter);
}
