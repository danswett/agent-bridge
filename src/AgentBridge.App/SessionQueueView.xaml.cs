using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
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
        Loaded += (_, _) => Bindings.Update();
        Unloaded += (_, _) => { if (!IsLoaded) { Bindings.StopTracking(); } };
    }
    public static string CopyNotice(string label) => label == DetailCopy.Ready ? "" : label;
    void Changed() { if (IsLoaded) { Bindings.Update(); } }
    async void OnResume(object sender, RoutedEventArgs e)
    {
        if (Card is { } card) { await card.Queue.ResumeAsync(); }
    }
    void OnCopy(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueueMessageRow row }) { Copier.Copy(row.Preview); }
    }
}
