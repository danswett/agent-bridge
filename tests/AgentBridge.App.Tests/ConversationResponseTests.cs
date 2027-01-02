using System.Reflection;
using AgentBridge.App.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class ConversationResponseTests
{
    [Fact]
    public void The_first_response_loaded_after_a_detached_card_is_bound_and_replacements_keep_that_source() => RunProbe("Run");

    [Fact]
    public void A_retained_prefix_trim_leaves_the_lists_anchoring_while_a_wholesale_replacement_keeps_its_place() => RunProbe("Trim");

    [Theory, InlineData("numeric"), InlineData("row"), InlineData("end")]
    public void A_retained_trim_invalidates_queued_numeric_restores_but_keeps_row_and_end_anchors(string anchor) => RunProbe("QueuedUpdate", anchor);

    [Fact]
    public void A_plain_append_preserves_the_numeric_restore_queued_by_a_wholesale_replacement() => RunProbe("QueuedUpdate", "append");

    [Fact]
    public void A_width_pass_blocked_by_an_earlier_scroll_remains_pending_until_it_can_run() => RunProbe("WidthPending");

    [Fact]
    public void Only_another_turns_reply_under_a_followed_end_is_an_arrival_and_the_shown_reply_growing_is_not() => RunProbe("Arrival");

    [Fact]
    public void A_turns_reply_times_arriving_with_the_same_words_redraw_the_earlier_replys_end() => RunProbe("Times");

    static void RunProbe(string run, string? anchor = null)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var conversation = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SessionView.Conversation.cs")))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().ToList();
        var method = conversation.Single(m => m.Identifier.ValueText == "ShowResponse");
        var readReplies = conversation.Single(m => m.Identifier.ValueText == "ReadReplies");
        var correction = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SessionView.Recovery.cs")))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "CorrectAfterLayout");
        var preserve = run == "QueuedUpdate"
            ? CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SessionView.History.cs")))
                .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "KeepPlace").ToString()
            : "void KeepPlace(bool atEnd, double offset, (string Id, double Top)? reading = null, bool arrived = false) { kept++; arrivals.Add(arrived); }";
        var source = $$"""
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using AgentBridge.App.Core;
            using Microsoft.UI.Xaml;
            using Microsoft.UI.Xaml.Controls;
            namespace Microsoft.UI.Xaml { public class FrameworkElement { public void UpdateLayout() { } } }
            namespace Microsoft.UI.Xaml.Controls { public enum ScrollIntoViewAlignment { Default, Leading } }
            namespace Microsoft.UI.Dispatching { public enum DispatcherQueuePriority { Low } }
            public sealed class Node { public object? ItemsSource; public double Height; public bool IsLoaded = true;
                // The reply's first block, laid out: these probes' replies are short ones that fit the view (Top below).
                public object? ContainerFromIndex(int index) => new Block(); public void ScrollIntoView(object item, ScrollIntoViewAlignment alignment) { } }
            public sealed class Block : FrameworkElement { }
            public sealed class TurnData { public string? ResponseTurn, Turn; }
            public sealed class SessionData { public TurnData Activity = new(); }
            public static class AppLog { public static void Write(string line) { } }
            public sealed class CardData { public string? Id => "probe"; public bool HasVoice => true; public string Response = "First response."; public SessionData Session = new();
                public IReadOnlyList<(string Text, DateTimeOffset? At)>? Parts;
                public IReadOnlyList<(string Text, DateTimeOffset? At)> Replies => Parts ?? [(Response, null)]; }
            public sealed class Queue {
                readonly Queue<Action> pending = new();
                public bool TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority priority, Action action) { pending.Enqueue(action); return true; }
                public bool TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority priority, Action action) => TryEnqueue(priority, action);
                public void Drain() { while (pending.TryDequeue(out var action)) action(); }
            }
            public sealed class Follow { public bool AtEnd; public bool Held; public bool Gripped; }
            public sealed class DrawTimer { public void Stop() { } }
            public sealed class Scroll { public double VerticalOffset; public double ScrollableHeight = 200; public double ViewportHeight = 100; public List<double> Targets = []; }
            public sealed record Row(string Id);
            public sealed class Rows { public object GetOrCreateElement(int index) => new FrameworkElement(); }
            public sealed class Probe {
                ConversationItems blocks = [];
                readonly MarkdownModel.Growing reply = new();
                readonly Dictionary<string, IReadOnlyList<MdBlock>> earlier = [];
                CardData? blocksOf;
                readonly RenderDiagnostics renderDiagnostics = new();
                int newestBlocks;
                void NoteRenderFailure(CardData? card, string stage, IReadOnlyList<(string Text, DateTimeOffset? At)>? replies, int count, Exception e) { }
                string? blocksFrom;
                string? replyTurn;
                readonly List<bool> arrivals = [];
                readonly CardData Card = new();
                readonly Node ConversationList = new(), FooterLead = new();
                readonly Queue DispatcherQueue = new();
                readonly Follow follow = new();
                Scroll? ConversationScroll = null;
                bool pinEnd;
                bool attached = true, conversationWidthChanged, widthBlocked;
                readonly List<bool> widthPasses = [];
                Action? duringWidth;
                ScrollAnchor? anchor = null;
                (string Id, double Top)? rowAnchor; bool anchorHeld; double anchorAt;
                bool atEnd, panning, scrolling;
                bool ReaderScrolling => scrolling;
                double? anchoring, keyTarget;
                string shownHistory = "probe";
                int pinReleases, responseAnchors, endKeepsQueued;
                object? restoreReading, navigationPending;
                DrawTimer? historyDraw = null;
                readonly HashSet<uint> scrollbarPointers = [];
                readonly FrameworkElement HistoryColumn = new();
                readonly List<Row> historyShown = [];
                readonly Rows HistoryRows = new();
                (string Id, double Top)? reading;
                void SetEndPin(bool value) => pinEnd = value;
                void EndKeepQueued() => endKeepsQueued++;
                void EndKeepDone() => endKeepsQueued--;
                bool UpdateConversationLayout(FrameworkElement content) { content.UpdateLayout(); return true; }
                bool HistoryAtEnd() => atEnd;
                bool startShown;
                bool ReplyStartShown() => startShown;
                (string Id, double Top)? ReadingHistory() => reading;
                double Top(FrameworkElement row, Scroll scroll) => row is Block ? scroll.ScrollableHeight - scroll.VerticalOffset : 0;
                void Anchoring(Scroll scroll, double target) { anchoring = target; scroll.Targets.Add(target); }
                void TakeAnchor() { }
                void ReleasePin() => pinReleases++;
                void ScrollProgrammatically(Action scroll) => scroll();
                bool RestoreReading() => false;
                void FollowPinnedEnd() { }
                bool KeepAnchoredBlock(bool widthChanged = false) {
                    widthPasses.Add(widthChanged);
                    duringWidth?.Invoke();
                    return !widthBlocked;
                }
                int kept;
                {{preserve}}
                {{readReplies}}
                {{method}}
                {{correction}}
                public static void WidthPending() {
                    var pane = new Probe { conversationWidthChanged = true, widthBlocked = true };
                    pane.CorrectAfterLayout();
                    if (!pane.conversationWidthChanged || !pane.widthPasses.SequenceEqual(new[] { true }))
                        throw new InvalidOperationException("The in-flight scroll consumed an unevaluated width change.");
                    pane.widthBlocked = false;
                    pane.CorrectAfterLayout();
                    if (pane.conversationWidthChanged || !pane.widthPasses.SequenceEqual(new[] { true, true }))
                        throw new InvalidOperationException("The deferred width change did not run once the scroll settled.");
                    pane.duringWidth = () => pane.conversationWidthChanged = true;
                    pane.CorrectAfterLayout();
                    if (!pane.conversationWidthChanged)
                        throw new InvalidOperationException("The correction lost a new reentrant width change.");
                }
                // #1756: only a reply arriving whole under a followed end is an arrival; the shown reply growing is not.
                public static void Arrival() {
                    var pane = new Probe { atEnd = true };
                    void Show(string response, string? turn) { pane.arrivals.Clear(); (pane.Card.Response, pane.Card.Session.Activity.ResponseTurn) = (response, turn); pane.ShowResponse(reset: false); }
                    void Expect(bool arrived, string what) { if (!pane.arrivals.SequenceEqual(new[] { arrived })) throw new InvalidOperationException($"{what}: arrived {string.Join(",", pane.arrivals)}."); }
                    Show("First reply.", "t1"); Expect(false, "the first reply shown for a card");
                    Show("A wholly different second reply.", "t2"); Expect(true, "another turn's reply");
                    Show("A wholly different second reply.\n\nAnd a line more.", "t2"); Expect(false, "the same turn growing");
                    // #7937: the same turn growing with its start in view is held there, as an arrival is, once it outgrows the view.
                    pane.startShown = true;
                    Show("A wholly different second reply.\n\nAnd a line more.\n\nAnd another.", "t2"); Expect(true, "the same turn growing, its start in view");
                    pane.startShown = false;
                    // The same reply redrawn from its stored copy keeps nothing of what was shown, and is no arrival.
                    Show("The second reply as its stored copy words it.", "t2"); Expect(false, "the same turn redrawn whole");
                    Show("A third.", null); Expect(false, "no turn to go by, nothing kept");
                    Show("A third.\n\nGrowing.", null); Expect(false, "no turn to go by, the reply growing");
                    // A reply drawn for a turn that had none shown yet is one: the turn was seen, the reply was not.
                    Show("A reply for the next turn.", "t3"); Expect(true, "the first reply of a later turn");
                    // A turn seen with nothing to show yet (the prompt just sent) has not been shown: its reply is still an arrival.
                    Show("", "t4"); Show("The reply the fourth turn ends in.", "t4"); Expect(true, "the reply of a turn first seen empty");
                    pane.atEnd = false; pane.reading = ("row", 10);
                    Show("A fifth, while the reader is back.", "t5"); Expect(false, "a reader not at the end");
                }
                // #4581: the replies' times arriving from the stored history, their words unchanged, redraw the earlier reply's end.
                public static void Times() {
                    var pane = new Probe();
                    pane.Card.Response = "First.\n\nSecond.";
                    pane.Card.Parts = [("First.", null), ("Second.", null)];
                    pane.ShowResponse(reset: false);
                    if (pane.blocks.Single(b => b.IsEnd).End is not null) throw new InvalidOperationException("An earlier reply with no time was not ended by a bare rule.");
                    var sent = new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
                    pane.Card.Parts = [("First.", sent), ("Second.", null)];
                    pane.ShowResponse(reset: false);
                    if (pane.blocks.Single(b => b.IsEnd).End is null) throw new InvalidOperationException("The earlier reply's time, once known, was never drawn.");
                    // The same words split elsewhere (count, times and joined text unchanged) move the end.
                    pane.Card.Response = "First.\n\nMore.\n\nSecond.";
                    pane.Card.Parts = [("First.\n\nMore.", sent), ("Second.", null)];
                    pane.ShowResponse(reset: false);
                    pane.Card.Parts = [("First.", sent), ("More.\n\nSecond.", null)];
                    pane.ShowResponse(reset: false);
                    if (pane.blocks.IndexOf(pane.blocks.Single(b => b.IsEnd)) != 1) throw new InvalidOperationException("A reply boundary moving within the same words was not redrawn.");
                }
                public static void Run() {
                    var pane = new Probe();
                    pane.ShowResponse(reset: false);
                    var bound = pane.ConversationList.ItemsSource;
                    if (!ReferenceEquals(bound, pane.blocks) || pane.blocks.Count == 0)
                        throw new InvalidOperationException("First detached-card response is not bound.");
                    pane.Card.Response = "Wholly different replacement.";
                    pane.ShowResponse(reset: false);
                    if (!ReferenceEquals(bound, pane.ConversationList.ItemsSource) || !ReferenceEquals(bound, pane.blocks))
                        throw new InvalidOperationException("Replacement changed the bound source.");
                }
                public static void Trim() {
                    var pane = new Probe();
                    pane.Card.Response = "Leading paragraph.\n\nSurviving paragraph.";
                    pane.ShowResponse(reset: false);
                    (pane.kept, pane.Card.Response) = (0, "Surviving paragraph.");
                    pane.ShowResponse(reset: false);
                    if (pane.kept != 0) throw new InvalidOperationException("A retained trim restored a stale offset.");
                    pane.Card.Response = "Wholly different replacement.";
                    pane.ShowResponse(reset: false);
                    if (pane.kept != 1) throw new InvalidOperationException("A wholesale replacement no longer keeps its place.");
                }
                public static void QueuedUpdate(string anchor) {
                    var pane = new Probe();
                    pane.ShowResponse(reset: true);
                    pane.ConversationScroll = new Scroll { VerticalOffset = 60 };
                    pane.Card.Response = "Leading paragraph.\n\nSurviving paragraph.";
                    pane.atEnd = anchor == "end";
                    if (anchor == "row") { pane.reading = ("row", 10); pane.historyShown.Add(new("row")); }
                    pane.ShowResponse(reset: false);
                    pane.atEnd = false; pane.reading = null;
                    pane.ConversationScroll.VerticalOffset = 50;
                    pane.Card.Response = anchor == "append" ? "Leading paragraph.\n\nSurviving paragraph.\n\nAppended paragraph." : "Surviving paragraph.";
                    pane.ShowResponse(reset: false);
                    pane.DispatcherQueue.Drain();
                    var expected = anchor == "numeric" ? Array.Empty<double>() : new[] { anchor == "append" ? 60.0 : anchor == "row" ? 40.0 : 200 };
                    if (!pane.ConversationScroll.Targets.SequenceEqual(expected))
                        throw new InvalidOperationException($"Queued {anchor} restore targets: {string.Join(",", pane.ConversationScroll.Targets)}.");
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(ConversationItems).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("ConversationResponseProbe", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        Assembly.Load(output.ToArray()).GetType("Probe")!.GetMethod(run)!.Invoke(null, anchor is null ? null : [anchor]);
    }
}
