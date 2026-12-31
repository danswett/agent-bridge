using System.Collections.Specialized;
using System.ComponentModel;
using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace AgentBridge.App;

// A card's pending question (pwa/js/ui/question-view.js): its message, then either the answer
// controls or why it can only be answered at the machine. A single-choice question answers on a
// click; Other opens a box; forms have one control per field; Ctrl+Enter sends. Built in code:
// the shape depends on the question's fields.
public sealed class QuestionView : StackPanel
{
    readonly QuestionViewModel vm;
    readonly Action<bool> editing;
    readonly List<Action> refreshers = [];
    readonly List<(INotifyPropertyChanged Source, PropertyChangedEventHandler Handler)> subscriptions = [];
    // The answer's receipt (ui.md §6.4, §6.5, #600, #617): words only, for an exception or "You
    // answered", a polite live region that hears every stage, in a row that keeps its place from
    // Send to the outcome. The ring and the check are the button's own.
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly Grid receipt = new();
    // Drawn clear and unheard under the words: the room the longest outcome needs at this width
    // (QuestionViewModel.Room), kept from Send so neither a stage nor the outcome moves what is below.
    readonly TextBlock room = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0, IsHitTestVisible = false };
    readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly Button resend = new() { Content = "Send again" };
    readonly TextBlock waiting = new() { TextWrapping = TextWrapping.Wrap };
    Button? send;

    // heading: who asks (ui.md §6.4, "Main agent asks" or "<delegate> asks"), in place of the
    // question's own Waiting on you or Permission requested.
    readonly TextBlock head;
    // The heading as where keyboard focus lands when the session is opened for its question (a
    // toast, Needs you): the question read first, its answers a Tab away. On the first control
    // instead, an approval's Approve once, the next Enter or Space answered it before the person
    // had read the command (#484). A tab stop only while it has focus, so Tab and Shift+Tab pass
    // over it otherwise; named, and a heading, for a screen reader.
    readonly ContentControl headFocus;

    // Who asks, again: a delegate's name can arrive after its question (S1's subagents list).
    public string Heading
    {
        get => head.Text;
        set
        {
            head.Text = value;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(headFocus, value);
        }
    }

    // Keyboard focus on the question's heading (#484): never on one of its answers.
    public bool FocusHeading(FocusState state)
    {
        headFocus.IsTabStop = true;
        if (headFocus.Focus(state)) { return true; }
        headFocus.IsTabStop = false;
        return false;
    }

    internal Control HeadingTarget => headFocus;

    // acted: the person activated one of its controls (a click, a key, UI Automation), as the control
    // acts: what the question lays out next is theirs (SessionView's AnswerWatch.Own). Called as the
    // click happens, not as the pointer went down: a press held longer than a frame or two, or Space
    // held down, acts only on release.
    public QuestionView(QuestionViewModel vm, Action<bool> editing, string? heading = null, Action? acted = null)
    {
        this.vm = vm;
        this.editing = editing;
        this.acted = acted;
        Spacing = 8;
        Padding = new Thickness(12);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        BorderBrush = Ui.Brush("AbNeeds");
        AutomationId(this, "Question");

        head = new TextBlock { Text = heading ?? vm.Heading, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("AbNeedsHead") };
        headFocus = new ContentControl { Content = head, IsTabStop = false, UseSystemFocusVisuals = true, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties(headFocus, head.Text, "QuestionHeading");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(headFocus, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
        headFocus.LostFocus += (_, _) => headFocus.IsTabStop = false;
        Children.Add(headFocus);
        waiting.Foreground = Ui.Brush("AbNeedsText");
        AutomationId(waiting, "PermissionsWaiting");
        Children.Add(waiting);
        // What its escapes stand for, above its text (ui.md §6.4): an escape can be read past while its
        // character still acts.
        foreach (var note in vm.Notes)
        {
            Children.Add(new TextBlock { Text = note, Style = Muted(), TextWrapping = TextWrapping.Wrap });
        }
        Children.Add(new MarkdownView { Approval = vm.Approval, Markdown = vm.Message });
        // The call Approve once lets run, drawn as written (P9a): Approve names exactly this text.
        if (vm.Input is { } input)
        {
            var label = new TextBlock { Text = "It runs:", Style = Muted(), TextWrapping = TextWrapping.Wrap };
            AutomationId(label, "QuestionInputLabel");
            Children.Add(label);
            foreach (var note in vm.InputNotes)
            {
                Children.Add(new TextBlock { Text = note, Style = Muted(), TextWrapping = TextWrapping.Wrap });
            }
            var block = new MarkdownView { Approval = true, Markdown = input };
            AutomationId(block, "QuestionInput");
            Children.Add(block);
        }

        if (!vm.Answerable)
        {
            var note = new TextBlock { Text = vm.ReadOnlyNote, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("AbNeedsText") };
            Children.Add(note);
            if (vm.AtMachineExplanation is { } explanation)
            {
                var line = new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("AbNeedsText") };
                void Ink() => note.Foreground = line.Foreground = Ui.ThemedBrush("AbNeedsText", line.ActualTheme);
                line.Loaded += (_, _) => Ink();
                line.ActualThemeChanged += (_, _) => Ink();
                AutomationId(line, "AtMachineExplanation");
                Children.Add(line);
            }
            if (vm.ShowReadOnlyFields)
            {
                foreach (var f in vm.Fields)
                {
                    var options = string.Join(", ", f.Options.Select(o => o.Label));
                    Children.Add(new TextBlock { Text = options.Length > 0 ? $"{f.Label}: {options}" : f.Label, Style = Muted(), TextWrapping = TextWrapping.Wrap });
                }
            }
        }
        else if (vm.Fields.Count == 0) { FreeText(); }
        else if (vm.Tap) { Tap(vm.Fields[0]); }
        else { Form(); }

        if (vm.Answerable)
        {
            error.Foreground = Ui.Brush("AbDangerText");
            Acting(resend).Click += (_, _) => vm.Resend();
            AutomationId(resend, "Resend");
            var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (send is not null) { footer.Children.Add(send); }
            footer.Children.Add(resend);
            Children.Add(footer);
            Children.Add(error);
            room.Text = vm.StatusRoom;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(room, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            receipt.Children.Add(room);
            receipt.Children.Add(status);
            Children.Add(receipt);
        }

        Watch(vm, Refresh);
        vm.EscapedConfirmRequested += OnEscapedConfirm;
        Refresh();
        drawn = true;
    }

    readonly Action? acted;

    T Acting<T>(T b) where T : ButtonBase
    {
        b.Click += (_, _) => acted?.Invoke();
        return b;
    }

    void OnEscapedConfirm() => _ = ConfirmEscapedAsync();

    // The confirmation sheet for an approval the host escaped anything in (#803, ui.md §6.4,
    // "Escaped approvals"): the escaped command in full, the warning, and the confirm at the end of
    // the command, held a second after the end is first shown. Cancel is the default and the Escape
    // action, and sends nothing.
    async Task ConfirmEscapedAsync()
    {
        if (XamlRoot is null || vm.Question.Escaped is not { } escaped) { return; }
        var marks = escaped.Marks;
        var content = new StackPanel { Spacing = 8 };
        var where = string.Join(" on ", new[] { vm.SessionTitle, vm.MachineName }.Where(s => !string.IsNullOrEmpty(s)));
        if (where.Length > 0) { content.Children.Add(new TextBlock { Text = where, Style = Muted(), TextWrapping = TextWrapping.Wrap }); }
        var warnings = EscapedApprovalView.Warnings(vm.Question.Message, marks);
        var warning = new StackPanel { Spacing = 4, Padding = new Thickness(12), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = Ui.Brush("AbNeeds") };
        foreach (var line in warnings) { warning.Children.Add(Boxed(line, null)); }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(warning, string.Join(" ", warnings));
        content.Children.Add(warning);
        var hint = new TextBlock { Text = EscapedApprovalView.ScrollHint, Style = Muted() };
        content.Children.Add(hint);
        var command = Boxed(vm.Question.Message, marks);
        AutomationId(command, "EscapedCommand");
        var confirm = new Button { Content = EscapedApprovalView.ConfirmLabel, IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 48, Margin = new Thickness(0, 16, 0, 0) };
        AutomationProperties(confirm, EscapedApprovalView.ConfirmName, "ConfirmEscaped");
        var announce = new TextBlock { Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(announce, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var problem = new TextBlock { Foreground = Ui.Brush("AbDangerText"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var inner = new StackPanel { Spacing = 4 };
        inner.Children.Add(command);
        // The Input Approve names (inputShown), in the scrolled text read to the end (#8516 review).
        foreach (var part in vm.EscapedSheetInput)
        {
            if (!part.Call) { inner.Children.Add(new TextBlock { Text = part.Text, Style = Muted(), TextWrapping = TextWrapping.Wrap }); continue; }
            var call = new MarkdownView { Approval = true, Markdown = part.Text };
            AutomationId(call, "EscapedInput");
            inner.Children.Add(call);
        }
        inner.Children.Add(confirm);
        inner.Children.Add(problem);
        var scroll = new ScrollViewer { Content = inner, MaxHeight = 360, IsTabStop = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroll, "The command, escaped");
        content.Children.Add(scroll);
        content.Children.Add(announce);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = EscapedApprovalView.Title,
            Content = content,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        // The confirm waits until the end of the command has been shown, then a moment more.
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
        void Seen()
        {
            if (timer is not null) { return; }
            hint.Visibility = Visibility.Collapsed;
            timer = DispatcherQueue.CreateTimer();
            timer.Interval = EscapedApprovalView.ConfirmDelay;
            timer.IsRepeating = false;
            timer.Tick += UiCallbacks.Ticks((_, _) =>
            {
                confirm.IsEnabled = true;
                announce.Text = EscapedApprovalView.Available;
                announce.Visibility = Visibility.Visible;
                // A live region's new text is read only when the change is raised (#836 review), as
                // LaunchView's Announce does, once the text is laid out.
                DispatcherQueue.TryEnqueueGuarded(() => Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(announce)?.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged));
            });
            timer.Start();
        }
        void Look() { if (scroll.ScrollableHeight <= 0 || scroll.VerticalOffset >= scroll.ScrollableHeight - 1) { Seen(); } }
        scroll.ViewChanged += (_, _) => Look();
        scroll.Loaded += (_, _) => Look();
        Acting(confirm).Click += (_, _) =>
        {
            confirm.IsEnabled = false;
            if (vm.ConfirmEscaped() is { } why)
            {
                problem.Text = why;
                problem.Visibility = Visibility.Visible;
                // Pressed again, it checks afresh: the Try again once the machine is back.
                confirm.IsEnabled = true;
                return;
            }
            dialog.Hide();
        };
        await dialog.ShowAsync();
        timer?.Stop();
    }

    // Text with the host's own escapes boxed (marks), or, with no marks, every \uXXXX code in it
    // boxed (the warning's own sentences): the code face, a 1 px outline in the Danger role, a 2 px
    // radius, 2 px side padding, no fill. Left to right, read in the order it runs.
    static RichTextBlock Boxed(string text, IReadOnlyList<IReadOnlyList<int>>? marks)
    {
        var block = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FlowDirection = FlowDirection.LeftToRight, TextReadingOrder = TextReadingOrder.UseFlowDirection };
        var mono = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["MonoFontFamily"];
        if (marks is not null) { block.FontFamily = mono; }
        var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
        IEnumerable<EscapedApprovalView.Piece> pieces = marks is not null ? EscapedApprovalView.Segments(text, marks) : Codes(text);
        foreach (var piece in pieces)
        {
            if (!piece.Mark) { paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = piece.Text }); continue; }
            foreach (var part in EscapedApprovalView.Pieces(piece.Text))
            {
                // Every character drawn: what in a mark is not an escape is plain text (#836 review).
                if (!part.Token) { paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = part.Text }); continue; }
                var token = part.Text;
                var label = new TextBlock { Text = token, FontFamily = mono };
                var box = new Border { Child = label, BorderThickness = new Thickness(1), BorderBrush = Ui.Brush("AbDanger"), CornerRadius = new CornerRadius(2), Padding = new Thickness(2, 0, 2, 0) };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, EscapedApprovalView.Describe(token));
                paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.InlineUIContainer { Child = box });
            }
        }
        block.Blocks.Add(paragraph);
        return block;
    }

    static IEnumerable<EscapedApprovalView.Piece> Codes(string text)
    {
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\\u[0-9A-F]{4}"))
        {
            if (m.Index > at) { yield return new(text[at..m.Index], false); }
            yield return new(m.Value, true);
            at = m.Index + m.Length;
        }
        if (at < text.Length) { yield return new(text[at..], false); }
    }

    // Past the first draw: what changes from here is news (an answer's outcome).
    bool drawn;
    // What the receipt last told a screen reader.
    string announced = "";

    // The card let go of this question; the view stops following it.
    public void Detach()
    {
        vm.EscapedConfirmRequested -= OnEscapedConfirm;
        foreach (var (s, h) in subscriptions) { s.PropertyChanged -= h; }
        subscriptions.Clear();
        foreach (var u in unwatch) { u(); }
        unwatch.Clear();
    }

    readonly List<Action> unwatch = [];

    void Watch(INotifyPropertyChanged source, Action changed)
    {
        PropertyChangedEventHandler h = (_, _) => changed();
        source.PropertyChanged += h;
        subscriptions.Add((source, h));
    }

    void Refresh()
    {
        waiting.Text = vm.Queue ?? "";
        waiting.Visibility = Ui.Show(vm.Queue is not null);
        // Each change of its words fades in (ui.md §5.3, Send and Answer); under reduced motion
        // Motion makes that the cross-fade alone.
        var fade = drawn && vm.StatusText.Length > 0 && vm.StatusText != status.Text;
        status.Text = vm.StatusText;
        ReceiptMarkView.SetTone(status, vm.StatusTone);
        receipt.Visibility = Ui.Show(vm.StatusText.Length > 0 || vm.InFlight);
        if (fade) { Motion.Enter(status, "Acknowledge"); }
        // Heard as it changes, not as the card is first drawn with what was said before.
        if (vm.Announcement != announced)
        {
            announced = vm.Announcement;
            if (drawn)
            {
                ReceiptMarkView.SetUrgent(status, vm.AnnouncementUrgent);
                ReceiptMarkView.SetAnnouncement(status, announced);
            }
        }
        error.Text = vm.Error ?? "";
        error.Visibility = Ui.Show(vm.HasError);
        resend.Visibility = Ui.Show(vm.ShowResend);
        if (send is not null)
        {
            send.Visibility = Ui.Show(vm.ShowSend);
            // The ring, then the check, on Send, unless one of the options sent it; Send keeps its
            // look while it shows them (ui.md §6.5), and vm.Send does nothing unless CanAnswer.
            var mine = !(vm.Tap && vm.Fields is [var tapped, ..] && tapped.Options.Any(o => o.Value == vm.SentValue));
            send.IsEnabled = !vm.Uploading && (vm.CanAnswer || (mine && (vm.InFlight || vm.SendCheck)));
            Ring(send, mine && vm.InFlight, mine && vm.SendCheck, vm.StatusMark == ReceiptMark.Still);
        }
        foreach (var r in refreshers) { r(); }
    }

    void FreeText()
    {
        var box = Box("Type your answer", multiline: true);
        box.Text = vm.FreeText;
        box.TextChanged += (_, _) => vm.FreeText = box.Text;
        AutomationId(box, "AnswerText");
        Children.Add(box);
        Attach();
        send = SendButton();
    }

    // Files with the answer (#695 S3, placement on #695): the paperclip on the free-text row, the
    // chosen files as chips above Send, each with Remove. Send waits while they upload.
    void Attach()
    {
        if (vm.Host is null) { return; }
        var clip = new Button { Content = new ContentControl { Style = (Style)Application.Current.Resources["AbIconAttach"], Width = 16, Height = 16 }, MinHeight = 32, MinWidth = 44 };
        AutomationProperties(clip, "Attach files", "AnswerAttach");
        ToolTipService.SetToolTip(clip, "Attach files");
        clip.Click += async (_, _) => await PickAsync();
        Children.Add(clip);
        var chips = new StackPanel { Spacing = 4 };
        AutomationId(chips, "AnswerFiles");
        Children.Add(chips);
        void Chips()
        {
            chips.Children.Clear();
            foreach (var f in vm.Attachments)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var name = new TextBlock { Text = f.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
                ToolTipService.SetToolTip(name, f.Name);
                var size = new TextBlock { Text = f.SizeText, Style = Muted(), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(size, 1);
                var remove = new Button { Content = "Remove", MinHeight = 32, Padding = new Thickness(8, 2, 8, 2), IsEnabled = !vm.InFlight };
                Grid.SetColumn(remove, 2);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, SessionView.RemoveName(f.Name));
                remove.Click += (_, _) => vm.Remove(f);
                row.Children.Add(name);
                row.Children.Add(size);
                row.Children.Add(remove);
                chips.Children.Add(row);
            }
        }
        NotifyCollectionChangedEventHandler h = (_, _) => Chips();
        vm.Attachments.CollectionChanged += h;
        unwatch.Add(() => vm.Attachments.CollectionChanged -= h);
        var inFlight = vm.InFlight;
        refreshers.Add(() =>
        {
            clip.Visibility = Ui.Show(vm.ShowAttach);
            clip.IsEnabled = !vm.InFlight;
            chips.Visibility = Ui.Show(vm.Attachments.Count > 0);
            if (inFlight != vm.InFlight) { inFlight = vm.InFlight; Chips(); }
        });
        Chips();
    }

    async Task PickAsync()
    {
        using var ingesting = vm.Ingesting();
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.CurrentHandle);
            picker.FileTypeFilter.Add("*");
            foreach (var file in await picker.PickMultipleFilesAsync())
            {
                try
                {
                    var size = (long)(await file.GetBasicPropertiesAsync()).Size;
                    // Only a picture can be made small enough; anything else over the limit is not read.
                    if (size > (file.ContentType.StartsWith("image/", StringComparison.Ordinal) ? MostRead : AttachmentLimits.Bytes)) { vm.Refuse(file.Name, size); continue; }
                    var buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
                    await vm.AddAsync(file.Name, file.ContentType, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(buffer));
                }
                catch (Exception e) when (Unreadable(e)) { vm.Unreadable(file.Name); }
            }
        }
        catch (Exception e) when (Unreadable(e)) { vm.Unreadable("the chosen file"); }
    }

    const long MostRead = 32 * 1024 * 1024;
    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException;

    // One click answers. Recommended first, allow and deny coloured on an approval.
    void Tap(FieldViewModel f)
    {
        var panel = new StackPanel { Spacing = 6 };
        var escaped = vm.EscapedMode;
        // Other the agent offers and this machine cannot send yet (#908): the reason is the
        // choices' description, read with each of them, and said under them.
        var unavailable = f.OtherUnavailable;
        if (unavailable is not null) { HelpText(panel, unavailable); }
        foreach (var o in f.Options)
        {
            // Approve once on an approval the host escaped anything in opens the sheet, or is not
            // offered here at all, its reason in its place (#803).
            if (escaped is not null && o.Value == "approve" && escaped != "confirm") { continue; }
            var opens = escaped == "confirm" && o.Value == "approve";
            var shown = opens ? EscapedApprovalView.ApproveLabel : o.Label;
            var b = new OptionButton { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var label = new TextBlock { Text = shown, TextWrapping = TextWrapping.Wrap };
            b.Content = WithRing(label, trailing: true);
            if (o.Recommended || (vm.Approval && o.Tone == "allow")) { b.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; }
            if (vm.Approval && o.Tone == "deny") { b.Foreground = Ui.Brush("AbDangerText"); }
            AutomationProperties(b, shown, $"Option:{o.Value}");
            if (unavailable is not null) { HelpText(b, unavailable); }
            // Choose changes the selection first, so only while the question can be answered.
            Acting(b).Click += (_, _) => { if (vm.CanAnswer) { vm.Choose(o); } };
            refreshers.Add(() =>
            {
                var sent = vm.SentValue == o.Value;
                // Tap to answer (ui.md §6.5): the tapped option is the control that sent it, so it
                // keeps full opacity, with its ring and then its check, while the others are disabled,
                // and stays pressed after: a stale or unconfirmed answer may have been typed, and is the
                // prompt's one attempt. Busy or refused typed nothing, so all are enabled again, none
                // pressed (QuestionViewModel.CanAnswer, SentValue). A press on it does nothing (Click).
                b.IsEnabled = vm.CanAnswer || sent;
                // Heard as pressed, as it is drawn (OptionButton): an enabled button that does nothing otherwise.
                b.Pressed = sent;
                // Its ring and check say it goes; the ✓ marks which option went once they are done.
                label.Text = sent && !vm.InFlight && !vm.SendCheck ? $"✓ {shown}" : shown;
                Ring(b, sent && vm.InFlight, sent && vm.SendCheck, vm.StatusMark == ReceiptMark.Still);
            });
            panel.Children.Add(b);
        }
        Children.Add(panel);
        if (vm.EscapedWhy is { } why)
        {
            var reason = new TextBlock { Text = why, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("AbNeedsText") };
            AutomationId(reason, "EscapedWhy");
            Children.Add(reason);
            if (escaped == "device")
            {
                Children.Add(new Expander
                {
                    Header = "How to approve a device",
                    Content = new TextBlock { Text = QuestionViewModel.EscapedHelp, TextWrapping = TextWrapping.Wrap },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                });
            }
        }
        if (unavailable is not null)
        {
            // Shown as the agent offers it, its label unchanged, and never pressable.
            var shown = new ToggleButton { Content = "Other…", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            AutomationProperties(shown, "Other", "OtherUnavailable");
            HelpText(shown, unavailable);
            panel.Children.Add(shown);
            var note = new TextBlock { Text = unavailable, Style = Muted(), TextWrapping = TextWrapping.Wrap };
            AutomationId(note, "OtherUnavailableNote");
            Children.Add(note);
            return;
        }
        if (!f.AllowOther) { return; }

        var other = new ToggleButton { Content = "Other…", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        AutomationProperties(other, "Other", "Other");
        Acting(other).Click += (_, _) => vm.ToggleOther();
        panel.Children.Add(other);
        var box = Box("Type your own answer", multiline: false);
        box.Text = f.OtherText;
        box.TextChanged += (_, _) => f.OtherText = box.Text;
        AutomationId(box, "OtherText");
        Children.Add(box);
        send = SendButton();
        refreshers.Add(() =>
        {
            other.IsChecked = vm.OtherOpen;
            other.IsEnabled = vm.CanAnswer;
            box.Visibility = Ui.Show(vm.OtherOpen);
        });
    }

    void Form()
    {
        foreach (var f in vm.Fields)
        {
            var field = new StackPanel { Spacing = 4 };
            field.Children.Add(new TextBlock
            {
                Text = f.Required ? $"{f.Label} (required)" : f.Label,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrEmpty(f.Description)) { field.Children.Add(new TextBlock { Text = f.Description, Style = Muted(), TextWrapping = TextWrapping.Wrap }); }
            field.Children.Add(new TextBlock { Text = f.TypeLabel, Style = Muted(), FontSize = 12 });
            field.Children.Add(Control(f));
            var frame = new Border { Child = field, BorderThickness = new Thickness(0, 0, 0, 0), Padding = new Thickness(0, 2, 0, 2) };
            Watch(f, () => FieldInvalid(frame, f));
            FieldInvalid(frame, f);
            Children.Add(frame);
        }
        if (vm.Fields is [{ Type: FieldType.Text }]) { Attach(); }
        send = SendButton();
    }

    // The bar sits in the gutter to the field's left, pulled out by a margin as wide as it and its
    // padding: the field's own controls stay where they are, invalid or not. Pushing them right
    // moved the next field's box under the pointer as a second Send marked it, which the answer
    // guard (#491) held as a move, dropping the person's click into it.
    static void FieldInvalid(Border frame, FieldViewModel f)
    {
        frame.BorderThickness = new Thickness(f.Invalid ? 2 : 0, 0, 0, 0);
        frame.BorderBrush = Ui.Brush("AbDanger");
        frame.Padding = new Thickness(f.Invalid ? 8 : 0, 2, 0, 2);
        frame.Margin = new Thickness(f.Invalid ? -10 : 0, 0, 0, 0);
    }

    UIElement Control(FieldViewModel f)
    {
        switch (f.Type)
        {
            case FieldType.Choice:
            case FieldType.Multi:
                {
                    var panel = new StackPanel { Spacing = 2 };
                    var group = $"{vm.Id}:{f.Name}";
                    foreach (var o in f.Options)
                    {
                        var choice = Acting<ToggleButton>(f.Type == FieldType.Choice ? new RadioButton { GroupName = group } : new CheckBox());
                        choice.Content = new TextBlock { Text = o.Label, TextWrapping = TextWrapping.Wrap };
                        AutomationProperties(choice, o.Label, $"Option:{f.Name}:{o.Value}");
                        choice.IsChecked = o.IsSelected;
                        choice.Checked += (_, _) => o.IsSelected = true;
                        choice.Unchecked += (_, _) => o.IsSelected = false;
                        Watch(o, () => { if (choice.IsChecked != o.IsSelected) { choice.IsChecked = o.IsSelected; } });
                        panel.Children.Add(choice);
                    }
                    if (f.AllowOther)
                    {
                        var other = Acting<ToggleButton>(f.Type == FieldType.Choice ? new RadioButton { GroupName = group, Content = "Other" } : new CheckBox { Content = "Other" });
                        AutomationProperties(other, "Other", $"Other:{f.Name}");
                        other.IsChecked = f.OtherChosen;
                        other.Checked += (_, _) => f.OtherChosen = true;
                        other.Unchecked += (_, _) => f.OtherChosen = false;
                        var box = Box("Type your own answer", multiline: false);
                        box.Text = f.OtherText;
                        box.TextChanged += (_, _) => f.OtherText = box.Text;
                        Watch(f, () => { if (other.IsChecked != f.OtherChosen) { other.IsChecked = f.OtherChosen; } });
                        panel.Children.Add(other);
                        panel.Children.Add(box);
                    }
                    return panel;
                }
            case FieldType.Boolean:
                {
                    var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    var yes = new ToggleButton { Content = "Yes", MinWidth = 72 };
                    var no = new ToggleButton { Content = "No", MinWidth = 72 };
                    AutomationProperties(yes, $"{f.Label}: Yes", $"Yes:{f.Name}");
                    AutomationProperties(no, $"{f.Label}: No", $"No:{f.Name}");
                    void Show() { yes.IsChecked = f.BoolValue == true; no.IsChecked = f.BoolValue == false; }
                    Acting(yes).Click += (_, _) => { f.ToggleBool(true); Show(); };
                    Acting(no).Click += (_, _) => { f.ToggleBool(false); Show(); };
                    Watch(f, Show);
                    Show();
                    panel.Children.Add(yes);
                    panel.Children.Add(no);
                    return panel;
                }
            case FieldType.Number:
                {
                    var box = Box("A number", multiline: false);
                    box.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } };
                    box.Text = f.Text;
                    box.TextChanged += (_, _) => f.Text = box.Text;
                    AutomationProperties(box, f.Label, $"Field:{f.Name}");
                    return box;
                }
            default:
                {
                    var box = Box("Type here", multiline: true);
                    box.Text = f.Text;
                    box.TextChanged += (_, _) => f.Text = box.Text;
                    AutomationProperties(box, f.Label, $"Field:{f.Name}");
                    return box;
                }
        }
    }

    // A button's label with the platform's progress ring beside it, shown while the answer it sent
    // is on its way (ui.md §5.3, Send and Answer; InFlightRing), and then the check for about a
    // second once it is delivered (§6.5, CheckGlyph). Beside the label, never over it or fading
    // it: before it on the answer's button, at a tapped option's trailing edge (§6.5, "Tap to
    // answer"). A grid, not a horizontal stack: a stack measures the label at any width, and a
    // long option would no longer wrap to the card. An option's indicator column keeps its room at
    // rest: sized to what it held, it grew from nothing to 24 px as the ring came, and a tapped
    // option's label re-wrapped and moved the options below it (#625, Copilot 4478422056). Send's
    // stays sized to it: the button grows by the ring beside its one-line label, which moves nothing
    // (Send again shows only once Send is at rest), where a gap kept at rest would set "Send" off
    // centre in its most common state.
    static Grid WithRing(FrameworkElement label, bool trailing = false)
    {
        const double Indicator = 16, Gap = 8;
        var margin = trailing ? new Thickness(Gap, 0, 0, 0) : new Thickness(0, 0, Gap, 0);
        var ring = new InFlightRing { Margin = margin, VerticalAlignment = VerticalAlignment.Center };
        var check = new CheckGlyph { Margin = margin, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var grid = new Grid();
        var auto = new ColumnDefinition { Width = trailing ? new GridLength(Indicator + Gap) : GridLength.Auto };
        var rest = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        grid.ColumnDefinitions.Add(trailing ? rest : auto);
        grid.ColumnDefinitions.Add(trailing ? auto : rest);
        Grid.SetColumn(label, trailing ? 0 : 1);
        Grid.SetColumn(ring, trailing ? 1 : 0);
        Grid.SetColumn(check, trailing ? 1 : 0);
        grid.Children.Add(ring);
        grid.Children.Add(check);
        grid.Children.Add(label);
        return grid;
    }

    // still: the answer waits on this device for its machine, so the ring stands still (§6.5).
    static void Ring(Button b, bool on, bool check, bool still)
    {
        if (b.Content is not Grid { Children: [InFlightRing ring, CheckGlyph glyph, ..] }) { return; }
        ring.Still = on && still;
        ring.Active = on;
        glyph.Visibility = Ui.Show(check && !on);
    }

    Button SendButton()
    {
        var b = new Button { Content = WithRing(new TextBlock { Text = vm.SendLabel }), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        AutomationProperties(b, vm.SendLabel, "SendAnswer");
        Acting(b).Click += (_, _) => vm.Send();
        return b;
    }

    // A text box that sends on Ctrl+Enter and holds the card list still while it has focus.
    TextBox Box(string placeholder, bool multiline)
    {
        var box = new TextBox { PlaceholderText = placeholder, TextWrapping = TextWrapping.Wrap, AcceptsReturn = multiline, MinHeight = multiline ? 64 : 0, MaxHeight = 240 };
        box.GotFocus += (_, _) => editing(true);
        box.LostFocus += (_, _) => editing(false);
        // Its text changed by the person however they did it, keys or not (a paste or Cut from the
        // context menu, an IME, undo): the box growing with it is theirs (acted). A paste or Cut
        // says so before anything is put in or taken out; any other edit, as early as the box tells
        // of it. (Text set from code is laid out before the box tells of it, so a self-test can't
        // stand in for a paste here.)
        box.BeforeTextChanging += (_, _) => { if (box.IsLoaded) { acted?.Invoke(); } };
        box.Paste += (_, _) => acted?.Invoke();
        box.CuttingToClipboard += (_, _) => acted?.Invoke();
        // Preview: a multi-line TextBox handles Enter itself and marks KeyDown handled, so a
        // KeyDown handler never saw Ctrl+Enter, and it inserted a line instead of sending (#119).
        box.PreviewKeyDown += (_, e) =>
        {
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (e.Key == VirtualKey.Enter && (ctrl || !multiline))
            {
                e.Handled = true;
                vm.Send();
            }
        };
        return box;
    }

    static Style Muted() => (Style)Application.Current.Resources["AbSecondaryText"];

    static void HelpText(DependencyObject o, string text) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(o, text);

    static void AutomationId(DependencyObject o, string id) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(o, id);

    static void AutomationProperties(DependencyObject o, string name, string id)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(o, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(o, id);
    }
}
