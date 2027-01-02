using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

public sealed partial class LaunchView : UserControl
{
    LaunchViewModel? viewModel;

    readonly ShownBindings bindings;

    public LaunchView()
    {
        InitializeComponent();
        bindings = new(() => Bindings.Update(), () => Bindings.StopTracking());
    }

    // The Launch page chosen in a window on screen (MainWindow.SyncSessionsOnScreen).
    internal bool Shown { set => bindings.Shown = value; }

    public LaunchViewModel ViewModel
    {
        get => viewModel!;
        set
        {
            if (viewModel is not null) { viewModel.PropertyChanged -= OnChanged; viewModel.FocusRequested -= OnFocusRequested; }
            viewModel = value;
            viewModel.PropertyChanged += OnChanged;
            viewModel.FocusRequested += OnFocusRequested;
            WatchCards();
            bindings.Update();
        }
    }

    // A launch's progress and outcome come long after the press: a screen reader hears each one.
    // The peer is made if it is not there yet: the line starts collapsed, and a screen reader may
    // never have visited it, so FromElement would find none and the first outcome would go unheard.
    void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LaunchViewModel.TrustQuestions)) { WatchCards(); return; }
        if (e.PropertyName != nameof(LaunchViewModel.StatusText) || string.IsNullOrEmpty(viewModel?.StatusText)) { return; }
        // A launch that failed stops the person and needs them to act: said assertively; progress and success politely (9.1 A6).
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(StatusLine, viewModel.StatusUrgent
            ? Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive : Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Announce(StatusLine);
    }

    // Each folder-trust card's progress and outcome is heard too, from its own status line.
    readonly HashSet<TrustCard> watchedCards = [];

    void WatchCards()
    {
        var now = viewModel?.TrustQuestions ?? [];
        foreach (var gone in watchedCards.Where(c => !now.Contains(c)).ToList()) { gone.PropertyChanged -= OnCardChanged; watchedCards.Remove(gone); }
        foreach (var card in now.Where(watchedCards.Add)) { card.PropertyChanged += OnCardChanged; }
    }

    void OnCardChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TrustCard.StatusText) || sender is not TrustCard { ShowStatus: true } card) { return; }
        DispatcherQueue.TryEnqueueGuarded(() =>
        {
            if (TrustList.ContainerFromItem(card) is DependencyObject container && Find(container, "TrustStatus") is { } line) { Announce(line); }
        });
    }

    static FrameworkElement? Find(DependencyObject root, string automationId)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement f && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(f) == automationId) { return f; }
            if (Find(child, automationId) is { } found) { return found; }
        }
        return null;
    }

    void Announce(FrameworkElement line) =>
        DispatcherQueue.TryEnqueueGuarded(() => Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged));

    public static Brush ProblemBrush() => Ui.ToneBrush(Tone.Bad);
    public static Style LaunchStyle(bool canLaunch) => Ui.ActionStyle(busy: !canLaunch);
    public static string LaunchStatus(bool canLaunch) => canLaunch ? "" : "Launching\u2026";
    public static Brush NoteBrush(bool warns) => warns ? Ui.Brush("AbNeedsText") : Ui.Brush("AbText2");
    public static bool Has(string? text) => !string.IsNullOrEmpty(text);

    // The pickers' choices go to the view model by hand: a two-way x:Bind on SelectedItem cannot
    // cast object to Choice, and a picker whose items were just replaced says null, which the
    // view model ignores.
    void OnApproveFolder(object sender, RoutedEventArgs e) => viewModel?.ApproveFolder();

    // A refusal naming a choice the machine no longer offers: that picker, read again, takes focus.
    // After layout: the expander holding it may only now be opening.
    void OnFocusRequested(string field) => DispatcherQueue.TryEnqueueGuarded(() =>
    {
        if (FindTagged(this, field) is { IsEnabled: true } box) { box.StartBringIntoView(); box.Focus(FocusState.Programmatic); }
    });

    static ComboBox? FindTagged(DependencyObject root, string tag)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ComboBox { Tag: string t } box && t == tag) { return box; }
            if (FindTagged(child, tag) is { } found) { return found; }
        }
        return null;
    }

    void OnPicked(object sender, SelectionChangedEventArgs e)
    {
        if (viewModel is null || sender is not ComboBox { SelectedItem: Choice choice, Tag: string field }) { return; }
        switch (field)
        {
            case "machine": viewModel.SelectedMachine = choice; break;
            case "resume": viewModel.Resume = choice; break;
            case "agent": viewModel.Agent = choice; break;
            case "workspace": viewModel.Workspace = choice; break;
            case "model": viewModel.Model = choice; break;
            case "effort": viewModel.Effort = choice; break;
            case "context": viewModel.Context = choice; break;
            case "permissions": viewModel.Permissions = choice; break;
        }
    }

    // A press the form refuses is answered aloud every time, even with the same reason as the last:
    // otherwise a screen reader hears nothing happen.
    async void OnLaunch(object sender, RoutedEventArgs e)
    {
        if (viewModel is not { } pressed) { return; }
        await pressed.LaunchAsync(ConfirmBypassAsync);
        if (ReferenceEquals(viewModel, pressed) && !string.IsNullOrEmpty(pressed.Problem)) { Announce(ProblemLine); }
    }

    // #1008: Claude's own Bypass Permissions warning, whole; Yes, I accept is the person's answer to it on that machine.
    async Task<bool> ConfirmBypassAsync(string intro)
    {
        if (XamlRoot is null) { return false; }
        var words = new StackPanel { Spacing = 8 };
        words.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = LaunchViewModel.BypassWarning, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Claude's Bypass Permissions warning", PrimaryButtonText = "Yes, I accept", CloseButtonText = "No, exit",
            DefaultButton = ContentDialogButton.Close, Content = new ScrollViewer { Content = words },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, "Person confirmation: Claude's Bypass Permissions warning");
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    void OnResend(object sender, RoutedEventArgs e) => viewModel?.Resend();
    void OnOpen(object sender, RoutedEventArgs e) => viewModel?.OpenSession();
    void OnReload(object sender, RoutedEventArgs e) => _ = viewModel?.RefreshAsync(everywhere: true);
    // After the disclosure has opened and drawn its controls: Resume can take focus only once it is shown.
    void OnResumeLink(object sender, RoutedEventArgs e)
    {
        viewModel?.ResumeASession();
        DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            ResumeBox.Focus(FocusState.Keyboard);
            ResumeBox.StartBringIntoView();
        });
    }

    static TrustCard? CardOf(object sender) => (sender as FrameworkElement)?.DataContext as TrustCard;
    void OnTrust(object sender, RoutedEventArgs e) => CardOf(sender)?.Trust();
    void OnQuit(object sender, RoutedEventArgs e) => CardOf(sender)?.Quit();
    void OnTrustResend(object sender, RoutedEventArgs e) => CardOf(sender)?.Resend();
    async void OnTrustAllow(object sender, RoutedEventArgs e) { if (CardOf(sender) is { } c) { await c.AllowHereAsync(); } }
}
