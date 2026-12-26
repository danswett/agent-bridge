// Compile the production pin hooks without loading WinUI or starting a live UI.
namespace Windows.Foundation
{
    public readonly record struct Point(double X, double Y);
}

namespace Microsoft.UI.Xaml
{
    public class DependencyObject
    {
        public DependencyObject? Parent { get; init; }
    }

    public class UIElement : DependencyObject
    {
        public static readonly object PointerPressedEvent = new();
        public static readonly object PointerWheelChangedEvent = new();
        public static readonly object PointerReleasedEvent = new();
        public static readonly object PointerCanceledEvent = new();
        public static readonly object PointerCaptureLostEvent = new();
        public bool IsLoaded { get; init; } = true;
        public double Top { get; init; } = -100;
        public double Height { get; init; } = 50;
        double? broughtAt;
        public Media.Transform TransformToVisual(UIElement viewport) =>
            new(Top + (broughtAt is { } at && viewport is Controls.ScrollViewer scroll ? at - scroll.VerticalOffset : 0));
        public event Action<UIElement, BringIntoViewRequestedEventArgs>? BringIntoViewRequested;
        public void Bring(UIElement target, double alignment = double.NaN, double offset = 0)
        {
            target.broughtAt = (this as Controls.ScrollViewer)?.VerticalOffset;
            BringIntoViewRequested?.Invoke(this, new(target) { VerticalAlignmentRatio = alignment, VerticalOffset = offset });
        }
    }

    public sealed class BringIntoViewRequestedEventArgs(UIElement target) : EventArgs
    {
        public UIElement TargetElement => target;
        public (double X, double Y, double Height) TargetRect => (0, 0, target.Height);
        public double VerticalAlignmentRatio { get; init; } = double.NaN;
        public double VerticalOffset { get; init; }
    }

    public enum Visibility { Visible, Collapsed }
    public sealed class RoutedEventArgs : EventArgs;

    public class FrameworkElement : UIElement
    {
        public double ActualHeight => Height;
        public string Text { get; set; } = "";
        public object? Content { get; set; }
        public Visibility Visibility { get; set; }
        public Action? Layout { get; set; }
        public void UpdateLayout() => Layout?.Invoke();
    }
}

namespace AgentBridge.App
{
    // The app's guard for timer ticks (UiCallbacks.Ticks): in the harness, the tick itself.
    static class UiCallbacks
    {
        public static EventHandler<object> Ticks(EventHandler<object> tick) => tick;
    }
}

namespace Microsoft.UI.Dispatching
{
    public enum DispatcherQueuePriority { Low }

    public sealed class DispatcherQueue
    {
        readonly Queue<Action> pending = [];
        public bool TryEnqueue(Action action) { pending.Enqueue(action); return true; }
        public bool TryEnqueue(DispatcherQueuePriority priority, Action action) => TryEnqueue(action);
        // The app's guarded posts (UiCallbacks): the harness runs them as posted.
        public bool TryEnqueueGuarded(Action action) => TryEnqueue(action);
        public bool TryEnqueueGuarded(DispatcherQueuePriority priority, Action action) => TryEnqueue(action);
        public List<DispatcherQueueTimer> Timers { get; } = [];
        public DispatcherQueueTimer CreateTimer() { var timer = new DispatcherQueueTimer(); Timers.Add(timer); return timer; }
        public void Drain() { while (pending.TryDequeue(out var action)) { action(); } }
    }

    public sealed class DispatcherQueueTimer
    {
        public TimeSpan Interval { get; set; }
        public bool IsRepeating { get; set; } = true;
        public bool IsRunning { get; private set; }
        public event EventHandler<object>? Tick;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        // Elapses once, as the dispatcher would after Interval: a one-shot timer stops first.
        public void Elapse()
        {
            if (!IsRunning) { return; }
            if (!IsRepeating) { IsRunning = false; }
            Tick?.Invoke(this, new());
        }
    }
}

namespace Microsoft.UI.Input
{
    public sealed class PointerPointProperties { public int MouseWheelDelta { get; init; } }
    public sealed class PointerPoint { public PointerPointProperties Properties { get; init; } = new(); }
}

namespace Microsoft.UI.Xaml.Input
{
    public sealed record Pointer(uint PointerId, bool IsInContact);

    public sealed class PointerRoutedEventArgs(Xaml.DependencyObject source, uint pointer = 1, bool contact = false, int wheel = 0)
    {
        public object OriginalSource => source;
        public Pointer Pointer { get; } = new(pointer, contact);
        public UI.Input.PointerPoint GetCurrentPoint(UIElement? relativeTo) => new() { Properties = new() { MouseWheelDelta = wheel } };
    }

    public delegate void PointerEventHandler(object sender, PointerRoutedEventArgs args);
}

namespace Microsoft.UI.Xaml.Controls
{
    public enum ItemsUpdatingScrollMode { KeepItemsInView, KeepLastItemInView }
    public enum ScrollIntoViewAlignment { Default, Leading }
    public sealed class ItemsStackPanel
    {
        public ItemsUpdatingScrollMode ItemsUpdatingScrollMode { get; set; }
    }

    public sealed class ScrollViewer : UIElement
    {
        readonly List<(object Event, Input.PointerEventHandler Handler, bool HandledToo)> handlers = [];
        public double VerticalOffset { get; set; } = 100;
        public double ScrollableHeight { get; set; } = 200;
        public double ViewportHeight { get; set; } = 100;
        public List<double> Targets { get; } = [];
        public bool AcceptChange { get; set; } = true;

        public void AddHandler(object routedEvent, object handler, bool handledEventsToo) =>
            handlers.Add((routedEvent, (Input.PointerEventHandler)handler, handledEventsToo));

        public void Press(DependencyObject source, uint pointer = 1) => Raise(PointerPressedEvent, source, pointer, true);
        // Positive turns the wheel away from the person (up the conversation), as WinUI reports it.
        public void Wheel(int delta = 120) => Raise(PointerWheelChangedEvent, this, wheel: delta);
        public void EndGesture(string end, uint pointer = 1, bool contact = false) =>
            Raise(end switch { "release" => PointerReleasedEvent, "cancel" => PointerCanceledEvent, _ => PointerCaptureLostEvent }, this, pointer, contact);

        void Raise(object routedEvent, DependencyObject source, uint pointer = 1, bool contact = false, int wheel = 0)
        {
            foreach (var hook in handlers.Where(h => h.Event == routedEvent && h.HandledToo))
            {
                hook.Handler(this, new(source, pointer, contact, wheel));
            }
        }

        public bool ChangeView(double? horizontalOffset, double? verticalOffset, float? zoomFactor, bool disableAnimation)
        {
            if (verticalOffset is { } to) { Targets.Add(to); }
            return AcceptChange;
        }
    }
}

namespace Microsoft.UI.Xaml.Controls.Primitives
{
    public sealed class ScrollBar : UIElement;
}

namespace Microsoft.UI.Xaml.Media
{
    public static class CompositionTarget
    {
        public static event EventHandler<object> Rendering { add { } remove { } }
    }

    public sealed class Transform(double top)
    {
        public Windows.Foundation.Point TransformPoint(Windows.Foundation.Point point) => new(point.X, point.Y + top);
    }

    public static class VisualTreeHelper
    {
        public static DependencyObject? GetParent(DependencyObject node) => node.Parent;
    }
}

namespace AgentBridge.App
{
    public sealed partial class SessionView
    {
        readonly Core.ConversationFollow follow = new();
        readonly ProbeList ConversationList = new();
        readonly bool attached = true;
        readonly List<object> blocks = [];
        Microsoft.UI.Xaml.Controls.ScrollViewer? ConversationScroll { get; } = new();
        bool panning = false;
        bool scrolling;
        double? anchoring;
        double? keyTarget = null;
        double anchorAt;
        int responseAnchors = 0;
        Core.ScrollAnchor? anchor;
        readonly Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue = new();
        readonly Microsoft.UI.Xaml.FrameworkElement HistoryLine = new(), HistoryRetry = new(), HistoryEarlier = new();
        readonly ProbeRows HistoryRows = new();
        readonly Microsoft.UI.Xaml.FrameworkElement HistoryColumn;
        ProbeCard? Card;
        bool IsLoaded => true;

        public SessionView()
        {
            pinEnd = true;
            pinLog = PinLines.Add;
            HistoryColumn = new() { Layout = () =>
            {
                Scroller.ScrollableHeight = MeasuredExtent ?? 100 + historyShown.Count * 100;
                LayoutDuringMeasure?.Invoke();
            } };
            HookConversationInput(Scroller);
        }
        public Microsoft.UI.Xaml.Controls.ScrollViewer Scroller => ConversationScroll!;
        public List<string> PinLines { get; } = [];
        public double? MeasuredExtent { get; set; }
        public Action? LayoutDuringMeasure { get; set; }
        public bool Pinned => pinEnd;
        public Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode NativeMode =>
            ((Microsoft.UI.Xaml.Controls.ItemsStackPanel)ConversationList.ItemsPanelRoot).ItemsUpdatingScrollMode;
        public bool IsScrolling => scrolling;
        public int Releases => pinReleases;
        public double AnchorAt => anchorAt;
        public bool HistoryEnd => HistoryAtEnd();
        public Core.ConversationFollow FollowState => follow;
        public void ResetSessionForProbe() => ResetScrollbarGestures();
        public void Follow() => FollowPinnedEnd();
        public void Moved(double offset, bool final = true) { Scroller.VerticalOffset = offset; PinViewChanged(Scroller, final); if (final) { anchoring = null; } }
        public void LayoutForProbe(Action layout) => DuringConversationLayout(() => { layout(); return 0; });
        public void Scrolling(double? correction = null) { scrolling = true; anchoring = correction; }
        public void StopScrolling() { scrolling = false; CompleteNavigation(); }
        public bool HasAnchor => anchor is not null;
        public int ShownCount => historyShown.Count;
        public bool HistoryDrawing => historyDraw?.IsRunning == true;
        public void FirstFrameForProbe() => historyFirstFrame?.Invoke(this, new());
        public void DrawEarlierForProbe() => DrawEarlier();
        public void KeepPlaceOfTurnForProbe(string id, double top) { KeepPlace(false, Scroller.VerticalOffset, (id, top)); DrainForProbe(); }
        public void RealizeRowsForProbe(Func<int, Microsoft.UI.Xaml.UIElement?> realize) => HistoryRows.Realize = realize;
        public void ProgrammaticBringForProbe(Microsoft.UI.Xaml.UIElement target, double alignment) => ScrollProgrammatically(() => Scroller.Bring(target, alignment));
        public void AnchorForProbe(double to) => Anchoring(Scroller, to);
        public void TakeAnchorForProbe(double top) { anchor = new(0, top); anchorAt = Scroller.VerticalOffset; anchorHeld = false; }
        public void LaidOutForProbe(bool widthChanged = false) => KeepAnchoredBlock(widthChanged);
        public bool TryWidthAnchorForProbe() => KeepAnchoredBlock(widthChanged: true);
        // What the app runs a turn after every layout: the end if it is followed, else the block at the top edge.
        public void AfterLayoutForProbe() => CorrectAfterLayout();
        public void LayoutEventForProbe() => OnConversationLaidOut(null, null!);
        public double BlockTopForProbe { set => ConversationList.BlockTop = value; }
        public void DrainForProbe() => DispatcherQueue.Drain();
        public Microsoft.UI.Dispatching.DispatcherQueueTimer DispatcherTimersForProbe => DispatcherQueue.Timers[^1];
        public void LapseWheelForProbe() { foreach (var timer in DispatcherQueue.Timers.Where(t => t.Interval == WheelStart).ToList()) { timer.Elapse(); } }
        public void KeepPlaceForProbe() => KeepPlace(false, Scroller.VerticalOffset);
        public void ReplyForProbe() => KeepPlace(HistoryAtEnd(), Scroller.VerticalOffset);
        // A new reply arrived whole: its first block drawn at `top` in the viewport, or not laid out at all (null).
        public void ArrivalForProbe(double? top)
        {
            if (blocks.Count == 0) { blocks.Add(new object()); }
            (ConversationList.Available, ConversationList.BlockTop) = (top is not null, top ?? 0);
            KeepPlace(HistoryAtEnd(), Scroller.VerticalOffset, arrived: true);
            DrainForProbe();
        }
        public int LedToStartForProbe => ConversationList.Led.Count;
        // A reply grew to `extent` while its first block was drawn at `top` in the viewport, as ShowResponse sees it (#7937).
        public void GrowForProbe(double top, double extent)
        {
            if (blocks.Count == 0) { blocks.Add(new object()); }
            (ConversationList.Available, ConversationList.BlockTop) = (true, top);
            var atEnd = HistoryAtEnd();
            var startShown = (atEnd || pinEnd) && ReplyStartShown();
            MeasuredExtent = Scroller.ScrollableHeight = extent;
            KeepPlace(atEnd, Scroller.VerticalOffset, arrived: startShown);
            DrainForProbe();
        }
        public void GestureForProbe(string gesture)
        {
            panning = gesture == "pan";
            scrolling = gesture == "scroll";
            keyTarget = gesture == "key" ? 50 : null;
        }
        public void DetachForProbe() => UnwatchHistory();
        public void SwitchForProbe()
        {
            Card = new("next", Card!.Stored);
            follow.Reset();
            WatchHistory();
            Scroller.VerticalOffset = 0;
        }
        public void PrepareHistoryForProbe(int olderTurns = 0)
        {
            var connection = new Core.HostConnection(
                _ => Task.FromException<AgentBridge.Local.LocalChannel>(new InvalidOperationException("Offline probe cannot connect.")),
                new LockedDispatcher());
            var stored = new Core.SessionHistory(connection, "probe");
            for (var i = olderTurns; i > 0; i--) { stored.AddLive(new() { Id = $"older{i}", At = default, Prompt = new() { Text = $"Older prompt {i}" } }); }
            stored.AddLive(new() { Id = "older", At = default, Prompt = new() { Text = "Older prompt" } });
            stored.AddLive(new() { Id = "newer", At = default, Prompt = new() { Text = "Newer prompt" } });
            Card = new("probe", stored);
            Scroller.VerticalOffset = Scroller.ScrollableHeight;
            WatchHistory();
            DrainForProbe();
            Scroller.Targets.Clear();
        }
        public void ObserveHistoryForProbe(Action changed) => historyShown.CollectionChanged += (_, _) => changed();
        public void AppendHistoryForProbe() => Card!.Stored!.AddLive(new() { Id = "latest", At = default, Prompt = new() { Text = "Latest prompt" } });
        static double Top(Microsoft.UI.Xaml.UIElement element, Microsoft.UI.Xaml.UIElement viewport) => element.Top;
        sealed record ProbeCard(string Id, Core.SessionHistory? Stored, string? UserMessage = null)
        {
            public ProbeRow? Row { get; init; }
            public Protocol.Session Session { get; set; } = Make.Session(Id);
            public string? LiveTurn => Session.Activity.Turn;
            public bool ResponseTruncated => Session.Activity.ResponseTruncated == true;
            public string? MachineNameOf(string id) => null;
            public int MachineNames => 0;
            public ProbeDelegates Delegates { get; } = new();
        }
        sealed class ProbeDelegates
        {
            public Core.DelegateLines? GapAfter(string id) => null;
            public void Place(IReadOnlyList<Core.TurnMark> marks, string? liveTurn, bool start, IReadOnlyCollection<string>? retained = null) { }
        }
        sealed record ProbeRow(string Key);
        sealed class ProbeList : Microsoft.UI.Xaml.FrameworkElement
        {
            public object ItemsPanelRoot { get; } = new Microsoft.UI.Xaml.Controls.ItemsStackPanel();
            public bool Available = true;
            public double BlockTop { get; set; } = 40;
            public object? ContainerFromIndex(int index) => Available ? new Microsoft.UI.Xaml.FrameworkElement { Top = BlockTop } : null;
            public void ScrollIntoView(object item) => Scrolled?.Invoke();
            public List<object> Led { get; } = [];
            public void ScrollIntoView(object item, Microsoft.UI.Xaml.Controls.ScrollIntoViewAlignment alignment) { Led.Add(item); Scrolled?.Invoke(); }
            public Action? Scrolled { get; set; }
        }
        sealed class ProbeRows
        {
            public Func<int, Microsoft.UI.Xaml.UIElement?>? Realize { get; set; }
            public Microsoft.UI.Xaml.UIElement? TryGetElement(int index) => Realize?.Invoke(index);
            public Microsoft.UI.Xaml.UIElement? GetOrCreateElement(int index) => Realize?.Invoke(index);
        }
    }

    static class Ui
    {
        public static Microsoft.UI.Xaml.Visibility Show(bool visible) =>
            visible ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }
}
