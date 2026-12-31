using System.Reflection;
using System.Xml.Linq;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

public sealed class SessionQueueTests
{
    static readonly PendingMessage Message = new("request", "Agent on node", Make.T0, 65, "urgent", 42, "First line\r\nNot offered");
    static SessionQueue Snapshot(int count = 1, bool truncated = false) => new(true, count, [Message], truncated);

    [Fact]
    public async Task Rows_are_fetched_once_for_the_rail_and_again_only_when_requested()
    {
        var calls = 0;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot(3, true)); });
        await queue.EnsureLoadedAsync();
        await queue.EnsureLoadedAsync();
        Assert.Equal(1, calls);
        Assert.True(queue.ShowBadge);
        Assert.Equal("3", queue.Badge);
        Assert.Equal("3 waiting to be typed. Some entries were omitted.", queue.Note);
        Assert.Equal("3 waiting to be typed", queue.BadgeLabel);
        var row = Assert.Single(queue.Messages);
        Assert.Equal("Agent on node", row.Sender);
        Assert.Contains("urgent", row.Metadata);
        Assert.Contains("42", row.Metadata);
        Assert.Contains("65", row.Metadata);
        Assert.Equal("First line", row.Preview);
        Assert.Equal("Sender (unverified)", row.SenderLabel);
        Assert.Equal("Owner (verified by this host)", QueueMessageRow.From(Message with { Owner = true }).SenderLabel);
        await queue.RefreshAsync();
        Assert.Equal(2, calls);
    }

    // #4891: the badge's level follows the host's backlog thresholds (#4877, BacklogPolicySettings.Default).
    [Theory]
    [InlineData(4, 600, QueueLevel.Healthy, "4 waiting to be typed")]
    [InlineData(5, 0, QueueLevel.BackingUp, "5 waiting to be typed, backing up")]
    [InlineData(1, 601, QueueLevel.BackingUp, "1 waiting to be typed, backing up")]
    [InlineData(14, 1800, QueueLevel.BackingUp, "14 waiting to be typed, backing up")]
    [InlineData(15, 0, QueueLevel.Overloaded, "15 waiting to be typed, overloaded")]
    [InlineData(1, 1801, QueueLevel.Overloaded, "1 waiting to be typed, overloaded")]
    public async Task The_badge_level_follows_the_hosts_backlog_thresholds(int count, long oldest, QueueLevel level, string label)
    {
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(
            new(true, count, [Message with { AgeSeconds = 1 }, Message with { AgeSeconds = oldest }])));
        await queue.RefreshAsync();
        Assert.Equal(level, queue.BadgeLevel);
        Assert.Equal(label, queue.BadgeLabel);
    }

    [Fact]
    public async Task A_hidden_badge_has_no_level()
    {
        SessionQueue? snapshot = new(true, 20, [Message]);
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(snapshot));
        await queue.RefreshAsync();
        Assert.Equal(QueueLevel.Overloaded, queue.BadgeLevel);
        snapshot = SessionQueue.Unavailable;
        await queue.RefreshAsync();
        Assert.Equal(QueueLevel.None, queue.BadgeLevel);
    }

    // #4891 (b): Discard is offered only with the host's sessions.queue.discard capability, names the queued item, and
    // sends the person's reason; done and gone read the queue again, refused says why and leaves it as it was.
    [Fact]
    public async Task Discard_is_offered_only_with_the_capability_and_sends_the_row_and_reason()
    {
        var reads = 0;
        var sent = new List<(string Request, string Reason)>();
        var queue = new SessionQueueViewModel(() => { reads++; return Task.FromResult<SessionQueue?>(Snapshot()); });
        await queue.RefreshAsync();
        var row = Assert.Single(queue.Messages);
        Assert.Equal("request", row.Request);
        Assert.False(row.Discardable);
        Assert.Contains("not offered", await queue.DiscardAsync(row, () => Task.FromResult<string?>("why")));
        Assert.Empty(sent);
        queue.Discarder = (r, reason) => { sent.Add((r.Request, reason)); return Task.FromResult(new QueueActionResult(QueueActionOutcome.Done)); };
        row = Assert.Single(queue.Messages);
        Assert.True(row.Discardable);
        Assert.Equal("Discarded: it will not be typed.", await queue.DiscardAsync(row, () => Task.FromResult<string?>("  stale ask  ")));
        Assert.Equal([("request", "stale ask")], sent);
        Assert.Equal(Tone.Ok, queue.ActionTone);
        Assert.Equal(2, reads);
        queue.Discarder = null;
        Assert.False(Assert.Single(queue.Messages).Discardable);
    }

    [Theory]
    [InlineData(null, "Not discarded.")]
    [InlineData("   ", "Not discarded: give a reason of 1 to 200 characters.")]
    public async Task A_cancelled_or_blank_reason_sends_nothing(string? reason, string status)
    {
        var sent = 0;
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(Snapshot()))
        { Discarder = (_, _) => { sent++; return Task.FromResult(new QueueActionResult(QueueActionOutcome.Done)); } };
        await queue.RefreshAsync();
        Assert.Equal(status, await queue.DiscardAsync(queue.Messages[0], () => Task.FromResult(reason)));
        Assert.Equal("Not discarded: give a reason of 1 to 200 characters.",
            await queue.DiscardAsync(queue.Messages[0], () => Task.FromResult<string?>(new string('x', 201))));
        Assert.Equal(0, sent);
    }

    [Theory]
    [InlineData(QueueActionOutcome.Gone, null, Tone.Ok, "Already gone: it was typed or removed first.", 2)]
    [InlineData(QueueActionOutcome.Refused, "the message is being delivered now", Tone.Warn, "Not discarded: the message is being delivered now.", 1)]
    [InlineData(QueueActionOutcome.Refused, null, Tone.Warn, "Not discarded: the host refused.", 1)]
    [InlineData(QueueActionOutcome.Failed, "lane busy", Tone.Bad, "Not confirmed: lane busy. The queue was read again.", 2)]
    public async Task Each_outcome_says_what_happened_and_rereads_when_the_queue_may_have_changed(
        QueueActionOutcome outcome, string? why, Tone tone, string status, int reads)
    {
        var calls = 0;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot()); })
        { Discarder = (_, _) => Task.FromResult(new QueueActionResult(outcome, why)) };
        await queue.RefreshAsync();
        Assert.Equal(status, await queue.DiscardAsync(queue.Messages[0], () => Task.FromResult<string?>("stale")));
        Assert.Equal(tone, queue.ActionTone);
        Assert.Equal(status, queue.ActionStatus);
        Assert.Equal(reads, calls);
    }

    // Q41 on #10092: a read already on its way when the discard went may predate it, so the reread is a fresh one.
    [Fact]
    public async Task A_discard_reads_the_queue_again_after_a_read_already_on_its_way()
    {
        var calls = 0;
        var stale = new TaskCompletionSource<SessionQueue?>();
        var queue = new SessionQueueViewModel(() => ++calls switch
        {
            1 => Task.FromResult<SessionQueue?>(Snapshot()),
            2 => stale.Task,
            _ => Task.FromResult<SessionQueue?>(new(true, 0, [])),
        })
        { Discarder = (_, _) => Task.FromResult(new QueueActionResult(QueueActionOutcome.Done)) };
        await queue.RefreshAsync();
        var inflight = queue.RefreshAsync();
        var discard = queue.DiscardAsync(queue.Messages[0], () => Task.FromResult<string?>("stale"));
        stale.SetResult(Snapshot());
        Assert.Equal("Discarded: it will not be typed.", await discard);
        await inflight;
        Assert.Equal(3, calls);
        Assert.Empty(queue.Messages);
    }

    // ui.md §9.1 A1/A2: each row's Discard is named for its row and has an AutomationId from its stable key.
    [Fact]
    public async Task Each_discard_is_named_for_its_row_and_keyed_by_its_request()
    {
        var other = Message with { Request = "second", Sender = "Agent on other" };
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(new(true, 2, [Message, other], false)));
        await queue.RefreshAsync();
        var (first, second) = (queue.Messages[0], queue.Messages[1]);
        Assert.StartsWith("Discard", first.DiscardName, StringComparison.Ordinal);
        Assert.Contains("Agent on node", first.DiscardName, StringComparison.Ordinal);
        Assert.Contains(first.QueuedTime, first.DiscardName, StringComparison.Ordinal);
        Assert.NotEqual(first.DiscardName, second.DiscardName);
        Assert.Equal("DiscardQueueMessage-request", first.DiscardId);
        Assert.Equal("DiscardQueueMessage-second", second.DiscardId);
        var button = QueueXaml().Descendants().Single(e => (string?)e.Attribute("Click") == "OnDiscard");
        Assert.Equal("{x:Bind DiscardName}", (string?)button.Attribute("AutomationProperties.Name"));
        Assert.Equal("{x:Bind DiscardId}", (string?)button.Attribute("AutomationProperties.AutomationId"));
    }

    // A1/A2 for #10101's row actions: Move to urgent and Deliver now are named for their row and keyed by its request.
    [Theory]
    [InlineData("OnPromote", "Promote", "Move queued message from", "PromoteQueueMessage-")]
    [InlineData("OnDeliver", "Deliver", "Deliver now: queued message from", "DeliverQueueMessage-")]
    public async Task Each_promote_and_deliver_is_named_for_its_row_and_keyed_by_its_request(string click, string member, string start, string id)
    {
        var other = Message with { Request = "second", Sender = "Agent on other" };
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(new(true, 2, [Message, other], false)));
        await queue.RefreshAsync();
        string Get(QueueMessageRow row, string suffix) => (string)typeof(QueueMessageRow).GetProperty(member + suffix)!.GetValue(row)!;
        var (first, second) = (queue.Messages[0], queue.Messages[1]);
        Assert.StartsWith(start, Get(first, "Name"), StringComparison.Ordinal);
        Assert.Contains("Agent on node", Get(first, "Name"), StringComparison.Ordinal);
        Assert.Contains(first.QueuedTime, Get(first, "Name"), StringComparison.Ordinal);
        Assert.NotEqual(Get(first, "Name"), Get(second, "Name"));
        Assert.Equal(id + "request", Get(first, "Id"));
        Assert.Equal(id + "second", Get(second, "Id"));
        var button = QueueXaml().Descendants().Single(e => (string?)e.Attribute("Click") == click);
        Assert.Equal($"{{x:Bind {member}Name}}", (string?)button.Attribute("AutomationProperties.Name"));
        Assert.Equal($"{{x:Bind {member}Id}}", (string?)button.Attribute("AutomationProperties.AutomationId"));
    }

    // ui.md §9.1 A6: WinUI raises no LiveRegionChanged when a bound TextBlock's text changes, so the view raises it.
    [Fact]
    public void The_action_status_line_is_announced_when_its_words_change()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var line = QueueXaml().Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "QueueActionStatus");
        Assert.Equal("Polite", (string?)line.Attribute("AutomationProperties.LiveSetting"));
        var name = (string?)line.Attribute(x + "Name");
        Assert.NotNull(name);
        var code = File.ReadAllText(Path.Combine(AppRoot(), "SessionQueueView.xaml.cs"));
        Assert.Contains($"{name}.RegisterPropertyChangedCallback(TextBlock.TextProperty", code, StringComparison.Ordinal);
        Assert.Contains($"CreatePeerForElement({name})?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged)", code, StringComparison.Ordinal);
    }

    static string AppRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        return Path.Combine(root!.FullName, "src", "AgentBridge.App");
    }

    static XDocument QueueXaml() => XDocument.Load(Path.Combine(AppRoot(), "SessionQueueView.xaml"));

    [Fact]
    public async Task A_lost_reply_is_not_called_a_discard_and_rereads_the_queue()
    {
        var calls = 0;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot()); })
        { Discarder = (_, _) => Task.FromException<QueueActionResult>(new IOException("the machine is not connected")) };
        await queue.RefreshAsync();
        Assert.Equal("Not confirmed: the machine is not connected. The queue was read again.",
            await queue.DiscardAsync(queue.Messages[0], () => Task.FromResult<string?>("stale")));
        Assert.Equal(Tone.Warn, queue.ActionTone);
        Assert.Equal(2, calls);
        queue.Discarder = (_, _) => Task.FromException<QueueActionResult>(new HostErrorException("only the owner may discard"));
        Assert.Equal("Not discarded: only the owner may discard.", await queue.DiscardAsync(queue.Messages[0], () => Task.FromResult<string?>("stale")));
        Assert.Equal(Tone.Bad, queue.ActionTone);
    }

    // #4891 (c): promote and deliver now follow their own capabilities, send no reason, and a cancelled confirm sends nothing.
    [Fact]
    public async Task Promote_and_deliver_are_offered_per_capability_and_send_the_row_without_a_reason()
    {
        var reads = 0;
        var sent = new List<(string Action, string Request, string? Reason)>();
        var queue = new SessionQueueViewModel(() => { reads++; return Task.FromResult<SessionQueue?>(Snapshot()); });
        await queue.RefreshAsync();
        Assert.Contains("not offered promote", await queue.PromoteAsync(queue.Messages[0], () => Task.FromResult(true)));
        Assert.Contains("not offered deliver now", await queue.DeliverAsync(queue.Messages[0], () => Task.FromResult(true)));
        queue.Promoter = (r, why) => { sent.Add(("promote", r.Request, why)); return Task.FromResult(new QueueActionResult(QueueActionOutcome.Done)); };
        var row = Assert.Single(queue.Messages);
        Assert.True(row.Promotable);
        Assert.False(row.Deliverable);
        Assert.False(row.Discardable);
        Assert.Equal("Not promoted.", await queue.PromoteAsync(row, () => Task.FromResult(false)));
        Assert.Empty(sent);
        Assert.Equal("Promoted: it is urgent now, typed next.", await queue.PromoteAsync(row, () => Task.FromResult(true)));
        queue.Deliverer = (r, why) => { sent.Add(("deliver", r.Request, why)); return Task.FromResult(new QueueActionResult(QueueActionOutcome.Done)); };
        row = Assert.Single(queue.Messages);
        Assert.True(row.Deliverable);
        Assert.Equal("Delivering now: this message and every one waiting before it are urgent.", await queue.DeliverAsync(row, () => Task.FromResult(true)));
        Assert.Equal([("promote", "request", null), ("deliver", "request", null)], sent);
        Assert.Equal(3, reads);
        queue.Promoter = null;
        queue.Deliverer = null;
        Assert.False(Assert.Single(queue.Messages).Promotable);
        Assert.False(queue.Messages[0].Deliverable);
    }

    [Theory]
    [InlineData(QueueActionOutcome.Refused, "the message is being delivered now", Tone.Warn, "Not delivered now: the message is being delivered now.")]
    [InlineData(QueueActionOutcome.Gone, null, Tone.Ok, "Already gone: it was typed or removed first.")]
    public async Task Deliver_now_reports_the_host_outcome(QueueActionOutcome outcome, string? why, Tone tone, string status)
    {
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(Snapshot()))
        { Deliverer = (_, _) => Task.FromResult(new QueueActionResult(outcome, why)) };
        await queue.RefreshAsync();
        Assert.Equal(status, await queue.DeliverAsync(queue.Messages[0], () => Task.FromResult(true)));
        Assert.Equal(tone, queue.ActionTone);
    }

    [Fact]
    public async Task Absent_unavailable_and_empty_queues_hide_the_badge_without_claiming_the_same_state()
    {
        SessionQueue? snapshot = Snapshot();
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(snapshot));
        await queue.RefreshAsync();
        Assert.True(queue.ShowBadge);
        snapshot = null;
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Contains("not supported", queue.Note);
        snapshot = SessionQueue.Unavailable;
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Contains("unavailable", queue.Note);
        snapshot = new(true, 0, []);
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Contains("No queued messages", queue.Note);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task Concurrent_opens_share_a_read_and_a_failure_clears_the_previous_snapshot()
    {
        var gate = new TaskCompletionSource<SessionQueue?>();
        var calls = 0;
        var fail = false;
        var queue = new SessionQueueViewModel(() =>
        {
            calls++;
            return fail ? Task.FromException<SessionQueue?>(new IOException("unavailable")) : gate.Task;
        });
        var first = queue.RefreshAsync();
        var second = queue.RefreshAsync();
        Assert.Equal(1, calls);
        gate.SetResult(Snapshot());
        await Task.WhenAll(first, second);
        Assert.True(queue.ShowBadge);
        fail = true;
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Empty(queue.Messages);
        Assert.Contains("Couldn't load", queue.Note);
        Assert.Contains("Refresh to retry", queue.Note);
        fail = false;
        await queue.RefreshAsync();
        Assert.True(queue.ShowBadge);
    }

    [Fact]
    public async Task A_reply_from_an_old_connection_or_a_detached_card_cannot_restore_a_badge()
    {
        var gate = new TaskCompletionSource<SessionQueue?>();
        long connection = 1;
        var current = true;
        var queue = new SessionQueueViewModel(() => gate.Task, () => current, () => connection);
        var read = queue.RefreshAsync();
        connection++;
        gate.SetResult(Snapshot());
        await read;
        Assert.False(queue.ShowBadge);
        Assert.Empty(queue.Messages);
        await queue.RefreshAsync();
        Assert.True(queue.ShowBadge);
        current = false;
        queue.RefreshAvailability();
        Assert.False(queue.ShowBadge);
        current = true;
        queue.Dispose();
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
    }

    [Fact]
    public async Task A_visible_row_of_an_away_host_raises_once_however_many_layout_passes_ask()
    {
        // SessionsPage.SyncQueueRows marks each drawn row visible at every list layout pass; a raise each time
        // re-bound the inspector's queue list and asked for another pass: a layout cycle while a host was away.
        var current = true;
        long connection = 1;
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(Snapshot(2)), () => current, () => connection);
        await queue.EnsureLoadedAsync();
        Assert.True(queue.ShowBadge);
        var raised = 0;
        queue.PropertyChanged += (_, _) => raised++;
        current = false;
        // The card says the host has gone (one raise); then every pass marks its row visible again.
        queue.RefreshAvailability();
        var row = new object();
        for (var pass = 0; pass < 300; pass++) { queue.SetRailVisible(row, true); }
        Assert.Equal(1, raised);
        var messages = queue.Messages;
        Assert.Empty(messages);
        queue.RefreshAvailability();
        Assert.Same(messages, queue.Messages);
        Assert.Equal(1, raised);
        // Back, then away on a new connection: said again, once.
        current = true;
        connection++;
        await queue.EnsureLoadedAsync();
        Assert.True(queue.ShowBadge);
        raised = 0;
        current = false;
        queue.RefreshAvailability();
        for (var pass = 0; pass < 300; pass++) { queue.SetRailVisible(row, true); }
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task A_read_that_lands_while_the_host_is_away_settles_and_raises_no_more_however_many_passes_ask()
    {
        var gate = new TaskCompletionSource<SessionQueue?>();
        var current = true;
        var queue = new SessionQueueViewModel(() => gate.Task, () => current, () => 1);
        var row = new object();
        queue.SetRailVisible(row, true);
        var read = queue.EnsureLoadedAsync();
        current = false;
        queue.RefreshAvailability();
        gate.SetResult(Snapshot(2));
        await read;
        // The read lands on an old state and settles on the away note itself.
        Assert.Equal("Queue unavailable: the session is not current or connected.", queue.Note);
        var raised = 0;
        queue.PropertyChanged += (_, _) => raised++;
        for (var pass = 0; pass < 300; pass++) { queue.SetRailVisible(row, true); }
        Assert.Equal(0, raised);
        Assert.False(queue.ShowBadge);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_new_connection_while_current_resets_once_and_reloads_once_however_many_passes_ask()
    {
        var calls = 0;
        long connection = 1;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot(2)); }, () => true, () => connection);
        var row = new object();
        queue.SetRailVisible(row, true);
        await queue.EnsureLoadedAsync();
        Assert.Equal(1, calls);
        var raised = 0;
        queue.PropertyChanged += (_, _) => raised++;
        connection++;
        queue.RefreshAvailability();
        for (var pass = 0; pass < 300; pass++) { queue.SetRailVisible(row, true); }
        await queue.EnsureLoadedAsync();
        Assert.Equal(2, calls);
        // The reset, then the new connection's read.
        Assert.Equal(2, raised);
        Assert.True(queue.ShowBadge);
        Assert.Equal("2", queue.Badge);
    }

    [Fact]
    public async Task A_visible_rail_row_loads_when_confirmed_and_once_after_reconnect_but_not_while_hidden()
    {
        var calls = 0;
        var current = false;
        long connection = 1;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot()); },
            () => current, () => connection);
        queue.RailVisible = true;
        Assert.Equal(0, calls);
        current = true;
        queue.RefreshAvailability();
        await queue.EnsureLoadedAsync();
        Assert.Equal(1, calls);
        Assert.True(queue.ShowBadge);
        current = false;
        queue.RefreshAvailability();
        Assert.False(queue.ShowBadge);
        current = true;
        connection++;
        queue.RefreshAvailability();
        await queue.EnsureLoadedAsync();
        queue.RefreshAvailability();
        Assert.Equal(2, calls);
        Assert.True(queue.ShowBadge);
        queue.RailVisible = false;
        connection++;
        queue.RefreshAvailability();
        Assert.Equal(2, calls);
        Assert.False(queue.ShowBadge);
        queue.RailVisible = true;
        await queue.EnsureLoadedAsync();
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Reconnecting_during_a_rail_read_discards_the_old_reply_and_loads_the_new_connection_once()
    {
        var old = new TaskCompletionSource<SessionQueue?>();
        long connection = 1;
        var calls = 0;
        var queue = new SessionQueueViewModel(() => ++calls == 1 ? old.Task : Task.FromResult<SessionQueue?>(Snapshot(2)),
            connection: () => connection);
        queue.RailVisible = true;
        var read = queue.EnsureLoadedAsync();
        connection++;
        queue.RefreshAvailability();
        old.SetResult(Snapshot(9));
        await read;
        await queue.EnsureLoadedAsync();
        Assert.Equal(2, calls);
        Assert.Equal("2", queue.Badge);
    }

    public sealed class QueueViewBehaviorTests
    {
        static readonly Lazy<Type> Probe = new(CompileProbe);

        [Fact]
        public void Loaded_rows_stop_queue_reads_when_the_list_is_hidden_including_rebind_and_recycle()
        {
            var calls = 0;
            long connection = 1;
            SessionQueueViewModel Queue() => new(() => { calls++; return Task.FromResult<SessionQueue?>(new(true, 1, [])); }, connection: () => connection);
            var first = Queue();
            var ui = Activator.CreateInstance(Probe.Value, first)!;
            Call(ui, "AddRow");
            Assert.Equal(1, calls);
            Call(ui, "ListShown", false, true);
            connection++;
            first.RefreshAvailability();
            Assert.Equal(1, calls);
            var second = Queue();
            Call(ui, "ReplaceRow", second);
            Assert.Equal(1, calls);
            Call(ui, "Recycle");
            Assert.Equal(1, calls);
            Call(ui, "ListShown", true, false);
            connection++;
            second.RefreshAvailability();
            Assert.Equal(1, calls);
            Call(ui, "ListShown", true, true);
            Assert.Equal(2, calls);
            Call(ui, "Park");
            connection++;
            second.RefreshAvailability();
            Assert.Equal(2, calls);
        }

        [Fact]
        public void Parking_an_old_row_does_not_hide_the_new_row_for_the_same_card()
        {
            var calls = 0;
            long connection = 1;
            var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(new(true, 1, [])); }, connection: () => connection);
            var ui = Activator.CreateInstance(Probe.Value, queue)!;
            Call(ui, "AddRow");
            Call(ui, "DuplicateRow");
            Call(ui, "Park");
            connection++;
            queue.RefreshAvailability();
            Assert.Equal(2, calls);
            Call(ui, "ListShown", false, true);
            connection++;
            queue.RefreshAvailability();
            Assert.Equal(2, calls);
            Call(ui, "ListShown", true, true);
            Assert.Equal(3, calls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_moved_attached_row_cannot_keep_or_regain_interest_after_its_current_replacement_is_recycled(bool layout)
        {
            var calls = 0;
            long connection = 1;
            var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot()); }, connection: () => connection);
            var ui = Activator.CreateInstance(Probe.Value, queue)!;
            Call(ui, "AddRow");
            Call(ui, "DuplicateRow");
            Call(ui, "Synchronize", layout);
            connection++;
            queue.RefreshAvailability();
            Assert.Equal(2, calls);
            Call(ui, "ParkCurrent");
            Call(ui, "Synchronize", layout);
            connection++;
            queue.RefreshAvailability();
            Assert.Equal(2, calls);
            Call(ui, "Recycle");
            connection++;
            queue.RefreshAvailability();
            Assert.Equal(2, calls);
            Call(ui, "ListShown", false, true);
            Call(ui, "ListShown", true, true);
            connection++;
            queue.RefreshAvailability();
            Assert.Equal(2, calls);
            Call(ui, "RestoreOriginal");
            Call(ui, "Synchronize", layout);
            Assert.Equal(3, calls);
        }

        static object? Call(object probe, string method, params object[] args) => Probe.Value.GetMethod(method)!.Invoke(probe, args);

        static Type CompileProbe()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
            Assert.NotNull(root);
            string Source(string name) => File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", name));
            // Execute actual lifecycle handlers; unrelated row/menu/motion code is outside this probe.
            string Slice(string file, params string[] names)
            {
                var type = CSharpSyntaxTree.ParseText(Source(file)).GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().First();
                return type.WithMembers(SyntaxFactory.List(type.Members.Where(member => member switch
                {
                    MethodDeclarationSyntax m => names.Contains(m.Identifier.ValueText),
                    PropertyDeclarationSyntax p => names.Contains(p.Identifier.ValueText),
                    FieldDeclarationSyntax f => f.Declaration.Variables.Any(v => names.Contains(v.Identifier.ValueText)),
                    ConstructorDeclarationSyntax => true,
                    _ => false,
                }).Select(member => member is ConstructorDeclarationSyntax ctor && file == "SessionsPage.xaml.cs"
                    ? ctor.WithBody(SyntaxFactory.Block(ctor.Body!.Statements.Where(s => s.ToString().StartsWith("List.LayoutUpdated +=", StringComparison.Ordinal) || s.ToString().StartsWith("bindings = new(", StringComparison.Ordinal))))
                    : member))).ToFullString();
            }
            var sources = new[]
            {
                "namespace AgentBridge.App { " + Slice("SessionRow.xaml.cs", "CardProperty", "Card", "attached", "parked", "words",
                    "listVisible", "ListVisible", "SyncQueueVisibility", "OnCard", "Unpark", "hidden", "Hidden", "Park", "Attach", "Detach") + " }",
                "namespace AgentBridge.App { " + Slice("SessionsPage.xaml.cs", "OnRowRecycled", "bindings", "ShowOnScreen", "OnLaneShown", "RowsUnder", "IsCurrentRow", "SyncQueueRows") + " }",
                Stubs,
                """
                global using System;
                global using System.Linq;
                global using System.Collections.Generic;
                global using System.ComponentModel;
                global using AgentBridge.App.Core;
                global using Microsoft.UI.Xaml;
                global using Microsoft.UI.Xaml.Controls;
                global using Microsoft.UI.Xaml.Automation;
                global using Microsoft.UI.Xaml.Media;
                """,
            };
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Append(typeof(SessionQueueViewModel).Assembly.Location).Append(typeof(PendingMessage).Assembly.Location)
                .Distinct().Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("QueueUiProbe", sources.Select(s => CSharpSyntaxTree.ParseText(s)), references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var output = new MemoryStream();
            var result = compilation.Emit(output);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return Assembly.Load(output.ToArray()).GetType("AgentBridge.App.QueueUiProbe")!;
        }

        const string Stubs = """
            namespace Microsoft.UI.Xaml
            {
                public class RoutedEventArgs : EventArgs { }
                public class DependencyPropertyChangedEventArgs(object? old, object? value) : EventArgs
                { public object? OldValue => old; public object? NewValue => value; }
                public class PropertyMetadata(object? value, Action<DependencyObject, DependencyPropertyChangedEventArgs>? changed = null)
                { public object? Value => value; public Action<DependencyObject, DependencyPropertyChangedEventArgs>? Changed => changed; }
                public class DependencyProperty(PropertyMetadata metadata)
                {
                    public PropertyMetadata Metadata => metadata;
                    public static DependencyProperty Register(string name, Type type, Type owner, PropertyMetadata metadata) => new(metadata);
                }
                public class DependencyObject
                {
                    readonly Dictionary<DependencyProperty, object?> values = new();
                    public DependencyObject? Parent;
                    public List<DependencyObject> Children = new();
                    public object? GetValue(DependencyProperty property) => values.GetValueOrDefault(property, property.Metadata.Value);
                    public void SetValue(DependencyProperty property, object? value)
                    {
                        var old = GetValue(property);
                        values[property] = value;
                        if (!Equals(old, value)) { property.Metadata.Changed?.Invoke(this, new(old, value)); }
                    }
                }
                public class UIElement : DependencyObject { }
                public class FrameworkElement : UIElement
                {
                    public bool IsLoaded { get; private set; }
                    public event Action<object, RoutedEventArgs>? Loaded, Unloaded, ActualThemeChanged;
                    public void Load() { IsLoaded = true; Loaded?.Invoke(this, new()); }
                    public void Unload() { IsLoaded = false; Unloaded?.Invoke(this, new()); }
                }
            }
            namespace Microsoft.UI.Xaml.Controls
            {
                public class UserControl : FrameworkElement { }
                public class ListViewBase : FrameworkElement
                {
                    public readonly Dictionary<object, ListViewItem> Containers = new();
                    public object? ContainerFromItem(object card) => Containers.GetValueOrDefault(card);
                    public event EventHandler<object>? LayoutUpdated;
                    public void Relayout() => LayoutUpdated?.Invoke(this, new());
                }
                public class ListViewItem : FrameworkElement { public object? ContentTemplateRoot { get; set; } }
                public class ContainerContentChangingEventArgs
                { public ListViewItem? ItemContainer { get; set; } public bool InRecycleQueue { get; set; } }
            }
            namespace Microsoft.UI.Xaml.Media
            {
                public static class VisualTreeHelper
                {
                    public static DependencyObject? GetParent(DependencyObject node) => node.Parent;
                    public static int GetChildrenCount(DependencyObject node) => node.Children.Count;
                    public static DependencyObject GetChild(DependencyObject node, int i) => node.Children[i];
                }
            }
            namespace Microsoft.UI.Xaml.Automation
            {
                public static class AutomationProperties
                { public static void SetAutomationId(FrameworkElement element, string id) { } }
            }
            namespace AgentBridge.App.Core
            {
                public class SessionCardViewModel(SessionQueueViewModel queue)
                {
                    public SessionQueueViewModel Queue => queue;
                    public string Id => "fake";
                    public event PropertyChangedEventHandler? PropertyChanged;
                }
                public class PaneLayoutViewModel { public bool ShowList = true, OnScreen = true; }
            }
            namespace AgentBridge.App
            {
                public class FakeBindings { public void Update() { } public void StopTracking() { } }
                public static class Motion { public static void Settle(object value) { } }
                public sealed partial class SessionRow
                {
                    readonly FakeBindings Bindings = new();
                    void InitializeComponent() { }
                    void OnCardChanged(object? sender, PropertyChangedEventArgs e) { }
                    void Settle() { }
                    void NameRow() { }
                    void ShowWords() { }
                    void TakeFocus() { }
                }
                public sealed partial class SessionsPage
                {
                    readonly FakeBindings Bindings = new();
                    public PaneLayoutViewModel Layout = new();
                    public readonly ListViewBase List = new();
                    readonly Guard laneGuard = new();
                    void KeepFocusWithSession(object? sender, object e) { }
                    static FrameworkElement? SelectionBar(ListViewItem item) => null;
                    void GuardLane() { }
                    public void Add(SessionRow row)
                    {
                        var item = new ListViewItem { ContentTemplateRoot = row, Parent = List };
                        row.Parent = item; item.Children.Add(row); List.Children.Add(item);
                        List.Containers[row.Card!] = item;
                    }
                    public void Recycle(SessionRow row, bool parked) => OnRowRecycled(List, new()
                        { ItemContainer = (ListViewItem)row.Parent!, InRecycleQueue = parked });
                    public void Shown(bool list, bool screen)
                    {
                        Layout.ShowList = list; Layout.OnScreen = screen;
                        OnLaneShown(this, new(nameof(PaneLayoutViewModel.ShowList)));
                    }
                    class Guard { public bool Shown(bool visible, DateTimeOffset now) => false; }
                }
                public sealed class QueueUiProbe(SessionQueueViewModel queue)
                {
                    readonly SessionsPage page = new();
                    SessionRow? row, current;
                    public void AddRow()
                    {
                        row = new() { Card = new(queue) };
                        page.Add(row); current = row;
                        row.Load();
                        page.Recycle(row, false);
                    }
                    public void DuplicateRow()
                    {
                        var duplicate = new SessionRow { Card = row!.Card };
                        page.Add(duplicate); current = duplicate;
                        duplicate.Load();
                        page.Recycle(duplicate, false);
                    }
                    public void ReplaceRow(SessionQueueViewModel next)
                    {
                        page.List.Containers.Remove(row!.Card!);
                        row.Card = new(next); page.List.Containers[row.Card] = (ListViewItem)row.Parent!;
                    }
                    public void Synchronize(bool layout) { if (layout) { page.List.Relayout(); } else { page.Shown(true, true); } }
                    public void ParkCurrent() { page.List.Containers.Remove(current!.Card!); page.Recycle(current, true); }
                    public void RestoreOriginal() => page.List.Containers[row!.Card!] = (ListViewItem)row.Parent!;
                    public void ListShown(bool list, bool screen) => page.Shown(list, screen);
                    public void Recycle() { page.Recycle(row!, true); page.Recycle(row!, false); }
                    public void Park() => page.Recycle(row!, true);
                }
            }
            """;
    }
}
