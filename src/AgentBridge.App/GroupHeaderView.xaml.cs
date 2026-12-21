using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// One group header (GroupHeaderView.xaml). The header is a record that is replaced when anything about it changes, so the bindings
// are updated when it is set; pressing it tells the view model, which draws the list again. A header told to take focus (a row
// folded away into its group, G6) takes it once drawn and says why.
public sealed partial class GroupHeaderView : UserControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(GroupHeader), typeof(GroupHeaderView), new PropertyMetadata(null, (d, _) => ((GroupHeaderView)d).Changed()));

    public GroupHeaderView()
    {
        InitializeComponent();
        Loaded += (_, _) => TakeFocus();
        Disclosure.LostFocus += (_, _) => Left();
    }

    public GroupHeader? Header
    {
        get => GetValue(HeaderProperty) as GroupHeader;
        set => SetValue(HeaderProperty, value);
    }

    StatusGlyph NeedsGlyph => StatusGlyph.Needs;

    void Changed()
    {
        Bindings.Update();
        TakeFocus();
    }

    // The button turns itself on a press; a header the filter holds open stays open, so it shows what the header says.
    void OnToggle(object sender, RoutedEventArgs e)
    {
        Header?.Toggle();
        if (Header is { } h) { Disclosure.IsExpanded = h.Expanded; }
    }

    void TakeFocus()
    {
        if (!IsLoaded || Header is not { Focus: not null, Actions: { } actions } h) { return; }
        DispatcherQueue.TryEnqueueGuarded(() =>
        {
            if (!IsLoaded || !ReferenceEquals(Header, h) || !actions.FocusRequested || !Disclosure.Focus(FocusState.Keyboard)) { return; }
            var say = actions.TookFocus();
            Disclosure.StartBringIntoView();
            if (say is { Length: > 0 }) { Say(say); }
        });
    }

    // Focus moved off the header by the person, not by its being drawn again (a header replaced is unloaded, or given a new record).
    void Left()
    {
        if (Header is not { Actions: { } actions } h) { return; }
        DispatcherQueue.TryEnqueueGuarded(() =>
        {
            if (IsLoaded && ReferenceEquals(Header, h) && Disclosure.FocusState == FocusState.Unfocused) { actions.LostFocus(); }
        });
    }

    void Say(string text) =>
        FrameworkElementAutomationPeer.CreatePeerForElement(Disclosure)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, text, "AgentBridgeGroupHeader");

    // Asks for the new name with the New group rules, its own name allowed; Save stays off while the name can't be used, and says why.
    async void OnRename(object sender, RoutedEventArgs e)
    {
        if (Header is not { Actions: { } actions } h) { return; }
        var box = new TextBox { Text = h.Name, AcceptsReturn = false };
        AutomationProperties.SetName(box, "Group name");
        box.SelectAll();
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Rename group", PrimaryButtonText = "Save", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 8, Children = { box, note } },
        };
        void Validate()
        {
            var problem = actions.RenameProblem(box.Text);
            note.Text = problem ?? "";
            dialog.IsPrimaryButtonEnabled = problem is null;
        }
        box.TextChanged += (_, _) => Validate();
        Validate();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || actions.RenameProblem(box.Text) is not null) { return; }
        actions.Rename(box.Text);
    }

    // No session ends, and its rows return to Sessions. A group with rows to move asks first (#6852); an empty one goes at once.
    // Said from the window, as the header goes.
    async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (Header is not { Actions: { } actions } || XamlRoot?.Content is not FrameworkElement root) { return; }
        if (actions.DeleteQuestion() is { } question)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "Delete group", Content = question, PrimaryButtonText = "Delete", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) { return; }
        }
        var said = actions.Delete();
        if (said.Length == 0) { return; }
        FrameworkElementAutomationPeer.CreatePeerForElement(root)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, said, "AgentBridgeGroupHeader");
    }
}
