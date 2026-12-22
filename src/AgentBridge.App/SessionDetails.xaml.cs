using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

public sealed partial class SessionDetails : UserControl
{
    public static readonly DependencyProperty CardProperty = DependencyProperty.Register(
        nameof(Card), typeof(object), typeof(SessionDetails), new PropertyMetadata(null, (d, _) => ((SessionDetails)d).Changed()));

    public SessionDetails()
    {
        InitializeComponent();
        Loaded += (_, _) => ReceiptMarkView.Hushed(Bindings.Update);
        // Let go of the card off screen, so a closed flyout or a hidden inspector keeps nothing alive.
        Unloaded += (_, _) => { if (!IsLoaded) { Bindings.StopTracking(); } };
    }

    public SessionCardViewModel? Card
    {
        get => GetValue(CardProperty) as SessionCardViewModel;
        set => SetValue(CardProperty, value);
    }

    // A row of Details is a Row-role line: mono values at the role's inline mono size (ui.md §4.2).
    public static Style ValueStyle(bool mono) => (Style)Application.Current.Resources[mono ? "InlineMonoRow" : "AbTypeRow"];
    public static string ValueId(string label) => $"Detail:{label}";

    // A value wraps rather than being cut off (ui.md §6.2): the Message sentence says what is wrong,
    // and a status or a count that ended in an ellipsis lost words. Only a folder shortens, by its
    // middle (OnValueSized), so it stays on one line.
    public static TextWrapping Wrap(bool path) => path ? TextWrapping.NoWrap : TextWrapping.Wrap;

    void Changed()
    {
        // A confirmation open for one session never converts the next one shown here.
        confirming = null;
        ToHeadlessConfirm?.Hide();
        if (IsLoaded) { ReceiptMarkView.Hushed(Bindings.Update); }
    }

    // A path cut in the middle to the width it has, keeping its start and the end people tell
    // paths apart by (#214), rather than its end cut off.
    void OnValueSized(object sender, SizeChangedEventArgs e)
    {
        if (sender is TextBlock { DataContext: DetailRow { Path: true } row } block) { FitMiddle(block, row.Value, e.NewSize.Width); }
    }

    static void FitMiddle(TextBlock block, string full, double width)
    {
        var probe = new TextBlock { Style = block.Style, FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight };
        double Width(string text)
        {
            probe.Text = text;
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }
        // A pixel spare: measured and laid-out widths round differently.
        var room = width - 1;
        if (width <= 0 || Width(full) <= room) { block.Text = full; return; }
        int low = 5, high = full.Length - 1, best = 5;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            if (Width(Words.Middle(full, mid)) <= room) { best = mid; low = mid + 1; }
            else { high = mid - 1; }
        }
        block.Text = Words.Middle(full, best);
    }
    // One state for the control, so "Copied" survives the row being redrawn by an update.
    readonly DetailCopy copier = new(ClipboardText.Put, new QueueDispatcher(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));

    // The button says what its copy came to; its name stays "Copy session ID" (#1245).
    void OnCopyLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: StackPanel { Children: [_, TextBlock label] } } button) { return; }
        void Show(object? _, System.ComponentModel.PropertyChangedEventArgs? __) => label.Text = copier.Label;
        Show(null, null);
        copier.PropertyChanged += Show;
        button.Unloaded += (_, _) => copier.PropertyChanged -= Show;
    }

    void OnCopyId(object sender, RoutedEventArgs e)
    {
        if (Card is not { } card || sender is not Button button) { return; }
        var copied = copier.Copy(card.Id);
        // Created if need be: FromElement finds only a peer something already asked for.
        Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(button)?.RaiseNotificationEvent(
            copied ? Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationKind.ActionCompleted : Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationKind.ActionAborted,
            Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationProcessing.MostRecent, copier.Label, "AgentBridgeIdCopied");
    }

    void OnEnd(object sender, RoutedEventArgs e) => Card?.End?.Press();
    async void OnSaveFleetName(object sender, RoutedEventArgs e) { if (Card?.FleetName is { } name) { await name.SaveAsync(); } }
    async void OnShowWindow(object sender, RoutedEventArgs e) { if (Card?.Window is { } window) { await window.PressAsync(); } }
    // The session the confirmation was opened for: Convert presses only that one, and only while it is still the one shown.
    SessionHeadlessViewModel? confirming;
    void OnToHeadlessOpening(object sender, object e) => confirming = Card?.Headless;
    async void OnToHeadless(object sender, RoutedEventArgs e)
    {
        var headless = confirming;
        confirming = null;
        ToHeadlessConfirm.Hide();
        if (headless is not null && ReferenceEquals(headless, Card?.Headless)) { await headless.PressAsync(); }
    }

    async void OnClearInput(object sender, RoutedEventArgs e) { if (Card?.ClearInput is { } clear) { await clear.PressAsync(words => ConfirmClearAsync(clear, words)); } }

    // The PWA's confirm (#7484): the box may hold someone's typing, so the default is Cancel.
    // If this control was rebound to another session meanwhile, no confirmation counts for the one that pressed.
    async Task<bool> ConfirmClearAsync(ClearInputViewModel pressed, string words)
    {
        if (XamlRoot is null || !ReferenceEquals(Card?.ClearInput, pressed)) { return false; }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Clear the input box?", PrimaryButtonText = "Clear", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { Text = words, TextWrapping = TextWrapping.Wrap },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, "Person confirmation: clear the input box");
        return await dialog.ShowAsync() == ContentDialogResult.Primary && ReferenceEquals(Card?.ClearInput, pressed);
    }

    void OnResendEnd(object sender, RoutedEventArgs e) => Card?.End?.Resend();
}