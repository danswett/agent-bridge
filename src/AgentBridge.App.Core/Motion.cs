using System.Globalization;

namespace AgentBridge.App.Core;

// Motion (ui.md §5.3): the catalogue's entries as the generated AbMotion* resources time them,
// and what each becomes with Windows' animation effects off. The app reads the resources by key
// (App's Motion), the tests read the same generated file, so no duration, curve or distance here
// is written by hand. The platform's own transitions (Expander, MenuFlyout, NavigationView,
// SelectorBar, the controls' pressed states) keep their own timing and follow the setting
// themselves; these time only what the app draws itself.
public enum MotionReduced { Instant, CrossFade }

// A cubic Bézier easing, as a KeySpline's two control points.
public readonly record struct MotionEase(double X1, double Y1, double X2, double Y2)
{
    public static MotionEase Parse(string text)
    {
        var parts = text.Split(',');
        if (parts.Length != 4) { throw new FormatException($"an easing is four numbers, not '{text}'"); }
        var n = parts.Select(p => double.Parse(p, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        return new MotionEase(n[0], n[1], n[2], n[3]);
    }
}

// One catalogue entry: in, out (an entry with no exit of its own leaves as it came), how far it
// travels, and its reduced-motion form.
public sealed record MotionEntry(string Name, TimeSpan Duration, MotionEase Ease, double Distance, TimeSpan ExitDuration, MotionEase ExitEase, MotionReduced Reduced);

// What to run: Duration zero runs nothing, the change simply shows.
public readonly record struct MotionStep(TimeSpan Duration, MotionEase Ease, double Distance)
{
    public static readonly MotionStep None = new(TimeSpan.Zero, default, 0);
    public bool Runs => Duration > TimeSpan.Zero;
}

public sealed class MotionCatalogue
{
    // Every entry in ui.md §5.3's catalogue, by its tokens.json name with a capital.
    public static readonly IReadOnlyList<string> Names =
        ["Push", "Pane", "Tab", "Disclosure", "ListItem", "Shift", "Glyph", "ActivityDot", "Selection", "Press", "Acknowledge", "Toast", "Sheet", "Menu", "Scroll", "Reorder"];

    readonly Dictionary<string, MotionEntry> entries;

    MotionCatalogue(Dictionary<string, MotionEntry> entries, TimeSpan crossFade, TimeSpan working, TimeSpan delegating)
    {
        this.entries = entries;
        CrossFade = crossFade;
        WorkingPeriod = working;
        DelegatingPeriod = delegating;
    }

    // Reduced motion's fade, for every entry marked CrossFade.
    public TimeSpan CrossFade { get; }
    // §2.1's two loops: the working arc's turn and the delegating orbit's.
    public TimeSpan WorkingPeriod { get; }
    public TimeSpan DelegatingPeriod { get; }

    public MotionEntry this[string name] => entries[name];

    // From the generated resources, each read by its key (AbMotionPushDuration and so on) as the
    // invariant text the generator wrote. A missing key throws: an entry with no tokens would
    // otherwise run untimed.
    public static MotionCatalogue From(Func<string, string?> resource)
    {
        string Need(string key) => resource(key) ?? throw new KeyNotFoundException($"no motion resource {key}");
        TimeSpan Time(string key) => TimeSpan.Parse(Need(key), CultureInfo.InvariantCulture);
        var all = new Dictionary<string, MotionEntry>(StringComparer.Ordinal);
        foreach (var name in Names)
        {
            var key = $"AbMotion{name}";
            var duration = Time($"{key}Duration");
            var ease = MotionEase.Parse(Need($"{key}Ease"));
            var distance = resource($"{key}Distance") is { } d ? double.Parse(d, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;
            var exit = resource($"{key}ExitDuration") is { } x ? TimeSpan.Parse(x, CultureInfo.InvariantCulture) : duration;
            var exitEase = resource($"{key}ExitEase") is { } xe ? MotionEase.Parse(xe) : ease;
            var reduced = Enum.Parse<MotionReduced>(Need($"{key}Reduced"));
            all[name] = new MotionEntry(name, duration, ease, distance, exit, exitEase, reduced);
        }
        return new MotionCatalogue(all, Time("AbMotionCrossFade"), Time("AbMotionGlyphWorkingPeriod"), Time("AbMotionGlyphDelegatingPeriod"));
    }

    // An entry coming in. With animations off it travels nowhere: a CrossFade entry fades over
    // CrossFade, and any other changes at once.
    public MotionStep Enter(string name, bool animations)
    {
        var e = entries[name];
        return animations ? new MotionStep(e.Duration, e.Ease, e.Distance) : Reduced(e);
    }

    // The same entry going out: quicker, accelerating, where it has an exit of its own.
    public MotionStep Exit(string name, bool animations)
    {
        var e = entries[name];
        return animations ? new MotionStep(e.ExitDuration, e.ExitEase, e.Distance) : Reduced(e);
    }

    MotionStep Reduced(MotionEntry e) => e.Reduced == MotionReduced.CrossFade ? new MotionStep(CrossFade, e.Ease, 0) : MotionStep.None;

    // The §2.1 glyphs and an in-flight progress ring: the only loops, and still with animations off.
    public static bool Loops(bool animations) => animations;
}

public enum ExceptionLineMotion { None, Enter, Leave }
public readonly record struct ExceptionLineChange(ExceptionLineMotion Motion, string Text, Tone Tone);

// Only changed exception words move; a cleared line leaves a drawn-only copy of its last words.
public sealed class ExceptionLineFade
{
    string text = "";
    Tone tone;

    public ExceptionLineChange Read(string next, Tone nextTone, bool reset = false)
    {
        var old = new ExceptionLineChange(ExceptionLineMotion.Leave, text, tone);
        var changed = text != next;
        (text, tone) = (next, nextTone);
        if (reset || !changed) { return new(ExceptionLineMotion.None, next, nextTone); }
        return next.Length > 0 ? new(ExceptionLineMotion.Enter, next, nextTone) : old;
    }
}

public enum SelectionMotionKind { None, Slide, Fade }
public readonly record struct SelectionMove(SelectionMotionKind Kind, double X = 0, double Y = 0);

public sealed class SelectionTracker<T> where T : class
{
    public T? Current { get; private set; }

    public bool Change(T? next, T? chosen)
    {
        // ListView may clear selection while moving a container, or on Ctrl+click; the chosen
        // session stays open and SyncList restores it. That is not another selection.
        if (ReferenceEquals(Current, next) || next is null && Current is not null && ReferenceEquals(Current, chosen)) { return false; }
        Current = next;
        return true;
    }

    public void Reset() => Current = null;
}

public static class SelectionMotion
{
    public static SelectionMove Between(LookBox? previous, LookBox? next, LookBox viewport, bool animations)
    {
        if (!animations || next is not { } to || !Visible(to, viewport)) { return default; }
        return previous is { } from && Visible(from, viewport)
            ? new(SelectionMotionKind.Slide, from.X - to.X, from.Y - to.Y)
            : new(SelectionMotionKind.Fade);
    }

    static bool Visible(LookBox box, LookBox viewport) =>
        Usable(box) && Usable(viewport) && box.X < viewport.X + viewport.Width && box.X + box.Width > viewport.X
        && box.Y < viewport.Y + viewport.Height && box.Y + box.Height > viewport.Y;

    static bool Usable(LookBox box) =>
        double.IsFinite(box.X) && double.IsFinite(box.Y) && double.IsFinite(box.Width) && double.IsFinite(box.Height)
        && box.Width > 0 && box.Height > 0;
}

// Scroll to a question (ui.md §5.3): the conversation follows a question that arrives only while
// the person is at its end, and never while they have scrolled back through it, are touching it, or
// have the pointer over it (#261's guard: a pointer over the conversation counts as a finger on it).
// "At the end" is where the person last left the view: content growing under them (a response
// streaming in, a question laid out) does not make them someone who scrolled back.
public sealed class ConversationFollow
{
    // Movement filtering is narrower than returning to the end after layout settles.
    public const double Slack = 1;
    public const double EndFollowSlack = 8;

    readonly HashSet<uint> contacts = [];
    readonly HashSet<uint> over = [];
    readonly HashSet<uint> pressed = [];
    bool manipulating;
    double? offset;

    public bool AtEnd { get; private set; } = true;
    // A finger on the conversation, a pan under way, or a mouse or pen over it or pressed in it.
    public bool Held => Gripped || over.Count > 0;
    // A finger, a pan or a press: what holds the view still at the end. A pointer merely over the transcript does not, so a
    // pinned end keeps following a reply as it streams in under the mouse (ui.md §6.4, #4243); it still holds back a question.
    public bool Gripped => contacts.Count > 0 || manipulating || pressed.Count > 0;
    // The grip let go (or the pointer left with none): the end, if pinned, is followed again.
    public event Action? HoldEnded;

    void EndedHold(bool held) { if (held && !Gripped) { HoldEnded?.Invoke(); } }

    // The view moved. Only a move of the view counts: the conversation growing or shrinking under
    // a still view (a response streaming in, a question laid out above) leaves the person where
    // they were, at the end or not.
    public void Scrolled(double offset, double scrollable)
    {
        if (this.offset is { } was && Math.Abs(was - offset) < Slack) { return; }
        this.offset = offset;
        AtEnd = offset >= scrollable - EndFollowSlack;
    }

    // Another session shown, from its top: where the last one was left says nothing about it.
    public void Reset()
    {
        offset = null;
        AtEnd = true;
    }

    // Each finger by its pointer id: the view is free only once the last one lifts.
    public void TouchDown(uint pointer) => contacts.Add(pointer);
    public void TouchUp(uint pointer) => EndedHold(contacts.Remove(pointer));
    // A touch the panning took over from: Windows cancels the pointer while the finger is still
    // down, and the manipulation carries on. Only a cancel with no pan under way ends the touch.
    public void TouchCanceled(uint pointer) { if (!manipulating) { TouchUp(pointer); } }
    public void PanStarted() => manipulating = true;
    public void PanEnded() { var held = Gripped; manipulating = false; contacts.Clear(); EndedHold(held); }

    // A mouse or pen over the conversation, by pointer id, until it leaves (or is lost).
    public void PointerOver(uint pointer) => over.Add(pointer);
    public void PointerLeft(uint pointer) => EndedHold(over.Remove(pointer));
    // A mouse button or pen pressed in the conversation holds it until released anywhere: a drag
    // (selecting text, the scroll bar's thumb) carries on after the pointer has left it.
    public void Pressed(uint pointer) => pressed.Add(pointer);
    public void Released(uint pointer) => EndedHold(pressed.Remove(pointer));

    // A question arrived on the session shown: whether to bring it into view.
    public bool Follows => AtEnd && !Held;
}

// A question's answer controls (its choices, Send, Approve once and Deny, in the conversation and
// in Needs you) take no pointer activation for a moment after they appear or are scrolled into
// view: a click aimed at what was there a moment before must not answer a question (#261's guard,
// from its security review). The keyboard is never held back: a key goes where focus visibly is.
public sealed class AnswerGuard
{
    // The PWA's (#261), to be the same on both clients.
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    DateTimeOffset? armed;

    // The controls appeared, or were brought into view: the window starts again.
    public void Arm(DateTimeOffset now) => armed = now;

    bool shown;

    // Whether the controls' place (the conversation, behind a tab) is on screen. Coming back into
    // view puts them under a pointer aimed at the tab that was there, so it arms as appearing does.
    // The controls moved under the pointer while held (the scroll that brought them into view, or
    // any other): the window runs again from the last movement, so it is whole once they are still.
    // Once it has run out, the person's own scrolling holds nothing back.
    public void Scrolled(DateTimeOffset now) { if (Remaining(now) > TimeSpan.Zero) { armed = now; } }

    public bool Shown(bool visible, DateTimeOffset now)
    {
        var revealed = visible && !shown;
        shown = visible;
        if (revealed) { Arm(now); }
        return revealed;
    }

    public TimeSpan Remaining(DateTimeOffset now) =>
        armed is { } at && at + Window - now is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    public bool Accepts(bool pointer, DateTimeOffset now) => !pointer || Remaining(now) == TimeSpan.Zero;
}

// A scroller holding a question's answers, as one look saw it: where its viewport is in the window,
// how far it is scrolled, how far it can be, and whether the person is scrolling it now (a wheel,
// a finger, a key or its scroll bar). Content is what it scrolls as that measured itself, which
// unlike the extent doesn't stop at the viewport: a conversation shorter than its pane grows as the
// question does, where the extent, the pane's height, stays put. Not given: taken to be the extent.
public readonly record struct ScrollerLook(
    double Left, double Top, double OffsetX, double OffsetY, double ScrollableWidth, double ScrollableHeight,
    double ViewportWidth, double ViewportHeight, double ExtentWidth, double ExtentHeight, bool Person,
    double ContentWidth = double.NaN, double ContentHeight = double.NaN)
{
    public double MeasuredWidth => double.IsNaN(ContentWidth) ? ExtentWidth : ContentWidth;
    public double MeasuredHeight => double.IsNaN(ContentHeight) ? ExtentHeight : ContentHeight;
}

// A box, in whatever coordinates its look says.
public readonly record struct LookBox(double X, double Y, double Width, double Height);

// One look at a question's answers (#491): where each shown answer is in the window, every scroller
// holding them (the same ones from one look to the next), the window's size, and, for the session
// view's question, the question's own box in what the innermost scroller scrolls.
public sealed record AnswerLook(
    IReadOnlyList<(double X, double Y)> Answers, IReadOnlyList<ScrollerLook> Scrollers, double WindowWidth, double WindowHeight, LookBox? Question = null, int Drawn = 0, int Rows = 0);

// How long the person's own act in their question holds what it lays out as theirs (#491; see
// AnswerMoves.Theirs). Not a count of frames, and not a fixed moment from the act: the first layout
// pass of a control shown for the first time (Other's box) can come most of a second after the act
// on a busy machine, and its later passes a frame or more apart. So the act holds for up to First
// until the question first lays itself out, then for Then after each pass that does; a move that
// isn't theirs ends it, whether or not it held for that read. The app drawing in the question itself
// (who asks) is never theirs: see AnswerLook.Drawn.
public sealed class OwnAct
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Then = TimeSpan.FromMilliseconds(300);

    DateTimeOffset until = DateTimeOffset.MinValue;

    public void Acted(DateTimeOffset now) => until = now + First;

    public bool Holds(DateTimeOffset now) => now < until;

    // After a read: theirs, the question laid itself out; found, something else moved.
    public void Read(DateTimeOffset now, bool theirs, bool found)
    {
        if (theirs) { until = now + Then; }
        else if (found) { until = now; }
    }
}

// Answers moved under a still pointer (#491, the app's half of #559's watchMoves): each look is
// compared with where the answers were last taken to be, and a move of more than a pixel of any
// answer, across or down, or a change in how many are shown, is a move: AnswerGuard holds them
// again. Whatever moved them: a
// title wrapping, the delegate strip coming or going, a banner, the pane or the window resized, or
// a scroller pulled back as what it scrolls gets shorter at its end. Only a scroll the person
// makes is taken off where the answers were, by how far it went: their own scroll isn't a move
// under their pointer. Never a clamp (the scroller pulled back to a lower end), even mid-scroll,
// and never the app's own scrolling, which holds the answers in its own right where it means to
// (a question or a row brought into view). So a scroll and a move in one look (content above
// growing as the person scrolls) still find the move.
public sealed class AnswerMoves
{
    // A move of more than this, in either direction, is one.
    public const double Slack = 1;

    AnswerLook? was;
    // Where the answers were last taken to be, less the person's scrolling since: each look is
    // measured from here, not from the look before, so moves too small to count one by one (a
    // centred column drifting half a pixel a pass) add up to one that does.
    (double X, double Y)[] at = [];

    // own: the person's own act in the question (a key, a click, typing) is being laid out. Their
    // question laying itself out in answer (Other's box opening, an error under a field) isn't a
    // move under their pointer, but only if nothing else changed with it: see Theirs.
    public bool Read(AnswerLook now, bool own = false)
    {
        Took = false;
        var before = was;
        was = now;
        if (before is null)
        {
            at = [.. now.Answers];
            drawing = false;
            return false;
        }
        // The app drew in the question (who asks): the next move is the app's, however late its
        // layout pass comes, and whatever reads come between.
        drawing |= now.Drawn != before.Drawn;
        // Rows of the list came, went or moved: the list may scroll itself to keep rows in place
        // (KeepItemsInView), and that scroll, whenever its layout pass comes, looks like the
        // person's if they are scrolling. Nothing is taken off as theirs until the person has
        // stopped and a look finds everything still: no rows changed, no scroller theirs, and none
        // moved or resized since the look before. Two identical looks while they scroll (a scroll's
        // ViewChanged and the layout pass after it) aren't enough: the list's own pass may still be
        // to come. Their own scrolling meanwhile holds the answers, the safe way round.
        if (now.Rows != before.Rows) { settling = true; }
        else if (settling && Still(before, now) && !now.Scrollers.Any(s => s.Person)) { settling = false; }
        var (dx, dy) = settling ? (0, 0) : Scrolled(before, now);
        var moved = now.Answers.Count != at.Length;
        for (var i = 0; i < at.Length && !moved; i++)
        {
            at[i] = (at[i].X - dx, at[i].Y - dy);
            var (x, y) = now.Answers[i];
            moved = Math.Abs(x - at[i].X) > Slack || Math.Abs(y - at[i].Y) > Slack;
        }
        if (!moved) { return false; }
        at = [.. now.Answers];
        Took = own && !drawing && Theirs(before, now);
        drawing = false;
        return !Took;
    }

    bool drawing;
    bool settling;

    static bool Resized(ScrollerLook was, ScrollerLook now) =>
        Math.Abs(now.ExtentWidth - was.ExtentWidth) > Exact || Math.Abs(now.ExtentHeight - was.ExtentHeight) > Exact
        || Math.Abs(now.MeasuredWidth - was.MeasuredWidth) > Exact || Math.Abs(now.MeasuredHeight - was.MeasuredHeight) > Exact;

    static bool Still(AnswerLook before, AnswerLook now)
    {
        if (now.Scrollers.Count != before.Scrollers.Count) { return false; }
        for (var i = 0; i < now.Scrollers.Count; i++)
        {
            var (s, w) = (now.Scrollers[i], before.Scrollers[i]);
            if (Math.Abs(s.OffsetX - w.OffsetX) > Exact || Math.Abs(s.OffsetY - w.OffsetY) > Exact || Resized(w, s)) { return false; }
        }
        return true;
    }

    // A read with the person's act (OwnAct) at the time: it exempts their own question laying itself
    // out while it holds, and any move that isn't theirs ends it, exempt or not (a move found while
    // the app draws who asks, or by the click-time check).
    public bool Read(AnswerLook now, OwnAct act, DateTimeOffset time, bool exempt)
    {
        var found = Read(now, own: exempt && act.Holds(time));
        act.Read(time, Took, found);
        return found;
    }

    // The last look's move was the person's own question laying itself out (own, and Theirs).
    public bool Took { get; private set; }

    // Measured afresh from the next look: a new set of answers drawn, or none shown.
    public void Forget()
    {
        was = null;
        at = [];
        drawing = false;
        settling = false;
    }

    // How far the person's own scrolling moved what the scrollers hold since the last look; nothing
    // if the scrollers aren't the same ones.
    static (double X, double Y) Scrolled(AnswerLook before, AnswerLook now)
    {
        if (now.Scrollers.Count != before.Scrollers.Count) { return (0, 0); }
        double x = 0, y = 0;
        for (var i = 0; i < now.Scrollers.Count; i++)
        {
            var (s, w) = (now.Scrollers[i], before.Scrollers[i]);
            // A scroll in the same look as what it scrolls changing size is the scroller keeping
            // what is in sight in place (KeepItemsInView, a row coming or going), or a clamp: never
            // the person's, whenever that look comes.
            if (!s.Person || Resized(w, s)) { continue; }
            if (!Clamped(w.OffsetX, s.OffsetX, s.ScrollableWidth)) { x += s.OffsetX - w.OffsetX; }
            if (!Clamped(w.OffsetY, s.OffsetY, s.ScrollableHeight)) { y += s.OffsetY - w.OffsetY; }
        }
        return (x, y);
    }

    // Pulled back from past its new end: it was scrolled further than it can be now. However far
    // it went, part of it wasn't the person's, so none of it is taken off: a person scrolling up in
    // the same look as the clamp ends short of the end, and still finds the move. Strictly, not to
    // within Slack: a clamp of under a pixel a look, taken off as the person's scroll, would hide
    // the whole of it however many looks it went on for.
    public static bool Clamped(double was, double now, double scrollable) =>
        now < was - Exact && was > scrollable + Exact;

    // Offsets that differ by less than this are the same: what a layout rounds.
    const double Exact = 0.01;

    // The person's own question resized, and nothing outside it changed: the window and every
    // scroller's viewport the same size and in the same place, the question where it was in what
    // scrolls, and what scrolls changed by no more than the question did. A pull back because their
    // question got shorter stays theirs; a window resized, a title wrapping or a response growing
    // as they type is not.
    static bool Theirs(AnswerLook before, AnswerLook now)
    {
        if (now.Question is not { } q || before.Question is not { } wq) { return false; }
        if (Math.Abs(q.Width - wq.Width) <= Slack && Math.Abs(q.Height - wq.Height) <= Slack) { return false; }
        if (Math.Abs(q.X - wq.X) > Slack) { return false; }
        if (now.WindowWidth != before.WindowWidth || now.WindowHeight != before.WindowHeight) { return false; }
        if (now.Scrollers.Count != before.Scrollers.Count || now.Scrollers.Count == 0) { return false; }
        // The question sits below the list, so it may grow up from its bottom edge instead of down
        // from its top, in a scroller whose content was already as tall as its view.
        var dh = q.Height - wq.Height;
        var bottom = Math.Abs(q.Y + q.Height - wq.Y - wq.Height) <= Slack;
        if (Math.Abs(q.Y - wq.Y) > Slack && !bottom) { return false; }
        for (var i = 0; i < now.Scrollers.Count; i++)
        {
            var (s, w) = (now.Scrollers[i], before.Scrollers[i]);
            if (Math.Abs(s.Left - w.Left) > Slack || Math.Abs(s.Top - w.Top) > Slack
                || Math.Abs(s.ViewportWidth - w.ViewportWidth) > Slack || Math.Abs(s.ViewportHeight - w.ViewportHeight) > Slack) { return false; }
        }
        // The innermost: what it scrolls is the question's, and grew or shrank only as it did.
        var (inner, wasInner) = (now.Scrollers[0], before.Scrollers[0]);
        var grew = inner.MeasuredHeight - wasInner.MeasuredHeight;
        return Math.Abs(inner.MeasuredWidth - wasInner.MeasuredWidth) <= Slack
            && (Math.Abs(grew - dh) <= Slack || bottom && Math.Abs(grew) <= Slack);
    }
}
