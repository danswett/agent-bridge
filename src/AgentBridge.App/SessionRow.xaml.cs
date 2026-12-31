using System.ComponentModel;
using AgentBridge.App.Core;
using Microsoft.UI.Text;
using Windows.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace AgentBridge.App;

// One session's row in the list (ui.md §6.1). Everything it shows comes from its
// SessionCardViewModel; this adds what only a window can do: its menu, the drag by its grip, and
// focus following a keyboard move.
public sealed partial class SessionRow : UserControl
{
    public static readonly DependencyProperty CardProperty = DependencyProperty.Register(
        nameof(Card), typeof(object), typeof(SessionRow), new PropertyMetadata(null, (d, e) => ((SessionRow)d).OnCard(e.OldValue as SessionCardViewModel, e.NewValue as SessionCardViewModel)));

    // The Words state the status words are in; null until entered, or after a theme change.
    string? words;
    // Listening to the card only while on screen: the list recycles row controls as the machine
    // picker and scrolling take rows off and put them back, while the card lives on, so a control
    // that kept listening once off screen would be kept, and called, for as long as the card lives.
    // Loaded and Unloaded can come in either order when a control is moved, so Unloaded counts only
    // once the control is no longer loaded.
    bool attached;
    bool listVisible;
    internal bool ListVisible
    {
        get => listVisible;
        set { listVisible = value; SyncQueueVisibility(); }
    }
    void SyncQueueVisibility()
    {
        if (Card is { } card) { card.Queue.SetRailVisible(this, attached && listVisible); }
    }

    public SessionRow()
    {
        InitializeComponent();
        // A parked row's generated bindings start tracking again as it loads: they stop again.
        Loaded += (_, _) => { if (parked || hidden) { Bindings.StopTracking(); } else { Attach(); } };
        Unloaded += (_, _) => { if (!IsLoaded) { Detach(); } };
        ActualThemeChanged += (_, _) => { words = null; ShowWords(); };
    }

    public SessionCardViewModel? Card
    {
        get => GetValue(CardProperty) as SessionCardViewModel;
        set => SetValue(CardProperty, value);
    }

    public static FontWeight Weight(bool unread) => unread ? FontWeights.SemiBold : FontWeights.Normal;
    public static string Separator(string? place) => string.IsNullOrEmpty(place) ? "" : " · ";
    // This face's tabular figures widen hyphens too; only runs with counts need them (#903).
    public static FontNumeralAlignment StatusFigures(string? status) => HasDigit(status)
        ? FontNumeralAlignment.Tabular : FontNumeralAlignment.Proportional;

    // A loop, not Any: this runs for every row on each upsert, on the UI thread (#6831).
    static bool HasDigit(string? status)
    {
        foreach (var c in status ?? "") { if (char.IsDigit(c)) { return true; } }
        return false;
    }

    public static string WordsState(StatusTone tone) => $"Words{tone}";

    void OnCard(SessionCardViewModel? old, SessionCardViewModel? card)
    {
        if (attached && old is not null) { old.Queue.SetRailVisible(this, false); }
        if (attached && old is not null) { old.PropertyChanged -= OnCardChanged; }
        if (card is not null)
        {
            if (attached) { card.PropertyChanged += OnCardChanged; }
            AutomationProperties.SetAutomationId(this, $"Row:{card.Id}");
        }
        if (!attached) { return; }
        SyncQueueVisibility();
        Bindings.Update();
        Settle();
        NameRow();
        ShowWords();
        // A row given another session's item as the list redraws for a move (#410).
        TakeFocus();
    }

    // Shown for another session, or again: what was moving was the last state's, not news.
    void Settle()
    {
        RowGlyph.Settle();
        Motion.Settle(UnreadDot);
        Motion.Hide(UnreadGone);
        unread = Card?.Unread == true;
    }

    // The dot last shown, so only a change of it on this session fades.
    bool unread;

    // Put aside by the list for reuse (SessionsPage), still loaded and still holding its old
    // session: Loaded comes again there, and must not have it listen to that session.
    bool parked;

    // Given a session to show again, by the list.
    internal void Unpark()
    {
        parked = false;
        if (IsLoaded && !hidden) { Attach(); }
    }

    // Off screen, the Sessions page or the window (#7700): the row lets go of its session as a
    // parked one does, and draws it as it is now, settled, once it is on screen again.
    bool hidden;
    internal bool Hidden
    {
        get => hidden;
        set
        {
            if (hidden == value) { return; }
            hidden = value;
            if (value) { Detach(); }
            else if (!parked && IsLoaded) { Attach(); }
        }
    }

    internal void Park()
    {
        parked = true;
        Detach();
    }

    void Attach()
    {
        if (attached) { return; }
        attached = true;
        if (Card is { } c) { c.PropertyChanged += OnCardChanged; }
        SyncQueueVisibility();
        Bindings.Update();
        Settle();
        NameRow();
        words = null;
        ShowWords();
        TakeFocus();
    }

    void Detach()
    {
        if (!attached) { return; }
        attached = false;
        SyncQueueVisibility();
        if (Card is { } c) { c.PropertyChanged -= OnCardChanged; }
        Bindings.StopTracking();
    }

    void OnCardChanged(object? sender, PropertyChangedEventArgs e)
    {
        var all = string.IsNullOrEmpty(e.PropertyName);
        if (all || e.PropertyName == nameof(SessionCardViewModel.StatusTone)) { ShowWords(); }
        if (all || e.PropertyName == nameof(SessionCardViewModel.Unread)) { ShowUnread(); }
        if (all || e.PropertyName is nameof(SessionCardViewModel.RowLabel) or nameof(SessionCardViewModel.Unread)) { NameRow(); }
        if (e.PropertyName == nameof(SessionCardViewModel.WantsRowFocus)) { TakeFocus(); }
    }

    // The session updated while not open: the dot fades in. Opened: it fades out where it was.
    void ShowUnread()
    {
        var now = Card?.Unread == true;
        if (now == unread) { return; }
        unread = now;
        if (now) { Motion.Hide(UnreadGone); Motion.Enter(UnreadDot, "ActivityDot"); }
        else { Motion.Leave(UnreadGone, "ActivityDot"); }
    }

    // The row read aloud (§9.1 A1), on the list item that has focus, not only on this control. Set
    // only when its words change: the clock ticks every five seconds, and the age in the name moves
    // once a minute at most.
    void NameRow()
    {
        if (Card is not { } c) { return; }
        var name = c.RowLabel;
        if (AutomationProperties.GetName(this) != name) { AutomationProperties.SetName(this, name); }
        if (Container is { } item && AutomationProperties.GetName(item) != name) { AutomationProperties.SetName(item, name); }
    }

    void ShowWords()
    {
        var next = WordsState(Card?.StatusTone ?? StatusTone.Plain);
        if (words == next) { return; }
        if (words is null) { VisualStateManager.GoToState(this, "WordsUnset", false); }
        VisualStateManager.GoToState(this, next, false);
        words = next;
    }

    ListViewItem? Container
    {
        get
        {
            DependencyObject? node = this;
            while (node is not null and not ListViewItem) { node = VisualTreeHelper.GetParent(node); }
            return node as ListViewItem;
        }
    }

    // After a keyboard or menu move the row is drawn in its new place, perhaps by a new control: its
    // list item takes focus back there, so the next Alt+Up/Down moves the same row.
    // Asked for again by whichever row shows the card when it attaches or is given the card, and
    // cleared only once focus has landed: a row parked for reuse while this was queued still holds
    // the card, and clearing it there left the row drawn for it unfocused, the next Alt+Up/Down
    // going elsewhere.
    // #410: the list redraws its rows for a move in a layout pass, keeping the moved session's old
    // item off screen, and this control may sit in that item, or in one the pass gives another
    // session: focus put there ended off screen or on another row. The pass is run first, and focus
    // goes to the item the list draws the session in; SessionsPage.KeepFocusWithSession covers a
    // pass that comes later.
    void TakeFocus()
    {
        if (parked || !attached || Card is not { WantsRowFocus: true } c) { return; }
        DispatcherQueue.TryEnqueue(UiCallbacks.Guarded(() =>
        {
            if (parked || !attached || !c.WantsRowFocus || Card != c || !IsLoaded || ListOf(this) is not { } list) { return; }
            list.UpdateLayout();
            // Not drawn (scrolled away): drawn, and the row given it asks again as it is.
            if (list.ContainerFromItem(c) is not ListViewItem item) { list.ScrollIntoView(c); return; }
            if (!ReferenceEquals(item.Content, c) || !item.Focus(FocusState.Keyboard)) { return; }
            c.WantsRowFocus = false;
            item.StartBringIntoView();
        }));
    }

    static ListViewBase? ListOf(DependencyObject node)
    {
        for (var up = VisualTreeHelper.GetParent(node); up is not null; up = VisualTreeHelper.GetParent(up))
        {
            if (up is ListViewBase list) { return list; }
        }
        return null;
    }

    // Shift+F10 or the menu key on the list item: the row's own menu, as right-click opens it.
    internal void OpenMenu() => RowMenu.ShowAt(RowRoot, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft });

    void OnRowMenuOpening(object sender, object e)
    {
        var row = Card?.Row;
        MoveUpItem.IsEnabled = row?.CanMoveUp == true;
        MoveDownItem.IsEnabled = row?.CanMoveDown == true;
        PinItem.Text = Card?.Pinned == true ? "Unpin" : "Pin";
        PinItem.IsEnabled = row is not null;
        FillGroupMenu(row);
    }

    async void OnRename(object sender, RoutedEventArgs e)
    {
        if (Card is not { } card) { return; }
        var box = new TextBox { Text = card.Title, AcceptsReturn = false, MaxLength = 120 };
        var initialTitle = box.Text;
        AutomationProperties.SetName(box, "Session title");
        box.SelectAll();
        var note = new TextBlock { Text = "Up to 120 characters. Leave blank to use the original title.", TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var reset = new Button { Content = "Reset to original", Visibility = card.HasDisplayTitle ? Visibility.Visible : Visibility.Collapsed };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Rename session", PrimaryButtonText = "Save", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 8, Children = { box, note, reset } },
        };
        var pending = false;
        async Task Save(string title, string? unchangedTitle = null)
        {
            if (pending) { return; }
            pending = true;
            box.IsEnabled = reset.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            try
            {
                note.Text = await card.RenameAsync(title, unchangedTitle);
                if (note.Text.Length == 0) { dialog.Hide(); }
                else { FrameworkElementAutomationPeer.CreatePeerForElement(note)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged); }
            }
            finally { pending = false; box.IsEnabled = reset.IsEnabled = dialog.IsPrimaryButtonEnabled = true; }
        }
        dialog.PrimaryButtonClick += async (_, args) => { args.Cancel = true; await Save(box.Text, initialTitle); };
        reset.Click += async (_, _) => await Save("");
        await dialog.ShowAsync();
    }

    // Move to group: each group with its count, the row's own checked, then New group... (G5b).
    void FillGroupMenu(RowActions? row)
    {
        GroupItem.Items.Clear();
        GroupItem.IsEnabled = row is not null;
        RemoveFromGroupItem.Visibility = row?.CanRemoveFromGroup == true ? Visibility.Visible : Visibility.Collapsed;
        if (row is null) { return; }
        foreach (var g in row.GroupChoices)
        {
            var item = new ToggleMenuFlyoutItem { Text = $"{g.Name} ({g.Count})", IsChecked = g.Current, Tag = g.Id };
            AutomationProperties.SetAutomationId(item, "MoveToGroup." + g.Id);
            AutomationProperties.SetName(item, $"{g.Name}, {g.Count} {(g.Count == 1 ? "session" : "sessions")}" + (g.Current ? ", current group" : ""));
            item.Click += OnMoveToGroup;
            GroupItem.Items.Add(item);
        }
        if (GroupItem.Items.Count > 0) { GroupItem.Items.Add(new MenuFlyoutSeparator()); }
        var add = new MenuFlyoutItem { Text = "New group..." };
        AutomationProperties.SetAutomationId(add, "NewGroup");
        AutomationProperties.SetName(add, "New group");
        add.Click += OnNewGroup;
        GroupItem.Items.Add(add);
    }

    // The row keeps focus after a group change, as after a move: it may be redrawn in another group.
    void OnMoveToGroup(object sender, RoutedEventArgs e)
    {
        if (Card is not { Row: { } row } c || sender is not ToggleMenuFlyoutItem { Tag: string id } item) { return; }
        if (row.GroupChoices.FirstOrDefault(choice => choice.Id == id) is not { } g || g.Current) { item.IsChecked = true; return; }
        c.WantsRowFocus = true;
        // Folded away into a collapsed group, its header takes focus and says so.
        if (row.MoveToGroup(id)) { Say($"Moved to {g.Name}"); }
    }

    void OnRemoveFromGroup(object sender, RoutedEventArgs e)
    {
        if (Card is not { Row: { } row } c || !row.CanRemoveFromGroup) { return; }
        c.WantsRowFocus = true;
        row.RemoveFromGroup();
        Say("Removed from group");
    }

    // Asks for a name; Create stays off while the name is empty, a duplicate or over the limit, and says why.
    async void OnNewGroup(object sender, RoutedEventArgs e)
    {
        if (Card is not { Row: { } row } c) { return; }
        var account = row.OrderAccount;
        var box = new TextBox { PlaceholderText = "Group name", AcceptsReturn = false };
        AutomationProperties.SetName(box, "Group name");
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "New group", PrimaryButtonText = "Create", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false,
            Content = new StackPanel { Spacing = 8, Children = { box, note } },
        };
        void Validate()
        {
            var problem = row.NewGroupProblem(box.Text, account);
            note.Text = problem ?? "";
            dialog.IsPrimaryButtonEnabled = problem is null;
        }
        box.TextChanged += (_, _) => Validate();
        Validate();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || row.NewGroupProblem(box.Text, account) is not null) { return; }
        c.WantsRowFocus = true;
        row.NewGroup(box.Text, account);
        Say($"Moved to new group {box.Text.Trim()}");
    }

    void OnMoveUp(object sender, RoutedEventArgs e) => MoveBy(-1);
    void OnMoveDown(object sender, RoutedEventArgs e) => MoveBy(1);

    // Alt+Up and Alt+Down on the list item (SessionsPage), and the menu: within or across groups (#1617).
    internal void MoveBy(int delta)
    {
        if (Card is not { Row: { } row } c) { return; }
        var from = Place();
        c.WantsRowFocus = true;
        if (!(delta < 0 ? row.MoveUp(Say) : row.MoveDown(Say))) { c.WantsRowFocus = false; return; }
        SlideFrom(c, from);
    }

    // Where this row's glyph sits in its list's panel, which scrolling does not move: the glyph,
    // not the row's top, since a group header moves from one row to another as rows move.
    (ListViewBase List, double Top)? Place() =>
        Container is { } item && ItemsControl.ItemsControlFromItemContainer(item) is ListViewBase list && list.ItemsPanelRoot is { } panel ? (list, Motion.TopIn(RowGlyph, panel)) : null;

    // A moved row slides from where it was to its new place (ui.md §5.3, Reorder); the row it
    // passed takes its own place at once, as the list has no transitions of its own.
    static void SlideFrom(SessionCardViewModel card, (ListViewBase List, double Top)? from)
    {
        if (from is not { } f) { return; }
        Motion.AfterLayout(f.List, card, container =>
        {
            if (f.List.ItemsPanelRoot is not { } panel) { return; }
            if (container is not ListViewItem { ContentTemplateRoot: SessionRow row }) { return; }
            var delta = f.Top - Motion.TopIn(row.RowGlyph, panel);
            if (Math.Abs(delta) >= 1) { Motion.Slide(container, "Reorder", new System.Numerics.Vector2(0, (float)delta)); }
        });
    }

    void OnPin(object sender, RoutedEventArgs e)
    {
        if (Card is not { Row: { } row } c) { return; }
        c.WantsRowFocus = true;
        var pinning = !c.Pinned;
        if (row.TogglePin()) { Say(pinning ? "Pinned" : "Unpinned"); }
    }

    // What a move did, said to a screen reader, as the PWA's live region does.
    void Say(string text) =>
        // Created if need be: FromElement finds only a peer something already asked for.
        FrameworkElementAutomationPeer.CreatePeerForElement(this)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, text, "AgentBridgeRowMoved");

    // A drag by the grip: the row being dragged, by key, while it is. Only this app's own rows are
    // dropped here, so nothing else needs to travel in the data package.
    static string? dragging;
    static SessionCardViewModel? draggingCard;
    // Where the pointer took hold, below the dragged row's glyph, so the row settles from under it.
    static double grabbedAt;

    void OnPointerEntered(object sender, PointerRoutedEventArgs e) => Grip.Opacity = Card?.Row?.CanDrag == true ? 1 : 0;
    void OnPointerExited(object sender, PointerRoutedEventArgs e) => Grip.Opacity = 0;

    void OnGripDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (Card?.Row is not { CanDrag: true } row) { args.Cancel = true; return; }
        dragging = row.Key;
        draggingCard = Card;
        grabbedAt = args.GetPosition(RowGlyph).Y;
        args.Data.RequestedOperation = DataPackageOperation.Move;
    }

    void OnGripDropCompleted(UIElement sender, DropCompletedEventArgs args) { dragging = null; draggingCard = null; }

    void OnDragOver(object sender, DragEventArgs e)
    {
        if (dragging is null || Card?.Row is not { } row || row.Key == dragging) { return; }
        e.AcceptedOperation = DataPackageOperation.Move;
        e.DragUIOverride.Caption = e.GetPosition(this).Y > ActualHeight / 2 ? "Move below" : "Move above";
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (dragging is not { } key || Card?.Row is not { } row || row.Key == key) { return; }
        // Where the dropped row was let go: it settles from there into its place.
        var moved = draggingCard;
        dragging = null;
        draggingCard = null;
        var at = Place() is { } here && here.List.ItemsPanelRoot is { } panel ? (here.List, e.GetPosition(panel).Y - grabbedAt) : ((ListViewBase, double)?)null;
        if (!row.Drop(key, after: e.GetPosition(this).Y > ActualHeight / 2)) { return; }
        if (moved is not null) { SlideFrom(moved, at); }
        Say("Moved");
    }
}
