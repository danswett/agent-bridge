using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5918: the host-pipe inbox.read and inbox.commit ops over MailboxReader (docs/protocol/local-pipe.md).
public sealed class InboxReadOpsTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-inbox-ops-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = []; readonly List<string> logs = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    readonly DateTimeOffset started; readonly DeliveryJournal journal; readonly MailboxStore store; readonly MailboxReader reader;
    readonly Func<IProtocolChannel, string, JsonElement, Task<object?>> handler;

    public InboxReadOpsTests()
    {
        started = time.GetUtcNow().AddHours(-1);
        journal = new(new byte[32], lines.Add, _ => { }, null, time: time);
        store = new(folder, journal, i => blobs.TryAdd(i.Request, i), blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, _ => { }, time);
        InboxSession[] live = [new("s1", new(42, started), "account"), new("s2", new(43, started), "account"), new(Canon, new(44, started), "account")];
        reader = new(store, journal, id => blobs.GetValueOrDefault(id), _ => true, () => live, logs.Add);
        handler = LocalApi.Handler(null!, null!, null!, logs.Add, mailbox: new InboxReadOps(reader));
    }

    public void Dispose() { journal.Dispose(); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    ProcessAncestry InS1 => new([new(900, started, "pwsh.exe"), new PeerProcess(42, started, "node.exe")], true);

    static LocalChannel Pipe(ProcessAncestry ancestry)
    {
        var constructor = typeof(LocalChannel).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        var local = (LocalChannel)constructor.Invoke([Stream.Null, "fixture", "fixture", "local", null, ProtocolJson.Options, 8]);
        typeof(LocalChannel).GetProperty(nameof(LocalChannel.Peer))!.SetValue(local, new PipePeer(int.MaxValue, "fixture", false, "agent") { Ancestry = ancestry });
        return local;
    }

    const string Canon = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";

    void Offer(string cls, string body, string sender = "peer sender", string session = "s1", int pid = 42)
    {
        var item = new DeliveryQueueItem(Guid.NewGuid(), session, session, new(sender, Owner: cls == "owner"), body, "account", new(pid, started), time.GetUtcNow());
        Assert.Equal(MailboxAdmission.Queued, store.Accept(item, cls, "normal"));
    }

    async Task<InboxReply> Call(string op, object data, ProcessAncestry? caller = null, Func<IProtocolChannel, string, JsonElement, Task<object?>>? with = null)
    {
        await using var channel = Pipe(caller ?? InS1);
        return Assert.IsType<InboxReply>(await (with ?? handler)(channel, op, data is JsonElement raw ? raw : JsonSerializer.SerializeToElement(data)));
    }

    string[] States() => journal.Mailbox("s1").Select(e => e.State).ToArray();

    [Fact]
    public async Task Read_serves_host_headed_sections_and_only_the_commit_of_its_page_acks()
    {
        Offer("agent", "agent words"); Offer("owner", "owner words");
        var page = await Call("inbox.read", new { session = "s1" });
        Assert.Matches(@"(?s)\A\[ab:section=owner\].*owner words.*\[ab:section=agent\].*agent words.*\nend page=p[0-9a-f]{16} through=m2 more=false\z", page.Text);
        Assert.Equal(["mailboxed", "mailboxed"], States());
        Assert.Equal(page, await Call("inbox.read", new { session = "s1", page = page.Page }));
        Assert.Equal(page, await Call("inbox.read", new { session = "s1", page = "last" }));
        Assert.Equal(["mailboxed", "mailboxed"], States());
        Assert.Equal(new InboxReply(Refused: "page"), await Call("inbox.commit", new { session = "s1", page = "last" }));
        Assert.Equal(new InboxReply(Page: page.Page), await Call("inbox.commit", new { session = "s1", page = page.Page }));
        Assert.Equal(["read", "read"], States());
    }

    [Fact]
    public async Task A_session_id_or_ancestry_mismatch_is_refused_with_a_fixed_cause_and_logs_no_body_or_sender()
    {
        Offer("agent", "secret words");
        var page = await Call("inbox.read", new { session = "s1" });
        var count = lines.Count;
        var inS2 = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(43, started, "node.exe")], true);
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.read", new { session = "s2" }));
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.read", new { session = "s1" }, inS2));
        Assert.Equal(new InboxReply(Refused: "ancestry-unreadable"), await Call("inbox.read", new { session = "s1" }, ProcessAncestry.Unknown));
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.commit", new { session = "s1", page = page.Page }, inS2));
        Assert.Equal(new InboxReply(Refused: "page"), await Call("inbox.commit", new { session = "s2", page = page.Page }, inS2));
        Assert.Equal(count, lines.Count);
        Assert.Equal(["mailboxed"], States());
        Assert.All(logs, l => Assert.DoesNotContain("secret", l));
        Assert.All(logs, l => Assert.DoesNotContain("peer sender", l));
    }

    [Fact]
    public async Task An_empty_mailbox_and_expired_messages_return_the_typed_empty_and_count_only_texts()
    {
        Assert.Matches(@"\ANo unread messages\.\n\nend page=p[0-9a-f]{16} through=m0 more=false\z", (await Call("inbox.read", new { session = "s1" })).Text);
        Offer("agent", "stale words");
        store.Commit("s1", journal.Mailbox("s1").Select(e => new MailboxChange(e.Id, "dropped", "ttl")).ToArray());
        var page = await Call("inbox.read", new { session = "s1" });
        Assert.Matches(@"\ANo unread messages\.\n\nexpired from=peer%20sender count=1\nend page=", page.Text);
        Assert.DoesNotContain("stale", page.Text);
        Assert.Null((await Call("inbox.commit", new { session = "s1", page = page.Page })).Refused);
        Assert.DoesNotContain("expired", (await Call("inbox.read", new { session = "s1" })).Text);
    }

    [Fact]
    public async Task Every_page_fits_the_pipe_reply_cap_and_more_pages_follow_after_each_commit()
    {
        for (var i = 0; i < 8; i++) { Offer("agent", new string('"', 4000)); }
        var pages = 0;
        for (var more = true; more; pages++)
        {
            var page = await Call("inbox.read", new { session = "s1" });
            Assert.True(ProtocolJson.ByteCount(new { re = long.MaxValue, ok = true, result = page }) <= ProtocolJson.MaxMessageBytes);
            Assert.Null((await Call("inbox.commit", new { session = "s1", page = page.Page })).Refused);
            more = page.More == true;
        }
        Assert.True(pages > 1);
        Assert.All(States(), s => Assert.Equal("read", s));
    }

    // #5865: only a successful fresh read proves the caller's reader; a refusal, replay, commit or read before the lane opens does not.
    [Fact]
    public async Task Only_a_successful_read_names_its_session_as_a_proven_reader()
    {
        List<string> by = []; MailboxReader? opened = null;
        var lazy = LocalApi.Handler(null!, null!, null!, logs.Add, mailbox: new InboxReadOps(() => opened) { ReadBy = t => by.Add(t.Session) });
        Assert.Equal(new InboxReply(Refused: "unavailable"), await Call("inbox.read", new { session = "s1" }, with: lazy));
        opened = reader;
        Offer("agent", "words");
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.read", new { session = "s2" }, with: lazy));
        Assert.Empty(by);
        var page = await Call("inbox.read", new { session = "s1" }, with: lazy);
        await Call("inbox.read", new { session = "s1", page = page.Page }, with: lazy);
        await Call("inbox.commit", new { session = "s1", page = page.Page }, with: lazy);
        Assert.Equal(["s1"], by);
    }

    // #6191: the advert names the incarnation the read served, though the roster moves before any second lookup.
    [Fact]
    public async Task A_read_names_the_incarnation_it_served_though_the_roster_moves_after()
    {
        InboxSession first = new("s1", new(42, started), "account"); var now = first; List<DoorbellTarget> by = []; Offer("agent", "words");
        var moving = new MailboxReader(store, journal, id => blobs.GetValueOrDefault(id), _ => (now = first with { Process = new(42, started.AddMilliseconds(500)) }) is not null, () => [now], logs.Add);
        Assert.Null((await Call("inbox.read", new { session = "s1" }, with: LocalApi.Handler(null!, null!, null!, logs.Add, mailbox: new InboxReadOps(moving) { ReadBy = by.Add }))).Refused);
        Assert.Equal([new DoorbellTarget("s1", 42, started.UtcTicks)], by);
    }

    // #9085 S3: no doorbell is typed into an elevated session, so it asks for its unread range itself; asking reads, acks and proves nothing.
    [Fact]
    public async Task Unread_names_the_unread_range_as_the_doorbell_line_and_reads_acks_or_proves_nothing()
    {
        List<string> by = [];
        var ops = LocalApi.Handler(null!, null!, null!, logs.Add, mailbox: new InboxReadOps(reader) { ReadBy = t => by.Add(t.Session) });
        var inCanon = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(44, started, "node.exe")], true);
        Assert.Equal(new InboxReply(Text: ""), await Call("inbox.unread", new { session = Canon }, inCanon, ops));
        Offer("agent", "one", session: Canon, pid: 44); Offer("owner", "two", session: Canon, pid: 44);
        var count = lines.Count;
        Assert.Equal(new InboxReply(Text: "[ab:inbox r=0 n=2 seq=m1-m2 run: agent-bridge-host inbox read --session-id 0f8e2c1a3b4d4e5f --through m2]"),
            await Call("inbox.unread", new { session = Canon }, inCanon, ops));
        Assert.Equal(count, lines.Count);
        Assert.Equal(["mailboxed", "mailboxed"], journal.Mailbox(Canon).Select(e => e.State));
        Assert.Empty(by);
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.unread", new { session = Canon }, with: ops));
        Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.unread", new { session = Canon, page = "last" }, inCanon, ops));
    }

    // #9085 S3d-2: an unproven elevated session's mail is held unfiled and no probe may be typed into it, so `inbox wait` asks
    // once with prove=reader: the same CLI proof a read gives its bound incarnation, with nothing read, acked or changed in the reply.
    [Fact]
    public async Task Unread_with_prove_reader_proves_only_the_callers_own_bound_incarnation_and_changes_nothing_else()
    {
        List<DoorbellTarget> by = [];
        var ops = LocalApi.Handler(null!, null!, null!, logs.Add, mailbox: new InboxReadOps(reader) { ReadBy = by.Add });
        var inCanon = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(44, started, "node.exe")], true);
        Assert.Equal(new InboxReply(Text: ""), await Call("inbox.unread", new { session = Canon, prove = "reader" }, inCanon, ops));
        Assert.Equal([new DoorbellTarget(Canon, 44, started.UtcTicks)], by);
        Offer("agent", "one", session: Canon, pid: 44);
        var count = lines.Count;
        Assert.Equal(new InboxReply(Text: "[ab:inbox r=0 n=1 seq=m1-m1 run: agent-bridge-host inbox read --session-id 0f8e2c1a3b4d4e5f --through m1]"),
            await Call("inbox.unread", new { session = Canon, prove = "reader" }, inCanon, ops));
        Assert.Equal(count, lines.Count);
        Assert.Equal(["mailboxed"], journal.Mailbox(Canon).Select(e => e.State));
        by.Clear();
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.unread", new { session = Canon, prove = "reader" }, with: ops));
        Assert.Equal(new InboxReply(Refused: "ancestry-unreadable"), await Call("inbox.unread", new { session = Canon, prove = "reader" }, ProcessAncestry.Unknown, ops));
        Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.unread", new { prove = "reader" }, inCanon, ops));
        Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.unread", new { session = Canon, prove = "yes" }, inCanon, ops));
        Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.read", new { session = Canon, prove = "reader" }, inCanon, ops));
        Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.commit", new { session = Canon, page = "last", prove = "reader" }, inCanon, ops));
        await Call("inbox.unread", new { session = Canon }, inCanon, ops);
        Assert.Empty(by);
    }

    // #9085 S3b-2: `send` names its target, not its caller, so it asks with the session omitted; only unread binds that by
    // ancestry alone, fails closed as the named bind does, and answers only for the caller's own session.
    [Fact]
    public async Task Unread_with_the_session_omitted_binds_the_caller_by_ancestry_alone_and_shows_only_its_own_mail()
    {
        var inCanon = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(44, started, "node.exe")], true);
        Offer("agent", "not yours"); Offer("agent", "yours", session: Canon, pid: 44);
        Assert.Equal(new InboxReply(Text: "[ab:inbox r=0 n=1 seq=m1-m1 run: agent-bridge-host inbox read --session-id 0f8e2c1a3b4d4e5f --through m1]"),
            await Call("inbox.unread", new { }, inCanon));
        var inS2 = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(43, started, "node.exe")], true);
        Assert.Equal(new InboxReply(Text: ""), await Call("inbox.unread", new { }, inS2));
        var both = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(44, started, "node.exe"), new PeerProcess(42, started, "node.exe")], true);
        Assert.Equal(new InboxReply(Refused: "ancestry-ambiguous"), await Call("inbox.unread", new { }, both));
        Assert.Equal(new InboxReply(Refused: "ancestry-unreadable"), await Call("inbox.unread", new { }, ProcessAncestry.Unknown));
        Assert.Equal(new InboxReply(Refused: "session-mismatch"), await Call("inbox.unread", new { }, new([new(900, started, "pwsh.exe")], true)));
        // A read never binds by ancestry alone: id-less, it is #6669's resolve, which needs every step's user and level.
        Assert.Equal(new InboxReply(Refused: "ancestry-unreadable"), await Call("inbox.read", new { }, inCanon));
        Assert.Equal(["mailboxed"], States());
    }

    // #9121: unread counts only what a read would show (doorbell-mailbox-delivery.md), so held mail alone rings nothing and
    // `inbox wait` never loops on a read that exits held-only.
    [Fact]
    public async Task Unread_counts_only_what_a_read_would_show_so_held_mail_alone_is_empty()
    {
        var fenced = new MailboxReader(store, journal, id => blobs.GetValueOrDefault(id), i => !i.Body.StartsWith("held", StringComparison.Ordinal),
            () => [new InboxSession(Canon, new(44, started), "account")], logs.Add);
        var ops = LocalApi.Handler(null!, null!, null!, logs.Add, mailbox: new InboxReadOps(fenced));
        var inCanon = new ProcessAncestry([new(900, started, "pwsh.exe"), new PeerProcess(44, started, "node.exe")], true);
        Offer("agent", "held one", session: Canon, pid: 44);
        var count = (lines.Count, logs.Count);
        Assert.Equal(new InboxReply(Text: ""), await Call("inbox.unread", new { session = Canon }, inCanon, ops));
        Offer("agent", "shown", session: Canon, pid: 44); Offer("agent", "held two", session: Canon, pid: 44);
        count = (lines.Count, logs.Count);
        Assert.Equal(new InboxReply(Text: "[ab:inbox r=0 n=1 seq=m2-m2 run: agent-bridge-host inbox read --session-id 0f8e2c1a3b4d4e5f --through m2]"),
            await Call("inbox.unread", new { session = Canon }, inCanon, ops));
        Assert.Equal(count, (lines.Count, logs.Count));
        Assert.Equal(["mailboxed", "mailboxed", "mailboxed"], journal.Mailbox(Canon).Select(e => e.State));
    }

    [Fact]
    public async Task No_reader_a_non_pipe_channel_or_a_malformed_request_is_refused_before_anything_is_read()
    {
        Offer("agent", "kept words");
        var count = lines.Count;
        Assert.Equal(new InboxReply(Refused: "unavailable"), await Call("inbox.read", new { session = "s1" }, with: LocalApi.Handler(null!, null!, null!)));
        Assert.Equal(new InboxReply(Refused: "unavailable"), Assert.IsType<InboxReply>(
            await handler(new RelayChannel(), "inbox.read", JsonSerializer.SerializeToElement(new { session = "s1" }))));
        object[] malformed = [new[] { "s1" }, new { session = 1 }, new { session = "s1", body = "x" }, new { session = "s1", through = "m1", page = "last" }];
        foreach (var data in malformed) { Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.read", data)); }
        foreach (var raw in new[] { """{"session":"\uD800"}""", """{"session":"s1","page":"\uDC00"}""", """{"\uD800":"s1"}""" })
        { Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.read", JsonDocument.Parse(raw).RootElement)); }
        foreach (var data in new object[] { new { session = "s1" }, new { session = "s1", page = "last", through = "m1" } })
        { Assert.Equal(new InboxReply(Refused: "request"), await Call("inbox.commit", data)); }
        Assert.Equal(count, lines.Count);
        Assert.Equal(["mailboxed"], States());
        Assert.Contains(logs, l => l == "inbox read refused: reason=request op=inbox.commit");
        var credentials = new AgentCredentials(folder, "machine");
        await using var script = Pipe(InS1);
        credentials.Accept(script, credentials.MintScript("inbox-fixture").Credential);
        var scripted = LocalApi.Handler(null!, null!, null!, credentials: credentials, mailbox: new InboxReadOps(reader));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scripted(script, "inbox.read", JsonSerializer.SerializeToElement(new { session = "s1" })));
        Assert.Equal(["mailboxed"], States());
    }

    sealed class RelayChannel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "relay";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
