using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

public sealed partial class SessionQueueView : UserControl
{
    public static readonly DependencyProperty CardProperty = DependencyProperty.Register(
        nameof(Card), typeof(object), typeof(SessionQueueView), new PropertyMetadata(null, (d, _) => ((SessionQueueView)d).Changed()));
    public SessionCardViewModel? Card
    {
        get => GetValue(CardProperty) as SessionCardViewModel;
        set => SetValue(CardProperty, value);
    }
    public DetailCopy Copier { get; } = new(ClipboardText.Put, new QueueDispatcher(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));

    public SessionQueueView()
    {
        InitializeComponent();
        // ui.md §9.1 A6: a bound TextBlock's new text raises no LiveRegionChanged, so the outcome of a discard is announced here.
        ActionLine.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            if (ActionLine.Text.Length > 0) { FrameworkElementAutomationPeer.CreatePeerForElement(ActionLine)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged); }
        });
        Loaded += (_, _) => Bindings.Update();
        Unloaded += (_, _) => { if (!IsLoaded) { Bindings.StopTracking(); } };
    }
    public static string CopyNotice(string label) => label == DetailCopy.Ready ? "" : label;
    void Changed() { if (IsLoaded) { Bindings.Update(); } }
    void OnCopy(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueueMessageRow row }) { Copier.Copy(row.Preview); }
    }
    async void OnDiscard(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueueMessageRow row } && Card?.Queue is { } queue) { await queue.DiscardAsync(row, () => AskReasonAsync(queue)); }
    }

    // #4891: discarding drops a message nobody has read yet, so the default is Cancel and a reason is required.
    async Task<string?> AskReasonAsync(SessionQueueViewModel pressed)
    {
        if (XamlRoot is null || !ReferenceEquals(Card?.Queue, pressed)) { return null; }
        var reason = new TextBox { Header = "Reason (1 to 200 characters)", MaxLength = 200, AcceptsReturn = false };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Discard this queued message?", PrimaryButtonText = "Discard", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, Content = reason,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, "Person confirmation: discard a queued message");
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary && ReferenceEquals(Card?.Queue, pressed) ? reason.Text : null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { return null; }
    }
}
