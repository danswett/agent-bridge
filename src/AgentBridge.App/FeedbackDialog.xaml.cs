using System.ComponentModel;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

public sealed partial class FeedbackDialog : ContentDialog
{
    readonly FeedbackReviewViewModel? review;
    readonly FeedbackSendViewModel? send;
    readonly Func<Task<byte[]?>>? pickScreenshot;
    readonly bool recovery;
    readonly bool autoSend;
    readonly string? component;
    readonly FeedbackAvailability availability;
    // #7700: one wake when Try again opens (RetryDueIn), not a 1 s tick for the dialog's whole life.
    readonly DispatcherTimer clock = new();
    readonly DueWake wake;
    bool closed;

    internal FeedbackDialog(IFeedbackBundleSource? source = null, IFeedbackSender? sender = null,
        string? sessionId = null, string? sessionTitle = null, Func<Task<byte[]?>>? pickScreenshot = null, PreviousRun? recovery = null,
        FeedbackAvailability availability = FeedbackAvailability.NoRelay, bool autoSend = true, Action<FeedbackBundle>? declined = null)
    {
        this.pickScreenshot = pickScreenshot;
        this.autoSend = autoSend;
        this.recovery = recovery is not null;
        component = HostCrashOffer.IsComponent(recovery) ? recovery!.Component : null;
        InitializeComponent();
        wake = new DueWake(() => closed || !opened ? null : send?.RetryDueIn, Arm, Draw);
        if (this.recovery)
        {
            Title = component switch { HostCrashOffer.Component => "Report the host's crash", HostCrashOffer.HookComponent => "Report the agent hook's failure", _ => "Report the previous app run" };
            this.availability = source is not null && sender is not null ? FeedbackAvailability.Available : availability;
            RecoveryNotice.Visibility = Visibility.Visible;
        }
        if (source is not null && sender is not null)
        {
            send = new FeedbackSendViewModel(sender, new QueueDispatcher(DispatcherQueue), announce: (_, urgent) =>
            {
                AutomationProperties.SetLiveSetting(Result, urgent ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
                FrameworkElementAutomationPeer.CreatePeerForElement(Result)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            });
            review = new FeedbackReviewViewModel(source, send, sessionId, sessionTitle, new QueueDispatcher(DispatcherQueue), recovery, autoSend, declined);
            ReviewControls.DataContext = review;
            review.PropertyChanged += Changed;
            send.PropertyChanged += Changed;
        }
        clock.Tick += UiCallbacks.TimerTicks((_, _) => { clock.Stop(); send?.RefreshRetry(); wake.Changed(); });
        Opened += (_, _) =>
        {
            if (GetTemplateChild("CloseButton") is Button close)
            {
                AutomationProperties.SetAutomationId(close, "FeedbackClose");
                AutomationProperties.SetName(close, "Close feedback");
            }
            review?.Start();
            if (review is not null) { opened = true; wake.Changed(); (this.recovery ? Preview : Note).Focus(FocusState.Programmatic); }
        };
        Closed += (_, _) => Clear();
        Draw();
    }

    void Changed(object? sender, PropertyChangedEventArgs e) { if (!closed) { wake.Changed(); } }

    // The main window on screen or not (minimised, hidden in the tray); see MainWindow.SyncSessionsOnScreen.
    internal void OnScreen(bool shown)
    {
        if (closed || wake.Shown == shown) { return; }
        if (shown) { send?.RefreshRetry(); }
        wake.Shown = shown;
    }

    bool opened;

    // A due-time wake for the one change time alone makes, just past it. The wait is timed on a
    // monotonic clock, as this timer is, so a wall clock moved either way does not move it.
    void Arm(TimeSpan? due)
    {
        clock.Stop();
        if (due is not { } d) { return; }
        clock.Interval = d + TimeSpan.FromMilliseconds(50);
        clock.Start();
    }

    void Draw()
    {
        Unavailable.Text = review is null && !recovery ? FeedbackSenderFactory.UnavailableText : "";
        if (recovery) { RecoveryNotice.Text = RecoveryOffer.Notice(send is { Failed: false }, availability, component, autoSend, send is { State: FeedbackSendState.Sending or FeedbackSendState.Sent }); }
        ReviewControls.Visibility = Ui.Show(review is not null);
        var editable = !recovery && send is { IsSending: false, State: not FeedbackSendState.Sent };
        Note.Visibility = Screenshot.Visibility = Turns.Visibility = Additional.Visibility = AdditionalHelp.Visibility = Ui.Show(!recovery);
        Note.IsEnabled = RemoveScreenshot.IsEnabled = editable;
        Send.Visibility = Ui.Show((!recovery || !autoSend) && send is not null && send.State is FeedbackSendState.Gathering or FeedbackSendState.Ready);
        Send.IsEnabled = send?.CanSend == true;
        Retry.Visibility = Ui.Show(send is { State: FeedbackSendState.Failed } && (send.CanRetry || send.RetryAt is not null));
        Retry.IsEnabled = send?.CanRetry == true;
        RetryHint.Text = send?.RetryHint ?? "";
        Result.Text = send?.Message ?? "";
        Rows.ItemsSource = review?.Rows;
        Preview.Text = review?.PreviewText ?? "";
        Turns.Content = review?.HasSession == true ? review.TurnsLabel : "No session selected";
        AutomationProperties.SetName(Turns, Turns.Content.ToString());
        Turns.IsEnabled = editable && review?.HasSession == true;
        Additional.Content = FeedbackReviewViewModel.AdditionalLabel;
        AdditionalHelp.Text = FeedbackReviewViewModel.AdditionalHelp;
        Additional.IsEnabled = editable;
        Screenshot.IsEnabled = editable && pickScreenshot is not null;
        RemoveScreenshot.Visibility = Ui.Show(review?.ScreenshotPng is not null);
    }

    void OnNote(object sender, TextChangedEventArgs e) { if (!closed && review is not null) { review.Note = Note.Text; } }
    void OnTurns(object sender, RoutedEventArgs e) { if (!closed && review is not null) { review.IncludeSessionTurns = Turns.IsChecked == true; } }
    void OnAdditional(object sender, RoutedEventArgs e) { if (!closed && review is not null) { review.IncludeAdditional = Additional.IsChecked == true; } }
    async void OnSend(object sender, RoutedEventArgs e) { if (send is not null) { await send.SendAsync(); } }
    async void OnRetry(object sender, RoutedEventArgs e) { if (send is not null) { await send.RetryAsync(); } }
    void OnRemoveScreenshot(object sender, RoutedEventArgs e)
    {
        if (!closed && review is not null) { ScreenshotProblem.Text = ""; review.ScreenshotPng = null; }
    }

    async void OnScreenshot(object sender, RoutedEventArgs e)
    {
        if (closed || review is null || pickScreenshot is null) { return; }
        try
        {
            var bytes = await pickScreenshot();
            if (closed || bytes is null) { return; }
            ScreenshotProblem.Text = "";
            review.ScreenshotPng = bytes;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            if (!closed) { ScreenshotProblem.Text = "Couldn't attach the screenshot. Choose a PNG of 1 MiB or less.";
                FrameworkElementAutomationPeer.CreatePeerForElement(ScreenshotProblem)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged); }
        }
    }

    void Clear()
    {
        closed = true;
        clock.Stop();
        if (review is not null) { review.PropertyChanged -= Changed; review.Close(); }
        if (send is not null) { send.PropertyChanged -= Changed; }
        Note.Text = Preview.Text = "";
        Rows.ItemsSource = null;
        if (review is not null) { review.ScreenshotPng = null; review.Note = ""; }
    }
}
