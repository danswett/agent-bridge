using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace AgentBridge.App;

static partial class SelfTest
{
    static async Task CheckMessageTimes(MainWindow window, MainViewModel main, Action<bool, string> check)
    {
        window.ShowPage("sessions");
        var view = await Choose(window, main, "demo-approval", "Response");
        if (view?.Card?.Stored is not { } stored) { check(false, "has stored history for the message-clock check"); return; }
        var sent = DateTimeOffset.UtcNow;
        stored.AddLive(new HistoryTurn
        {
            Id = "message-clock", At = sent, Prompt = new HistoryPrompt { Text = "A stored clock fixture" },
            Parts = new[] { new HistoryPart { Id = "message-clock-reply", Kind = HistoryPartKind.Response, At = sent, Text = "A dated reply." } },
        });
        MessageTimeView? time = null;
        // The history list is virtualised: the new row may be past the realised range, so bring it into view first (#9491).
        await Until(() => { BringRowIntoView(view, "message-clock"); return (time = Find<MessageTimeView>(view).FirstOrDefault(t => t.Stamp?.At == sent)) is not null; }, TimeSpan.FromSeconds(5));
        if (time is null) { check(false, "draws stored stamps as refreshable time buttons"); return; }
        var now = sent.AddSeconds(9);
        time.ReadClock = () => new MessageClock(now, TimeZoneInfo.Utc, System.Globalization.CultureInfo.InvariantCulture);
        time.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        time.Focus(FocusState.Keyboard);
        await Until(() => Shown(time, view) && ReferenceEquals(FocusManager.GetFocusedElement(time.XamlRoot), time), TimeSpan.FromSeconds(5));
        time.Refresh();
        window.RootElement.UpdateLayout();
        // StartBringIntoView scrolls asynchronously: capture the offset only once two polls agree (#9523).
        double? settled = double.NaN;
        await Until(() => { window.RootElement.UpdateLayout(); var o = ConversationScroller(view)?.VerticalOffset; var same = o == settled; settled = o; return same; }, TimeSpan.FromSeconds(5));
        var scroll = ConversationScroller(view);
        var rows = ById<ItemsRepeater>(view, "History");
        var source = rows?.ItemsSource;
        var offset = scroll?.VerticalOffset;
        var height = time.ActualHeight;
        var width = time.ActualWidth;
        var exact = AutomationProperties.GetName(time);
        var failed = scroll is null || rows is null ? "no scroller or history" : null;
        foreach (var age in new[] { 10, 59, 60, 120, 3600 })
        {
            now = sent.AddSeconds(age);
            time.Refresh();
            window.RootElement.UpdateLayout();
            var why = !time.RefreshPending ? "not pending"
                : (time.Content as TextBlock)?.Text != MessageTime.Label(sent, now, TimeZoneInfo.Utc, System.Globalization.CultureInfo.InvariantCulture) ? "text"
                : time.ActualHeight != height || time.ActualWidth != width ? "size"
                : scroll?.VerticalOffset != offset ? $"offset {offset} -> {scroll?.VerticalOffset}"
                : !ReferenceEquals(rows?.ItemsSource, source) ? "source"
                : !ReferenceEquals(FocusManager.GetFocusedElement(time.XamlRoot), time) ? "focus"
                : AutomationProperties.GetName(time) != exact ? "name" : null;
            failed ??= why is null ? null : $"{why} at {age}s";
        }
        check(failed is null, $"refreshes an existing stored label across second, minute and clock boundaries without changing its size, history source, focus or scroll offset{(failed is null ? "" : $" ({failed})")}");
        foreach (var minutes in new[] { 10, 20 })
        {
            var before = (time.Content as TextBlock)?.Text;
            window.ShowPage("settings");
            now = sent.AddMinutes(minutes);
            window.RootElement.UpdateLayout();
            var stopped = await Until(() => !time.RefreshPending, TimeSpan.FromSeconds(5));
            time.Refresh();
            check(stopped && !time.RefreshPending && (time.Content as TextBlock)?.Text == before,
                $"stops hidden message clocks without changing their text ({minutes} min; stopped {stopped}, pending {time.RefreshPending}, text {(time.Content as TextBlock)?.Text})");
            window.ShowPage("sessions");
            var resumed = await Until(() => (time.Content as TextBlock)?.Text == $"{minutes} min ago" && time.RefreshPending, TimeSpan.FromSeconds(5));
            check(resumed,
                $"recomputes a stored message time when its view returns, without another history event ({minutes} min; pending {time.RefreshPending}, text {(time.Content as TextBlock)?.Text})");
        }
        time.ReadClock = () => MessageClock.Local;
        time.Refresh();
    }

    static void BringRowIntoView(SessionView view, string id)
    {
        if (ById<ItemsRepeater>(view, "History") is not { ItemsSourceView: { } items } rows) { return; }
        for (var i = 0; i < items.Count; i++)
        {
            if (items.GetAt(i) is HistoryRow row && row.Id == id && rows.GetOrCreateElement(i) is FrameworkElement element)
            {
                element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                return;
            }
        }
    }
}
