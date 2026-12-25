using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Leaf 6 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 6), host core and CLI.
public sealed class MailboxPersonCommandsTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-inbox-person-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = []; readonly List<string> logs = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = []; readonly HashSet<Guid> served = []; readonly Composer composer = new();
    readonly DeliveryJournal journal; readonly MailboxStore store; readonly DoorbellRinger ringer; readonly MailboxPersonCommands inbox;
    readonly AgentBridge.Host.Delivery.DeliveryGate gate;
    long free = 2L << 30; bool alive = true; Guid broken;

    sealed class Composer : IDoorbellComposer
    {
        public readonly List<string> Typed = [];
        public DoorbellKeys Keys = DoorbellKeys.Submitted;
        public bool? Fit;
        public bool CanType(string session, string text) => Fit != false;
        public bool? Fits(string session, string text) => Fit;
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter) { Typed.Add(text); return Keys; }
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) => false;
    }

    public MailboxPersonCommandsTests()
    {
        journal = new(new byte[32], lines.Add, _ => { }, null, time: time);
        store = new(folder, journal, i => blobs.TryAdd(i.Request, i), blobs.ContainsKey, id => blobs.Remove(id), () => free, logs.Add, time);
        gate = new(time);
        ringer = new(store, journal, composer, time, logs.Add, gate);
        inbox = new(store, journal, id => id == broken ? throw new IOException("disk") : blobs.GetValueOrDefault(id), _ => served, ringer,
            s => alive && s == S ? (new DoorbellTarget(S, 42, 1234), 7) : null, Path.Combine(folder, "inbox-spill"), () => free, time, logs.Add);
    }

    public void Dispose() { journal.Dispose(); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    DeliveryQueueItem Offer(string cls, string body, string sender = "peer", string priority = "normal")
    {
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new(sender, Owner: cls == "owner"), body, "account", new(42, time.GetUtcNow()), time.GetUtcNow());
        Assert.Equal(MailboxAdmission.Queued, store.Accept(item, cls, priority));
        return item;
    }

    InboxPersonReply Run(string verb, string? sender = null, string? through = null, string? text = null, string session = S) =>
        inbox.Run(new(verb, session, sender, through, text));
    string States() => string.Join(',', journal.Mailbox(S).Select(e => e.State + ":" + e.Reason));
    string[] Spilled() => Directory.GetFiles(Path.Combine(folder, "inbox-spill"));

    [Fact]
    public void Show_lists_counts_and_metadata_and_prints_one_body_even_expired_but_never_marks_read()
    {
        Offer("agent", "old words", priority: "fyi"); time.Advance(TimeSpan.FromMinutes(61));
        Offer("agent", "new words"); Offer("owner", "owner words", "dan"); Offer("agent", "other words", "bob");
        Assert.Equal(1, store.Expire(S)); var (before, states) = (lines.Count, States());
        var shown = Run("show").Text!;
        Assert.Contains("class=agent sender=peer expired=1 unread=1", shown); Assert.Contains("class=owner sender=dan unread=1", shown);
        Assert.Contains("m1 class=agent sender=peer pri=fyi state=expired", shown); Assert.DoesNotContain("words", shown);
        Assert.Contains("] old words", Run("show", text: "m1").Text); Assert.Contains("] owner words", Run("show", text: "m3").Text);
        Assert.DoesNotContain("sender=bob", Run("show", sender: "peer").Text); Assert.DoesNotContain("m4 ", Run("show", through: "m3").Text);
        Assert.All(new[] { Run("show", text: "m9"), Run("show", "peer", text: "m3"), Run("show", through: "m2", text: "m3") },
            r => Assert.Equal("no-such-message", r.Refused));
        Assert.Equal((before, states), (lines.Count, States())); Assert.All(logs, l => Assert.DoesNotContain("words", l));
    }

    // #6669 slice 1: mail never rung (console too narrow) says so in show, in the expiry log and in the sender's expired outcome.
    [Fact]
    public void Mail_never_rung_for_width_is_named_in_show_the_expiry_log_and_the_expired_outcome()
    {
        var notice = Offer("agent", "old words", priority: "fyi"); composer.Fit = false;
        Assert.Equal("doorbell-width", ringer.Ring(new(S, 42, 1234), 1));
        Assert.Contains("m1 class=agent sender=peer pri=fyi state=unread unrung=width", Run("show").Text);
        time.Advance(TimeSpan.FromMinutes(31)); Assert.Equal(1, store.Expire(S));
        Assert.Contains("state=expired unrung=width", Run("show").Text);
        Assert.Contains($"mailbox expiry: session={S}, expired=1, unrung=1", logs);
        Assert.Equal(("expired", true), journal.MailboxOutcome(notice.Request, S, notice.Sender) is { } o ? (o.Outcome, o.Unrung) : default);
    }

    [Fact]
    public void Purge_drops_selected_unread_in_one_batch_deletes_blobs_and_logs_one_line_without_text_skipping_served_pages()
    {
        var a = Offer("agent", "secret one"); var b = Offer("owner", "secret two", "dan"); var c = Offer("agent", "secret three");
        var d = Offer("agent", "secret four"); var e = Offer("agent", "secret five", "bob");
        served.Add(c.Request); Assert.Equal([d.Request], store.Hold(S, "page", [d.Request]));
        Assert.Equal("purged=2 skipped=2 seq=m1-m2\n", Run("purge", through: "m4").Text); Assert.False(blobs.ContainsKey(a.Request) || blobs.ContainsKey(b.Request));
        Assert.Equal("dropped:purged,dropped:purged,mailboxed:,mailboxed:,mailboxed:", States());
        Assert.True(blobs.ContainsKey(c.Request) && blobs.ContainsKey(d.Request) && blobs.ContainsKey(e.Request));
        Assert.Equal("inbox purge: session=" + S + " count=2 seq=m1-m2", Assert.Single(logs, l => l.StartsWith("inbox purge", StringComparison.Ordinal)));
        Assert.All(logs, l => Assert.DoesNotContain("secret", l));
        Assert.Equal("purged=0 skipped=0\n", Run("purge", sender: "nobody").Text); store.Release(S, "page"); served.Clear();
        Assert.Equal("purged=1 skipped=0 seq=m5-m5\n", Run("purge", sender: "bob").Text);
    }

    [Fact]
    public void Spill_writes_one_private_file_of_unread_and_expired_and_marks_nothing_within_its_quotas()
    {
        Offer("agent", "gone words"); time.Advance(TimeSpan.FromMinutes(61));
        Offer("agent", "kept words"); Offer("agent", "read words"); Offer("owner", "owner words", "dan");
        store.Expire(S); store.Commit(S, [new(journal.Mailbox(S)[2].Id, "read")]); var (count, states) = (lines.Count, States());
        var path = Run("spill").Text!.Trim(); var spilled = File.ReadAllText(path); Assert.StartsWith(Path.Combine(folder, "inbox-spill"), path);
        Assert.Contains("] gone words", spilled); Assert.Contains("] kept words", spilled); Assert.Contains("] owner words", spilled);
        Assert.DoesNotContain("read words", spilled); Assert.Equal((count, states), (lines.Count, States()));
        for (var i = 1; i < 10; i++) { Assert.NotNull(Run("spill").Text); } Assert.Equal("spill-quota", Run("spill").Refused);
        time.Advance(TimeSpan.FromDays(7)); inbox.Sweep(); Assert.Empty(Spilled());
        Assert.NotNull(Run("spill").Text); Assert.Single(Spilled());
        free = (1L << 30) - 1; Assert.Equal("lowDisk", Run("spill").Refused);
    }

    [Fact]
    public void Spill_stops_at_8_MiB_and_names_what_it_left_out_without_loading_it()
    {
        for (var i = 0; i < 9; i++) { broken = Offer("agent", new string((char)('a' + i), 1 << 20)).Request; }
        var spilled = File.ReadAllText(Run("spill").Text!.Split('\n')[0]);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(spilled), 7 << 20, 8 << 20); Assert.EndsWith("omitted=2 (8 MiB spill cap)\n", spilled);
        var shown = Run("show", text: "m1").Text!; Assert.EndsWith("or use inbox spill]\n", shown);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(new InboxPersonReply(shown), AgentBridge.Protocol.ProtocolJson.Options).Length < 60_000);
    }

    [Fact]
    public void Spill_names_unavailable_bodies_refuses_when_none_load_and_leaves_no_file_when_a_write_fails()
    {
        blobs.Remove(Offer("agent", "trimmed").Request);
        Assert.Equal("body-unavailable", Run("spill").Refused); Assert.Empty(Spilled());
        Offer("agent", "kept"); var reply = Run("spill").Text!;
        Assert.EndsWith("] kept\n\nunavailable=1 (body gone)\n", File.ReadAllText(reply.Split('\n')[0])); Assert.EndsWith("\nunavailable=1 (body gone)\n", reply);
        broken = Offer("agent", "breaks").Request; Assert.Throws<IOException>(() => Run("spill")); Assert.Single(Spilled());
    }

    [Fact]
    public void A_short_id_names_the_one_session_with_mail_it_prefixes_and_two_such_sessions_refuse()
    {
        Offer("agent", "words"); const string Short = "0f8e2c1a3b4d4e5f";
        Assert.Contains("m1 class=agent", Run("show", session: Short).Text); Assert.Equal("rung\n", Run("ring", session: Short).Text);
        Assert.Equal("no messages\n", Run("show", session: "0f8e2c1a3b4d4e50").Text);
        var twin = new DeliveryQueueItem(Guid.NewGuid(), S[..^1] + "c", S[..^1] + "c", new("peer"), "twin", "account", new(43, time.GetUtcNow()), time.GetUtcNow());
        Assert.Equal(MailboxAdmission.Queued, store.Accept(twin, "agent", "normal"));
        Assert.Equal("session-ambiguous", Run("show", session: Short).Refused); Assert.Contains("m1 class=agent", Run("show").Text);
    }

    [Fact]
    public void A_manual_ring_runs_expiry_first_sparing_served_pages_and_waits_out_a_deferred_expiry_so_a_message_past_its_ttl_never_rings()
    {
        Offer("agent", "stale", priority: "fyi"); served.Add(Offer("agent", "served", priority: "fyi").Request); time.Advance(TimeSpan.FromMinutes(61)); Offer("agent", "fresh");
        Assert.Equal("rung\n", Run("ring").Text); Assert.Equal("dropped:ttl,mailboxed:,mailboxed:", States());
        Assert.Contains(" n=2 seq=m2-m3 ", composer.Typed[^1]);
        Assert.True(ringer.Sighted(new(S, 42, 1234), composer.Typed[^1], 8)); served.Clear(); Assert.Equal("expiry-deferred", Run("ring").Refused);
        time.Advance(TimeSpan.FromMilliseconds(1)); Assert.Equal("rung\n", Run("ring").Text); Assert.Contains(" n=1 seq=m3-m3 ", composer.Typed[^1]);
    }

    [Fact]
    public void A_manual_ring_skips_the_backoff_but_never_a_pending_ring_and_needs_a_live_session()
    {
        Offer("agent", "words");
        Assert.Equal("rung", ringer.Ring(new(S, 42, 1234), 1)); Assert.True(ringer.Sighted(new(S, 42, 1234), composer.Typed[^1], 2));
        Assert.Equal("doorbell-waiting", ringer.Ring(new(S, 42, 1234), 3)); Assert.Equal("rung\n", Run("ring").Text);
        composer.Keys = DoorbellKeys.Uncertain; Assert.True(ringer.Sighted(new(S, 42, 1234), composer.Typed[^1], 8));
        Assert.Equal("doorbell-parked", Run("ring").Refused); var typed = composer.Typed.Count;
        Assert.Equal("doorbell-parked", Run("ring").Refused); Assert.Equal(typed, composer.Typed.Count);
        alive = false; Assert.Equal("no-live-session", Run("ring").Refused);
    }

    // #5979 P1: a person's ring takes no keys while a failed injector's worker may still be typing, or the shared gate's journal is uncertain.
    [Fact]
    public void A_manual_ring_types_nothing_while_a_failed_injector_worker_may_still_type_or_the_journal_is_uncertain()
    {
        Offer("agent", "words"); var worker = new TaskCompletionSource();
        gate.MarkWorkerUncertain(worker.Task); Assert.Equal("composer-busy", Run("ring").Refused); Assert.Empty(composer.Typed);
        worker.SetResult(); Assert.Equal("rung\n", Run("ring").Text); Assert.True(ringer.Sighted(new(S, 42, 1234), composer.Typed[^1], 8));
        Offer("agent", "more"); gate.MarkJournalUncertain(); Assert.Equal("composer-busy", Run("ring").Refused); Assert.Single(composer.Typed);
    }

    [Theory]
    [InlineData("show", "bad id", null, null, "session-id")]
    [InlineData("show", S, "9", null, "through")]
    [InlineData("show", S, null, "m0", "text")]
    [InlineData("purge", S, null, "m1", "text")]
    [InlineData("read", S, null, null, "verb")]
    public void Malformed_requests_are_refused_by_name(string verb, string session, string? through, string? text, string reason) =>
        Assert.Equal(reason, Run(verb, through: through, text: text, session: session).Refused);

    [Fact]
    public async Task The_cli_refuses_inside_an_agent_session_or_on_bad_usage_before_calling_the_host()
    {
        var (output, error, calls) = (new StringWriter(), new StringWriter(), new List<object>());
        object reply = new { text = "purged=1\n" };
        Task<int> Cli(bool agent, params string[] args) => InboxCommands.RunAsync(args, folder, () => agent, output, error, (_, data) =>
        { calls.Add(data); return Task.FromResult(JsonSerializer.SerializeToElement(reply)); });
        Assert.Equal(4, await Cli(true, "inbox", "purge", "--session-id", S)); Assert.Equal(2, await Cli(false, "inbox", "purge"));
        Assert.Equal(2, await Cli(false, "inbox", "ring", "--session-id", S, "--sender", "x"));
        Assert.Equal(2, await Cli(false, "inbox", "spill", "--session-id", S, "--text", "m1"));
        Assert.Equal(2, await Cli(false, "inbox", "show", "--session-id", S, "--session-id", S)); Assert.Empty(calls);
        Assert.Equal(0, await Cli(false, "inbox", "purge", "--session-id", S, "--through", "m3")); Assert.Equal("purged=1\n", output.ToString());
        Assert.Equal(new InboxPersonRequest("purge", S, null, "m3"), Assert.Single(calls));
        reply = new { refused = "doorbell-parked" }; Assert.Equal(4, await Cli(false, "inbox", "ring", "--session-id", S));
        Assert.Contains("refused: doorbell-parked", error.ToString());
    }
}
