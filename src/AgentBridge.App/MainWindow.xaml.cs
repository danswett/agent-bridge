using System.Numerics;
using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.App.Core.FleetView;
using AgentBridge.Protocol;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace AgentBridge.App;

public sealed partial class MainWindow : Window
{
    bool active;
    // Where the window is kept between runs (<profile>-window.json); null in the self-test, whose
    // window is sized for its pictures.
    readonly string? placementFile;
    // The last place the window had while neither maximised nor minimised: a maximised window is
    // kept as maximised over where it goes back to.
    PixelRect? normal;
    DispatcherQueueTimer? saveSoon;
    // Maximised when first shown, not when placed: maximising shows a window, and one started in the
    // background at sign-in must stay hidden.
    bool maximizeWhenShown;
    // Whether the window was maximised before it was last minimised: what it comes back as.
    bool wasMaximized;
    // Kept: the colour change is raised only while the UISettings that took the handler lives.
    readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    // The UI thread's, taken while on it: the change arrives on another.
    readonly DispatcherQueue ui = DispatcherQueue.GetForCurrentThread();
    bool closed;
    bool feedbackDialogOpen;
    bool feedbackWhenLoaded;
    RecoveryOffer recoveryOffer = new(null);
    Func<PreviousRun, FeedbackDialog>? createRecoveryDialog;

    internal MainWindow(MainViewModel viewModel, LaunchViewModel launch, bool selfTest, string? placementFile = null)
    {
        ViewModel = viewModel;
        Launch = launch;
        this.placementFile = selfTest ? null : placementFile;
        InitializeComponent();
        Title = Product.Name;
        AppTitleBar.Title = Product.Name;
        Motion.Banner(Banner);
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        CurrentHandle = Handle;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, AppAssets.Icon));

        // The title bar is the window's own (ui.md §7), over Mica; the caption buttons stay the
        // system's, as tall as the bar and in the app's theme (PaintCaptionButtons).
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        PaintCaptionButtons();
        Root.ActualThemeChanged += (_, _) => PaintCaptionButtons();
        // Raised on a thread-pool thread: painted on the UI thread, as everything else is.
        uiSettings.ColorValuesChanged += OnColorValuesChanged;
        Closed += (_, _) =>
        {
            closed = true;
            watch?.Dispose();
            uiSettings.ColorValuesChanged -= OnColorValuesChanged;
        };

        if (selfTest) { AppWindow.Resize(new SizeInt32(1100, 1400)); }
        else { Place(); }
        KeepSmallest();
        Root.Loaded += (_, _) =>
        {
            if (Root.XamlRoot is { } x) { x.Changed += (_, _) => KeepSmallest(); }
            if (feedbackWhenLoaded) { feedbackWhenLoaded = false; _ = ShowFeedbackAsync(); }
            TryShowRecovery();
        };
        Root.SizeChanged += (_, e) => FitSearch(e.NewSize.Width);
        AppWindow.Changed += OnWindowChanged;
        // Shown for the first time by Activate, which AppWindow.Changed doesn't always report.
        VisibilityChanged += (_, _) => SyncSessionsOnScreen();
        // Cloaked on another desktop, or wholly under other windows, it is not on screen either (#7700).
        if (!selfTest) { watch = new OnScreenWatch(Handle); watch.Changed += SyncSessionsOnScreen; }

        AppWindow.Closing += (_, e) => CloseRequested?.Invoke(e);
        Activated += (_, e) =>
        {
            active = e.WindowActivationState != WindowActivationState.Deactivated;
            SyncSessionsOnScreen();
            if (active) { Reactivated(); }
            TryShowRecovery();
            if (active && maximizeWhenShown && AppWindow.Presenter is OverlappedPresenter p)
            {
                maximizeWhenShown = false;
                p.Maximize();
            }
        };
        UsagePane.ViewModel = viewModel.Usage;
        LaunchPane.ViewModel = launch;
        GrantsPane.ViewModel = new GrantListViewModel();
        GrantsPane.BackRequested += () => { GrantsPane.Visibility = Visibility.Collapsed; MachinesPage.Visibility = Visibility.Visible; SyncSessionsOnScreen(); FleetGrantsButton.Focus(FocusState.Programmatic); };
        if (viewModel.Settings is { } s)
        {
            SettingsPane.ViewModel = s;
            SettingsPane.FeedbackRequested += () => _ = ShowFeedbackAsync();
            s.PropertyChanged += (_, _) => DrawSettingsDot(s);
            DrawSettingsDot(s);
            // The first launch with no agent set up opens on Get started (#384).
            s.GuideWanted += () => DispatcherQueue.TryEnqueueGuarded(() => ShowPage("settings"));
        }
        SessionsView.ViewModel = viewModel;
        SessionsView.Launch = launch;
        SessionsView.NewRequested += () => ShowPage("launch");
        // Into Settings' own Add folder: its picker and confirmation (Cancel default), nothing approved by the press.
        launch.ApproveFolderRequested += () => { ShowPage("settings"); SettingsPane.AddFolder(); };
        Nav.SelectedItem = SessionsItem;
        viewModel.OpenRequested += Reveal;
        FollowAppUpdate();
        viewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.AppUpdate)) { FollowAppUpdate(); } };
    }

    // The grey dot on the Settings item follows the card for an agent installed later (#231): shown
    // and named while one waits, and gone when Not now, Set up or a host that can't be set up
    // takes the card away.
    void DrawSettingsDot(SettingsViewModel settings)
    {
        SettingsDot.Visibility = Ui.Show(settings.HasAgentOffers);
        AutomationProperties.SetName(SettingsItem, settings.AgentsNavName);
    }

    // The update bar is a polite live region (ui.md §9.1 A6): its words changing (ready,
    // restarting, failed) are said once, after the binding has put them in.
    AppUpdateViewModel? announcing;
    void FollowAppUpdate()
    {
        if (announcing is not null)
        {
            announcing.Announced -= AnnounceUpdate;
            announcing.PropertyChanged -= FollowUpdating;
        }
        announcing = ViewModel.AppUpdate;
        announcing.Announced += AnnounceUpdate;
        announcing.PropertyChanged += FollowUpdating;
        FollowUpdating(null, null);
    }

    void AnnounceUpdate() => AnnounceLive(UpdateReady);

    void AnnounceLive(UIElement region) =>
        DispatcherQueue.TryEnqueueGuarded(() => Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(region)?.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged));

    // The Updating screen (#1167) takes the window's content: the rail and the pages under it are
    // collapsed, out of reach of Tab and a screen reader as well as the pointer, and search is
    // disabled. Its heading takes focus, so its line is read; failing that (the window not in front),
    // its polite live region says it. Should the install not go ahead (InstallAsync clears
    // installing on every way out), all of it comes back and focus goes where it was (the bar's
    // button, now Try again, ui.md §9.1 A4). The Updated bar is said once as it opens.
    bool showingUpdating;
    bool showingUpdated;
    Control? focusBeforeUpdating;
    void FollowUpdating(object? sender, System.ComponentModel.PropertyChangedEventArgs? e)
    {
        var update = ViewModel.AppUpdate;
        if (update.IsUpdating != showingUpdating)
        {
            showingUpdating = update.IsUpdating;
            if (showingUpdating)
            {
                focusBeforeUpdating = Root.XamlRoot is { } x ? FocusManager.GetFocusedElement(x) as Control : null;
                Nav.Visibility = Visibility.Collapsed;
                SearchBox.IsEnabled = false;
                // Shown here too, not only by its binding, which may follow this handler: focus
                // needs the heading on screen.
                UpdatingPane.Visibility = Visibility.Visible;
                UpdatingPane.UpdateLayout();
                UpdatingHeading.IsTabStop = true;
                if (!UpdatingHeading.Focus(FocusState.Programmatic)) { UpdatingHeading.IsTabStop = false; AnnounceLive(UpdatingHeading); }
            }
            else
            {
                Nav.Visibility = Visibility.Visible;
                UpdatingPane.Visibility = Visibility.Collapsed;
                SearchBox.IsEnabled = true;
                UpdatingHeading.IsTabStop = false;
                var back = focusBeforeUpdating;
                focusBeforeUpdating = null;
                if (back is { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible }) { Root.UpdateLayout(); back.Focus(FocusState.Programmatic); }
            }
        }
        if (update.HasUpdated != showingUpdated)
        {
            showingUpdated = update.HasUpdated;
            if (showingUpdated) { AnnounceLive(UpdatedBar); }
        }
    }

    void OnUpdatingHeadingLostFocus(object sender, RoutedEventArgs e) => UpdatingHeading.IsTabStop = false;
    void OnSessionNoticeClosed(InfoBar sender, InfoBarClosedEventArgs args) => ViewModel.DismissNotice();

    void OnCloseUpdated(InfoBar sender, object args) => ViewModel.AppUpdate.CloseUpdated();

    public MainViewModel ViewModel { get; }
    public LaunchViewModel Launch { get; }
    public nint Handle { get; }
    // The window file pickers belong to: an unpackaged app must say which.
    internal static nint CurrentHandle { get; private set; }
    public event Action<AppWindowClosingEventArgs>? CloseRequested;

    // In front and visible: a toast would only repeat what the window shows.
    public bool IsInFront => active && AppWindow.IsVisible;
    public bool IsShown => AppWindow.IsVisible;

    internal SessionsPage Sessions => SessionsView;
    internal SettingsView SettingsPage => SettingsPane;
    internal GrantListView GrantsPage => GrantsPane;
    internal FrameworkElement RootElement => Root;
    internal NavigationView Rail => Nav;
    internal TitleBar Bar => AppTitleBar;
    internal AutoSuggestBox Search => SearchBox;
    internal string CurrentPage => (Nav.SelectedItem as NavigationViewItem)?.Tag as string ?? "";

    public void ShowInFront()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) { p.Restore(); }
        Activate();
        TrayIcon.SetForegroundWindow(Handle);
    }

    public void HideToTray()
    {
        SavePlacement();
        AppWindow.Hide();
    }

    internal void ShowPage(string tag) =>
        Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == tag);

    // The tray's Send feedback: the window may be hidden in the notification area.
    internal void FeedbackFromTray()
    {
        ShowInFront();
        _ = ShowFeedbackAsync();
    }

    internal bool FeedbackOpen => feedbackDialogOpen;
    internal Func<FeedbackDialog>? CreateFeedbackDialog { get; set; }

    internal void OfferRecovery(PreviousRun? previous, Func<PreviousRun, FeedbackDialog> create, Func<FeedbackAvailability> availability)
    {
        recoveryOffer = new(previous, availability);
        createRecoveryDialog = create;
        TryShowRecovery();
        RecoveryWaits?.Invoke();
    }

    // #2756: the other architecture's build, said once on an interactive start when the window is in front; the recovery
    // offer waits behind it. Continue anyway is the default, and nothing is stopped or blocked either way.
    readonly StartupNotice<ArchitectureCheck.Mismatch> architectureNotices = new();
    Action? architectureAnswered;

    internal void OfferArchitectureNotice(ArchitectureCheck.Mismatch notice, Action answered)
    {
        architectureAnswered = answered;
        architectureNotices.Offer(notice);
        TryShowRecovery();
    }

    async Task ShowArchitectureNoticeAsync(ArchitectureCheck.Mismatch notice, XamlRoot root)
    {
        var answered = false;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "This build is for a different kind of PC",
            Content = new TextBlock { Text = notice.Message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = notice.Button,
            CloseButtonText = "Continue anyway",
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) { _ = Windows.System.Launcher.LaunchUriAsync(notice.Installer); }
            answered = true;
            architectureAnswered?.Invoke();
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { AppLog.Write($"architecture notice: cannot open dialog: {e.GetType().Name}"); }
        finally { architectureNotices.Closed(notice, answered)?.Invoke(); RecoveryWaits?.Invoke(); }
    }

    internal void TryShowRecovery()
    {
        if (Root.XamlRoot is { } at && architectureNotices.Take(IsInFront && !closed && !feedbackDialogOpen
            && VisualTreeHelper.GetOpenPopupsForXamlRoot(at).Count == 0) is { } notice)
        {
            _ = ShowArchitectureNoticeAsync(notice, at);
            return;
        }
        if (architectureNotices.Showing) { return; }
        if (createRecoveryDialog is { } create
            && Root.XamlRoot is { } root
            && recoveryOffer.Take(IsInFront, !closed && !feedbackDialogOpen
                && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count == 0) is { } run)
        {
            _ = ShowRecoveryAsync(run, create);
        }
    }

    async Task ShowRecoveryAsync(PreviousRun run, Func<PreviousRun, FeedbackDialog> create)
    {
        if (!await ShowFeedbackAsync(() => create(run))) { recoveryOffer.Retry(run); RecoveryWaits?.Invoke(); }
    }

    // A start-up notice or the recovery offer waits for the screen to be free (#7700): while one does, the
    // app's tick tries again each second, and RecoveryWaits says when one starts waiting.
    internal bool RecoveryWaiting => architectureNotices.Pending || recoveryOffer.Pending;
    internal event Action? RecoveryWaits;

    internal async Task<bool> ShowFeedbackAsync(Func<FeedbackDialog>? create = null)
    {
        if (feedbackDialogOpen) { return false; }
        if (architectureNotices.Defer(() => _ = ShowFeedbackAsync(create))) { return false; }
        if (Root.XamlRoot is not { } root) { feedbackWhenLoaded |= create is null; return false; }
        feedbackDialogOpen = true;
        var opened = false;
        try
        {
            var dialog = (create ?? CreateFeedbackDialog)?.Invoke() ?? new FeedbackDialog();
            dialog.XamlRoot = root;
            dialog.Opened += (_, _) => opened = true;
            feedbackDialog = dialog;
            dialog.OnScreen(open);
            await dialog.ShowAsync();
        }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        {
            AppLog.Write($"feedback: cannot open dialog: {e.Message}");
        }
        finally { feedbackDialogOpen = false; feedbackDialog = null; }
        return opened;
    }

    FeedbackDialog? feedbackDialog;

    void OnGrants(object sender, RoutedEventArgs e)
    {
        MachinesPage.Visibility = Visibility.Collapsed;
        SyncSessionsOnScreen();
        GrantsPane.Visibility = Visibility.Visible;
        GrantsPane.Opened();
    }

    // Where something may be typed that no session card keeps (#7004): Launch, Settings, Grants, any dialog,
    // flyout or menu open, or a text box with words in it that has the focus.
    internal bool EditorOpen => page is "launch" or "settings" || GrantsPane.Visibility == Visibility.Visible || feedbackDialogOpen || SettingsPane.HasDraft
        || Content?.XamlRoot is { } root && (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0
            || Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is TextBox { Text.Length: > 0 } or AutoSuggestBox { Text.Length: > 0 } or PasswordBox { Password.Length: > 0 } or RichEditBox);
    string? page;

    void OnNavigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        GrantsPane.Visibility = Visibility.Collapsed;
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        page = tag;
        Program.Marker?.NotePage(tag);
        SessionsView.Visibility = Ui.Show(tag == "sessions");
        MachinesPage.Visibility = Ui.Show(tag == "machines");
        UsagePane.Visibility = Ui.Show(tag == "usage");
        LaunchPane.Visibility = Ui.Show(tag == "launch");
        SettingsPane.Visibility = Ui.Show(tag == "settings");
        // Each page's bindings current again before it opens (#7700).
        SyncSessionsOnScreen();
        if (tag == "launch") { Launch.Opened(); } else { Launch.Closed(); }
        if (tag == "settings") { SettingsPane.Opened(); }
    }

    // The Fleet page's width: under 760 px a new card's Running starts closed (ui.md §6.6.1 rule 10); CardGrid sets the columns.
    void OnFleetSized(object sender, SizeChangedEventArgs e) => ViewModel.FleetNarrow = FleetLayout.Narrow(e.NewSize.Width);

    void OnShowAllRunning(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.Tag as FleetCardViewModel)?.ShowAll();

    // A Needs you row on a Fleet card: its session, opened as the lane opens it (OpenRequested shows the Sessions page).
    void OnOpenFleetSession(object sender, RoutedEventArgs e)
    {
        DependencyObject? at = sender as DependencyObject;
        while (at is not null and not MachineCardGroup) { at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at); }
        if ((sender as FrameworkElement)?.Tag is FleetSessionRow row && (at as FrameworkElement)?.DataContext is FleetCardViewModel card)
        {
            ViewModel.OpenFleetSession(card, row);
        }
    }

    // A machine's card on the Fleet page: its sessions, on the Sessions page.
    void OnShowMachineSessions(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MachineRowViewModel row || ViewModel.Machines.FirstOrDefault(c => c.Key == row.Key) is not { } choice) { return; }
        ViewModel.SelectedMachine = choice;
        ShowPage("sessions");
    }

    void OnLaunchHere(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row || Launch.Machines.FirstOrDefault(c => c.Value == row.Key) is not { } choice) { return; }
        Launch.SelectedMachine = choice;
        ShowPage("launch");
    }

    static MachineRowViewModel? RowOf(object sender) => (sender as FrameworkElement)?.Tag as MachineRowViewModel;
    // This machine's updates are Settings': its check, progress, outcome and Update and restart.
    void OnCheckHere(object sender, RoutedEventArgs e)
    {
        ShowPage("settings");
        // Not while Settings is busy with another operation, as its own Check is disabled then: two
        // at once would each clear Busy as it ended, with the other still running.
        if (ViewModel.Settings is { Busy: false } s) { _ = s.CheckForUpdatesAsync(); }
    }
    void OnCheckMachine(object sender, RoutedEventArgs e) => RowOf(sender)?.Update?.Check();
    async void OnInstallMachine(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.Update is { } update) { await ViewModel.InstallMachineUpdateNowAsync(update, ConfirmMachineUpdateAsync); }
    }
    async void OnUpdateAll(object sender, RoutedEventArgs e) => await ViewModel.UpdateAllAsync(ConfirmMachineUpdateAsync);

    // One confirmation at a time (#7774): WinUI shows one ContentDialog per XamlRoot, so a second press's (or a run's) waits for
    // the first to close, and one withdrawn meanwhile is not shown.
    readonly SemaphoreSlim confirming = new(1, 1);
    async Task<bool> ConfirmMachineUpdateAsync(MachineUpdateNowPrompt prompt)
    {
        await confirming.WaitAsync();
        try { return !prompt.Cancelled && await ShowMachineUpdateConfirmAsync(prompt); }
        finally { confirming.Release(); }
    }
    async Task<bool> ShowMachineUpdateConfirmAsync(MachineUpdateNowPrompt prompt)
    {
        var sheet = prompt.Sheet ?? throw new InvalidOperationException("The update confirmation is no longer available.");
        var lines = sheet.Sessions.Select(s => $"{s.Name}: {s.State}")
            .Concat(new[] { sheet.More, sheet.Unknown, sheet.Pause, sheet.Warn, sheet.Policy }.OfType<string>());
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = sheet.Title,
            Content = new TextBlock { Text = string.Join("\n", lines), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = UpdateNowWords.ConfirmButton,
            CloseButtonText = UpdateNowWords.CancelButton,
            DefaultButton = ContentDialogButton.Close,
        };
        System.ComponentModel.PropertyChangedEventHandler withdrawn = (_, _) =>
        {
            if (prompt.Cancelled) { DispatcherQueue.TryEnqueueGuarded(dialog.Hide); }
        };
        prompt.PropertyChanged += withdrawn;
        try { return !prompt.Cancelled && await dialog.ShowAsync() == ContentDialogResult.Primary; }
        finally { prompt.PropertyChanged -= withdrawn; }
    }
    void OnDiagnoseMachine(object sender, RoutedEventArgs e) => RowOf(sender)?.Diagnosis?.Diagnose();
    void OnCopyMachineDiagnosis(object sender, RoutedEventArgs e) => RowOf(sender)?.Diagnosis?.Copy(text => MarkdownView.PutText(text));
    void OnCloseMachineDiagnosis(object sender, RoutedEventArgs e)
    {
        FocusDiagnose(sender);
        RowOf(sender)?.Diagnosis?.Close();
    }
    // Escape closes a report being read, as Close does: from the report, and from its Copy and
    // Close, which sit with the row's other buttons rather than in the report's panel.
    void OnMachineDiagnosisKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || RowOf(sender)?.Diagnosis is not { HasText: true } diagnosis) { return; }
        e.Handled = true;
        FocusDiagnose(sender);
        diagnosis.Close();
    }
    // Focus goes back to the card's Diagnose, as the Close button or report that had it goes away:
    // looked for only within the card that holds them.
    static void FocusDiagnose(object sender)
    {
        DependencyObject? at = sender as DependencyObject;
        while (at is not null && !(at is FrameworkElement f && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(f) == "MachineRow")) { at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at); }
        if (RowOf(sender) is not null && at is not null && FindDiagnose(at) is { } diagnose) { diagnose.Focus(FocusState.Programmatic); }
    }
    static Button? FindDiagnose(DependencyObject at)
    {
        if (at is Button b && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(b) == "DiagnoseMachine") { return b; }
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(at); i++)
        {
            if (FindDiagnose(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(at, i)) is { } found) { return found; }
        }
        return null;
    }
    void OnForgetMachine(object sender, RoutedEventArgs e) => RowOf(sender)?.Offline?.Press();

    // The banner's Restart to update (#516): warned, just before the host stops, when a session here is busy.
    async void OnRestartToUpdate(object sender, RoutedEventArgs e)
    {
        var update = ViewModel.AppUpdate;
        if (!update.CanRestart) { return; }
        // async void: an escape would end the app, the very thing this must never do unasked.
        try
        {
            if (update.OffersRebootstrap) { await update.RebootstrapAsync(); }
            else { await update.RestartAsync(RestartDialog.For(Content.XamlRoot)); }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { AppLog.Write($"update: Restart to update: {ex.Message}"); }
    }

    // A window brought back from behind another (not minimised, so still on screen) shows its
    // question and Needs you under a pointer aimed at what covered it: they wait (AnswerGuard).
    internal void Reactivated() { if (SessionsView.Visibility == Visibility.Visible) { SessionsView.Reactivated(); } }

    // The Sessions page's tool history, and the Fleet page's roster, are asked for only while on screen: the page
    // shown, in a window that is neither hidden in the tray, minimised, cloaked nor wholly covered (#7700).
    void SyncSessionsOnScreen()
    {
        var minimised = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        open = AppWindow.IsVisible && !minimised;
        watch?.Refresh();
        var shown = WindowCover.OnScreen(AppWindow.IsVisible, minimised, watch?.Watched == true, watch?.Cloaked == true, watch?.Covered == true);
        var was = seen;
        seen = shown;
        if (was != shown) { OnScreenChanged?.Invoke(shown); }
        ViewModel.FleetShown = MachinesPage.Visibility == Visibility.Visible && shown;
        feedbackDialog?.OnScreen(shown);
        // The other pages listen to their models only while on screen (#7700).
        UsagePane.Shown = UsagePane.Visibility == Visibility.Visible && shown;
        LaunchPane.Shown = LaunchPane.Visibility == Visibility.Visible && shown;
        SettingsPane.Shown = SettingsPane.Visibility == Visibility.Visible && shown;
        if (SessionsView.Layout is { } layout)
        {
            layout.OnScreen = SessionsView.Visibility == Visibility.Visible && shown;
        }
    }

    // On screen, neither hidden in the tray nor minimised; read off the UI thread, by the updater
    // as it begins an install (#1167): the Updating screen, and the window again afterwards, are
    // only for a window someone could be looking at.
    volatile bool open;
    bool seen;
    OnScreenWatch? watch;
    public bool IsOpen => open;
    // Seen, or hidden, minimised, cloaked or covered (#7700): the app ticks only while it is seen.
    public event Action<bool>? OnScreenChanged;
    // A toast, the tray or the search box asked for a session: it is MainViewModel.Selected
    // already, so the Sessions page shows it, its row scrolled into view.
    void Reveal(SessionCardViewModel card) => Nav.SelectedItem = SessionsItem;

    // --- Search (ui.md §7, §9): every machine's sessions, opened as a toast opens one. ---

    void OnFocusSearch(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        FocusSearch();
    }

    // Programmatic, not Keyboard (#256): WinUI opens a control's tooltip when it takes keyboard
    // focus, so Ctrl+K opened "Search sessions (Ctrl+K)" under the box, naming the keys just
    // pressed. The box still shows it has focus and takes typing; Tab into it still shows the hint.
    internal bool FocusSearch() => SearchBox.Focus(FocusState.Programmatic);

    void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) { SearchFor(sender.Text); }
    }

    // Up to 400 px, centred; narrower with the window, so the mark, the name and the caption buttons
    // keep their room down to the smallest window.
    // At every resize step; from 800 wide up the width is a constant, so it is not set again.
    void FitSearch(double width)
    {
        var fit = Math.Clamp(width - 400, 120, 400);
        if (SearchBox.Width != fit) { SearchBox.Width = fit; }
    }

    internal void SearchFor(string text) => SearchBox.ItemsSource = ViewModel.Search(text);

    // Enter, a click or a tap opens the suggestion picked, or the first one found. Not on
    // SuggestionChosen: that comes as the arrow keys move through the suggestions, and opening
    // then would leave the keyboard no way past the first.
    void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var hit = args.ChosenSuggestion as SearchHit ?? ViewModel.Search(args.QueryText).FirstOrDefault();
        if (hit is not null) { OpenHit(hit); }
    }

    internal void OpenHit(SearchHit hit)
    {
        SearchBox.Text = "";
        SearchBox.ItemsSource = null;
        ViewModel.Open(hit);
    }

    // --- The caption buttons (#240) ---

    // In the window's theme, set here on the UI thread, and the system's own in high contrast. Not
    // through AppWindow.TitleBar.PreferredTheme: for that, Windows App SDK repaints the caption
    // buttons from UISettings.ColorValuesChanged on a thread-pool thread (AppWindowTitleBar::
    // OnUISettingsColorValuesChanged, CTitleBar::UpdateColors, PaintTitle), racing the UI thread's
    // own repaint of them and the window's teardown. A high-contrast switch then ended the app
    // in dcomp.dll: an access violation on x64, a CFG fail fast on Arm64, with no managed
    // exception. With the theme left Legacy, that handler paints nothing.
    void OnColorValuesChanged(Windows.UI.ViewManagement.UISettings sender, object args) =>
        ui.TryEnqueueGuarded(PaintCaptionButtons);

    internal void PaintCaptionButtons()
    {
        if (closed) { return; }
        var bar = AppWindow.TitleBar;
        var colours = CaptionColours(Root.ActualTheme);
        bar.ButtonForegroundColor = colours?.Text;
        bar.ButtonHoverForegroundColor = colours?.Text;
        bar.ButtonPressedForegroundColor = colours?.Text;
        bar.ButtonInactiveForegroundColor = colours?.Inactive;
        bar.ButtonHoverBackgroundColor = colours?.Hover;
        bar.ButtonPressedBackgroundColor = colours?.Pressed;
    }

    // The design's text and fills for a theme (Design/DesignResources.xaml); none in high
    // contrast, where the system's colours are the right ones.
    internal static (Windows.UI.Color Text, Windows.UI.Color Inactive, Windows.UI.Color Hover, Windows.UI.Color Pressed)? CaptionColours(ElementTheme theme)
    {
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) { return null; }
        var design = Application.Current.Resources.MergedDictionaries.FirstOrDefault(d => d.Source?.ToString().EndsWith(Design.DesignKeys.Source["ms-appx:///".Length..], StringComparison.OrdinalIgnoreCase) == true);
        if (design?.ThemeDictionaries.TryGetValue(theme == ElementTheme.Dark ? "Dark" : "Light", out var d) != true || d is not ResourceDictionary themed) { return null; }
        Windows.UI.Color? Of(string key) => themed.TryGetValue(key, out var b) && b is Microsoft.UI.Xaml.Media.SolidColorBrush s ? s.Color : null;
        // A caption glyph's alpha is ignored (only the backgrounds take it), so the translucent
        // tertiary text is laid over the shell the title bar sits on, as it would be drawn.
        return Of("AbText") is { } text && Of("AbText3") is { } inactive && Of("AbShell") is { } shell && Of("AbSubtle") is { } hover && Of("AbSelected") is { } pressed
            ? (Over(text, shell), Over(inactive, shell), hover, pressed) : null;
    }

    static Windows.UI.Color Over(Windows.UI.Color top, Windows.UI.Color under)
    {
        byte Mix(byte t, byte u) => (byte)Math.Round((t * top.A + u * (255 - top.A)) / 255.0);
        return new Windows.UI.Color { A = 255, R = Mix(top.R, under.R), G = Mix(top.G, under.G), B = Mix(top.B, under.B) };
    }

    // --- Size and place (#180): down to 360×600, and back where it was left. ---

    double Scale => GetDpiForWindow(Handle) is var dpi and > 0 ? dpi / 96.0 : 1;

    // The smallest window ui.md allows, at the scale of the display the window is on now. Asked at
    // every step of a live resize (#765), it sets the presenter's minimums only when they change.
    void KeepSmallest()
    {
        if (AppWindow.Presenter is not OverlappedPresenter p) { return; }
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        var (w, h) = area is null ? WindowPlacement.Smallest(Scale) : WindowPlacement.Smallest(new Display(new PixelRect(area.WorkArea.X, area.WorkArea.Y, area.WorkArea.Width, area.WorkArea.Height), Scale));
        if (p.PreferredMinimumWidth != w) { p.PreferredMinimumWidth = w; }
        if (p.PreferredMinimumHeight != h) { p.PreferredMinimumHeight = h; }
    }

    // A layout cycle in this run. The window stays where the person put it (#7529): moving it to the first start's size
    // here restored a maximised window and resized it from a queued callback, which re-laid out a long conversation inside
    // that callback, where a second cycle fail-fasts past every guard (HOME, Dec 12-18: each reset followed one survived
    // cycle and this move). A saved place that cycles at every start is LayoutReset's, at the next start.
    internal void LayoutCycled()
    {
        LayoutCycleCapture.Cycled();
        RelayoutAfterCycle();
    }

    // Also as a take-over shows (#8404): the old window saved its place as it let go.
    internal void Place() => Place(WindowPlacement.Load(placementFile));

    // MITIGATION (#7529): a cycle abandons the layout pass it was raised in, and may leave nothing to ask for another, so a
    // window resized in that pass could keep drawing only the part laid out before it (the rest black). Once the failed
    // pass has gone, the whole window is measured and arranged again. CycleRelayout bounds it: a few a run, and none for a
    // cooldown after one that cycled again, so a cycle that recurs cannot keep feeding the UI exception guard a fresh pass.
    readonly CycleRelayout cycleRelayout = new();

    void RelayoutAfterCycle()
    {
        switch (cycleRelayout.Cycled())
        {
            case CycleRelayoutStep.Stopped:
                AppLog.Write($"layout cycle: a relayout cycled again; relayouts hold for {CycleRelayout.Cooldown.TotalSeconds:0} s");
                return;
            case CycleRelayoutStep.Skip:
                return;
        }
        DispatcherQueue.TryEnqueueGuarded(DispatcherQueuePriority.Low, () =>
        {
            cycleRelayout.Relaid();
            if (Content is not UIElement root) { return; }
            root.InvalidateMeasure();
            root.InvalidateArrange();
            AppLog.Write($"layout cycle: the window is laid out again ({cycleRelayout.Count} of {CycleRelayout.Limit})");
        });
    }

    void Place(WindowPlacement? saved)
    {
        var areas = DisplayArea.FindAll();
        var displays = new List<Display>();
        for (var i = 0; i < areas.Count; i++) { displays.Add(Of(areas[i])); }
        var primary = Of(DisplayArea.Primary);
        var at = WindowPlacement.Place(saved, displays, primary);
        AppWindow.MoveAndResize(new RectInt32(at.X, at.Y, at.Width, at.Height));
        normal = at.Rect;
        maximizeWhenShown = at.Maximized;
    }

    static Display Of(DisplayArea area)
    {
        var w = area.WorkArea;
        var scale = 1.0;
        var monitor = Win32Interop.GetMonitorFromDisplayId(area.DisplayId);
        if (GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0) { scale = dpi / 96.0; }
        return new Display(new PixelRect(w.X, w.Y, w.Width, w.Height), scale);
    }

    void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Shown, hidden, minimised or restored: the history is asked for only while it can be seen.
        SyncSessionsOnScreen();
        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange) { return; }
        if (args.DidPositionChange || args.DidSizeChange) { KeepSmallest(); }
        if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Minimized } shown) { wasMaximized = shown.State == OverlappedPresenterState.Maximized; }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            normal = new PixelRect(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        }
        if (placementFile is null) { return; }
        // Kept once the window settles, not at every step of a drag.
        saveSoon ??= DispatcherQueue.CreateTimer();
        saveSoon.Interval = TimeSpan.FromSeconds(1);
        saveSoon.IsRepeating = false;
        saveSoon.Tick -= OnSaveSoon;
        saveSoon.Tick += OnSaveSoon;
        saveSoon.Start();
    }

    void OnSaveSoon(DispatcherQueueTimer sender, object args) => UiCallbacks.Guard.Run(SavePlacement);

    // Also on hiding to the tray and on quitting.
    internal void SavePlacement()
    {
        if (placementFile is null || normal is not { } r || AppWindow.Presenter is not OverlappedPresenter p) { return; }
        // Minimised, it keeps the place and state it had before, which it comes back to.
        var maximized = p.State == OverlappedPresenterState.Minimized ? wasMaximized : p.State == OverlappedPresenterState.Maximized;
        // A window started hidden in the tray keeps the maximised state it has yet to be shown in.
        try { new WindowPlacement(r.X, r.Y, r.Width, r.Height, maximizeWhenShown || maximized).Save(placementFile); }
        // A nicety: the window opens at the first start's place instead.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"window placement not kept: {e.Message}"); }
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}
