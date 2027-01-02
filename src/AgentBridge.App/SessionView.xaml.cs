using System.ComponentModel;
using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;

namespace AgentBridge.App;

// The session pane (ui.md §6.2, §6.4, §6.5; pwa/js/ui/session-card.js before #179): the session
// open in the list, MainViewModel.Selected. Everything it shows comes from its
// SessionCardViewModel and the panes' PaneLayoutViewModel; this adds what only a window can do:
// pasting and picking files, the clipboard and keyboard shortcuts. Its status glyph turns on its own
// (StatusGlyphView).
public sealed partial class SessionView : UserControl
{
    // Pictures are read to be made smaller; nothing else over the limit is read at all.
    const long MostRead = 32 * 1024 * 1024;

    public static readonly DependencyProperty CardProperty = DependencyProperty.Register(
        nameof(Card), typeof(object), typeof(SessionView), new PropertyMetadata(null, (d, e) => ((SessionView)d).OnCard(e.OldValue as SessionCardViewModel, e.NewValue as SessionCardViewModel)));

    QuestionView? questionView;
    // The Words state the status words are in; null until entered, or after a theme change.
    string? words;
    // Listening to the card only while on screen (SessionRow says why).
    bool attached;
    // Off screen (#7700) the view's bindings stop listening to its session; its own handlers keep
    // the question, the reply and the reading place as they are, and the bindings catch up once.
    readonly ShownBindings bindings;
    PaneLayoutViewModel? layout;
    bool showingTab;
    bool replyComposing;

    public SessionView()
    {
        InitializeComponent();
        bindings = new(() => ReceiptMarkView.Hushed(Bindings.Update), () => Bindings.StopTracking(), () => attached);
        ConversationList.LayoutOwner = DuringConversationLayout;
        ReplyBox.TextCompositionStarted += (_, _) => replyComposing = true;
        ReplyBox.TextCompositionEnded += (_, _) => replyComposing = false;
        HistoryRows.ItemsSource = historyShown;
        Loaded += (_, _) =>
        {
            Attach();
            WatchReleases();
            FocusManager.GettingFocus -= OnFocusMoving;
            FocusManager.GettingFocus += OnFocusMoving;
        };
        SizeChanged += (_, e) => FitComposer(e.NewSize.Height);
        Unloaded += (_, _) => { if (!IsLoaded) { Detach(); UnwatchReleases(); FocusManager.GettingFocus -= OnFocusMoving; } };
        // The Words states' ThemeResources are read as a state is entered: entered again, they are
        // the new theme's.
        ActualThemeChanged += (_, _) => { words = null; ShowWords(); };
        // Where the person has left the conversation, and whether a finger is on it (ui.md §5.3,
        // Scroll to a question). Touch through handled events too: the scroller handles them. The
        // scroller is the conversation list's own, there once its template is (HookConversation).
        // Hooked once the list's template is there: at Loaded, or at its first layout when it was
        // collapsed then (nothing chosen yet), since showing it raises no Loaded.
        ConversationList.Loaded += (_, _) => HookConversation();
        ConversationList.SizeChanged += (_, e) =>
        {
            HookConversation();
            if (e.PreviousSize.Width != e.NewSize.Width)
            {
                conversationWidthChanged = true;
                OnConversationLaidOut(ConversationList, e);
            }
        };
        AddHandler(LosingFocusEvent, new Windows.Foundation.TypedEventHandler<UIElement, LosingFocusEventArgs>(OnLeavingBlock), true);
        AddHandler(GettingFocusEvent, new Windows.Foundation.TypedEventHandler<UIElement, GettingFocusEventArgs>(OnReachingBlock), true);
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnTabKey), true);
        // A press anywhere in the session moves focus as the person means it: a held Tab then does nothing (Resume).
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => presses++), true);
        ConversationList.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (Touch(e)) { follow.TouchDown(e.Pointer.PointerId); }
            else { follow.Pressed(e.Pointer.PointerId); }
            SyncConversationAnchoring();
        }), true);
        ConversationList.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) => { if (Touch(e)) { follow.TouchUp(e.Pointer.PointerId); } }), true);
        ConversationList.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, e) => { if (Touch(e)) { follow.TouchCanceled(e.Pointer.PointerId); } }), true);
        ConversationList.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, e) => { if (Touch(e)) { follow.TouchCanceled(e.Pointer.PointerId); } }), true);
        // A mouse or pen over the conversation holds it as a finger does (#261's guard).
        ConversationList.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, e) => { if (!Touch(e)) { HoldConversationPointer(e.Pointer.PointerId); } }), true);
        ConversationList.AddHandler(PointerExitedEvent, new PointerEventHandler((_, e) => { if (!Touch(e)) { ReleaseConversationPointer(e.Pointer.PointerId); } }), true);
        // The question's answers moved where they are (#491): held again. And a pointer's press on
        // one reads where they are first, and is dropped if they moved (PointerLets).
        answers = new AnswerWatch(QuestionCard, () => questionView, OnAnswersMoved);
        QuestionCard.AddHandler(PointerPressedEvent, new PointerEventHandler(OnQuestionPressed), true);
        QuestionCard.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => answers.Own()), true);
    }

    readonly AnswerWatch answers;

    readonly ConversationFollow follow = new();
    static bool Touch(PointerRoutedEventArgs e) => e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch;

    // A mouse or pen pressed in the conversation is let go wherever in the window it is released,
    // or, released outside the window, as soon as it moves in the window again not pressed.
    UIElement? releases;
    PointerEventHandler? onRelease, onMove;

    void WatchReleases()
    {
        if (releases is not null || XamlRoot?.Content is not UIElement root) { return; }
        releases = root;
        onRelease ??= (_, e) => { EndScrollbarGesture(e.Pointer.PointerId); if (!Touch(e)) { follow.Released(e.Pointer.PointerId); } };
        onMove ??= (_, e) => { if (!e.Pointer.IsInContact) { EndScrollbarGesture(e.Pointer.PointerId); if (!Touch(e)) { follow.Released(e.Pointer.PointerId); } } };
        root.AddHandler(PointerReleasedEvent, onRelease, true);
        root.AddHandler(PointerCanceledEvent, onRelease, true);
        root.AddHandler(PointerCaptureLostEvent, onMove, true);
        root.AddHandler(PointerMovedEvent, onMove, true);
    }

    void UnwatchReleases()
    {
        if (releases is null) { return; }
        releases.RemoveHandler(PointerReleasedEvent, onRelease);
        releases.RemoveHandler(PointerCanceledEvent, onRelease);
        releases.RemoveHandler(PointerCaptureLostEvent, onMove);
        releases.RemoveHandler(PointerMovedEvent, onMove);
        releases = null;
    }

    // What the conversation last showed of these, so only a change on this session moves.
    string shownMessage = "";
    string shownReceipt = "";
    readonly ExceptionLineFade replyLine = new();
    ReplyViewModel? watchedReply;

    bool WatchReply()
    {
        var next = attached ? Card?.Reply : null;
        if (ReferenceEquals(next, watchedReply)) { return false; }
        if (watchedReply is { } old) { old.PropertyChanged -= OnReplyStatusChanged; }
        watchedReply = next;
        if (next is not null) { next.PropertyChanged += OnReplyStatusChanged; }
        return true;
    }

    void ShowReplyStatus(bool reset = false)
    {
        var reply = Card?.Reply;
        var change = replyLine.Read(reply?.StatusText ?? "", reply?.StatusTone ?? Tone.None, reset);
        if (reset || change.Motion == ExceptionLineMotion.Enter)
        {
            Motion.Hide(ReplyStatusGone);
            Motion.Settle(ReplyStatusLine);
        }
        if (change.Motion == ExceptionLineMotion.Leave)
        {
            Motion.Settle(ReplyStatusLine);
            ReplyStatusGone.Text = change.Text;
            ReceiptMarkView.SetTone(ReplyStatusGone, change.Tone);
            ReplyStatusSpace.Visibility = Visibility.Visible;
            Motion.Leave(ReplyStatusGone, "Acknowledge", () =>
                ReplyStatusSpace.Visibility = Ui.Show(Card?.Reply?.ShowStatus == true));
        }
        else
        {
            if (ReplyStatusGone.Visibility != Visibility.Visible)
            {
                ReplyStatusSpace.Visibility = Ui.Show(reply?.ShowStatus == true);
            }
            if (change.Motion == ExceptionLineMotion.Enter) { Motion.Enter(ReplyStatusLine, "Acknowledge"); }
        }
    }

    void OnReplyStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, watchedReply)) { return; }
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ReplyViewModel.ShowStatus)) { ShowReplyStatus(); }
    }

    // The panes' motion on this pane (SessionsPage passes it on once the app has drawn): the
    // session pushed in from the trailing side, fading only when it asks a question; a question
    // arriving mid-push settles it; a tab chosen fades its content in without sliding.
    internal void Moved(PaneMove move)
    {
        switch (move.Kind)
        {
            case PaneMotion.Push: Motion.Enter(ViewRoot, "Push", move.Travels ? Motion.Trailing(this) : default); break;
            case PaneMotion.Settle: Motion.Settle(ViewRoot); break;
            case PaneMotion.Tab: Motion.Enter(TabContent, "Tab"); break;
        }
    }

    // The last question this session was seen asking, kept through a moment with none.
    string? questionSeen;

    // Shown for another session, or again: what it shows now is not news.
    void Settle()
    {
        questionSeen = Card?.Question?.Id;
        HeaderGlyph.Settle();
        Motion.Settle(YourMessage);
        Motion.Settle(YourMessageBelow);
        Motion.Settle(Receipt);
        shownMessage = Card?.UserMessage ?? "";
        shownReceipt = Card?.ReceiptText ?? "";
        ShowReplyStatus(reset: true);
        promptShownOpen = Card?.PromptOpen == true;
        Motion.Settle(PromptRule);
        Motion.Turn(PromptChevron, "Disclosure", promptShownOpen, instant: true);
        eventsShownOpen = Card?.Delegates.EventsOpen == true;
        Motion.Settle(EventsRule);
        Motion.Turn(EventsChevron, "Disclosure", eventsShownOpen, instant: true);
    }

    // Show prompt (§5.3, Disclosure): the chevron turns, and what opens settles 4 down into a space
    // opened at once; closing is at once but for the chevron turning back.
    bool promptShownOpen;
    void Disclose()
    {
        if (Card is not { } c || c.PromptOpen == promptShownOpen) { return; }
        promptShownOpen = c.PromptOpen;
        Motion.Turn(PromptChevron, "Disclosure", promptShownOpen);
        if (promptShownOpen) { Motion.Enter(PromptRule, "Disclosure", new System.Numerics.Vector2(0, -1)); }
        else { Motion.Settle(PromptRule); }
    }

    // Your message rises 12 as it fades in; an answer's outcome fades in where it is.
    void Acknowledge()
    {
        if (Card is not { } c) { return; }
        if (c.UserMessage != shownMessage)
        {
            shownMessage = c.UserMessage;
            if (c.HasUserMessage) { Motion.Enter(c.UserMessageBelow ? YourMessageBelow : YourMessage, "Acknowledge", new System.Numerics.Vector2(0, 1)); }
        }
        if (c.ReceiptText != shownReceipt)
        {
            shownReceipt = c.ReceiptText;
            // What a screen reader hears of it is the view model's ReceiptAnnouncement, once a
            // change and at most one a second (Receipt), bound on the line.
            if (c.ReceiptText.Length > 0) { Motion.Enter(Receipt, "Acknowledge"); }
        }
    }

    public SessionCardViewModel? Card
    {
        get => GetValue(CardProperty) as SessionCardViewModel;
        set => SetValue(CardProperty, value);
    }

    // The panes this view sits in: its back button, tabs and inspector toggle. Set once.
    public PaneLayoutViewModel? Layout
    {
        get => layout;
        set
        {
            if (layout is not null) { layout.PropertyChanged -= OnLayout; layout.QuestionWanted -= OnQuestionWanted; layout.ConversationShifted -= OnConversationShifted; }
            layout = value;
            if (layout is not null) { layout.PropertyChanged += OnLayout; layout.QuestionWanted += OnQuestionWanted; layout.ConversationShifted += OnConversationShifted; }
            TabDelegate.Layout = value;
            MoveStrip.Shown = layout?.OnScreen ?? true;
            bindings.Update();
            ShowTab();
        }
    }

    public static string RemoveName(string name) => $"Remove {name}";
    public static string StripId(string id) => $"Strip:{id}";
    public static string RowId(string id) => $"Delegate:{id}";
    public static Thickness IndentOf(double indent) => new(indent, 0, 0, 0);
    public static string PinName(bool pinned) => pinned ? "Unpin" : "Pin";
    public static string WordsState(StatusTone tone) => $"Words{tone}";
    public static Visibility Unpinned(bool pinned) => Ui.Show(!pinned);

    void OnCard(SessionCardViewModel? old, SessionCardViewModel? card)
    {
        RecoverReading();
        if (attached && old is not null) { old.PropertyChanged -= OnCardChanged; old.Delegates.ReplyWanted -= OnReplyWanted; old.Delegates.PropertyChanged -= OnDelegatesChanged; }
        // The box the person is typing in now belongs to the next session: the last one is no longer
        // being edited, which would otherwise keep holding its list's order (MainViewModel.Rearrange).
        if (old is not null) { old.Editing = false; old.WantsFocus = false; }
        if (card is not null) { card.Editing = ReplyBox.FocusState != FocusState.Unfocused; }
        if (card is not null)
        {
            if (attached) { card.PropertyChanged += OnCardChanged; card.Delegates.ReplyWanted += OnReplyWanted; card.Delegates.PropertyChanged += OnDelegatesChanged; }
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(this, $"Session:{card.Id}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, card.Title);
        }
        DetailsFlyout.Card = card;
        ToolsTabList.Card = card;
        WatchReply();
        if (!attached) { return; }
        // Another session's answers: measured from where they are drawn, held as they appear.
        answers.Forget();
        SyncQuestion();
        bindings.Update();
        Settle();
        // Another session: nothing the last one was doing (a push, a tab's fade) carries over.
        Motion.Settle(ViewRoot);
        Motion.Settle(TabContent);
        ShowWords();
        follow.Reset();
        ShowResponse(reset: true);
        WatchHistory();
        if (restoreReading is null && ConversationScroll is { VerticalOffset: > 0.5 } top) { Anchoring(top, 0); }
        TakeFocus();
    }

    void Attach()
    {
        if (attached) { return; }
        attached = true;
        if (Card is { } c) { c.PropertyChanged += OnCardChanged; c.Delegates.ReplyWanted += OnReplyWanted; c.Delegates.PropertyChanged += OnDelegatesChanged; }
        WatchReply();
        answers.Start();
        SyncQuestion();
        bindings.Update();
        ShowResponse(reset: false);
        WatchHistory();
        Settle();
        words = null;
        ShowWords();
        TakeFocus();
    }

    void Detach()
    {
        if (!attached) { return; }
        attached = false;
        if (Card is { } c) { c.PropertyChanged -= OnCardChanged; c.Delegates.ReplyWanted -= OnReplyWanted; c.Delegates.PropertyChanged -= OnDelegatesChanged; }
        WatchReply();
        ShowReplyStatus(reset: true);
        // The question goes with the view: its guard's timer has nothing left to let go of.
        guardTimer?.Stop();
        UnwatchHistory();
        answers.Stop();
        questionView?.Detach();
        questionView = null;
        QuestionHost.Content = null;
        Bindings.StopTracking();
    }

    void OnCardChanged(object? sender, PropertyChangedEventArgs e)
    {
        var all = string.IsNullOrEmpty(e.PropertyName);
        if ((all || e.PropertyName == nameof(SessionCardViewModel.Reply)) && WatchReply()) { ShowReplyStatus(reset: true); }
        if (all || e.PropertyName == nameof(SessionCardViewModel.Question))
        {
            SyncQuestion();
            // A question the host asked since: not the same one rebuilt (new capabilities replace
            // it through a moment with none), nor one shown before.
            if (Card?.Question is { Id: var id } && id != questionSeen)
            {
                questionSeen = id;
                FollowQuestion();
            }
        }
        if (all || e.PropertyName is nameof(SessionCardViewModel.UserMessage) or nameof(SessionCardViewModel.ReceiptText)) { Acknowledge(); }
        if (all || e.PropertyName is nameof(SessionCardViewModel.Response) or nameof(SessionCardViewModel.HasVoice)) { ShowResponse(reset: false); }
        if (all || e.PropertyName == nameof(SessionCardViewModel.PromptOpen)) { Disclose(); }
        if (all) { RetryHistory(); }
        if (all || e.PropertyName == nameof(SessionCardViewModel.UserMessage)) { ShowHistory(); }
        if ((all || e.PropertyName == nameof(SessionCardViewModel.AsksText)) && questionView is not null && Card is { } c && questionView.Heading != c.AsksText)
        {
            // Who asks, drawn by the app in the question: not the person's typing laid out.
            answers.NotOwn();
            questionView.Heading = c.AsksText;
        }
        if (all || e.PropertyName == nameof(SessionCardViewModel.StatusTone)) { ShowWords(); }
        if (e.PropertyName == nameof(SessionCardViewModel.WantsFocus)) { TakeFocus(); }
    }

    // Opened from Needs you or a toast (SessionCardViewModel.WantsFocus): keyboard focus on the
    // question's heading, or the reply box when there is none, so the next Tab is in the session
    // and not back in the lane. Never on the question's first control: an approval's is Approve
    // once, and the next Enter or Space answered it before the person had read the command
    // (#484). Tried again after each layout pass while the pane is still hidden (one column,
    // before the layout changes), and cleared only once it lands (it was once cleared by a row
    // the list had hidden), or once the pane is shown with nothing to take it. The heading is
    // focused programmatically, so its ring shows only if a key brought it there, not after a
    // click on a toast (ui.md A12).
    bool focusPending;
    void TakeFocus()
    {
        if (!attached || Card is not { WantsFocus: true } c) { return; }
        var shown = Visibility == Visibility.Visible && ActualWidth > 0 && ActualHeight > 0;
        var heading = questionView?.HeadingTarget;
        var target = heading
            ?? (ReplyBox is { IsEnabled: true, Visibility: Visibility.Visible } ? ReplyBox : null)
            ?? FocusManager.FindFirstFocusableElement(this) as Control;
        if (target is null && shown)
        {
            c.WantsFocus = false;
            if (focusPending) { focusPending = false; LayoutUpdated -= OnFocusLayout; }
            return;
        }
        if (target is not null && (target == heading ? questionView!.FocusHeading(FocusState.Programmatic) : target.Focus(FocusState.Keyboard)))
        {
            c.WantsFocus = false;
            // One scroll for the question: focus inside it brings the whole card into view, heading
            // first, on the same terms as QuestionWanted's (smooth once the page has drawn, a jump
            // at start or with animations off), and that queued scroll then stands down. A card
            // taller than the conversation's viewport brings the focused heading instead: brought
            // in with the least scroll, a card already filling the viewport from midway through
            // it moves nowhere, and the heading with focus stays out of sight (#893 review, Copilot
            // 4481392664, the PWA's revealQuestion).
            var inQuestion = Motion.Within(target, QuestionCard);
            var tall = ConversationScroll is { ViewportHeight: > 0 } scroll && QuestionCard.ActualHeight > scroll.ViewportHeight;
            (inQuestion && !(tall && target == heading) ? (UIElement)QuestionCard : target).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ready && Motion.Scrolls });
            if (inQuestion) { GuardAnswer(); }
            questionScrolled |= inQuestion;
            if (focusPending) { focusPending = false; LayoutUpdated -= OnFocusLayout; }
        }
        else if (!focusPending)
        {
            focusPending = true;
            LayoutUpdated += OnFocusLayout;
        }
    }

    void OnFocusLayout(object? sender, object e)
    {
        if (!attached || Card is not { WantsFocus: true })
        {
            focusPending = false;
            LayoutUpdated -= OnFocusLayout;
            return;
        }
        TakeFocus();
    }

    // After the pane has laid out the session and its tab: the conversation's top is set as a
    // session is shown (OnCard), and the question is brought into view after that.
    void OnQuestionWanted(SessionCardViewModel card)
    {
        // The conversation is shown at once for the question, not still fading in from a tab.
        Motion.Settle(TabContent);
        // A toast that started the app jumps to its question: nothing moves as the app starts.
        var smooth = Ready && Motion.Scrolls;
        // Only a scroll focus made for this same request stands in for this one: focus left in the
        // question from before (a toast reopening the session) scrolls nothing by itself.
        questionScrolled = false;
        DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Card != card || QuestionCard.Visibility != Visibility.Visible || questionScrolled) { return; }
            QuestionCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = smooth });
            GuardAnswer();
        });
    }

    // Focus going into the question since the last request brought the card into view.
    bool questionScrolled;

    // The Sessions page has drawn its list (SessionsPage): until then, nothing here moves.
    internal bool Ready { get; set; }

    // A question arriving on the session shown is scrolled to, smoothly, only while the person was
    // at the end of the conversation and not touching it, as they left it before the question was
    // laid out; never once they have scrolled back through it (ui.md §5.3, Scroll to a question).
    void FollowQuestion()
    {
        if (!Ready || !follow.Follows || layout?.ViewingConversation != true || Card is not { } card) { return; }
        DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            // Asked again: a scroll of the person's own since (a wheel, a key) has the last word.
            // Follows changes only as the view moves, never as the question is laid out above it.
            if (Card != card || !follow.Follows || layout?.ViewingConversation != true || QuestionCard.Visibility != Visibility.Visible) { return; }
            QuestionCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Motion.Scrolls });
            GuardAnswer();
        });
    }

    // The reply box takes at most half the pane and scrolls inside that, so the conversation, and a
    // question arriving while a long draft is held, always keep the other half.
    void FitComposer(double height)
    {
        // Called at every step of a resize, which mostly changes the width: an unchanged limit is not set again.
        if (height > 0 && Composer.MaxHeight != Math.Floor(height / 2)) { Composer.MaxHeight = Math.Floor(height / 2); }
    }

    void ShowWords()    {
        var next = WordsState(Card?.StatusTone ?? StatusTone.Plain);
        if (words == next) { return; }
        if (words is null) { VisualStateManager.GoToState(this, "WordsUnset", false); }
        VisualStateManager.GoToState(this, next, false);
        words = next;
    }

    void OnLayout(object? sender, PropertyChangedEventArgs e)
    {
        if (layout is not null) { MoveStrip.Shown = layout.OnScreen; bindings.Shown = layout.OnScreen; }
        if (e.PropertyName is nameof(PaneLayoutViewModel.ShownTab) or "" or null) { ShowTab(); }
        if (e.PropertyName is nameof(PaneLayoutViewModel.ViewingConversation) or "" or null) { SyncQuestionBar(); }
        // The conversation back (its tab picked again, the session pushed in, the window shown):
        // its question is under a pointer aimed at what was there, motion or none.
        if (e.PropertyName is (nameof(PaneLayoutViewModel.ViewingConversation) or "" or null) && layout is not null
            && guard.Shown(layout.ViewingConversation, DateTimeOffset.UtcNow)) { GuardAnswer(); }
    }

    // The tab the panes show, selected in the bar: the one picked, or Conversation once the picked
    // one has gone (a resize can bring the bar back with it).
    void ShowTab()
    {
        if (layout is null) { return; }
        var want = layout.ShownTab switch { SessionTab.Delegates => DelegatesTab, SessionTab.Tools => ToolsTab, SessionTab.Queue => QueueTab, _ => ConversationTab };
        if (Tabs.SelectedItem == want) { return; }
        // Not the person's choice: the tab they picked stays picked, to come back to when the session
        // or the width has it again.
        showingTab = true;
        try { Tabs.SelectedItem = want; }
        finally { showingTab = false; }
    }

    void OnTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (showingTab || layout is null || sender.SelectedItem?.Tag is not string tag || !Enum.TryParse<SessionTab>(tag, out var tab)) { return; }
        layout.Tab = tab;
    }

    void OnBack(object sender, RoutedEventArgs e) => layout?.Back();
    void OnToggleInspector(object sender, RoutedEventArgs e) => layout?.ToggleInspector();
    void OnPin(object sender, RoutedEventArgs e) => Card?.Row?.TogglePin();

    // A strip item (PaneLayoutViewModel.PressStripItem).
    void OnStripItem(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DelegateItem item) { layout?.PressStripItem(item); }
    }

    void OnDelegateRow(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DelegateItem item) { layout?.OpenDelegate(item.Id); }
    }

    internal void OnDelegateEvent(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0) { layout?.OpenDelegate(id); }
    }

    // "N more" on a line of three or more started together, in any gap: names them all in place, and focus goes
    // to the first name it brought, as the PWA's does.
    internal void OnDelegateMore(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DelegateEventPart part } button
            || Card?.Delegates.LineOf(part) is not { } line || line.Names.Count < 3) { return; }
        DependencyObject? list = button;
        while (list is not null and not ItemsControl) { list = VisualTreeHelper.GetParent(list); }
        var first = line.Names[2].Id;
        line.Expanded = true;
        DispatcherQueue.TryEnqueueGuarded(() =>
        {
            if (list is not null && LinkTo(list, first) is { } link) { link.Focus(FocusState.Programmatic); }
        });
    }

    static HyperlinkButton? LinkTo(DependencyObject root, string id)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is HyperlinkButton { Visibility: Visibility.Visible, Tag: string tag } link && tag == id) { return link; }
            if (LinkTo(child, id) is { } found) { return found; }
        }
        return null;
    }

    // The delegate events' fold (ui.md §6.4, Runs fold): its lines are drawn under a rule from the
    // icon's centre, as the PWA's are.
    public static Thickness RuleMargin(bool folded) => folded ? new(7, 4, 0, 0) : new(0);
    public static Thickness RulePadding(bool folded) => folded ? new(16, 0, 0, 0) : new(0);
    public static Thickness RuleThickness(bool folded) => folded ? new(1, 0, 0, 0) : new(0);

    // A line's "· 19m" comes after the name's link, a piece of its own: it is drawn as near the name
    // as "back" is to the "·" in "reported back · 19m" (a space), not a whole piece away. A comma
    // after a name sits against it.
    public static Thickness PartMargin(string text, bool glued) => glued ? new(-4, 0, 0, 0) : text is ['·', ..] ? new(-2.5, 0, 0, 0) : new(0);

    // The fold opened or closed (Disclosure, §5.3): the chevron turns, and the lines settle in 4
    // down into a space opened at once; closing is at once but for the chevron turning back.
    bool eventsShownOpen;
    void DiscloseEvents()
    {
        if (Card is not { } c || c.Delegates.EventsOpen == eventsShownOpen) { return; }
        eventsShownOpen = c.Delegates.EventsOpen;
        Motion.Turn(EventsChevron, "Disclosure", eventsShownOpen);
        if (eventsShownOpen) { Motion.Enter(EventsRule, "Disclosure", new System.Numerics.Vector2(0, -1)); }
        else { Motion.Settle(EventsRule); }
    }

    void OnDelegatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        var all = string.IsNullOrEmpty(e.PropertyName);
        if (all || e.PropertyName is nameof(DelegatesViewModel.HasFold) or nameof(DelegatesViewModel.HasFoldLink)) { KeepFoldFocus(); }
        if (all || e.PropertyName == nameof(DelegatesViewModel.EventsOpen)) { DiscloseEvents(); }
    }

    // Focus on the fold's button or its "still working" link as that link goes (§9.1 A4): while the
    // fold stays, to its button; if the fold goes too, to the first delegate's name. Read as the
    // change arrives, before the collapsed control is let go of.
    void KeepFoldFocus()
    {
        if (Card is not { } c || XamlRoot is null) { return; }
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (!ReferenceEquals(focused, EventsToggle) && !ReferenceEquals(focused, EventsWorking)) { return; }
        var d = c.Delegates;
        if (d.HasFold && (d.HasFoldLink || ReferenceEquals(focused, EventsToggle))) { return; }
        DispatcherQueue.TryEnqueueGuarded(() =>
        {
            if (d.HasFold) { EventsToggle.Focus(FocusState.Programmatic); }
            else { FocusFirstDelegate(10); }
        });
    }

    // Its line is drawn a pass after the fold goes (the lines were hidden, and one changed words in
    // place), so it is looked for again for a moment. With no line to go to, focus goes where the
    // delegates are listed, the strip or the Delegates tab, rather than be left with nothing.
    async void FocusFirstDelegate(int tries)
    {
        if (!NamedLines())
        {
            DelegatesPlace()?.Focus(FocusState.Programmatic);
            return;
        }
        for (var i = 0; i < tries; i++)
        {
            if (FirstDelegateLink(EventsRule) is { } link && link.Focus(FocusState.Programmatic)) { return; }
            await Task.Delay(60);
        }
    }

    // Whether any line names a delegate to go to: every line does (#661 D3), once one is drawn.
    bool NamedLines() => Card?.Delegates.Events.Any(l => l.HasName) == true;

    // Where the delegates are listed, for focus to go to when no line has a name: the strip at three
    // panes, else the Delegates tab.
    Control? DelegatesPlace()
    {
        if (DelegateStrip.Visibility == Visibility.Visible && DelegateStrip.ContainerFromIndex(0) is Control item) { return item; }
        return Tabs.Visibility == Visibility.Visible && DelegatesTab.Visibility == Visibility.Visible ? DelegatesTab : null;
    }

    // The same, as the framework moves focus off a control it has hidden (§9.1 A4): said as it
    // moves, so it lands where the fold's rule says and not on whatever is next.
    bool RedirectFoldFocus(GettingFocusEventArgs e)
    {
        if (Card is not { } c) { return false; }
        var from = e.OldFocusedElement;
        for (var node = from as DependencyObject; node is not null and not SessionView; node = VisualTreeHelper.GetParent(node))
        {
            if (node is DelegateGapView gap) { return gap.Redirect(e); }
        }
        var onFold = ReferenceEquals(from, EventsToggle) || ReferenceEquals(from, EventsWorking);
        var d = c.Delegates;
        if (!onFold || (d.HasFold && (d.HasFoldLink || ReferenceEquals(from, EventsToggle)))) { return false; }
        if (d.HasFold) { return ReferenceEquals(e.NewFocusedElement, EventsToggle) || e.TrySetNewFocusedElement(EventsToggle); }
        if (!NamedLines()) { return DelegatesPlace() is { } place && e.TrySetNewFocusedElement(place); }
        if (FirstDelegateLink(EventsRule) is { } first) { return e.TrySetNewFocusedElement(first); }
        FocusFirstDelegate(10);
        return false;
    }

    internal static HyperlinkButton? FirstDelegateLink(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is HyperlinkButton { Visibility: Visibility.Visible } link) { return link; }
            if (FirstDelegateLink(child) is { } found) { return found; }
        }
        return null;
    }

    // "Ask main agent to stop it" filled the reply box: the person reads it there, at its end, and
    // sends it or not.
    void OnReplyWanted()
    {
        if (ReplyBox is not { IsEnabled: true, Visibility: Visibility.Visible }) { return; }
        ReplyBox.Focus(FocusState.Programmatic);
        ReplyBox.Select(ReplyBox.Text.Length, 0);
    }

    void SyncQuestion()
    {
        var q = Card?.Question;
        if (questionView is not null && q is not null && ReferenceEquals(questionView.Tag, q)) { return; }
        questionView?.Detach();
        questionView = q is null ? null : new QuestionView(q, Editing, Card?.AsksText, answers.Own) { Tag = q };
        QuestionHost.Content = questionView;
        answers.Forget();
        if (questionView is not null) { GuardAnswer(); }
        QuestionCard.Visibility = Ui.Some(questionView);
        SyncQuestionBar();
    }

    // "Question waiting" over the reply box while an open question is scrolled out of view.
    void SyncQuestionBar()
    {
        double top = 0, height = 0, viewport = 0;
        var asked = QuestionCard.Visibility == Visibility.Visible;
        if (asked && ConversationScroll is { } scroll && QuestionCard.IsLoaded)
        {
            try { top = QuestionCard.TransformToVisual(scroll).TransformPoint(default).Y; }
            catch (ArgumentException) { asked = false; }
            height = QuestionCard.ActualHeight;
            viewport = scroll.ViewportHeight;
        }
        // Its desired height has its margin, and is there from the measure that took its row from the conversation.
        var barSpace = QuestionWaiting.Visibility == Visibility.Visible ? QuestionWaiting.DesiredSize.Height : 0;
        QuestionWaiting.Visibility = Ui.Some(QuestionBar.Shows(asked, layout?.ViewingConversation == true, top, height, viewport, barSpace) ? this : null);
    }

    void OnQuestionBar(object sender, RoutedEventArgs e)
    {
        QuestionCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
    }

    void Editing(bool on)
    {
        if (Card is { } c) { c.Editing = on; }
    }
    void OnOrphanClosed(InfoBar sender, InfoBarClosedEventArgs args) => Card?.DismissOrphan();

    void OnCopyOrphan(object sender, RoutedEventArgs e) => ClipboardText.Put(Card?.OrphanText ?? "");

    void OnEditing(object sender, RoutedEventArgs e) => Editing(true);
    void OnNotEditing(object sender, RoutedEventArgs e) => Editing(false);

    // Wired to PreviewKeyDown: this multi-line TextBox handles Enter itself and marks KeyDown
    // handled, so on KeyDown Ctrl+Enter inserted a line and never sent (#119).
    void OnReplyKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) { return; }
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (Card?.ReplyReturnSends(ctrl, shift, replyComposing) != true) { return; }
        e.Handled = true;
        Card?.Reply?.Send();
    }

    void OnSendReply(object sender, RoutedEventArgs e) => Card?.Reply?.Send();
    void OnResendReply(object sender, RoutedEventArgs e) => Card?.Reply?.Resend();

    void OnRemoveAttachment(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReplyAttachment file }) { Card?.Reply?.Remove(file); }
    }


    // A pasted picture or file goes with the reply, as on the PWA; pasted text is just text.
    // These handlers are async void: anything they let escape would end the app and every
    // unsent draft with it, so the clipboard and files failing (locked, deleted, offline) is
    // reported on the reply instead.
    async void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        if (Card?.Reply is not { ShowAttach: true } reply) { return; }
        using var ingesting = reply.Ingesting();
        try
        {
            var clip = Clipboard.GetContent();
            if (clip.Contains(StandardDataFormats.StorageItems))
            {
                e.Handled = true;
                foreach (var item in await clip.GetStorageItemsAsync())
                {
                    if (item is StorageFile file) { await AddFileAsync(reply, file); }
                }
            }
            else if (clip.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled = true;
                var reference = await clip.GetBitmapAsync();
                using var stream = await reference.OpenReadAsync();
                await reply.AddAsync("pasted.png", "image/png", await AsPngAsync(stream));
            }
        }
        catch (Exception ex) when (Unreadable(ex)) { reply.Unreadable("what was pasted"); }
    }

    async void OnAttach(object sender, RoutedEventArgs e)
    {
        if (Card?.Reply is not { } reply) { return; }
        using var ingesting = reply.Ingesting();
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.CurrentHandle);
            picker.FileTypeFilter.Add("*");
            var files = await picker.PickMultipleFilesAsync();
            foreach (var file in files) { await AddFileAsync(reply, file); }
        }
        catch (Exception ex) when (Unreadable(ex)) { reply.Unreadable("the chosen file"); }
    }

    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException;

    // Each file on its own: one that went missing does not stop the others.
    static async Task AddFileAsync(ReplyViewModel reply, StorageFile file)
    {
        string type;
        byte[] bytes;
        try
        {
            var size = (long)(await file.GetBasicPropertiesAsync()).Size;
            type = file.ContentType;
            var image = type.StartsWith("image/", StringComparison.Ordinal);
            if (size > reply.MaxBytes && (!image || size > MostRead))
            {
                reply.Refuse(file.Name, type, size);
                return;
            }
            var buffer = await FileIO.ReadBufferAsync(file);
            bytes = new byte[buffer.Length];
            using var reader = DataReader.FromBuffer(buffer);
            reader.ReadBytes(bytes);
        }
        catch (Exception e) when (Unreadable(e))
        {
            reply.Unreadable(file.Name);
            return;
        }
        await reply.AddAsync(file.Name, type, bytes);
    }

    // The clipboard's picture as PNG, whatever form Windows holds it in.
    static async Task<byte[]> AsPngAsync(IRandomAccessStream source)
    {
        var decoder = await BitmapDecoder.CreateAsync(source);
        var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(pixels);
        await encoder.FlushAsync();
        var bytes = new byte[output.Size];
        using var reader = new DataReader(output.GetInputStreamAt(0));
        await reader.LoadAsync((uint)output.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    // The question's controls take no click for a moment after they appear or are brought into
    // view (App.Core's AnswerGuard): out of hit testing meanwhile, so a pointer passes through to
    // nothing, while keyboard focus and keys work as ever.
    readonly AnswerGuard guard = new();
    Microsoft.UI.Dispatching.DispatcherQueueTimer? guardTimer;

    // The window activated again with the conversation in view (SessionsPage.Reactivated).
    internal void Reactivated() { if (layout?.ViewingConversation == true) { GuardAnswer(); } }

    // For the self-test: the question's controls, and whether they take a pointer.
    internal UIElement? QuestionShown => questionView;

    // Where the question's answers are moved, with the question still: on screen, held again.
    void OnAnswersMoved() { if (layout?.ViewingConversation != false) { GuardAnswer(); } }

    // A pointer pressed in the question: on one of its answers, let through only if they are where
    // they were and the wait has run out (PointerLets). Dropped, the button lets the pointer go, so
    // no click follows from this press. Let through, what the question lays out next is theirs.
    void OnQuestionPressed(object sender, PointerRoutedEventArgs e)
    {
        if (questionView is null || e.OriginalSource is not DependencyObject source || !Motion.Within(source, questionView)) { return; }
        if (PointerLets(source)) { answers.Own(); return; }
        (answers.AnswerAt(source) as UIElement)?.ReleasePointerCaptures();
    }

    // Whether a pointer's press at target goes through (#491, #559's click-time check). On an answer,
    // where the answers are is read first: one moved since the last read (laid out after an update
    // in the same task) holds them, and so does a read that fails; either way this press is dropped.
    // Keys, a gamepad and UI Automation never come here: they act at once.
    internal bool PointerLets(DependencyObject target)
    {
        if (answers.AnswerAt(target) is null) { return true; }
        try
        {
            // Held here as well as by the move's own call: that one holds only a conversation on
            // screen, and this press is on the question whatever the layout says.
            if (answers.Check()) { GuardAnswer(); return false; }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"answers: unreadable as a pointer pressed one ({e.GetType().Name})");
            GuardAnswer();
            return false;
        }
        if (guard.Accepts(pointer: true, DateTimeOffset.UtcNow)) { return true; }
        GuardAnswer();
        return false;
    }

    void OnConversationShifted() => GuardAnswer();

    // For the self-test's failure text only (HoldProbe.Cause): which of this view's methods last held the question, and
    // when, and the last move the watch found. Kept, never read by the app.
    internal (string By, DateTimeOffset At) Guarded { get; private set; } = ("nothing", DateTimeOffset.MinValue);
    internal (AnswerLook? Before, AnswerLook After, DateTimeOffset At)? AnswerMove => answers.Found;

    void GuardAnswer([System.Runtime.CompilerServices.CallerMemberName] string by = "")
    {
        if (questionView is null) { return; }
        Guarded = (by, DateTimeOffset.UtcNow);
        guard.Arm(DateTimeOffset.UtcNow);
        questionView.IsHitTestVisible = false;
        guardTimer ??= NewGuardTimer();
        guardTimer.Interval = guard.Remaining(DateTimeOffset.UtcNow);
        guardTimer.Start();
    }

    Microsoft.UI.Dispatching.DispatcherQueueTimer NewGuardTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += UiCallbacks.Ticks((t, _) =>
        {
            var left = guard.Remaining(DateTimeOffset.UtcNow);
            if (left > TimeSpan.Zero) { t.Interval = left; t.Start(); return; }
            if (questionView is not null) { questionView.IsHitTestVisible = true; }
        });
        return timer;
    }
}