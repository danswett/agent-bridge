using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S5b (review-records.md S5, proposal A, dark): an outstanding notice for each final NOT CLEAN record of a bound PR goes to the owner's
// host, re-checked on every push, until that device acknowledges it under the binding's current generation; a rebind re-queues it.
public sealed class ReviewNoticeTests
{
    const string Account = "account-a", HostA = "host-a", HostB = "host-b", Builder = "builder-1", Other = "builder-2", Gpt = "reader-gpt", Claude = "reader-claude";
    static readonly string Head = new('7', 40);
    readonly RoleSeatTestTable table = new();
    readonly TableReviewRecordStore store;
    readonly ReviewRecordIngress ingress;
    readonly HashSet<(string, string)> published = [(HostA, Builder), (HostA, Gpt), (HostA, Claude), (HostB, Other)];
    readonly Dictionary<string, List<JsonElement>> received = new() { [HostA] = [], [HostB] = [] };
    readonly HashSet<string> admitted = [HostA, HostB];
    bool killed, stall;
    Func<Task>? duringAdmission, beforeSend;
    readonly ReviewNoticePush push;

    public ReviewNoticeTests()
    {
        store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        ingress = new(store, (_, device, session) => published.Contains((device, session)), (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(false));
        push = new(store, _ => new[] { HostA, HostB }.Select(d => new ReviewNoticePush.Target(d, async ct => { if (duringAdmission is { } during) { await during(); } if (stall) { await Task.Delay(Timeout.Infinite, ct); } return admitted.Contains(d); },
            async (frame, still) =>
            {
                if (beforeSend is { } hook) { await hook(); }
                if (!await still()) { return false; }
                received[d].Add(JsonSerializer.SerializeToElement(frame));
                return true;
            })),
            (_, device, session) => published.Contains((device, session)), (_, _) => Task.FromResult(killed));
    }

    Task<JsonElement> Send(string device, string t, string session, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["t"] = t, ["id"] = 4, ["repository"] = "danswett/agent-bridge", ["pr"] = 7351, ["readerSession"] = session };
        if (extra is not null) { foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) { body[p.Name] = p.Value; } }
        return ingress.HandleAsync(Account, device, "host", false, JsonSerializer.SerializeToElement(body));
    }

    Task<JsonElement> Ack(string device, string notice, string outcome = "delivered") => ingress.HandleAsync(Account, device, "host", false,
        JsonSerializer.SerializeToElement(new { t = "review-notice-ack", id = 5, notice, outcome }));

    static string? Error(JsonElement r) => r.GetProperty("error").GetString();

    async Task Read(string session, string family, string verdict, string? summary = null)
    {
        Assert.Null(Error(await Send(HostA, "review-claim", session, new { head = Head, family, model = family + "-m" })));
        Assert.Null(Error(await Send(HostA, "review-verdict", session, summary is null ? new { head = Head, family, verdict } : new { head = Head, family, verdict, summary })));
    }

    async Task<int> Push() => (await push.PushAsync(Account, pr: ("danswett/agent-bridge", 7351))).Sent;

    [Fact]
    public async Task A_not_clean_record_reaches_only_the_owners_host_until_that_device_acknowledges_it()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        await Read(Gpt, "gpt", "NOT CLEAN", "P1: the fence");
        await Read(Claude, "claude", "CLEAN");
        Assert.Equal(1, await Push());
        var notice = Assert.Single(received[HostA]);
        Assert.Empty(received[HostB]);
        Assert.Equal(("review-notice", Builder, "gpt", "NOT CLEAN", Head), (notice.GetProperty("t").GetString(), notice.GetProperty("session").GetString(),
            notice.GetProperty("family").GetString(), notice.GetProperty("verdict").GetString(), notice.GetProperty("head").GetString()));
        // Identity only (Engineering's S5 ruling): the summary and the model stay in the record, for the owner view.
        Assert.Equal(["t", "notice", "repository", "pr", "head", "family", "verdict", "session"], notice.EnumerateObject().Select(p => p.Name));
        var id = notice.GetProperty("notice").GetString()!;

        Assert.Equal("stale", Error(await Ack(HostB, id)));                       // another device acknowledges nothing
        Assert.Equal("stale", Error(await Ack(HostA, new string('0', 32))));      // nor a notice that is not outstanding
        Assert.Equal("bad-request", Error(await Ack(HostA, id, "read")));
        Assert.Equal(1, await Push());                                             // still outstanding
        Assert.Null(Error(await Ack(HostA, id, "ended")));
        Assert.Equal(0, await Push());
        Assert.Equal("stale", Error(await Ack(HostA, id)));

        // A new owner's generation re-queues it, with a new id, to its own host.
        Assert.Null(Error(await Send(HostA, "review-owner-release", Builder)));
        Assert.Null(Error(await Send(HostB, "review-owner", Other)));
        Assert.Equal("", table.Rows.Values.Single(e => e.RowKey.StartsWith("O~", StringComparison.Ordinal)).GetString("acked"));   // a new generation starts with none acknowledged
        Assert.Equal(1, await Push());
        var again = Assert.Single(received[HostB]);
        Assert.NotEqual(id, again.GetProperty("notice").GetString());
        Assert.Equal(Other, again.GetProperty("session").GetString());
    }

    [Fact]
    public async Task Every_push_rechecks_admission_publication_and_the_kill_and_an_expired_binding_has_no_notices()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        await Read(Gpt, "gpt", "NOT CLEAN");
        admitted.Remove(HostA);
        Assert.Equal(0, await Push());
        admitted.Add(HostA);
        published.Remove((HostA, Builder));
        Assert.Equal(new ReviewNoticePush.Outcome(0, 1), await push.PushAsync(Account, device: HostA));   // counted, so a replay tries again
        published.Add((HostA, Builder));
        killed = true;
        Assert.Equal(0, await Push());
        killed = false;
        Assert.Equal(0, (await push.PushAsync(Account, device: HostB)).Sent);       // another device's replay carries none
        Assert.Equal(new ReviewNoticePush.Outcome(1, 0), await push.PushAsync(Account, device: HostA));
        table.Now += TableReviewRecordStore.OwnerFor;
        Assert.Equal(0, await Push());
        Assert.Empty(await store.NoticesAsync(Account) ?? throw new InvalidOperationException());
    }
    // The hub's three triggers (end to end with a host in S5c): the hello flag, a connection's replay, and a NOT CLEAN verdict or a bind.
    [Fact]
    public void The_hub_pushes_on_hello_on_a_not_clean_verdict_and_on_a_bind()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var hub = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Relay", "RelayHub.cs"));
        Assert.Matches(@"ReviewNotice = kind == ""host"" && hello\.ValueKind == JsonValueKind\.Object && hello\.TryGetProperty\(""reviewNotice""", hub);
        Assert.Matches(@"if \(committed > 0 && conn\.ReviewNotice && !conn\.Pending && Volatile\.Read\(ref conn\.NoticeReplayAttempts\) < 3", hub);
        Assert.Matches(@"\{ _ = push\.TriggerAsync\(c\.Account\.Id\); \}", hub);
        Assert.Matches(@"== ""review-owner"" \|\| RoleSeatIngress\.Text\(message, ""t""\) == ""review-verdict"" && RoleSeatIngress\.Text\(message, ""verdict""\) == ""NOT CLEAN""", hub);
        Assert.Matches(@"devices\.Values\.Where\(c => c\.ReviewNotice && !c\.Pending\)", hub);
    }
    // Review fixes: a binding moved during the checks sends nothing to its former owner, and triggers fold into one more pass.
    [Fact]
    public async Task A_rebind_during_the_checks_stops_the_send_and_triggers_meanwhile_fold_into_one_pass()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        await Read(Gpt, "gpt", "NOT CLEAN");
        duringAdmission = async () =>
        {
            duringAdmission = null;
            Assert.Null(Error(await Send(HostA, "review-owner-release", Builder)));
            Assert.Null(Error(await Send(HostB, "review-owner", Other)));
        };
        Assert.Equal(0, await Push());
        Assert.Empty(received[HostA]);

        var gate = new TaskCompletionSource();
        var waiting = 0;
        duringAdmission = async () => { Interlocked.Increment(ref waiting); await gate.Task; };
        var first = push.TriggerAsync(Account);
        await Task.WhenAll(push.TriggerAsync(Account), push.TriggerAsync(Account), push.TriggerAsync(Account)).WaitAsync(TimeSpan.FromSeconds(10));   // fold, return at once
        Assert.Equal(1, Volatile.Read(ref waiting));
        duringAdmission = null;
        gate.SetResult();
        await first;
        Assert.Equal(2, received[HostB].Count);                                 // the running pass and one more, not four
    }
    // Review fix: a rebind while the notice waits for the connection's send slot stops it there.
    [Fact]
    public async Task A_rebind_while_waiting_to_send_stops_the_notice()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        await Read(Gpt, "gpt", "NOT CLEAN");
        beforeSend = async () =>
        {
            beforeSend = null;
            Assert.Null(Error(await Send(HostA, "review-owner-release", Builder)));
            Assert.Null(Error(await Send(HostB, "review-owner", Other)));
        };
        Assert.Equal(0, await Push());
        Assert.Empty(received[HostA]);
    }
    // Review fixes: a pass the store could not answer, or whose checks ran past their budget, is incomplete, never done.
    [Fact]
    public async Task An_unanswered_or_stalled_pass_is_incomplete_so_a_replay_tries_again()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        await Read(Gpt, "gpt", "NOT CLEAN");
        stall = true;
        var stalled = await push.PushAsync(Account, device: HostA);
        Assert.Equal((0, 1, false), (stalled.Sent, stalled.Incomplete, stalled.Done));
        stall = false;
        Assert.True((await push.PushAsync(Account, device: HostA)).Done);

        table.Rows.Values.Single(e => e.RowKey.StartsWith("O~", StringComparison.Ordinal))["generation"] = -1L;
        var unread = await push.PushAsync(Account, device: HostA);
        Assert.Equal((1, false), (unread.Incomplete, unread.Done));
    }
}