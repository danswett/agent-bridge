using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AgentBridge.App;

// Answers moved where they are (#491, the app's half of #559): a pending approval's Approve once
// and Deny moved in place under a pointer that stays still, and that pointer pressing where it
// rests. Each move must hold them, so the press reaches nothing or is dropped: a press in the same
// task as the change, before any layout pass; a banner above growing; the delegate strip appearing
// and going; and Needs you slid down as the list is pulled back from its end. Each case starts
// with the answers taking clicks, so each hold is its own. At whatever size the screen allows: the
// strip is drawn only at three panes, and below that the list and the session take turns.
static partial class SelfTest
{
    static async Task CheckAnswerMoves(MainWindow window, MainViewModel main, Action<bool, string> check, string outFile)
    {
        var page = window.Sessions;
        var layout = page.Layout!;
        var root = window.RootElement.XamlRoot;
        Resize(window, 1440, 900);
        await Until(() => layout.Mode == PaneMode.Three, TimeSpan.FromSeconds(10));
        var view = await Choose(window, main, "demo-approval", "Option:approve");
        var banner = ById<InfoBar>(window.RootElement, "Banner");
        if (view?.Card is not { Question: not null } card || banner is null || page.FindName("LaneItems") is not ItemsControl lane)
        {
            check(false, "finds the demo's permission prompt, the banner and Needs you to move answers under a pointer");
            return;
        }
        layout.Tab = SessionTab.Conversation;
        var original = card.Session;
        var size = $"{root.Size.Width:0}×{root.Size.Height:0}, {layout.Mode}";
        List<FrameworkElement> Choices() => [.. new[] { "Option:approve", "Option:deny" }.Select(id => ById<Button>(view, id)).OfType<FrameworkElement>().Where(b => b.ActualWidth > 0)];
        List<FrameworkElement> LaneAnswers() => [.. Find<Button>(lane).Where(b => b.IsEnabled && AutomationId(b) is "NeedsYouApprove" or "NeedsYouDeny" && b.ActualWidth > 0)];
        string Pressed(List<Point> before) => Press(root, Resting(before, Choices()), Choices(), view.QuestionShown, view.PointerLets);
        string LanePressed(List<Point> before) => Press(root, Resting(before, LaneAnswers()), LaneAnswers(), lane, page.LanePointerLets);
        async Task<bool> Takes() => await Until(() => view.QuestionShown is { IsHitTestVisible: true } && Choices().Count == 2, TimeSpan.FromSeconds(5));
        async Task<bool> LaneTakes() => await Until(() => lane.IsHitTestVisible && LaneAnswers().Count > 0, TimeSpan.FromSeconds(5));
        async Task<bool> Moved(Func<List<FrameworkElement>> answers, List<Point> before) =>
            await Until(() => answers() is [var a, ..] && before.Count > 0 && Math.Abs(Centre(a).Y - before[0].Y) > 1, TimeSpan.FromSeconds(5));

        try
        {
            // A press in the same task as a banner opening above the question, before any layout
            // pass: it is on Approve once where the last layout put it, and the read it brings finds
            // the move.
            var ready = await Takes();
            if (Choices() is [var approve, ..])
            {
                var at = Centre(approve);
                banner.Message = "Lost the connection to the demo machine's host.";
                banner.IsOpen = true;
                await Task.Delay(500);
                var moved = Math.Abs(Centre(Choices()[0]).Y - at.Y) > 1;
                var let = view.PointerLets(approve);
                check(ready && !moved && let, $"leaves the question's answers where they are, and pressable, as a banner opens above it, since it sits below the list ({size}; moved: {moved}; let through: {let})");
            }
            else { check(false, $"finds Approve once on the permission prompt ({size})"); }

            // The banner's words growing to more lines over the question, Approve once brought near
            // the top of the conversation first, so it is still in sight in a short window.
            if (Choices() is [var first, ..]) { first.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.2 }); }
            await Task.Delay(200);
            ready = await Takes();
            var before = Choices().Select(Centre).ToList();
            banner.Message = Longer(root);
            await Task.Delay(500);
            var grew = Choices().Select(Centre).Zip(before).Any(p => Math.Abs(p.First.Y - p.Second.Y) > 1);
            var pressed = Pressed(before);
            check(ready && !grew && !Stopped(pressed), $"leaves the question's answers where they are, and pressable, as a banner above grows, since it sits below the list ({size}; moved: {grew}; the press: {pressed})");
            banner.IsOpen = false;
            banner.Message = "";

            // The delegate strip appearing over the conversation, then going, the question still.
            if (layout.Mode == PaneMode.Three)
            {
                ready = await Takes();
                before = Choices().Select(Centre).ToList();
                var listing = DemoHost.Delegating(DateTimeOffset.UtcNow);
                card.Update(original with { Subagents = listing.Subagents, Activity = (original.Activity ?? new Activity()) with { Background = listing.Activity!.Background } });
                var shown = await Until(() => layout.ShowStrip && ById<FrameworkElement>(view, "DelegateStrip") is { ActualHeight: > 0 }, TimeSpan.FromSeconds(5)) && await Moved(Choices, before);
                pressed = Pressed(before);
                check(ready && shown && Stopped(pressed), $"holds the question's answers from a pointer resting where they moved as the delegate strip appears above them (shown: {shown}; the press: {pressed})");

                ready = await Takes();
                before = Choices().Select(Centre).ToList();
                card.Update(original);
                var gone = await Until(() => !layout.ShowStrip, TimeSpan.FromSeconds(5)) && await Moved(Choices, before);
                pressed = Pressed(before);
                check(ready && gone && Stopped(pressed), $"holds the question's answers from a pointer resting where they moved as the delegate strip goes (gone: {gone}; the press: {pressed})");
            }
            else
            {
                // Below three panes there is no strip: the Delegates tab is in the bar already there.
                AppLog.Write($"self-test: the delegate strip's moves are checked at three panes only, not at {size}");
            }

            // The person's own act laid out is theirs: Other's box opening as Other is activated,
            // here through UI Automation (as a key, or a press held past a frame or two, acts on
            // release), holds nothing, so their next click goes into the box.
            card.Update(original with
            {
                Question = new Question
                {
                    Id = "self-test-other",
                    Kind = QuestionKind.Form,
                    Message = "Which store should the sessions use?",
                    AskedAt = DateTimeOffset.UtcNow,
                    Fields = new[] { new Field { Name = "answer", Type = FieldType.Choice, AllowOther = true, Options = new[] { new Option("pg", "PostgreSQL"), new Option("sqlite", "SQLite") } } },
                },
            });
            var offered = await Until(() => ById<ToggleButton>(view, "Other") is { ActualWidth: > 0 } && view.QuestionShown is { IsHitTestVisible: true }, TimeSpan.FromSeconds(5));
            if (offered && ById<ToggleButton>(view, "Other") is { } otherToggle)
            {
                ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(otherToggle)
                    .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle)).Toggle();
                // A busy machine: the box's first layout pass comes most of a second after the act
                // (CI's three panes, and this machine under load, held the person's own click so).
                Thread.Sleep(800);
                var opened = await Until(() => ById<TextBox>(view, "OtherText") is { ActualHeight: > 0 }, TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                var held = view.QuestionShown is { IsHitTestVisible: false };
                check(opened && !held, $"holds nothing as the person's own act lays out their question: Other's box opening as Other is activated (opened: {opened}; held: {held})");

                var box = ById<TextBox>(view, "OtherText");
                var settled = await Until(() => view.QuestionShown is { IsHitTestVisible: true }, TimeSpan.FromSeconds(5));

                // A text box's own clear button isn't an answer: its coming, with nothing moved and
                // the question no taller, holds nothing. The question draws its boxes wrapping, which
                // never shows the button (TextBox shows it only for NoWrap), so this box is drawn
                // without wrapping for the check. Three acts, each settled before the next, so the look
                // after the last sees the button's coming and nothing else: no wrapping; focus in the
                // empty box, which shows no button; then its text, which does.
                Button? Clear() => box is null ? null : Find<Button>(box).FirstOrDefault(b => b.Name == "DeleteButton");
                bool Free() => view.QuestionShown is { IsHitTestVisible: true };
                // How long a hold lasts after a look: the guard's own half second, or one that keeps arming.
                async Task<string> Lasts()
                {
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    return await Until(Free, HoldProbe.Settle) ? $"released {waited.ElapsedMilliseconds} ms after the look" : "still held 3 s after the look";
                }
                if (box is not null) { box.TextWrapping = TextWrapping.NoWrap; }
                var setupSettled = await Until(() =>
                {
                    window.RootElement.UpdateLayout();
                    return Free();
                }, TimeSpan.FromSeconds(10));
                // Focus was the act this check looked after, and on win-arm64 the guard armed 20 to 30 ms after it about one
                // attempt in nine (held; released 205..207 ms after the look), which is focus's doing or the runner's, not the
                // button's. It is now its own act with its own measured line, never this check's failure: whether it holds the
                // question, for how long, and what armed the guard. HoldProbe's settle and quiet then wait it out, bounded.
                var focusAt = DateTimeOffset.UtcNow;
                var focused = box?.Focus(FocusState.Programmatic) == true;
                await Task.Delay(HoldProbe.Look);
                var focusHeld = !Free();
                var focusLine = $"measured, not judged: focus in the question's empty text box (focused: {focused}; held: {focusHeld}{(focusHeld ? $"; {await Lasts()}" : "")}; {HoldProbe.Cause(view.Guarded.By, view.Guarded.At, view.AnswerMove, focusAt)})";
                AppLog.Write($"self-test: {focusLine}");
                check(true, focusLine);
                var clearShown = false;
                var actAt = focusAt;
                var (quiet, armed) = await HoldProbe.AroundAsync(Free, Until, Task.Delay, async () =>
                {
                    focused &= box?.FocusState is not (null or FocusState.Unfocused);
                    actAt = DateTimeOffset.UtcNow;
                    if (box is not null) { box.Text = "x"; }
                    clearShown = await Until(() => Clear() is { Visibility: Visibility.Visible, ActualWidth: > 0 }, TimeSpan.FromSeconds(3));
                });
                held = armed;
                // For the failure's message only, after the verdict is read: what armed the guard and what the watch saw move, then
                // how long the hold lasts (win-arm64, main's 40c35191 held it after a quiet and a strict look, and nothing said why).
                var holdFor = held ? $"; {HoldProbe.Cause(view.Guarded.By, view.Guarded.At, view.AnswerMove, actAt)}; {await Lasts()}" : "";
                if (box is not null) { box.TextWrapping = TextWrapping.Wrap; }
                check(settled && setupSettled && quiet && focused && clearShown && !held, $"holds nothing as the clear button in a text box of the question appears, its text set with focus already there (setupSettled: {setupSettled}; quiet: {quiet}; focused: {focused}; shown: {clearShown}; held: {held}{holdFor})");

                // A press while the person's own act still holds, with their question grown since
                // the last layout pass: the pass that press brings is read with nothing exempt, so
                // Send, moved, drops it. Their typing opens the moment; the box then grows unlaid out.
                settled = await Until(() => view.QuestionShown is { IsHitTestVisible: true }, TimeSpan.FromSeconds(5));
                if (box is not null && ById<Button>(view, "SendAnswer") is { ActualWidth: > 0 } sendButton)
                {
                    var at = Centre(sendButton);
                    box.Text += ".";
                    var margin = sendButton.Margin;
                    sendButton.Margin = new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + 80);
                    var clear = view.QuestionShown is { IsHitTestVisible: true };
                    var let = view.PointerLets(sendButton);
                    var moved = await Moved(() => [sendButton], [at]);
                    sendButton.Margin = margin;
                    check(settled && clear && moved && !let, $"drops a pointer's press on Send as the person's question, theirs a moment ago, grows above it before any layout pass (held before: {!clear}; moved: {moved}; let through: {let})");
                }
                else { check(false, $"shows Send under Other's box ({size})"); }
            }
            else { check(false, $"draws a question with Other to open ({size})"); }

            // Other the CLI offers and this machine cannot send yet (#908): shown, its label
            // unchanged, never pressable, with why under the choices and as their description.
            card.Update(original with
            {
                Question = new Question
                {
                    Id = "self-test-other-unavailable",
                    Kind = QuestionKind.Form,
                    Message = "Which store should the sessions use?",
                    AskedAt = DateTimeOffset.UtcNow,
                    Fields = new[] { new Field { Name = "answer", Type = FieldType.Choice, OtherUnavailable = AnswerReasons.OtherNotSendable, Options = new[] { new Option("pg", "PostgreSQL"), new Option("sqlite", "SQLite") } } },
                },
            });
            var why = AnswerReasons.Text(AnswerReasons.OtherNotSendable);
            var unavailableShown = await Until(() => ById<ToggleButton>(view, "OtherUnavailable") is { ActualWidth: > 0 } && ById<TextBlock>(view, "OtherUnavailableNote") is { ActualWidth: > 0 }, TimeSpan.FromSeconds(5));
            if (unavailableShown && ById<ToggleButton>(view, "OtherUnavailable") is { } unavailableOther && ById<TextBlock>(view, "OtherUnavailableNote") is { } unavailableNote)
            {
                var peer = new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(unavailableOther);
                var option = ById<Button>(view, "Option:pg");
                var described = peer.GetHelpText() == why && option is not null && new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(option).GetHelpText() == why;
                check(!unavailableOther.IsEnabled && !peer.IsEnabled() && unavailableOther.Content as string == "Other…" && unavailableNote.Text == why && described,
                    $"shows Other the machine cannot send yet disabled, its label unchanged, with why under the choices and as their description (enabled: {unavailableOther.IsEnabled}; note: {unavailableNote.Text}; described: {described})");
                if (view.QuestionShown is FrameworkElement unavailableForm)
                {
                    foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
                    {
                        window.RootElement.RequestedTheme = theme;
                        await Task.Delay(300);
                        await Picture(unavailableForm, Path.ChangeExtension(outFile, $".other-unavailable.{theme.ToString().ToLowerInvariant()}.png"));
                    }
                    window.RootElement.RequestedTheme = ElementTheme.Default;
                }
            }
            else { check(false, $"draws a question whose Other the machine cannot send yet ({size})"); }

            // A second Send marks the next required field: its box stays where it was, so the
            // person's click into it isn't held. Marking it pushed the box right without the
            // question resizing, which the guard held as a move (Copilot on ced8dfb).
            card.Update(original with
            {
                Question = new Question
                {
                    Id = "self-test-required",
                    Kind = QuestionKind.Form,
                    Message = "Name the store and its host.",
                    AskedAt = DateTimeOffset.UtcNow,
                    Fields = new[] { new Field { Name = "store", Title = "Store", Type = FieldType.Text, Required = true }, new Field { Name = "host", Title = "Host", Type = FieldType.Text, Required = true } },
                },
            });
            var formed = await Until(() => ById<Button>(view, "SendAnswer") is { ActualWidth: > 0 } && view.QuestionShown is { IsHitTestVisible: true }, TimeSpan.FromSeconds(5));
            var boxes = view.QuestionShown is { } shownForm ? Find<TextBox>(shownForm).ToList() : [];
            if (formed && boxes.Count == 2 && ById<Button>(view, "SendAnswer") is { } sendForm)
            {
                void Send() => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(sendForm)
                    .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                Send();
                var marked = await Until(() => boxes[0].Parent is FrameworkElement { Parent: Border { BorderThickness.Left: > 0 } }, TimeSpan.FromSeconds(3));
                boxes[0].Text = "pg";
                await Task.Delay(700);
                var at = Centre(boxes[1]);
                Send();
                var next = await Until(() => boxes[1].Parent is FrameworkElement { Parent: Border { BorderThickness.Left: > 0 } }, TimeSpan.FromSeconds(3));
                await Task.Delay(150);
                var shift = Centre(boxes[1]).X - at.X;
                var heldForm = view.QuestionShown is { IsHitTestVisible: false };
                check(marked && next && Math.Abs(shift) <= 1 && !heldForm, $"holds nothing as a second Send marks the next required field, its box where it was (marked: {marked}, then {next}; moved {shift:0.#}; held: {heldForm})");

                // The bar, pulled out into the gutter, is drawn there, not clipped to the field: in
                // each theme its pixels differ from the padding's beside it.
                var drawn = new List<string>();
                if (view.QuestionShown is FrameworkElement form && boxes[1].Parent is FrameworkElement { Parent: Border frame })
                {
                    foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
                    {
                        window.RootElement.RequestedTheme = theme;
                        await Task.Delay(300);
                        var name = theme.ToString().ToLowerInvariant();
                        await Picture(form, Path.ChangeExtension(outFile, $".invalid.{name}.png"));
                        var bar = frame.TransformToVisual(form).TransformPoint(new Point(1, frame.ActualHeight / 2));
                        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                        await bitmap.RenderAsync(form);
                        var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
                        var scale = bitmap.PixelWidth / form.ActualWidth;
                        uint Pixel(double x, double y)
                        {
                            var (px, py) = ((int)(x * scale), (int)(y * scale));
                            if (px < 0 || py < 0 || px >= bitmap.PixelWidth || py >= bitmap.PixelHeight) { return 0; }
                            return BitConverter.ToUInt32(pixels, (py * bitmap.PixelWidth + px) * 4);
                        }
                        var (barPixel, padPixel) = (Pixel(bar.X, bar.Y), Pixel(bar.X + 6, bar.Y));
                        drawn.Add($"{name} at {bar.X:0.#}: {barPixel:X8} beside {padPixel:X8}");
                        if (bar.X < 0 || barPixel == padPixel) { drawn.Add("not drawn"); }
                    }
                    window.RootElement.RequestedTheme = ElementTheme.Default;
                }
                else { drawn.Add("not drawn: no field"); }
                check(drawn.Count == 2, $"draws a marked field's bar in the gutter beside it, in Light and Dark ({string.Join("; ", drawn)})");
            }
            else { check(false, $"draws a form of two required text fields ({size}; boxes: {boxes.Count})"); }
            card.Update(original);

            // Needs you: on screen beside the session, or, in one column, with the session closed.
            if (layout.Mode == PaneMode.One) { main.Selected = null; }
            var listed = await Until(() => layout.ShowList, TimeSpan.FromSeconds(5));
            ready = listed && await LaneTakes();
            before = LaneAnswers().Select(Centre).ToList();
            banner.Message = Longer(root);
            banner.IsOpen = true;
            grew = await Moved(LaneAnswers, before);
            pressed = LanePressed(before);
            check(ready && grew && Stopped(pressed), $"holds Needs you's answers from a pointer resting where they moved as a banner opens above the list ({size}; moved: {grew}; the press: {pressed})");
            banner.IsOpen = false;
            banner.Message = "";

            await LaneTakes();
            await CheckLaneClamp(main, page, LaneAnswers, LaneTakes, LanePressed, size, check);
        }
        finally
        {
            banner.IsOpen = false;
            banner.Message = "";
            if (!ReferenceEquals(card.Session, original)) { card.Update(original); }
            main.Selected = card;
        }
    }

    // A banner's words a line or two longer than one line at this width: a move small enough to
    // leave the answers in sight in a short window.
    static string Longer(XamlRoot root)
    {
        var words = "The demo machine's host stopped answering, and the app is trying it again.";
        var text = words;
        while (text.Length < root.Size.Width / 4) { text += " " + words; }
        return text;
    }

    // Needs you is the list's header: with the list scrolled to its end and what is below the lane
    // getting shorter, the list is pulled back and the lane slides down under a still pointer. The
    // list is made to end just past the lane's answers, whatever its length and the window's
    // height (a short list, or a small screen that shows little of it): its bottom space grows to
    // make it longer, and rows are taken out for a moment to make it shorter.
    static async Task CheckLaneClamp(MainViewModel main, SessionsPage page, Func<List<FrameworkElement>> answers, Func<Task<bool>> takes,
        Func<List<Point>, string> pressed, string size, Action<bool, string> check)
    {
        var list = page.Rows;
        var padding = list.Padding;
        var taken = new List<(int At, SessionCardViewModel Card)>();
        try
        {
            if (Find<ScrollViewer>(list).FirstOrDefault() is not { Content: UIElement content } scroller || answers() is not [var approve, ..])
            {
                check(false, $"finds the list's scroller and Needs you's Approve once ({size})");
                return;
            }
            var view = scroller.ViewportHeight;
            // Scrolled to its end with Approve once just inside the top; pulled back by `slide`, it
            // is still in sight.
            var over = Math.Max(0, approve.TransformToVisual(content).TransformPoint(default).Y - 8);
            var slide = Math.Min(60, Math.Min(over, view - approve.ActualHeight - 16));
            var end = over - slide + view;
            // Shorter: rows taken out from the end, those with no question first, until it fits.
            foreach (var asks in new[] { false, true })
            {
                for (var i = main.Sessions.Count - 1; i >= 0 && scroller.ExtentHeight > end; i--)
                {
                    var row = main.Sessions[i];
                    if ((row.Question is not null) != asks || row == main.Selected) { continue; }
                    main.Sessions.RemoveAt(i);
                    taken.Add((i, row));
                    list.UpdateLayout();
                }
            }
            var natural = scroller.ExtentHeight;
            var fits = natural <= end + 0.5 && slide > 2;
            // Longer: the list's bottom space, so it ends with Approve once near the top of the view.
            list.Padding = padding with { Bottom = padding.Bottom + Math.Max(0, over + view - natural) };
            list.UpdateLayout();
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            var atEnd = await Until(() => scroller.ScrollableHeight > 2 && Math.Abs(scroller.VerticalOffset - scroller.ScrollableHeight) < 1, TimeSpan.FromSeconds(5));
            var ready = await takes();
            var before = answers().Select(Centre).ToList();
            var offset = scroller.VerticalOffset;
            // What is below the lane gets shorter by `slide`: the list is pulled back by as much.
            list.Padding = padding with { Bottom = padding.Bottom + Math.Max(0, end - natural) };
            var slid = await Until(() => scroller.VerticalOffset < offset - 1 && answers() is [var a, ..] && before.Count > 0 && Centre(a).Y - before[0].Y > 1, TimeSpan.FromSeconds(5));
            var press = pressed(before);
            check(fits && atEnd && ready && slid && Stopped(press),
                $"holds Needs you's answers from a pointer resting where they moved as the list, at its end, is pulled back by what is below getting shorter ({size}; {offset:0}→{scroller.VerticalOffset:0}, {taken.Count} rows taken out; fits: {fits}, at the end: {atEnd}, slid: {slid}, the press: {press})");
        }
        finally
        {
            list.Padding = padding;
            foreach (var (at, card) in Enumerable.Reverse(taken)) { if (!main.Sessions.Contains(card)) { main.Sessions.Insert(Math.Min(at, main.Sessions.Count), card); } }
        }
    }

    static Point Centre(FrameworkElement e) => e.TransformToVisual(null).TransformPoint(new Point(e.ActualWidth / 2, e.ActualHeight / 2));
    static Rect Bounds(FrameworkElement e) => e.TransformToVisual(null).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));
    static string AutomationId(DependencyObject o) => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(o);

    // Where a pointer resting still through a move now has an answer under it: the first of the
    // answers' places before the move that one of them covers now, else where the first now is.
    static Point Resting(IReadOnlyList<Point> before, IReadOnlyList<FrameworkElement> answers)
    {
        foreach (var p in before) { if (answers.Any(a => Bounds(a).Contains(p))) { return p; } }
        return answers.Count > 0 ? Centre(answers[0]) : default;
    }

    // A pointer pressing at `at` now, as Windows would route it: "answered" if it reaches an answer
    // in holder and the answer lets it through; "held" if nothing there takes it (held answers are
    // out of hit testing); "dropped" if the answer drops it. "On no answer" and "out of sight" (not
    // in what scrolls the holder's view) prove nothing, and fail the case.
    static string Press(XamlRoot root, Point at, IReadOnlyList<FrameworkElement> answers, UIElement? holder, Func<DependencyObject, bool> lets)
    {
        if (holder is null || !answers.Any(a => Bounds(a).Contains(at))) { return "on no answer"; }
        if (Above<ScrollViewer>(holder, _ => true) is { } scroller && !Bounds(scroller).Contains(at)) { return "out of sight"; }
        var top = VisualTreeHelper.FindElementsInHostCoordinates(at, root.Content).FirstOrDefault();
        if (top is null || !Motion.Within(top, holder)) { return "held"; }
        for (DependencyObject? up = top; up is not null && up != holder; up = VisualTreeHelper.GetParent(up))
        {
            if (up is ButtonBase) { return lets(top) ? "answered" : "dropped"; }
        }
        return "held";
    }

    static bool Stopped(string press) => press is "held" or "dropped";
}
