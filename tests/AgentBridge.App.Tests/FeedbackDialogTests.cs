using System.Reflection;
using System.Xml.Linq;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Transport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

public sealed class FeedbackDialogTests
{
    static readonly string Root = FindRoot();
    static readonly Lazy<Type> Dialog = new(Compile);
    static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentBridge.slnx"))) { dir = dir.Parent; }
        return dir!.FullName;
    }
    static object Make(Source? source = null, Sender? sender = null, PreviousRun? recovery = null, FeedbackAvailability availability = FeedbackAvailability.NoRelay,
        bool autoSend = true, Action<FeedbackBundle>? declined = null) => Activator.CreateInstance(Dialog.Value,
        BindingFlags.Instance | BindingFlags.NonPublic, null, [source, sender, "session-one", "Build fix", (Func<Task<byte[]?>>)(() => Task.FromException<byte[]?>(new InvalidDataException())), recovery, availability, autoSend, declined], null)!;
    static object? Read(object view, string name) => Dialog.Value.GetProperty(name)!.GetValue(view);
    static void Act(object view, string name) => Dialog.Value.GetMethod(name)!.Invoke(view, null);

    [Fact]
    public void The_apps_feedback_sender_uses_a_client_that_disables_redirects_and_cookies()
    {
        var app = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "App.xaml.cs"))).GetRoot();
        var field = app.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Single(f => f.Declaration.Variables.Any(v => v.Identifier.ValueText == "feedbackHttp"));
        var factory = app.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(e => e.Type.ToString() == "FeedbackSenderFactory");
        Assert.Equal("feedbackHttp", factory.ArgumentList!.Arguments[2].Expression.ToString());
        var probe = Compile("FeedbackHttpProbe",
            "using System.Net.Http; using AgentBridge.Transport; public class FeedbackHttpProbe { " +
            field + " public HttpClient Client => feedbackHttp; }").GetType("FeedbackHttpProbe")!;
        using var client = (HttpClient)probe.GetProperty("Client")!.GetValue(Activator.CreateInstance(probe))!;
        var handler = Assert.IsType<SocketsHttpHandler>(typeof(HttpMessageInvoker)
            .GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public void Unavailable_dialog_neither_gathers_nor_offers_to_send()
    {
        var source = new Source();
        var view = Make(source);
        Act(view, "Open");
        Assert.Equal(FeedbackSenderFactory.UnavailableText, Read(view, "Availability"));
        Assert.False((bool)Read(view, "SendVisible")!);
        Assert.Empty(source.Requests);
    }

    [Theory]
    [InlineData("sent", "Thanks. Sent at", "is being sent automatically")]
    [InlineData("failed", FeedbackSendViewModel.FailedText, "The report was not sent; the reason is shown below.")]
    public void Recovery_dialog_sends_only_the_previous_run_with_no_click_and_shows_the_outcome(string outcome, string result, string notice)
    {
        var source = new Source();
        var sender = new Sender(outcome);
        var previous = new PreviousRun(true, "1.2.3");
        var view = Make(source, sender, previous);
        Assert.Contains("is being sent automatically", (string)Read(view, "RecoveryText")!);
        Act(view, "Open");
        Assert.Same(previous, Assert.IsType<FeedbackRecovery>(Assert.Single(source.Requests).Recovery).Run);
        Assert.False((bool)Read(view, "OptionalVisible")!);
        Assert.False((bool)Read(view, "Editable")!);
        Assert.False((bool)Read(view, "SendVisible")!);
        Assert.True((bool)Read(view, "RecoveryExpanded")!);
        Assert.Equal(source.Bundle.Text, Read(view, "PreviewText"));
        Assert.Same(source.Bundle, Assert.Single(sender.Bundles));
        Assert.StartsWith(result, (string)Read(view, "ResultText")!);
        Assert.Contains(notice, (string)Read(view, "RecoveryText")!);
        Assert.Equal("", Read(view, "Availability"));
    }

    [Fact]
    public void With_automatic_crash_reports_off_the_recovery_dialog_offers_send_and_closing_declines()
    {
        var source = new Source();
        var sender = new Sender("sent");
        var declined = new List<FeedbackBundle>();
        var view = Make(source, sender, new PreviousRun(true, "1.2.3"), autoSend: false, declined: declined.Add);
        Act(view, "Open");
        Assert.Contains("ready to send if you choose Send", (string)Read(view, "RecoveryText")!);
        Assert.Empty(sender.Bundles);
        Assert.True((bool)Read(view, "SendVisible")!);
        Assert.False((bool)Read(view, "OptionalVisible")!);
        Act(view, "CloseReport");
        Assert.Same(source.Bundle, Assert.Single(declined));
        Assert.Empty(sender.Bundles);

        var pressed = Make(new Source(), sender, new PreviousRun(true, "1.2.3"), autoSend: false, declined: declined.Add);
        Act(pressed, "Open");
        Act(pressed, "SendReport");
        Assert.Single(sender.Bundles);
        Assert.Contains("You chose to send a short report", (string)Read(pressed, "RecoveryText")!);
        Assert.False((bool)Read(pressed, "SendVisible")!);
        Act(pressed, "CloseReport");
        Assert.Single(declined);
    }

    [Theory]
    [InlineData(FeedbackAvailability.NoRecipientKey, "can't send crash reports yet")]
    [InlineData(FeedbackAvailability.UploadOff, "feedback upload is turned off in Settings")]
    [InlineData(FeedbackAvailability.NoRelay, "can't be reached right now")]
    [InlineData(FeedbackAvailability.RelayNotAccepting, "can't be reached right now")]
    public void Recovery_without_a_sender_says_why_the_report_was_not_sent_and_closing_never_sends(FeedbackAvailability availability, string reason)
    {
        var source = new Source();
        var view = Make(source, recovery: new PreviousRun(true), availability: availability);
        Act(view, "Open");
        var text = (string)Read(view, "RecoveryText")!;
        Assert.StartsWith("The app did not close cleanly. The report was not sent", text);
        Assert.Contains(reason, text);
        Assert.DoesNotContain("No report was collected", text);
        Assert.Equal("", Read(view, "Availability"));
        Assert.False((bool)Read(view, "SendVisible")!);
        Act(view, "CloseReport");
        Assert.Empty(source.Requests);
    }

    [Fact]
    public void Recovery_notice_exposes_its_full_text_to_screen_readers()
    {
        var xml = XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "FeedbackDialog.xaml"));
        var notice = xml.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "RecoveryNotice");
        Assert.Null(notice.Attribute("AutomationProperties.Name"));
    }

    [Fact]
    public async Task Recovery_without_a_loaded_root_never_queues_an_ordinary_feedback_dialog()
    {
        var method = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "MainWindow.xaml.cs")))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "ShowFeedbackAsync");
        var window = Compile("DeferredFeedbackProbe", """
            using System;
            using System.Runtime.InteropServices;
            using System.Threading.Tasks;
            public class MainWindow {
                bool feedbackDialogOpen, feedbackWhenLoaded, open = true;
                FeedbackDialog? feedbackDialog;
                readonly RootView Root = new();
                Func<FeedbackDialog>? CreateFeedbackDialog;
                readonly NoNotice architectureNotices = new();
                readonly NoNotice relaunchNotices = new();
                public bool Deferred => feedbackWhenLoaded;
                public Task<bool> Show(bool recovery) => ShowFeedbackAsync(recovery ? () => new FeedbackDialog() : null);
            """ + method + """
            }
            class RootView { public object? XamlRoot { get; set; } }
            class NoNotice { public bool Defer(Action later) => false; }
            class FeedbackDialog {
                public object? XamlRoot { get; set; }
                public event Action<object, object>? Opened;
                public void OnScreen(bool shown) { }
                public Task ShowAsync() { Opened?.Invoke(this, this); return Task.CompletedTask; }
            }
            static class AppLog { public static void Write(string text) { } }
            """).GetType("MainWindow")!;
        var view = Activator.CreateInstance(window)!;
        async Task Show(bool recovery) => Assert.False(await (Task<bool>)window.GetMethod("Show")!.Invoke(view, [recovery])!);
        bool Deferred() => (bool)window.GetProperty("Deferred")!.GetValue(view)!;
        await Show(recovery: true);
        Assert.False(Deferred());
        await Show(recovery: false);
        Assert.True(Deferred());
        await Show(recovery: true);
        Assert.True(Deferred());
    }

    // #8603: WinUI allows one ContentDialog per XamlRoot. Send feedback asked while the relaunch notice is showing waits
    // for it to close, then opens, instead of failing in ShowAsync and being lost.
    [Fact]
    public async Task Send_feedback_asked_while_the_relaunch_notice_shows_opens_once_it_closes()
    {
        var method = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "MainWindow.xaml.cs")))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "ShowFeedbackAsync");
        var window = Compile("RelaunchCollisionProbe", """
            using System;
            using System.Runtime.InteropServices;
            using System.Threading.Tasks;
            using AgentBridge.App.Core;
            public class MainWindow {
                bool feedbackDialogOpen, feedbackWhenLoaded;
                readonly RootView Root = new() { XamlRoot = new object() };
                Func<FeedbackDialog>? CreateFeedbackDialog;
                readonly NoNotice architectureNotices = new();
                readonly StartupNotice<string> relaunchNotices = new();
                public static int Shown;
                public bool Showing(string notice) { relaunchNotices.Offer(notice); return relaunchNotices.Take(true) == notice; }
                public void Close(string notice) => relaunchNotices.Closed(notice, answered: true)?.Invoke();
                public Task<bool> Show() => ShowFeedbackAsync();
            """ + method + """
            }
            class RootView { public object? XamlRoot { get; set; } }
            class NoNotice { public bool Defer(Action later) => false; }
            class FeedbackDialog {
                public object? XamlRoot { get; set; }
                public event Action<object, object>? Opened;
                public Task ShowAsync() { MainWindow.Shown++; Opened?.Invoke(this, this); return Task.CompletedTask; }
            }
            static class AppLog { public static void Write(string text) { } }
            """).GetType("MainWindow")!;
        var view = Activator.CreateInstance(window)!;
        int Shown() => (int)window.GetField("Shown")!.GetValue(null)!;
        Assert.True((bool)window.GetMethod("Showing")!.Invoke(view, ["restarted"])!);

        Assert.False(await (Task<bool>)window.GetMethod("Show")!.Invoke(view, [])!);
        Assert.Equal(0, Shown());

        window.GetMethod("Close")!.Invoke(view, ["restarted"]);
        Assert.Equal(1, Shown());
    }

    [Fact]
    public void Sending_locks_edits_and_Close_cancels_and_clears_the_review()
    {
        var sender = new Sender("sent") { Hold = new() };
        var view = Make(new Source(), sender);
        Act(view, "Open");
        Assert.True((bool)Read(view, "Editable")!);
        Act(view, "SendReport");
        Assert.False((bool)Read(view, "Editable")!);
        Act(view, "CloseReport");
        Assert.True(sender.Cancellation.IsCancellationRequested);
    }

    [Theory]
    [InlineData("sent")]
    [InlineData("failed")]
    [InlineData("large")]
    [InlineData("refused")]
    public void The_dialog_sends_only_the_reviewed_bundle_and_surfaces_the_result_and_manual_retry(string outcome)
    {
        var source = new Source();
        var sender = new Sender(outcome);
        var view = Make(source, sender);
        Act(view, "Open");
        Assert.Equal(source.Bundle.Text, Read(view, "PreviewText"));
        Assert.Equal("Include the last turns of \"Build fix\"", Read(view, "TurnsLabel"));
        Assert.Null(Assert.Single(source.Requests).SessionTurnsFor);
        Assert.Empty(sender.Bundles);
        Act(view, "AttachScreenshot"); Assert.NotEmpty((string)Read(view, "ScreenshotError")!);
        Act(view, "SendReport");
        Assert.Same(source.Bundle, Assert.Single(sender.Bundles));
        Assert.NotEmpty((string)Read(view, "ResultText")!);
        Assert.Equal(outcome == "failed", Read(view, "RetryEnabled"));
        if (outcome == "failed") { Act(view, "RetryReport"); Assert.Equal(2, sender.Bundles.Count); }
        Act(view, "CloseReport");
        Assert.Equal("", Read(view, "PreviewText"));
        Assert.False((bool)Read(view, "SendEnabled")!);
    }

    [Fact]
    public void The_review_controls_have_accessible_names_and_exact_payload_is_read_only()
    {
        var xml = XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "FeedbackDialog.xaml"));
        var controls = xml.Descendants().Where(e => e.Name.LocalName is "Button" or "TextBox" or "CheckBox" or "Expander");
        Assert.All(controls, e => { Assert.NotNull(e.Attribute("AutomationProperties.AutomationId")); Assert.NotNull(e.Attribute("AutomationProperties.Name")); });
        Assert.Equal("True", xml.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "FeedbackPreview").Attribute("IsReadOnly")?.Value);
        Assert.Contains("RowsExpanded", xml.Descendants().Single(e => e.Name.LocalName == "Expander").Attribute("IsExpanded")?.Value);
        Assert.All(xml.Descendants().Where(e => e.Name.LocalName == "CheckBox"), e => Assert.Equal("False", e.Attribute("IsChecked")?.Value));
    }

    sealed class Source : IFeedbackBundleSource
    {
        public readonly List<FeedbackRequest> Requests = [];
        public readonly FeedbackBundle Bundle = new(System.Text.Encoding.UTF8.GetBytes("{\"note\":\"[redacted]\"}"), new byte[16], DateTimeOffset.UnixEpoch, []);
        public Task<FeedbackGatherResult> GatherAsync(FeedbackRequest request, IProgress<FeedbackGatherStage>? progress, CancellationToken ct)
        { Requests.Add(request); return Task.FromResult<FeedbackGatherResult>(new FeedbackGatherResult.Ready(Bundle)); }
    }
    sealed class Sender(string outcome) : IFeedbackSender
    {
        public readonly List<FeedbackBundle> Bundles = [];
        public TaskCompletionSource<FeedbackSendResult>? Hold;
        public CancellationToken Cancellation;
        public Task<FeedbackSendResult> SendAsync(FeedbackBundle bundle, CancellationToken ct)
        {
            Bundles.Add(bundle);
            Cancellation = ct;
            if (Hold is not null) { ct.Register(() => Hold.TrySetCanceled(ct)); return Hold.Task; }
            return Task.FromResult<FeedbackSendResult>(outcome switch {
                "failed" => new FeedbackSendResult.Failed(FeedbackFailureReason.Offline, FeedbackRetry.WhenOnline),
                "large" => new FeedbackSendResult.TooLarge(3, 2),
                "refused" => new FeedbackSendResult.Refused(FeedbackSendRefusal.NoKey),
                _ => new FeedbackSendResult.Sent(DateTimeOffset.UnixEpoch) });
        }
    }
    static Type Compile() => Compile("FeedbackDialogProbe",
        File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "FeedbackDialog.xaml.cs")), Stubs)
        .GetType("AgentBridge.App.FeedbackDialog")!;
    static Assembly Compile(string name, params string[] sources)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(FeedbackSendViewModel).Assembly.Location).Append(typeof(BlobHttp).Assembly.Location)
            .Distinct().Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(name,
            sources.Append("global using System; global using System.IO; global using System.Threading.Tasks;").Select(s => CSharpSyntaxTree.ParseText(s)),
            refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Assembly.Load(output.ToArray());
    }
    const string Stubs = """
        namespace Microsoft.UI.Xaml {
            public enum Visibility { Visible, Collapsed } public enum FocusState { Programmatic }
            public class RoutedEventArgs : EventArgs { }
            public class DispatcherTimer { public TimeSpan Interval { get; set; } public event Action<object, object>? Tick; public void Start() { _ = Tick; } public void Stop() { } }
        }
        namespace AgentBridge.App { static class UiCallbacks { public static Action<object, object> TimerTicks(Action<object, object> tick) => tick; } }
        namespace Microsoft.UI.Xaml.Controls {
            public class Control { public Microsoft.UI.Xaml.Visibility Visibility { get; set; } public bool IsEnabled { get; set; } public object? Content { get; set; } public object? DataContext { get; set; } public bool Focus(Microsoft.UI.Xaml.FocusState state) => true; }
            public class ContentDialog : Control { public object? Title { get; set; } public object DispatcherQueue => this; public event Action<object, object>? Opened, Closed; protected object GetTemplateChild(string name) => new Button(); public void Open() => Opened?.Invoke(this, this); public void Hide() => Closed?.Invoke(this, this); }
            public class Button : Control { } public class CheckBox : Control { public bool? IsChecked { get; set; } }
            public class TextBox : Control { public string Text { get; set; } = ""; }
            public class TextBlock : TextBox { } public class TextChangedEventArgs { }
            public class ItemsControl : Control { public object? ItemsSource { get; set; } }
        }
        namespace Microsoft.UI.Xaml.Automation { public static class AutomationProperties { public static void SetLiveSetting(object e, object value) { } public static void SetAutomationId(object e, string value) { } public static void SetName(object e, string? value) { } } }
        namespace Microsoft.UI.Xaml.Automation.Peers { public enum AutomationLiveSetting { Assertive, Polite } public enum AutomationEvents { LiveRegionChanged } public class FrameworkElementAutomationPeer { public static FrameworkElementAutomationPeer CreatePeerForElement(object e) => new(); public void RaiseAutomationEvent(AutomationEvents e) { } } }
        namespace AgentBridge.App {
            class QueueDispatcher(object queue) : AgentBridge.App.Core.IUiDispatcher { public void Post(Action action) => action(); }
            static class Ui { public static Microsoft.UI.Xaml.Visibility Show(bool value) => value ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed; }
            public sealed partial class FeedbackDialog {
                readonly Microsoft.UI.Xaml.Controls.TextBlock Unavailable = new(), Result = new(), RetryHint = new(), ScreenshotProblem = new(), RecoveryNotice = new(), AdditionalHelp = new();
                readonly Microsoft.UI.Xaml.Controls.TextBox Note = new(), Preview = new();
                readonly Microsoft.UI.Xaml.Controls.Button ReviewControls = new(), Send = new(), Retry = new(), Screenshot = new(), RemoveScreenshot = new();
                readonly Microsoft.UI.Xaml.Controls.ItemsControl Rows = new(); readonly Microsoft.UI.Xaml.Controls.CheckBox Turns = new(), Additional = new();
                void InitializeComponent() { }
                public string Availability => Unavailable.Text; public string PreviewText => Preview.Text; public object? TurnsLabel => Turns.Content; public string ResultText => Result.Text; public string ScreenshotError => ScreenshotProblem.Text;
                public bool SendVisible => Send.Visibility == Microsoft.UI.Xaml.Visibility.Visible; public bool SendEnabled => Send.IsEnabled; public bool RetryEnabled => Retry.IsEnabled;
                public bool Editable => Note.IsEnabled && Turns.IsEnabled;
                public bool OptionalVisible => Note.Visibility == Microsoft.UI.Xaml.Visibility.Visible || Screenshot.Visibility == Microsoft.UI.Xaml.Visibility.Visible || Turns.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
                public bool RecoveryExpanded => review?.RowsExpanded == true; public string RecoveryText => RecoveryNotice.Text;
                public void SendReport() => OnSend(this, new()); public void RetryReport() => OnRetry(this, new()); public void CloseReport() { Hide(); Draw(); } public void AttachScreenshot() => OnScreenshot(this, new());
            }
        }
        """;
}
