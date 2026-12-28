namespace AgentBridge.App.Core;

// The self-test's look at whether an act arms the answer guard, which holds a question's answers for about half a
// second and then lets go (SelfTest.AnswerMoves: a text box's clear button appearing). Two things are kept apart:
// work the act did not start (a loaded runner's late layout, #3752) is waited out BEFORE the act, with a quiet
// longer than the guard, so it cannot be mistaken for the act's doing; and the look AFTER the act stays short and
// strict, since waiting for a hold to end would pass a regression whose guard simply lets go.
public static class HoldProbe
{
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);
    public static readonly TimeSpan Look = TimeSpan.FromMilliseconds(100);

    // Settled: the question was free before the act, after a quiet. Held: it was held at the look after the act.
    // A caller that sees Settled false fails on that, not on the act.
    public static async Task<(bool Settled, bool Held)> AroundAsync(Func<bool> free, Func<Func<bool>, TimeSpan, Task<bool>> until, Func<TimeSpan, Task> delay, Func<Task> act)
    {
        var settled = await until(free, Settle);
        await delay(Quiet);
        settled &= free();
        await act();
        await delay(Look);
        return (settled, !free());
    }

    // For a held look's failure text: what armed the guard since the act, and the move AnswerWatch found (its looks before
    // and after). win-arm64 held this check about one attempt in nine with the guard armed 20 to 30 ms after focus, and
    // nothing said what had moved: AnswerWatch logs a move only within 2 s of a person's act.
    public static string Cause(string by, DateTimeOffset armed, (AnswerLook? Before, AnswerLook After, DateTimeOffset At)? move, DateTimeOffset act) =>
        (armed >= act ? $"guard last armed by {by} {Ms(armed - act)} ms after the act" : $"guard not armed since the act (last by {by})")
        + (move is { } m && m.At >= act ? $"; a move seen {Ms(m.At - act)} ms after the act: {Moved(m.Before, m.After)}" : "; no move seen since the act");

    // Which answer moved furthest and by how much, or the change in how many are shown, then each scroller's offset and
    // what it scrolls, and the question's box, before and after.
    public static string Moved(AnswerLook? before, AnswerLook now)
    {
        if (before is null) { return $"first look, {now.Answers.Count} answers"; }
        var parts = new List<string>();
        if (now.Answers.Count != before.Answers.Count) { parts.Add($"answers {before.Answers.Count} -> {now.Answers.Count}"); }
        else
        {
            var (at, far) = (-1, 0.0);
            for (var i = 0; i < now.Answers.Count; i++)
            {
                var d = Math.Max(Math.Abs(now.Answers[i].X - before.Answers[i].X), Math.Abs(now.Answers[i].Y - before.Answers[i].Y));
                if (d > far) { (at, far) = (i, d); }
            }
            parts.Add(at < 0 ? $"{now.Answers.Count} answers where they were"
                : $"answer {at + 1} of {now.Answers.Count} moved {N(now.Answers[at].X - before.Answers[at].X)},{N(now.Answers[at].Y - before.Answers[at].Y)} px");
        }
        if (now.Scrollers.Count != before.Scrollers.Count) { parts.Add($"scrollers {before.Scrollers.Count} -> {now.Scrollers.Count}"); }
        for (var i = 0; i < now.Scrollers.Count && i < before.Scrollers.Count; i++)
        {
            var (s, w) = (now.Scrollers[i], before.Scrollers[i]);
            parts.Add($"scroller {i + 1} offset {N(w.OffsetY)} -> {N(s.OffsetY)}{(s.Person ? " (theirs)" : "")}, top {N(w.Top)} -> {N(s.Top)}, "
                + $"view {N(w.ViewportHeight)} -> {N(s.ViewportHeight)}, content {N(w.MeasuredHeight)} -> {N(s.MeasuredHeight)}");
        }
        parts.Add($"question {Box(before.Question)} -> {Box(now.Question)}");
        if (now.WindowWidth != before.WindowWidth || now.WindowHeight != before.WindowHeight) { parts.Add($"window {N(before.WindowWidth)}x{N(before.WindowHeight)} -> {N(now.WindowWidth)}x{N(now.WindowHeight)}"); }
        if (now.Drawn != before.Drawn || now.Rows != before.Rows) { parts.Add($"drawn {before.Drawn} -> {now.Drawn}, rows {before.Rows} -> {now.Rows}"); }
        return string.Join("; ", parts);
    }

    static string Box(LookBox? b) => b is { } q ? $"{N(q.X)},{N(q.Y)} {N(q.Width)}x{N(q.Height)}" : "none";
    static string N(double value) => value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
    static string Ms(TimeSpan span) => N(Math.Round(span.TotalMilliseconds));
}
