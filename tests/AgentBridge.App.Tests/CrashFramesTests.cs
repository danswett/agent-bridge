using System.Text;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Xunit;

namespace AgentBridge.App.Tests;

// #7765 (owner ruling, Dec 16): an automatic crash report names the app's own methods the error passed through, and
// nothing else of the error. Fakes only: an exception raised here through product code, never a real crash.
public sealed class CrashFramesTests : IDisposable
{
    const string Canary = "canary-secret-person";
    readonly string root = Directory.CreateTempSubdirectory("ab-crash-frames-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    // An error raised inside product code (RunMarker's constructor), carrying the canary three ways: in the path it
    // was given as an argument, in the message the runtime made from that path, and in an outer message of our own.
    Exception Crash()
    {
        var file = Path.Combine(root, "a-file");
        File.WriteAllText(file, "");
        try { RunMarker.Start(Path.Combine(file, Canary), "1.2.3"); }
        catch (Exception inner) { return new InvalidOperationException($"the title was {Canary}", inner); }
        throw new InvalidOperationException("the fixture did not fail");
    }

    static string AppSource(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "AgentBridge.App"))) { dir = dir.Parent; }
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "AgentBridge.App", name));
    }

    // #5847 P3: the app's own frames are kept only because CrashLog trusts the app assembly before its first write.
    [Fact]
    public void The_app_trusts_its_own_assembly_before_the_first_crash_is_logged()
    {
        var crashLog = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(AppSource("AppOptions.cs")).GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single(c => c.Identifier.Text == "CrashLog");
        var ctor = crashLog.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>()
            .Single(c => c.Modifiers.Any(m => m.Text == "static"));
        Assert.EndsWith("CrashFrames.Trust(typeof(CrashLog).Assembly)", ctor.ExpressionBody?.Expression.ToString() ?? "");
    }

    // #5847 P3: host and hook reports carry no frames (HostCrashOfferTests), so Settings says method names come only
    // with the app's own reports.
    [Fact]
    public void Settings_says_only_app_reports_name_methods()
    {
        var copy = AppSource("SettingsView.xaml");
        Assert.Contains("for the app, also the names of its own methods the error passed through", copy);
        Assert.DoesNotContain("when it happened, and the names of the app's own methods", copy);
    }

    static void NoCanary(string text)
    {
        Assert.DoesNotContain(Canary, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("a-file", text, StringComparison.Ordinal);
        Assert.DoesNotContain(".cs", text, StringComparison.OrdinalIgnoreCase);
    }

    // #5847: reading the frames happens while the crash is recorded, so a failure there keeps what was read and
    // never throws; the crash's type and code are then still written.
    [Fact]
    public void Frames_that_fail_to_read_keep_those_read_so_far_and_do_not_throw()
    {
        var ours = typeof(RunMarker).GetMethod(nameof(RunMarker.Start))!;
        static IEnumerable<System.Reflection.MethodBase?> Failing(System.Reflection.MethodBase first)
        {
            yield return first;
            throw new InvalidOperationException("frames unreadable");
        }

        Assert.Equal(["AgentBridge.App.Core.RunMarker.Start"], CrashFrames.Of(new InvalidOperationException(), _ => Failing(ours)));
        Assert.Empty(CrashFrames.Of(new InvalidOperationException(), _ => throw new InvalidOperationException("no trace")));
    }

    [Fact]
    public void A_crash_is_named_by_the_apps_own_methods_and_nothing_of_its_message_arguments_paths_or_other_code()
    {
        var crash = Crash();
        Assert.Contains(Canary, crash.ToString());

        var frames = CrashFrames.Of(crash);

        // The inner exception's frames are there: the product method it came through, by type and method only.
        Assert.Contains("AgentBridge.App.Core.RunMarker.Start", frames);
        Assert.All(frames, f => Assert.True(CrashFrames.IsName(f), f));
        Assert.All(frames, NoCanary);
        // This test, xunit and the runtime are not the product: one "[external]" for each run of them, never a name.
        Assert.Contains(CrashFrames.External, frames);
        Assert.DoesNotContain(frames, f => f.Contains("Tests", StringComparison.Ordinal) || f.StartsWith("System", StringComparison.Ordinal) || f.Contains("Xunit", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(frames.Zip(frames.Skip(1)), pair => pair.First == CrashFrames.External && pair.Second == CrashFrames.External);
        Assert.InRange(frames.Count, 2, CrashFrames.Max);
        Assert.Empty(CrashFrames.Of(null));
    }

    [Fact]
    public void What_a_marker_stored_is_checked_again_and_anything_that_is_not_a_name_of_ours_is_sent_as_external()
    {
        string?[] stored =
        [
            @"C:\Users\" + Canary + @"\src\RunMarker.cs:line 12", "AgentBridge.App.Core.RunMarker.Start", "AgentBridge.App.Session View.Show",
            "System.IO.File.ReadAllText", null, "AgentBridge", "AgentBridge.App.Core.RunMarker..ctor", "AgentBridge.App.SessionView.<ShowResponse>b__12_0",
            "AgentBridge.App.X/../y", "at AgentBridge.App.Core.RunMarker.Start(String dir)",
        ];

        Assert.Equal([CrashFrames.External, "AgentBridge.App.Core.RunMarker.Start", CrashFrames.External, "AgentBridge.App.Core.RunMarker..ctor",
            "AgentBridge.App.SessionView.<ShowResponse>b__12_0", CrashFrames.External], CrashFrames.Kept(stored));
        // Nothing of ours left is nothing worth sending; and a long list is cut at the bound, not refused.
        Assert.Null(CrashFrames.Kept(["System.String.Concat", @"C:\secret"]));
        Assert.Null(CrashFrames.Kept(null));
        Assert.Equal(CrashFrames.Max, CrashFrames.Kept(Enumerable.Range(0, 60).Select(n => $"AgentBridge.App.Type{n}.Method"))!.Count);
        Assert.False(CrashFrames.IsName("AgentBridge." + new string('x', 400)));
    }

    // #7981 review, P2: the sender refuses a whole report, never to retry, when any string in it reads like the name of a
    // secret, and a method of ours may honestly be named so. Such a name is sent as "[app]": ours, unnamed.
    const string NamedLikeASecret = "AgentBridge.App.Core.AuthState.RefreshToken";

    [Fact]
    public void A_name_of_ours_the_sender_would_take_for_a_secrets_name_is_sent_as_app_and_never_as_external()
    {
        Assert.Equal(["AgentBridge.App.Core.RunMarker.Start", CrashFrames.Unnamed, CrashFrames.External, "AgentBridge.App.Core.RunMarker..ctor"],
            CrashFrames.Kept(["AgentBridge.App.Core.RunMarker.Start", NamedLikeASecret, "AgentBridge.App.Core.SignIn.<StorePassword>b__3_0", "System.String.Concat", "AgentBridge.App.Core.RunMarker..ctor"]));
        // One stored as "[app]" by the run that crashed stays so; a run of them is one; and only markers is nothing worth sending.
        Assert.Equal([CrashFrames.Unnamed, "AgentBridge.App.Core.RunMarker.Start"], CrashFrames.Kept([CrashFrames.Unnamed, CrashFrames.Unnamed, "AgentBridge.App.Core.RunMarker.Start"]));
        Assert.Null(CrashFrames.Kept([NamedLikeASecret, "System.String.Concat", CrashFrames.Unnamed]));
        // What is sent is exactly what Kept writes: the marker is allowed, the name it stands for is not.
        using var withheld = JsonDocument.Parse("""["AgentBridge.App.Core.RunMarker.Start","[app]"]""");
        using var named = JsonDocument.Parse($$"""["AgentBridge.App.Core.RunMarker.Start","{{NamedLikeASecret}}"]""");
        Assert.True(CrashFrames.IsAllowed(withheld.RootElement));
        Assert.False(CrashFrames.IsAllowed(named.RootElement));
    }

    sealed class Uplink : IFeedbackUplink
    {
        public int Uploads;
        public long MaxBytes => 8 * 1024 * 1024;
        public Task<string> RequestSlotAsync(long storedSize, CancellationToken ct) => Task.FromResult("/v1/feedback/x");
        public Task UploadAsync(string slotUrl, byte[] stored, CancellationToken ct) { Uploads++; return Task.CompletedTask; }
    }

    [Fact]
    public async Task A_crash_that_passed_through_a_method_named_like_a_secret_is_still_reported()
    {
        var dir = Path.Combine(root, "run");
        using (var crashed = RunMarker.Start(dir, "1.2.3")) { crashed.RecordCrash(Crash()); }
        using var next = RunMarker.Start(dir, "1.2.3");
        var previous = next.Previous with { Frames = ["AgentBridge.App.Core.RunMarker.Start", NamedLikeASecret, "AgentBridge.App.Core.RunMarker..ctor"] };
        using var key = NSec.Cryptography.Key.Create(NSec.Cryptography.KeyAgreementAlgorithm.X25519);
        var recipient = new FeedbackRecipient("test", key.PublicKey.Export(NSec.Cryptography.KeyBlobFormat.RawPublicKey));

        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(RecoveryFeedback.Build(previous, DateTimeOffset.UnixEpoch)).Bundle;
        var text = Encoding.UTF8.GetString(bundle.CanonicalBytes.Span);
        Assert.DoesNotContain("RefreshToken", text, StringComparison.Ordinal);
        Assert.Contains("\"[app]\"", text, StringComparison.Ordinal);
        var uplink = new Uplink();
        Assert.IsType<FeedbackSendResult.Sent>(await new FeedbackSender(uplink, recipient).SendAsync(bundle, default));
        Assert.Equal(1, uplink.Uploads);

        // The premise, so this cannot pass by the sender having stopped looking: the same report with the name in it is refused for good.
        var named = RecoveryFeedback.Restore(Encoding.UTF8.GetBytes(text.Replace("\"[app]\"", $"\"{NamedLikeASecret}\"", StringComparison.Ordinal)), bundle.BundleId.ToArray(), DateTimeOffset.UnixEpoch, frames: true);
        var refused = Assert.IsType<FeedbackSendResult.Failed>(await new FeedbackSender(uplink, recipient).SendAsync(named, default));
        Assert.Equal((FeedbackFailureReason.BadRequest, FeedbackRetry.Never), (refused.Reason, refused.Retry));
        Assert.Equal(1, uplink.Uploads);
    }
    [Fact]
    public void A_crash_recorded_by_one_run_reaches_the_next_runs_report_as_frames_and_says_so_to_the_person()
    {
        var dir = Path.Combine(root, "run");
        using (var crashed = RunMarker.Start(dir, "1.2.3")) { crashed.RecordCrash(Crash()); }
        using var next = RunMarker.Start(dir, "1.2.3");
        Assert.Contains("AgentBridge.App.Core.RunMarker.Start", next.Previous.Frames!);

        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(RecoveryFeedback.Build(next.Previous, DateTimeOffset.UnixEpoch)).Bundle;
        var text = Encoding.UTF8.GetString(bundle.CanonicalBytes.Span);
        NoCanary(text);
        using var doc = JsonDocument.Parse(text);
        var recovery = doc.RootElement.GetProperty("recovery");
        Assert.Equal("crash", recovery.GetProperty("Stage").GetString());
        Assert.Contains("AgentBridge.App.Core.RunMarker.Start", recovery.GetProperty("Frames").EnumerateArray().Select(f => f.GetString()));
        Assert.True(RecoveryFeedback.IsAllowed(doc.RootElement));
        var row = Assert.Single(bundle.Items);
        Assert.Contains("names of the app's own methods", row.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("metadata only", row.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_run_with_no_frames_sends_the_report_it_always_sent_and_frames_are_never_sent_for_a_hang()
    {
        var plain = new PreviousRun(true, "1.2.3", DateTimeOffset.UnixEpoch, "System.InvalidOperationException 0x80131509\n   at AgentBridge.App.SessionView.Measure()");
        var hang = new PreviousRun(true, "1.2.3", DateTimeOffset.UnixEpoch, Hang: new(DateTimeOffset.UnixEpoch, 1, 30, []))
        { Frames = ["AgentBridge.App.Core.RunMarker.Start"] };
        foreach (var run in new[] { plain, hang })
        {
            var bundle = Assert.IsType<FeedbackGatherResult.Ready>(RecoveryFeedback.Build(run, DateTimeOffset.UnixEpoch)).Bundle;
            using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
            // Nothing is parsed out of the stored crash text (crash-reports.md), so its "at ..." line names no frame.
            Assert.False(doc.RootElement.GetProperty("recovery").TryGetProperty("Frames", out _));
            Assert.True(RecoveryFeedback.IsAllowed(doc.RootElement));
            Assert.Contains("metadata only", Assert.Single(bundle.Items).Summary, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("""["AgentBridge.App.Core.RunMarker.Start","[external]"]""", true)]
    [InlineData("""["[external]"]""", false)]
    [InlineData("""[]""", false)]
    [InlineData("\"AgentBridge.App.Core.RunMarker.Start\"", false)]
    [InlineData("""["AgentBridge.App.Core.RunMarker.Start",7]""", false)]
    [InlineData("""["[external]","[external]","AgentBridge.App.Core.RunMarker.Start"]""", false)]
    [InlineData("""["AgentBridge.App.Core.RunMarker.Start","C:\\Users\\someone\\notes.txt"]""", false)]
    [InlineData("""["AgentBridge.App.Core.RunMarker.Start","the title was secret"]""", false)]
    public void A_stored_or_outgoing_report_is_refused_unless_its_frames_are_exactly_names_of_ours(string frames, bool allowed)
    {
        var json = $$$"""{"schema":"{{{FeedbackLimits.Schema}}}","bundleId":"AAAAAAAAAAAAAAAAAAAAAA","createdAt":"2026-11-18T12:00:00Z","recovery":{"Version":"1.2.3","Stage":"crash","StartedAt":null,"HangAt":null,"SecondsStalled":null,"ExceptionType":"System.InvalidOperationException","HResult":null,"Frames":{{{frames}}}}}""";
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(allowed, RecoveryFeedback.IsAllowed(doc.RootElement));
        using var tooMany = JsonDocument.Parse(json.Replace(frames, "[" + string.Join(",", Enumerable.Range(0, CrashFrames.Max + 1).Select(n => $"\"AgentBridge.App.Type{n}.Method\"")) + "]"));
        Assert.False(RecoveryFeedback.IsAllowed(tooMany.RootElement));
    }

    // #5847: a layout cycle has no frames of ours, so the report says which page the app was on, as a fixed nav tag only.
    [Theory]
    [InlineData("launch", "launch")]
    [InlineData("the title was " + Canary, CrashPage.Other)]
    [InlineData(null, null)]
    public void A_crash_report_names_the_page_the_app_was_showing_and_nothing_else_of_it(string? tag, string? page)
    {
        var dir = Path.Combine(root, "paged");
        using (var crashed = RunMarker.Start(dir, "1.2.3"))
        {
            crashed.NotePage("sessions");
            if (tag is null) { crashed.NotePage(""); } else { crashed.NotePage(tag); }
            crashed.RecordCrash(Crash());
        }
        using var next = RunMarker.Start(dir, "1.2.3");
        Assert.Equal(page, next.Previous.Page);

        var text = Encoding.UTF8.GetString(Assert.IsType<FeedbackGatherResult.Ready>(RecoveryFeedback.Build(next.Previous, DateTimeOffset.UnixEpoch)).Bundle.CanonicalBytes.Span);
        NoCanary(text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(page, doc.RootElement.GetProperty("recovery").TryGetProperty("Page", out var shown) ? shown.GetString() : null);
        Assert.True(RecoveryFeedback.IsAllowed(doc.RootElement));
        // A marker edited on disk is checked again as it is read.
        var edited = next.Previous with { Page = Canary };
        using var again = JsonDocument.Parse(Assert.IsType<FeedbackGatherResult.Ready>(RecoveryFeedback.Build(edited, DateTimeOffset.UnixEpoch)).Bundle.CanonicalBytes);
        Assert.Equal(CrashPage.Other, again.RootElement.GetProperty("recovery").GetProperty("Page").GetString());
    }

    [Theory]
    [InlineData("\"settings\"", true)]
    [InlineData("\"other\"", true)]
    [InlineData("\"Settings\"", false)]
    [InlineData("\"C:\\\\Users\\\\someone\"", false)]
    [InlineData("null", false)]
    [InlineData("7", false)]
    public void A_stored_or_outgoing_report_is_refused_unless_its_page_is_a_nav_tag_or_other(string page, bool allowed)
    {
        var json = $$$"""{"schema":"{{{FeedbackLimits.Schema}}}","bundleId":"AAAAAAAAAAAAAAAAAAAAAA","createdAt":"2026-11-18T12:00:00Z","recovery":{"Version":"1.2.3","Stage":"crash","StartedAt":null,"HangAt":null,"SecondsStalled":null,"ExceptionType":"System.InvalidOperationException","HResult":null,"Page":{{{page}}}}}""";
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(allowed, RecoveryFeedback.IsAllowed(doc.RootElement));
    }

    [Fact]
    public void The_app_notes_each_page_it_navigates_to_and_the_allowed_pages_are_exactly_its_nav_tags()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "AgentBridge.slnx"))) { dir = dir.Parent; }
        var app = Path.Combine(dir.FullName, "src", "AgentBridge.App");
        var onNavigate = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(app, "MainWindow.xaml.cs"))).GetRoot()
            .DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "OnNavigate");
        Assert.Contains(onNavigate.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax>(),
            call => call.ToString() == "Program.Marker?.NotePage(tag);");

        var tags = System.Xml.Linq.XDocument.Load(Path.Combine(app, "MainWindow.xaml")).Descendants()
            .Where(e => e.Name.LocalName == "NavigationViewItem").Select(e => (string?)e.Attribute("Tag")).OfType<string>();
        Assert.Equal(tags.Order(), CrashPage.Tags.Order());
        Assert.Contains("which page the app was showing", File.ReadAllText(Path.Combine(app, "SettingsView.xaml")), StringComparison.Ordinal);
    }

    // #7529: each HOME reset followed one survived cycle and the recovery's queued move to the first start's size, which
    // re-laid out a long conversation inside a queued callback, where a second cycle fail-fasts.
    [Fact]
    public void A_layout_cycle_never_moves_resizes_or_restores_the_window()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "AgentBridge.slnx"))) { dir = dir.Parent; }
        var methods = Directory.GetFiles(Path.Combine(dir.FullName, "src", "AgentBridge.App"), "MainWindow*.cs")
            .SelectMany(f => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(File.ReadAllText(f)).GetRoot().DescendantNodes()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>())
            .ToLookup(m => m.Identifier.ValueText);
        var reached = new HashSet<string>();
        var invoked = new HashSet<string>();
        var pending = new Stack<string>(["LayoutCycled"]);
        while (pending.TryPop(out var name))
        {
            if (!reached.Add(name)) { continue; }
            // Called, not merely named: a nameof() or a log line naming the relayout must not satisfy the check below.
            foreach (var call in methods[name].SelectMany(m => m.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()))
            {
                if (call.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax { Identifier.ValueText: var target } && target != "nameof") { invoked.Add(target); }
            }
            // Every name, not just invocations: a method group handed to the dispatcher and `presenter?.Restore()` count too.
            foreach (var used in methods[name].SelectMany(m => m.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax>()))
            {
                var called = used.Identifier.ValueText;
                if (methods.Contains(called) || called is "MoveAndResize" or "Move" or "Resize" or "Restore" or "Maximize") { pending.Push(called); }
            }
        }
        Assert.Contains("RelayoutAfterCycle", invoked);
        Assert.DoesNotContain(reached, n => n is "Place" or "MoveAndResize" or "Move" or "Resize" or "Restore" or "Maximize");
    }
}
