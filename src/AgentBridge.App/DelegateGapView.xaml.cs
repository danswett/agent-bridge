using System.ComponentModel;
using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

// The delegate lines in one gap between earlier messages, or Earlier (DelegateGapView.xaml). A name opens its delegate and
// "N more" names the rest, as the live lines do: both are the session view's.
public sealed partial class DelegateGapView : UserControl
{
    public static readonly DependencyProperty LinesProperty = DependencyProperty.Register(
        nameof(Lines), typeof(DelegateLines), typeof(DelegateGapView), new PropertyMetadata(null, (d, e) => ((DelegateGapView)d).Changed(e.OldValue as DelegateLines)));

    bool shownOpen;

    public DelegateGapView()
    {
        InitializeComponent();
        Loaded += (_, _) => Watch(true);
        Unloaded += (_, _) => Watch(false);
    }

    public DelegateLines? Lines
    {
        get => GetValue(LinesProperty) as DelegateLines;
        set => SetValue(LinesProperty, value);
    }

    // Each gap's, and its button's and link's, from the message it follows, unique in the window
    // (§9.1 A2): repeated on every earlier message, so never shared.
    public static string Id(bool earlier, string turnId) => earlier ? "DelegatesEarlier" : $"DelegateGap:{turnId}";
    public static string ToggleId(bool earlier, string turnId) => $"{Id(earlier, turnId)}:Toggle";
    public static string WorkingId(bool earlier, string turnId) => $"{Id(earlier, turnId)}:Working";

    void Changed(DelegateLines? old)
    {
        if (old is not null) { old.PropertyChanged -= OnLines; }
        if (IsLoaded) { Watch(true); }
        Bindings.Update();
    }

    // Watched only while drawn, so a gap the card keeps doesn't keep a row the history let go.
    void Watch(bool on)
    {
        if (Lines is not { } l) { return; }
        l.PropertyChanged -= OnLines;
        if (!on) { return; }
        l.PropertyChanged += OnLines;
        shownOpen = l.Open;
        Motion.Turn(Chevron, "Disclosure", shownOpen, instant: true);
    }

    void OnLines(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(DelegateLines.HasFold) or nameof(DelegateLines.HasFoldLink)) { KeepFocus(); }
        if (Lines is not { } l || l.Open == shownOpen) { return; }
        shownOpen = l.Open;
        Motion.Turn(Chevron, "Disclosure", shownOpen);
        if (shownOpen) { Motion.Enter(Rule, "Disclosure", new System.Numerics.Vector2(0, -1)); }
        else { Motion.Settle(Rule); }
    }

    // Focus on this gap's fold button or "still working" link as that link goes (§9.1 A4), as the
    // live fold's: to its own button while the fold stays, else to its first delegate's name.
    void KeepFocus()
    {
        if (Lines is not { } l || XamlRoot is null) { return; }
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (!ReferenceEquals(focused, Toggle) && !ReferenceEquals(focused, Working)) { return; }
        var to = l.FocusAfterChange(ReferenceEquals(focused, Toggle));
        if (to == FoldFocus.Stay) { return; }
        var view = View();
        DispatcherQueue.TryEnqueueGuarded(() =>
        {
            if (to == FoldFocus.Toggle) { Toggle.Focus(FocusState.Programmatic); }
            else { FirstNameOrPlace(view)?.Focus(FocusState.Programmatic); }
        });
    }

    // The same, as the framework moves focus off a control it has hidden.
    internal bool Redirect(GettingFocusEventArgs e)
    {
        if (Lines is not { } l) { return false; }
        var from = e.OldFocusedElement;
        if (!ReferenceEquals(from, Toggle) && !ReferenceEquals(from, Working)) { return false; }
        return l.FocusAfterChange(ReferenceEquals(from, Toggle)) switch
        {
            FoldFocus.Toggle => ReferenceEquals(e.NewFocusedElement, Toggle) || e.TrySetNewFocusedElement(Toggle),
            FoldFocus.FirstName => FirstNameOrPlace(View()) is { } first && e.TrySetNewFocusedElement(first),
            _ => false,
        };
    }

    // With no name left in the gap (Earlier emptied as history loaded), focus goes where the
    // delegates are listed, as the live fold's does, rather than be left with nothing (#9577). The
    // view is found before the gap can leave the tree.
    Control? FirstNameOrPlace(SessionView? view) => SessionView.FirstDelegateLink(Rule) ?? view?.DelegatesPlace();

    SessionView? View()
    {
        DependencyObject? node = this;
        while (node is not null and not SessionView) { node = VisualTreeHelper.GetParent(node); }
        return node as SessionView;
    }

    void OnDelegateEvent(object sender, RoutedEventArgs e) => View()?.OnDelegateEvent(sender, e);

    void OnDelegateMore(object sender, RoutedEventArgs e) => View()?.OnDelegateMore(sender, e);
}
