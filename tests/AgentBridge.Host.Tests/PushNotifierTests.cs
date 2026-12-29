using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// When the host notifies, what it sends, and to whom: the rules ported from agent-ha-bridge,
// on a fake clock with a fake source and push sender, so every delay is exact.
public sealed class PushNotifierTests : IDisposable
{
    const string Account = "1";
    const string Machine = "53d1997f0a1b2c3d4e5f60718293a4b5";
    const string Phone = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Laptop = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static readonly DateTimeOffset T = new(2026, 10, 28, 4, 0, 0, TimeSpan.Zero);

    readonly FakeTimeProvider time = new(T);
    readonly FakeSource source = new();
    readonly FakeSender sender = new(Account);
    readonly Dictionary<string, (P256KeyPair Key, byte[] Auth)> browsers = [];
    readonly List<string> logs = [];
    readonly string folder = Path.Combine(Path.GetTempPath(), "abpush-" + Guid.NewGuid().ToString("N"));
    PushNotifier notifier = null!;
    PushStore store = null!;
    RemoteAuthorization? trust;

    public PushNotifierTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        trust?.Dispose();
        foreach (var b in browsers.Values) { b.Key.Dispose(); }
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    string StorePath => Path.Combine(folder, "push-subscriptions.json");

    // The account the saved file belongs to, read without loading it: a load as another account forgets the file.
    string? SavedAccount() => JsonDocument.Parse(File.ReadAllText(StorePath)).RootElement.GetProperty("account").GetString();

    PushNotifier Start(PushOptions? options = null, params Session[] existing)
    {
        source.Sessions.AddRange(existing);
        store = PushStore.Load(StorePath, Account);
        notifier = new PushNotifier(source, new MachineInfo(Machine, "DEV", "windows", "0.1.0"), store, options, logs.Add, time, trust);
        if (trust is not null) { trust.Changed += notifier.RevalidateTrust; notifier.RevalidateTrust(); }
        notifier.Attach(sender);
        return notifier;
    }

    static Session S(string id, SessionStatus status, string? response = null, Question? question = null, int turns = 1, string? title = "Fix the login") => new()
    {
        Id = id,
        Agent = AgentKind.Copilot,
        Title = title,
        Status = question is null ? status : SessionStatus.Waiting,
        StatusSince = T,
        UpdatedAt = T,
        Activity = new Activity { Response = response, TurnCount = turns },
        Question = question,
    };

    static Question Q(string id, string message = "Which database?", QuestionKind kind = QuestionKind.Form) =>
        new() { Id = id, Kind = kind, Message = message, AskedAt = T };

    PushPeer Peer(string device, string account = Account, bool inAccount = true, bool person = true) =>
        new(device, device == Phone ? "iPhone" : "Laptop", account, inAccount, IsPerson: person);

    object? Subscribe(string device, string? endpoint = null, PushPeer? peer = null, string? name = null, string app = "https://danswett.github.io/agent-bridge/app/", object? notify = null)
    {
        if (!browsers.TryGetValue(device, out var b)) { browsers[device] = b = (P256KeyPair.Generate(), System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)); }
        var data = JsonSerializer.SerializeToElement(new
        {
            endpoint = endpoint ?? $"https://web.push.apple.com/{device}",
            keys = new { p256dh = B64Url.Encode(b.Key.Public), auth = B64Url.Encode(b.Auth) },
            app,
            device = name ?? (device == Phone ? "iPhone" : "Laptop"),
            notify,
        });
        return notifier.Handle(peer ?? Peer(device), Ops.PushSubscribe, data);
    }

    object? SubscribeApns(string device, string target, string token, PushPeer? peer = null, string? name = null)
    {
        if (!browsers.TryGetValue(device, out var b)) { browsers[device] = b = (P256KeyPair.Generate(), System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)); }
        return notifier.Handle(peer ?? Peer(device), ApnsPushRequest.Subscribe, JsonSerializer.SerializeToElement(new
        {
            token,
            target,
            keyId = B64Url.Encode(new byte[32]),
            keys = new { p256dh = B64Url.Encode(b.Key.Public), auth = B64Url.Encode(b.Auth) },
            device = name,
        }));
    }

    // What the browser decrypts: the endpoint's device, the notification and its push headers.
    List<(string Device, JsonElement Notification, int Ttl, string Urgency, string? Topic)> Received() =>
        [.. sender.Sent.Select(p =>
        {
            var device = p.Endpoint.Split('/')[^1];
            var (key, auth) = browsers[device];
            var plain = WebPushCrypto.Decrypt(p.Body, key, auth);
            Assert.True(plain.Length <= PushNotice.MaxBytes);
            return (device, JsonDocument.Parse(plain).RootElement.GetProperty("notification"), p.Ttl, p.Urgency, p.Topic);
        })];

    static string Kind(JsonElement n) => n.GetProperty("data").GetProperty("kind").GetString()!;

    async Task After(TimeSpan t)
    {
        time.Advance(t);
        await notifier.PumpAsync();
    }

    [Fact]
    public async Task A_new_question_is_notified_once_after_its_delay_however_often_the_session_changes()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));

        await After(TimeSpan.FromSeconds(1));
        Assert.Empty(sender.Sent);
        await After(TimeSpan.FromSeconds(1));
        var (device, n, ttl, urgency, topic) = Assert.Single(Received());
        Assert.Equal(Phone, device);
        Assert.Equal("Fix the login", n.GetProperty("title").GetString());
        Assert.Equal("DEV · waiting on you\nWhich database?", n.GetProperty("body").GetString());
        Assert.Equal("question", Kind(n));
        Assert.Equal("q1", n.GetProperty("data").GetProperty("question").GetString());
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}&session=s1&question=q1", n.GetProperty("navigate").GetString());
        Assert.Equal((86400, "high", PushNotice.Topic(Machine, "s1")), (ttl, urgency, topic));

        // The same question in later upserts, and seen pending again after an answer was
        // typed (agent-ha-bridge's reason for keeping its dedupe until the question is done).
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        source.Upsert(S("s1", SessionStatus.Waiting, response: "thinking", question: Q("q1")));
        await After(TimeSpan.FromSeconds(10));
        Assert.Single(sender.Sent);
    }

    // #780: what a reboot took, to every device, as words only. An app from before restored reads
    // it as a question; with no question and no session named, it opens the machine and nothing
    // that could be answered.
    [Fact]
    public async Task What_a_reboot_took_reaches_every_device_naming_no_question_and_opening_only_the_machine()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);

        notifier.NotifyRestore(new RestoreNotice
        {
            At = T,
            Cause = RestoreCause.Reboot,
            Why = RestoreWhy.Pending,
            Offered = [new RestoreSession { Id = "s1", Agent = AgentKind.Copilot, Title = "Fix the login", MidTurn = true }, new RestoreSession { Id = "s2", Agent = AgentKind.Claude, QuestionLost = true }],
        });
        await After(TimeSpan.Zero);

        var received = Received();
        Assert.Equal([Phone, Laptop], received.Select(r => r.Device).Order(StringComparer.Ordinal));
        var (_, n, ttl, urgency, topic) = received.Single(r => r.Device == Phone);
        Assert.Equal("restored", Kind(n));
        Assert.Equal("DEV restarted", n.GetProperty("title").GetString());
        Assert.Equal("2 sessions went with it.\nMid-turn: Fix the login.\nA question went unanswered in Claude session.\nResume them from Launch.", n.GetProperty("body").GetString());
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}", n.GetProperty("navigate").GetString());
        Assert.Equal("", n.GetProperty("data").GetProperty("session").GetString());
        Assert.False(n.GetProperty("data").TryGetProperty("question", out _));
        Assert.Equal((86400, "normal", PushNotice.Topic(Machine, "~restore")), (ttl, urgency, topic));
    }

    // #801, Q-O3: who restarted the machine, kept in the other devices' trays. As a resolved notice
    // the PWA's worker withdrew it the moment it showed it (Codex on #886); finished and done, it is
    // silent and stays. The device that acted is not told, and the task says when it has gone.
    [Fact]
    public async Task A_machine_notice_reaches_the_other_devices_as_a_silent_one_kept_in_the_tray()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);

        var sent = notifier.NotifyMachine(Phone, "DEV", "DEV was restarted from iPhone (pwa aaaaaaaa) at 21:00 PT.");
        Assert.False(sent.IsCompleted);
        await After(TimeSpan.Zero);

        await sent.WaitAsync(TimeSpan.FromSeconds(30));
        var (device, n, _, urgency, topic) = Assert.Single(Received());
        Assert.Equal(Laptop, device);
        Assert.Equal("finished", Kind(n));
        Assert.Equal("done", n.GetProperty("data").GetProperty("class").GetString());
        Assert.True(n.GetProperty("silent").GetBoolean());
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}", n.GetProperty("navigate").GetString());
        Assert.Equal(("normal", PushNotice.Topic(Machine, PushNotifier.MachineNotice)), (urgency, topic));
    }

    // A subscribed URL that already routes somewhere (the page it was installed from was a session's)
    // still opens only the machine: its routing is replaced, not appended to, and nothing else in it
    // is lost.
    [Fact]
    public async Task What_a_reboot_took_opens_only_the_machine_from_an_app_url_that_already_routes_to_a_session()
    {
        Start();
        Subscribe(Phone, app: "https://danswett.github.io/agent-bridge/app/?v=2&host=other&session=s9&question=q9#top");

        notifier.NotifyRestore(new RestoreNotice
        {
            At = T,
            Cause = RestoreCause.Crash,
            Why = RestoreWhy.Pending,
            Offered = [new RestoreSession { Id = "s1", Agent = AgentKind.Copilot, Title = "Fix the login" }],
        });
        await After(TimeSpan.Zero);

        var n = Assert.Single(Received()).Notification;
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?v=2&host={Machine}", n.GetProperty("navigate").GetString());
    }

    // #780 Host B: what was restored is said first, and what was not after it, with those that died
    // again too soon after a restore counted.
    [Fact]
    public async Task What_a_reboot_took_says_how_many_were_restored_and_which_are_left_to_resume()
    {
        Start();
        Subscribe(Phone);

        notifier.NotifyRestore(new RestoreNotice
        {
            At = T,
            Cause = RestoreCause.Reboot,
            Why = RestoreWhy.Pending,
            Restored = 3,
            Loops = 1,
            Offered = [new RestoreSession { Id = "s1", Agent = AgentKind.Copilot, Title = "Fix the login" }],
        });
        await After(TimeSpan.Zero);

        var (_, n, _, _, _) = Assert.Single(Received());
        Assert.Equal("3 sessions were restored, idle.\n1 more went with it.\n1 died again soon after a restore, so it wasn't restored again.\nResume them from Launch.", n.GetProperty("body").GetString());
    }

    // Restored or not, a turn cut short and a question nobody answered are said.
    [Fact]
    public async Task What_restored_sessions_lost_is_said_when_every_session_was_restored()
    {
        Start();
        Subscribe(Phone);

        notifier.NotifyRestore(new RestoreNotice { At = T, Cause = RestoreCause.Reboot, Why = RestoreWhy.Pending, Restored = 2 },
            [new RestoreSession { Id = "s1", Agent = AgentKind.Copilot, Title = "Fix the login", MidTurn = true }, new RestoreSession { Id = "s2", Agent = AgentKind.Claude, QuestionLost = true }]);
        await After(TimeSpan.Zero);

        var (_, n, _, _, _) = Assert.Single(Received());
        Assert.Equal("2 sessions were restored, idle.\nMid-turn: Fix the login.\nA question went unanswered in Claude session.", n.GetProperty("body").GetString());
    }

    [Fact]
    public async Task A_question_answered_at_the_machine_before_its_delay_is_never_notified()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(1));
        source.Upsert(S("s1", SessionStatus.Working));

        await After(TimeSpan.FromSeconds(10));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task An_answered_question_is_replaced_quietly_where_it_was_shown_but_not_on_the_device_that_answered()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(2, sender.Sent.Count);

        notifier.Answered(Laptop, "s1", "q1");
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));

        var resolved = Received().Skip(2).ToList();
        var (device, n, _, urgency, topic) = Assert.Single(resolved);
        Assert.Equal(Phone, device);
        Assert.Equal("resolved", Kind(n));
        Assert.True(n.GetProperty("silent").GetBoolean());
        Assert.Equal("DEV · no longer waiting", n.GetProperty("body").GetString());
        // Replaces the question: on the device (tag) and, if still undelivered, at the push
        // service (topic).
        Assert.Equal($"{Machine}:s1", n.GetProperty("tag").GetString());
        Assert.Equal((PushNotice.Topic(Machine, "s1"), "normal"), (topic, urgency));
    }

    [Fact]
    public async Task A_session_that_ends_while_its_question_is_shown_says_so()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));

        source.Remove("s1");
        await After(TimeSpan.FromSeconds(1));

        var n = Received()[^1].Notification;
        Assert.Equal(("resolved", "DEV · session ended"), (Kind(n), n.GetProperty("body").GetString()));
        Assert.Equal(2, sender.Sent.Count);
    }

    // Parity row 16: "reconnect never reannounces old work". A relay that drops and comes back, or a new connection, re-reads the
    // same sessions in the same state; what the phone was already shown is not pushed again.
    [Fact]
    public async Task After_a_relay_reconnect_a_question_and_a_finished_turn_already_shown_are_not_pushed_again()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        source.Upsert(S("s2", SessionStatus.Working, turns: 0));
        source.Upsert(S("s2", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(["finished", "question"], Received().Select(r => Kind(r.Notification)).Order());
        var shown = sender.Sent.Count;

        // The connection drops and comes back: the same sessions, the same state.
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        source.Upsert(S("s2", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromMinutes(2));
        sender.Connected = true;
        await After(TimeSpan.FromMinutes(2));
        Assert.Equal(shown, sender.Sent.Count);

        // A new connection to the relay takes over, and the host reads the sessions again.
        var next = new FakeSender(Account);
        notifier.Attach(next);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        source.Upsert(S("s2", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromMinutes(5));
        Assert.Empty(next.Sent);
        Assert.Equal(shown, sender.Sent.Count);
    }

    [Fact]
    public async Task A_finished_turn_is_notified_with_the_start_of_its_response_after_it_stays_idle()
    {
        Start();
        Subscribe(Phone);
        var response = "First line.\n\n" + new string('x', 2000);
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: response));

        await After(TimeSpan.FromSeconds(2));
        Assert.Empty(sender.Sent);
        await After(TimeSpan.FromSeconds(1));
        var (_, n, ttl, urgency, _) = Assert.Single(Received());
        Assert.Equal("finished", Kind(n));
        var body = n.GetProperty("body").GetString()!;
        Assert.StartsWith("DEV · finished\nFirst line. xxx", body);
        Assert.EndsWith("…", body);
        Assert.Equal("DEV · finished\n".Length + PushNotice.PreviewChars + 1, body.Length);
        Assert.False(n.GetProperty("data").TryGetProperty("question", out _));
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}&session=s1", n.GetProperty("navigate").GetString());
        Assert.Equal((21600, "normal"), (ttl, urgency));
    }

    // #913: each notice says its tier, so a client follows the host's class rather than its own
    // rules. A resolved notice withdraws one and is none itself.
    [Fact]
    public async Task A_question_goes_as_needs_you_its_finished_turn_as_done_and_its_withdrawal_with_no_class()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        notifier.Answered(Laptop, "s1", "q1");
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Postgres it is.", turns: 2));
        await After(TimeSpan.FromSeconds(3));

        var classes = Received()
            .Select(r => (Kind(r.Notification), r.Notification.GetProperty("data").TryGetProperty("class", out var c) ? c.GetString() : null))
            .Distinct().ToList();
        Assert.Equal(new (string, string?)[] { ("question", "needsYou"), ("resolved", null), ("finished", "done") }, classes);
    }

    // #913 (the owner's B): a finished turn is Done, which waits and never alerts, on any client.
    // The question before it still alerts.
    [Fact]
    public async Task A_finished_turn_goes_silent_while_a_question_does_not()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Postgres it is.", turns: 2));
        await After(TimeSpan.FromSeconds(3));

        var silent = Received()
            .Select(r => (Kind(r.Notification), r.Notification.TryGetProperty("silent", out var s) && s.GetBoolean()))
            .Where(r => r.Item1 != "resolved").Distinct().ToList();
        Assert.Equal(new[] { ("question", false), ("finished", true) }, silent);
    }

    // #913 Q3: a finished push is always done, even for a session whose own class is needsYou at
    // the time (here it stopped responding as its turn ended), so no client alerts it as finished.
    [Fact]
    public async Task A_finished_push_is_never_needs_you_even_when_its_session_is()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(1));
        var stalled = S("s1", SessionStatus.Idle, response: "Postgres it is.", turns: 2) with
        {
            Attention = new Attention { Kind = AttentionKind.NotResponding, Since = T, LastEventAt = T },
        };
        Assert.Equal(NotificationClass.NeedsYou, AgentBridge.Host.Core.NotificationClasses.Of(stalled));
        source.Upsert(stalled);
        await After(TimeSpan.FromSeconds(3));

        var n = Assert.Single(Received()).Notification;
        Assert.Equal(("finished", "done"), (Kind(n), n.GetProperty("data").GetProperty("class").GetString()));
    }

    // #913: sign-in needed and sessions a crash took are needsYou; a planned reboot or restart of
    // the host is no tier of #913's, so its notice carries none and clients keep today's rules.
    [Theory]
    [InlineData(RestoreCause.Crash, "needsYou")]
    [InlineData(RestoreCause.Reboot, null)]
    [InlineData(RestoreCause.Restart, null)]
    public async Task What_a_crash_took_goes_as_needs_you_and_a_reboot_with_no_class(RestoreCause cause, string? expected)
    {
        Start();
        Subscribe(Phone);
        notifier.NotifyRestore(new RestoreNotice
        {
            At = T,
            Cause = cause,
            Why = RestoreWhy.Pending,
            Offered = [new RestoreSession { Id = "s1", Agent = AgentKind.Copilot, Title = "Fix the login", MidTurn = true }],
        });
        await After(TimeSpan.Zero);

        var data = Assert.Single(Received()).Notification.GetProperty("data");
        Assert.Equal(expected, data.TryGetProperty("class", out var c) ? c.GetString() : null);
    }

    [Fact]
    public async Task A_sign_in_notice_goes_as_needs_you()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with
        {
            Attention = new Attention { Kind = AttentionKind.SignInNeeded, Since = T, Agent = AgentKind.Copilot, Provider = "github" },
        });
        await After(TimeSpan.Zero);

        var n = Assert.Single(Received()).Notification;
        Assert.Equal(("signIn", "needsYou"), (Kind(n), n.GetProperty("data").GetProperty("class").GetString()));
    }

    [Fact]
    public async Task A_turn_that_carries_on_within_its_delay_is_not_notified_until_it_really_finishes()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "one", turns: 1));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working, response: "one", turns: 1));
        await After(TimeSpan.FromSeconds(5));
        Assert.Empty(sender.Sent);

        source.Upsert(S("s1", SessionStatus.Idle, response: "two", turns: 2));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal("DEV · finished\ntwo", Assert.Single(Received()).Notification.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Only_a_turn_seen_ending_with_a_response_is_notified_and_each_once()
    {
        // Idle with a response when the host started: not news.
        Start(existing: S("old", SessionStatus.Idle, response: "earlier"));
        Subscribe(Phone);
        source.Upsert(S("old", SessionStatus.Idle, response: "earlier", title: "renamed"));
        // A turn that ends with nothing to say.
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "  "));
        await After(TimeSpan.FromSeconds(5));
        Assert.Empty(sender.Sent);

        source.Upsert(S("s2", SessionStatus.Working));
        source.Upsert(S("s2", SessionStatus.Idle, response: "done"));
        await After(TimeSpan.FromSeconds(5));
        // The same finished turn seen ending again (a status flap) is the same notice.
        source.Upsert(S("s2", SessionStatus.Working, response: "done"));
        source.Upsert(S("s2", SessionStatus.Idle, response: "done"));
        await After(TimeSpan.FromSeconds(5));
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task A_device_on_screen_is_not_sent_a_finished_turn_it_sees_and_one_that_is_not_on_screen_is()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        notifier.Watching = device => device == Phone;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));
        Assert.Equal([Laptop], Received().Select(r => r.Device));
    }

    [Fact]
    public async Task A_finished_turn_waiting_for_the_relay_is_not_sent_to_a_device_that_has_come_on_screen_since()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(1, notifier.Pending);

        notifier.Watching = device => device == Phone;
        var next = new FakeSender(Account);
        notifier.Attach(next);
        await notifier.PumpAsync();
        Assert.Empty(next.Sent);
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public async Task Finished_turns_of_one_session_reach_a_device_at_most_once_in_ten_minutes_until_it_replies()
    {
        Start();
        Subscribe(Phone);
        async Task TurnAsync(string response, int turns)
        {
            source.Upsert(S("s1", SessionStatus.Working, turns: turns - 1));
            source.Upsert(S("s1", SessionStatus.Idle, response: response, turns: turns));
            await After(TimeSpan.FromSeconds(3));
        }
        string LastBody() => Received()[^1].Notification.GetProperty("body").GetString()!;

        await TurnAsync("one", 1);
        Assert.Single(sender.Sent);
        await TurnAsync("two", 2);
        await TurnAsync("three", 3);
        Assert.Single(sender.Sent);

        // Only the latest, once the ten minutes since the last are up.
        await After(new PushOptions().FinishedCollapse);
        Assert.Equal(2, sender.Sent.Count);
        Assert.Equal("DEV · finished\nthree", LastBody());

        // A reply from the phone: the turn it starts is awaited there, and goes at once.
        notifier.Replied(Phone, "s1");
        await TurnAsync("four", 4);
        Assert.Equal(3, sender.Sent.Count);
        Assert.Equal("DEV · finished\nfour", LastBody());
    }

    // #1190: where a push's time goes, in the host's log: when what it says was first seen, when the
    // host made the notice, handed it to the relay and heard back, by the start of the ids only.
    [Fact]
    public async Task A_question_push_logs_when_it_was_queued_decided_sent_and_answered_by_the_push_service()
    {
        Start();
        Subscribe(Phone);
        sender.Respond = _ =>
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            return new PushResult(201, null);
        };
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));

        await After(TimeSpan.FromSeconds(2));

        var line = Assert.Single(logs, l => l.StartsWith("push question ", StringComparison.Ordinal));
        Assert.Equal("push question session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+2000ms sent=+2000ms response=+2250ms status=201 attempt=1 outcome=delivered", line);
        Assert.DoesNotContain(Phone, line);
        Assert.DoesNotContain("Which database", line);
    }

    [Fact]
    public async Task A_push_the_push_service_turns_away_for_now_logs_its_status_and_that_it_will_be_retried()
    {
        Start();
        Subscribe(Phone);
        sender.Respond = _ => new PushResult(503, "busy");
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));

        await After(TimeSpan.FromSeconds(2));

        Assert.Contains("push question session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+2000ms sent=+2000ms response=+2000ms status=503 attempt=1 outcome=retrying", logs);
    }

    [Fact]
    public async Task A_finished_turn_not_pushed_to_a_device_on_screen_is_logged_as_dropped_there_and_sent_to_the_other()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        notifier.Watching = device => device == Phone;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));

        Assert.Contains("push finished session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+3000ms dropped=on-screen at=+3000ms", logs);
        Assert.Contains("push finished session=s1 device=bbbbbbbb queued=2026-10-28T04:00:00.000Z decided=+3000ms sent=+3000ms response=+3000ms status=201 attempt=1 outcome=delivered", logs);
    }

    [Fact]
    public async Task A_finished_push_that_waited_for_the_relay_is_logged_as_dropped_once_its_device_is_on_screen()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));

        notifier.Watching = device => device == Phone;
        notifier.Attach(new FakeSender(Account));
        await After(TimeSpan.FromSeconds(5));

        Assert.Contains("push finished session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+3000ms dropped=on-screen at=+8000ms", logs);
    }

    [Fact]
    public async Task A_finished_turn_held_by_the_ten_minute_collapse_logs_that_it_is_held_and_how_long_it_took_once_it_goes()
    {
        Start();
        Subscribe(Phone);
        async Task TurnAsync(string response, int turns)
        {
            source.Upsert(S("s1", SessionStatus.Working, turns: turns - 1));
            source.Upsert(S("s1", SessionStatus.Idle, response: response, turns: turns));
            await After(TimeSpan.FromSeconds(3));
        }

        await TurnAsync("one", 1);
        await TurnAsync("two", 2);
        Assert.Contains("push finished session=s1 device=aaaaaaaa queued=2026-10-28T04:00:03.000Z decided=+3000ms held=collapse until=+600000ms", logs);

        await After(new PushOptions().FinishedCollapse);
        Assert.Contains("push finished session=s1 device=aaaaaaaa queued=2026-10-28T04:00:03.000Z decided=+3000ms sent=+603000ms response=+603000ms status=201 attempt=1 outcome=delivered", logs);
    }

    // #1190: what a device says it shows (sessions.focus), as SessionService.Presences gives it; input
    // so many seconds before now, or null for a device that gave no idleMs.
    DevicePresence Said(string device, bool visible = true, string? open = null, string? question = null, int? inputSecondsAgo = 10) =>
        new(device, visible, open, question, inputSecondsAgo is { } s ? time.GetUtcNow() - TimeSpan.FromSeconds(s) : null);

    // The owner's rule (#1190): no finished push while the person uses the app, on that device or any other.
    [Fact]
    public async Task A_finished_turn_is_pushed_to_none_of_the_persons_devices_while_one_of_them_is_in_use()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var said = new List<DevicePresence> { Said(Phone) };
        notifier.Presences = () => said;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));

        Assert.Empty(sender.Sent);
        Assert.Contains("push finished session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+3000ms dropped=in-use at=+3000ms", logs);
        Assert.Contains("push finished session=s1 device=bbbbbbbb queued=2026-10-28T04:00:00.000Z decided=+3000ms dropped=in-use-elsewhere by=aaaaaaaa at=+3000ms", logs);
    }

    // Presence that is stale, unknown (no idleMs) or out of sight is no sign of use: send as before.
    [Theory]
    [InlineData(true, 123)]
    [InlineData(true, null)]
    [InlineData(false, 10)]
    public async Task A_finished_turn_still_goes_when_the_persons_presence_is_stale_unknown_or_out_of_sight(bool visible, int? inputSecondsAgo)
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var said = new List<DevicePresence> { Said(Phone, visible, inputSecondsAgo: inputSecondsAgo) };
        notifier.Presences = () => said;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));

        Assert.Equal([Phone, Laptop], Received().Select(r => r.Device).Order());
    }

    // A question needs the person, who may be in another session: it goes, at its usual time, to a
    // device in use, unless that device shows its very card, or the device is not in use at all.
    [Theory]
    [InlineData("s2", "q1", 10)]
    [InlineData("s1", "q0", 10)]
    [InlineData("s1", null, 10)]
    [InlineData(null, null, 10)]
    [InlineData("s1", "q1", null)]
    [InlineData("s1", "q1", 150)]
    public async Task A_question_still_goes_to_a_device_in_use_unless_it_shows_that_questions_card(string? open, string? question, int? inputSecondsAgo)
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var said = new List<DevicePresence> { Said(Phone, open: open, question: question, inputSecondsAgo: inputSecondsAgo) };
        notifier.Presences = () => said;
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));

        await After(TimeSpan.FromSeconds(2));

        Assert.Equal([Phone, Laptop], Received().Select(r => r.Device).Order());
    }

    // Seen on a device in use counts for every device (Creative's ruling on #1190).
    [Fact]
    public async Task A_question_whose_card_a_device_in_use_shows_is_pushed_to_none_of_the_persons_devices()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var said = new List<DevicePresence> { Said(Phone, open: "s1", question: "q1") };
        notifier.Presences = () => said;
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));

        await After(TimeSpan.FromSeconds(2));

        Assert.Empty(sender.Sent);
        Assert.Contains("push question session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+2000ms dropped=card-on-screen at=+2000ms", logs);
        Assert.Contains("push question session=s1 device=bbbbbbbb queued=2026-10-28T04:00:00.000Z decided=+2000ms dropped=card-on-screen-elsewhere by=aaaaaaaa at=+2000ms", logs);
    }

    // Held back, it would leave the earlier question, answered, on a device that shows its notice:
    // there the new one goes, and replaces it.
    [Fact]
    public async Task A_question_whose_card_a_device_in_use_shows_still_replaces_an_earlier_questions_notice_on_any_device()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var said = new List<DevicePresence>();
        notifier.Presences = () => said;
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q0")));
        await After(TimeSpan.FromSeconds(2));

        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        said.Add(Said(Phone, open: "s1", question: "q1"));
        await After(TimeSpan.FromSeconds(2));

        Assert.Equal([Phone, Laptop], Received().Where(r => r.Notification.GetProperty("data").GetProperty("question").GetString() == "q1").Select(r => r.Device).Order());
    }

    // Checked as it goes, not as it is made: a device that came into use while the notice waited for
    // the relay holds it back, and one that went idle meanwhile no longer does.
    [Fact]
    public async Task A_device_that_comes_into_use_before_a_waiting_finished_push_goes_holds_it_back()
    {
        Start();
        Subscribe(Phone);
        var said = new List<DevicePresence>();
        notifier.Presences = () => said;
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(1, notifier.Pending);

        said.Add(Said(Phone));
        var next = new FakeSender(Account);
        notifier.Attach(next);
        await notifier.PumpAsync();

        Assert.Empty(next.Sent);
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public async Task A_device_in_use_when_a_finished_push_was_made_but_idle_before_it_goes_is_sent_it()
    {
        Start();
        Subscribe(Phone);
        var said = new List<DevicePresence> { Said(Phone) };
        notifier.Presences = () => said;
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(1, notifier.Pending);

        time.Advance(TimeSpan.FromMinutes(2));
        var next = new FakeSender(Account);
        notifier.Attach(next);
        await notifier.PumpAsync();

        Assert.Single(next.Sent);
    }

    // In use means input less than two minutes before the push goes (decided at +3 s), not before it was made.
    [Theory]
    [InlineData(119, false)]
    [InlineData(120, true)]
    [InlineData(121, true)]
    public async Task A_finished_turn_is_held_back_with_input_119_seconds_before_it_goes_and_sent_with_input_120_or_121(int secondsBeforeSend, bool sent)
    {
        Start();
        Subscribe(Phone);
        notifier.Presences = () => [new DevicePresence(Phone, true, null, null, T.AddSeconds(3 - secondsBeforeSend))];
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));

        Assert.Equal(sent ? 1 : 0, sender.Sent.Count);
    }

    // As Sees: the finished notice takes the place of the question notice still on the device, which
    // held back would stay there, answered.
    [Fact]
    public async Task A_finished_turn_still_replaces_a_question_notice_on_the_device_in_use()
    {
        Start();
        Subscribe(Phone);
        var inUse = false;
        notifier.Presences = () => inUse ? new[] { Said(Phone, open: "s1") } : [];
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));

        inUse = true;
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "All done."));
        await After(TimeSpan.FromSeconds(3));

        Assert.Equal(["question", "finished"], Received().Select(r => Kind(r.Notification)));
    }

    // The reminder is the question's own notice again: on the card's screen it is as read.
    [Fact]
    public async Task A_reminder_of_a_question_whose_card_a_device_in_use_shows_is_not_sent()
    {
        Start();
        Subscribe(Phone);
        var showing = false;
        notifier.Presences = () => showing ? new[] { Said(Phone, open: "s1", question: "q1") } : [];
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Single(sender.Sent);

        showing = true;
        await After(TimeSpan.FromMinutes(15));
        await After(TimeSpan.FromSeconds(1));

        Assert.Single(sender.Sent);
        Assert.Contains(logs, l => l.Contains("push question session=s1 device=aaaaaaaa", StringComparison.Ordinal) && l.Contains("dropped=card-on-screen", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_question_whose_card_is_open_on_a_device_out_of_sight_still_goes_to_every_device()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        notifier.Presences = () => [Said(Phone, visible: false, open: "s1", question: "q1")];
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));

        await After(TimeSpan.FromSeconds(2));

        Assert.Equal([Phone, Laptop], Received().Select(r => r.Device).Order());
    }

    // One channel in use is enough, whatever the device's other channels and the other devices say.
    [Fact]
    public async Task A_device_in_use_on_one_channel_holds_back_a_finished_turn_though_its_other_channel_is_hidden_and_another_device_is_stale()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        notifier.Presences = () => [Said(Phone, visible: false), Said(Laptop, inputSecondsAgo: 200), Said(Phone, open: "s2")];
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));

        Assert.Empty(sender.Sent);
        Assert.Contains("push finished session=s1 device=aaaaaaaa queued=2026-10-28T04:00:00.000Z decided=+3000ms dropped=in-use at=+3000ms", logs);
        Assert.Contains("push finished session=s1 device=bbbbbbbb queued=2026-10-28T04:00:00.000Z decided=+3000ms dropped=in-use-elsewhere by=aaaaaaaa at=+3000ms", logs);
    }

    // Only finished turns and questions are held back: a resolved replaces what is shown, and the
    // rest need the person.
    [Fact]
    public async Task Restored_sign_in_resolved_and_grouped_notices_still_go_while_a_device_is_in_use()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        notifier.Presences = () => [Said(Phone, open: "s9")];

        notifier.NotifyRestore(new RestoreNotice { At = T, Cause = RestoreCause.Reboot, Why = RestoreWhy.Pending, Restored = 1 });
        source.Upsert(S("s5", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut with { Account = "octo" } });
        await After(TimeSpan.Zero);

        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        notifier.Answered(Laptop, "s1", "q1");
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));

        await After(TimeSpan.FromHours(1));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(10));

        var toPhone = Received().Where(r => r.Device == Phone).Select(r => Kind(r.Notification)).ToList();
        Assert.Contains("restored", toPhone);
        Assert.Contains("signIn", toPhone);
        Assert.Contains("resolved", toPhone);
        Assert.Contains("group", toPhone);
        Assert.DoesNotContain(logs, l => l.Contains("dropped=in-use", StringComparison.Ordinal) || l.Contains("dropped=card-on-screen", StringComparison.Ordinal));
    }

    static readonly Attention SignedOut = new() { Kind = AttentionKind.SignInNeeded, Since = T, Agent = AgentKind.Copilot, Provider = "github" };

    // The pushes about sessions, without the machine's sign-in notices.
    List<string> SessionKinds() => [.. Received().Select(r => Kind(r.Notification)).Where(k => k != "signIn")];

    int SignInsSent() => Received().Count(r => Kind(r.Notification) == "signIn");

    // #800 P0: a 401 stopped every session on the machine, each idle beside its last answer, and
    // nothing told the owner. One notice per agent and account, at once, on every device, in ui.md
    // §6.13's words; never per session, never for an agent error; again hourly while it lasts.
    [Fact]
    public async Task Sessions_that_need_sign_in_send_one_notice_per_agent_and_account_at_once_and_again_hourly_while_any_still_does()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var octo = SignedOut with { Account = "octo" };
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = octo });
        source.Upsert(S("s2", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = octo with { Since = T.AddSeconds(5) } });
        source.Upsert(S("s3", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = new Attention { Kind = AttentionKind.Error, Since = T, Agent = AgentKind.Copilot } });
        await After(TimeSpan.Zero);

        var sent = Received();
        Assert.Equal([Phone, Laptop], sent.Select(r => r.Device).Order());
        var (_, n, ttl, urgency, topic) = sent.Single(r => r.Device == Phone);
        var key = PushNotice.SignInKey(AgentKind.Copilot, "octo");
        Assert.Equal(("Copilot on DEV needs sign-in", "2 sessions affected", $"{Machine}:{key}"), (n.GetProperty("title").GetString(), n.GetProperty("body").GetString(), n.GetProperty("tag").GetString()));
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}&signin=copilot", n.GetProperty("navigate").GetString());
        var data = n.GetProperty("data");
        Assert.Equal(("signIn", "copilot", 2, false), (Kind(n), data.GetProperty("agent").GetString(), data.GetProperty("sessions").GetInt32(), data.TryGetProperty("session", out _)));
        Assert.Equal((21600, "high", PushNotice.Topic(Machine, key)), (ttl, urgency, topic));
        // The owner's question sound (ui.md §6.13), and nothing of the account.
        Assert.False(n.TryGetProperty("silent", out _));
        Assert.DoesNotContain("octo", n.GetRawText(), StringComparison.Ordinal);

        await After(TimeSpan.FromMinutes(59));
        Assert.Equal(2, sender.Sent.Count);
        await After(TimeSpan.FromMinutes(1));
        Assert.Equal(4, SignInsSent());
    }

    // Stuck-prompt owner decision B1 (fleet-session-registry.md, "Host-side evidence producer"): a launched agent waiting on a folder-trust
    // answer is told to the owner by the host itself after TrustWaitAfter (2 minutes), once per question, in the existing needs-you class and
    // question kind, in host-built words with nothing the agent said and no folder.
    static TrustQuestion TrustAsk(string id, DateTimeOffset? at = null) => new()
    {
        Id = id, Agent = "claude", Kind = AgentKind.Claude, Label = "Claude", Workspace = "App", Folder = @"C:\private\folder",
        Warning = "private agent warning", AskedAt = at ?? T, Answerable = false,
    };

    [Fact]
    public async Task A_folder_trust_question_waiting_two_minutes_sends_one_host_built_needs_you_notice_per_device_and_not_again()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var asks = new List<TrustQuestion> { TrustAsk("t1") };
        notifier.TrustQuestions = () => asks;
        await After(TimeSpan.FromSeconds(119));
        Assert.Empty(sender.Sent);

        await After(TimeSpan.FromSeconds(1));

        var sent = Received();
        Assert.Equal([Phone, Laptop], sent.Select(r => r.Device).Order());
        var (_, n, ttl, urgency, topic) = sent.Single(r => r.Device == Phone);
        Assert.Equal(("Claude on DEV needs a folder-trust answer", "A launched session is waiting for a folder-trust answer"),
            (n.GetProperty("title").GetString(), n.GetProperty("body").GetString()));
        var data = n.GetProperty("data");
        Assert.Equal(("question", "needsYou", Machine), (Kind(n), data.GetProperty("class").GetString(), data.GetProperty("machine").GetString()));
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}&needsyou=1", n.GetProperty("navigate").GetString());
        Assert.Equal((86400, "high"), (ttl, urgency));
        // Nothing the agent said and nothing of the folder, in the notice or its tag.
        Assert.DoesNotContain("private", n.GetRawText(), StringComparison.Ordinal);
        Assert.False(n.TryGetProperty("silent", out _));

        await After(TimeSpan.FromHours(3));
        Assert.Equal(2, sender.Sent.Count);
    }

    // #4742: a question the host no longer reads stays listed for hours. It is told once or not at all: nagging is worse than silence.
    [Fact]
    public async Task A_question_that_stays_listed_after_the_host_stopped_reading_it_sends_no_further_notice()
    {
        Start();
        Subscribe(Phone);
        var asks = new List<TrustQuestion> { TrustAsk("t1") };
        notifier.TrustQuestions = () => asks;
        await After(TimeSpan.FromMinutes(2));
        Assert.Single(sender.Sent);

        // The same question, now unread, and one never listed while it was followed (Bypass Permissions, hooks review).
        asks = [TrustAsk("t1") with { WasAskingAt = T }, TrustAsk("w1", T.AddSeconds(1)) with { WasAskingAt = T }];
        await After(TimeSpan.FromHours(3));

        Assert.Single(sender.Sent);
    }

    // #4742: a window that can't be read in full gives its question a new id on every look. The notice is the launch's, not the id's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_launch_whose_question_has_a_new_id_on_every_look_is_told_once_even_across_a_look_that_missed_it(bool connected)
    {
        Start();
        Subscribe(Phone);
        sender.Connected = connected;
        var (look, seen) = (0, true);
        notifier.TrustQuestions = () => seen ? [TrustAsk($"look-{++look}")] : [];
        for (var minute = 0; minute < 10; minute++) { await After(TimeSpan.FromMinutes(1)); }
        seen = false;
        await After(TimeSpan.FromMinutes(1));
        (seen, sender.Connected) = (true, true);
        for (var minute = 0; minute < 10; minute++) { await After(TimeSpan.FromMinutes(1)); }

        Assert.Single(sender.Sent);
    }

    // Session watch S2 (docs/design/session-watch.md): ONE host-built digest per machine per pass, in the existing needs-you class and
    // question kind (the pair the folder-trust notice uses), visible and never silent, one slot per device so a newer digest replaces
    // an older one that has not gone yet.
    [Fact]
    public async Task A_watch_digest_sends_one_visible_needs_you_notice_per_device_in_the_question_kind()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);

        notifier.NotifyWatch("2 sessions need you", "2 waiting at a prompt: a, b");
        await After(TimeSpan.FromSeconds(1));

        var sent = Received();
        Assert.Equal([Phone, Laptop], sent.Select(r => r.Device).Order());
        var (_, n, ttl, urgency, topic) = sent.Single(r => r.Device == Phone);
        Assert.Equal(("2 sessions need you", "2 waiting at a prompt: a, b"), (n.GetProperty("title").GetString(), n.GetProperty("body").GetString()));
        var data = n.GetProperty("data");
        Assert.Equal(("question", "needsYou", Machine), (Kind(n), data.GetProperty("class").GetString(), data.GetProperty("machine").GetString()));
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}&needsyou=1", n.GetProperty("navigate").GetString());
        Assert.Equal("high", urgency);
        Assert.False(n.TryGetProperty("silent", out _));
    }

    [Fact]
    public async Task A_device_that_does_not_want_questions_gets_no_watch_digest()
    {
        Start();
        Subscribe(Phone, notify: Filters(questions: false));
        Subscribe(Laptop);

        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        await After(TimeSpan.FromSeconds(1));

        Assert.Equal(Laptop, Assert.Single(Received()).Device);
    }

    [Fact]
    public async Task A_newer_watch_digest_replaces_one_that_has_not_gone_yet()
    {
        Start();
        Subscribe(Phone);

        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        notifier.NotifyWatch("2 sessions need you", "2 waiting at a prompt: a, b");
        await After(TimeSpan.FromSeconds(1));

        Assert.Equal("2 sessions need you", Assert.Single(Received()).Notification.GetProperty("title").GetString());
    }

    // FABLE-TURNS-REVIEW step 2: the held-mail notice has its own slot, so it and a watch digest waiting together both go.
    [Fact]
    public async Task A_held_mail_notice_and_a_watch_digest_do_not_replace_each_other()
    {
        Start();
        Subscribe(Phone);

        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        notifier.NotifyHeld("Urgent mail is held behind a turn", "Held over 10 min: b");
        await After(TimeSpan.FromSeconds(1));

        var sent = Received();
        Assert.Equal(["1 session needs you", "Urgent mail is held behind a turn"], sent.Select(r => r.Notification.GetProperty("title").GetString()).Order());
        Assert.All(sent, r => Assert.Equal(("question", "high"), (Kind(r.Notification), r.Urgency)));
    }

    async Task QueuePromptWatch()
    {
        using var cts = new CancellationTokenSource();
        await SessionWatchLoop.StartIfEnabled(true, true, source.Snapshot, () => source.Held is not null,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt } },
            notifier.NotifyWatch, logs.Add, cts.Token, () => T,
            _ => { cts.Cancel(); return Task.CompletedTask; })!;
    }

    async Task QueueFinishedWatch(params Session[] sessions)
    {
        source.Sessions.Clear();
        source.Sessions.AddRange(sessions.Select(s => s with { Status = SessionStatus.Working }));
        using var cts = new CancellationTokenSource();
        var now = T;
        var passes = 0;
        await SessionWatchLoop.StartIfEnabled(true, true, source.Snapshot, () => source.Held is not null,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt, WatchRule.Finished } },
            notifier.NotifyWatch, logs.Add, cts.Token, () => now, _ =>
            {
                source.Sessions.Clear();
                source.Sessions.AddRange(sessions);
                now = T.AddMinutes(30);
                if (++passes == 2) cts.Cancel();
                return Task.CompletedTask;
            })!;
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("?host=old&session=old&question=old", "")]
    [InlineData("?theme=dark&%68ost=old&session=old&question=old#stale", "theme=dark&")]
    [InlineData("?needsyou=1", "")]
    [InlineData("?signin=claude", "")]
    [InlineData("?theme=dark&%6Eeedsyou=1&%73ignin=claude", "theme=dark&")]
    public async Task Finished_offers_reach_the_person_as_one_push_without_ending_or_replying_to_sessions(string route, string kept)
    {
        Start();
        Subscribe(Phone, app: "https://danswett.github.io/agent-bridge/app/" + route);
        var sessions = Enumerable.Range(0, 150).Select(i =>
            S($"done-{i:000}", SessionStatus.Idle, response: "Delivered.", title: "private title")).ToArray();
        await QueueFinishedWatch(sessions);
        await notifier.PumpAsync();

        var (_, notice, _, urgency, _) = Assert.Single(Received());
        // #10326: an all-finished digest is news, not a call: silent, done, normal urgency.
        Assert.Equal("150 sessions finished/idle", notice.GetProperty("title").GetString());
        Assert.Equal("finished", Kind(notice));
        Assert.Equal("done", notice.GetProperty("data").GetProperty("class").GetString());
        Assert.True(notice.GetProperty("silent").GetBoolean());
        Assert.Equal("normal", urgency);
        Assert.Equal("150 finished and idle: " +
            string.Join(", ", sessions.Take(10).Select(s => s.Id)) + " and 140 more", notice.GetProperty("body").GetString());
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?{kept}host={Machine}&session={sessions[0].Id}", notice.GetProperty("navigate").GetString());
        Assert.DoesNotContain("private", notice.GetRawText());
        Assert.Equal(sessions, source.Sessions);
        Assert.DoesNotContain(logs, l => l.StartsWith("session watch:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("working")]
    [InlineData("error")]
    [InlineData("sign-in")]
    [InlineData("question")]
    public async Task A_finished_offer_is_revalidated_after_a_transient_push_failure(string change)
    {
        Start();
        Subscribe(Phone);
        var session = S("aaaaaaaa-1111", SessionStatus.Idle, response: "Delivered.");
        await QueueFinishedWatch(session);
        sender.Respond = _ => new PushResult(503, "unavailable");
        await notifier.PumpAsync();
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(1, notifier.Pending);

        source.Sessions[0] = change switch
        {
            "working" => session with { Status = SessionStatus.Working },
            "error" => session with { Attention = new Attention { Kind = AttentionKind.Error, Since = T } },
            "sign-in" => session with { Attention = SignedOut },
            "question" => session with { Question = Q("q1") },
            _ => session,
        };
        sender.Respond = null;
        await After(TimeSpan.FromSeconds(5));

        Assert.Equal(change == "idle" ? 2 : 1, sender.Attempts);
        Assert.Equal(change == "idle" ? 1 : 0, Received().Count);
        Assert.Equal(0, notifier.Pending);
    }

    [Theory]
    [InlineData(false, AttentionKind.Error)]
    [InlineData(false, AttentionKind.SignInNeeded)]
    [InlineData(true, AttentionKind.Error)]
    [InlineData(true, AttentionKind.SignInNeeded)]
    public async Task A_failed_finished_offer_stays_withdrawn_after_attention_clears(bool retry, AttentionKind kind)
    {
        Start();
        Subscribe(Phone);
        sender.Connected = retry;
        var session = S("aaaaaaaa-1111", SessionStatus.Idle, response: "Delivered.");
        await QueueFinishedWatch(session);
        sender.Respond = _ => new PushResult(503, "unavailable");
        await notifier.PumpAsync();
        Assert.Equal(retry ? 1 : 0, sender.Attempts);
        Assert.Equal(1, notifier.Pending);

        source.Sessions[0] = session with { Attention = new Attention { Kind = kind, Since = T } };
        source.Upsert(source.Sessions[0]);
        source.Sessions[0] = session;
        source.Upsert(session);
        sender.Connected = true;
        sender.Respond = null;
        await After(TimeSpan.FromSeconds(5));

        Assert.Equal(retry ? 1 : 0, sender.Attempts);
        Assert.Empty(Received());
        Assert.Equal(0, notifier.Pending);

        source.Sessions[0] = session with { StatusSince = T.AddMinutes(1) };
        WatchNotice[] later = [new(WatchRule.Finished, session.Id, null, TimeSpan.FromMinutes(30), false) { Since = source.Sessions[0].StatusSince }];
        var digest = WatchDigest.Compose(later, WatchDigest.SessionLabel)!.Value;
        notifier.NotifyWatch(digest.Title, digest.Body, later);
        await notifier.PumpAsync();
        Assert.Single(Received());
    }

    [Fact]
    public async Task A_mixed_watch_digest_keeps_the_current_finished_offer_when_the_prompt_resolves()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        var finished = S("aaaaaaaa-1111", SessionStatus.Idle, response: "Delivered.");
        await QueueFinishedWatch(finished);
        var prompt = S("bbbbbbbb-2222", SessionStatus.Waiting, question: Q("q1")) with { StatusSince = T.AddMinutes(-6) };
        source.Sessions.Add(prompt);
        WatchNotice[] notices =
        [
            new(WatchRule.Finished, finished.Id, null, TimeSpan.FromMinutes(30), false) { Since = finished.StatusSince },
            new(WatchRule.Prompt, prompt.Id, null, TimeSpan.FromMinutes(6), false) { Since = prompt.StatusSince, Question = "q1" },
        ];
        var digest = WatchDigest.Compose(notices, WatchDigest.SessionLabel)!.Value;
        notifier.NotifyWatch(digest.Title, digest.Body, notices);
        source.Sessions.Remove(prompt);
        sender.Connected = true;
        await notifier.PumpAsync();

        var (_, notice, _, urgency, _) = Assert.Single(Received());
        // #10326: with the prompt gone the refreshed digest is passive and goes quiet.
        Assert.Equal("1 session finished/idle", notice.GetProperty("title").GetString());
        Assert.Equal("1 finished and idle: aaaaaaaa", notice.GetProperty("body").GetString());
        Assert.Equal("done", notice.GetProperty("data").GetProperty("class").GetString());
        Assert.True(notice.GetProperty("silent").GetBoolean());
        Assert.Equal("normal", urgency);
        Assert.Equal(PushNotice.Navigate("https://danswett.github.io/agent-bridge/app/", Machine, finished.Id, null), notice.GetProperty("navigate").GetString());
    }

    [Theory]
    [InlineData("working")]
    [InlineData("ending")]
    [InlineData("removed")]
    [InlineData("new-episode")]
    [InlineData("held")]
    [InlineData("error")]
    [InlineData("sign-in")]
    [InlineData("question")]
    public async Task A_queued_finished_offer_is_dropped_when_the_idle_episode_is_no_longer_current(string change)
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        var session = S("aaaaaaaa-1111", SessionStatus.Idle, response: "Delivered.");
        await QueueFinishedWatch(session);
        Assert.Equal(1, notifier.Pending);

        source.Sessions.Clear();
        if (change != "removed")
            source.Sessions.Add(change switch
            {
                "working" => session with { Status = SessionStatus.Working },
                "ending" => session with { Status = SessionStatus.Ending },
                "new-episode" => session with { StatusSince = T.AddMinutes(1) },
                "error" => session with { Attention = new Attention { Kind = AttentionKind.Error, Since = T } },
                "sign-in" => session with { Attention = SignedOut },
                "question" => session with { Question = Q("q1") },
                _ => session,
            });
        if (change == "held") source.Held = new DiscoveryHeld("incomplete", [AgentKind.Copilot]);
        sender.Connected = true;
        await notifier.PumpAsync();
        Assert.Empty(Received());
        Assert.Equal(0, notifier.Pending);
    }

    [Theory]
    [InlineData("answered")]
    [InlineData("ending")]
    [InlineData("removed")]
    [InlineData("new-question")]
    [InlineData("new-episode")]
    [InlineData("held")]
    public async Task A_queued_prompt_watch_is_dropped_on_reconnect_when_its_episode_is_no_longer_known_current(string change)
    {
        var prompt = S("aaaaaaaa-1111", SessionStatus.Waiting, question: Q("q1")) with { StatusSince = T.AddMinutes(-6) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, prompt);
        Subscribe(Phone);
        sender.Connected = false;
        await QueuePromptWatch();
        Assert.Equal(1, notifier.Pending);

        source.Sessions.Clear();
        if (change != "removed")
            source.Sessions.Add(change switch
            {
                "answered" => prompt with { Status = SessionStatus.Working, Question = null },
                "ending" => prompt with { Status = SessionStatus.Ending },
                "new-question" => prompt with { Question = Q("q2") },
                "held" => prompt,
                _ => prompt with { StatusSince = T },
            });
        if (change == "held") source.Held = new DiscoveryHeld("incomplete", [AgentKind.Copilot]);
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();

        Assert.Empty(Received());
        Assert.Equal(0, notifier.Pending);
    }

    // Session watch S3 (#6584): a queued R2 is kept while its idle episode is current, a queued R3 while the session is still gone.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_queued_idle_or_missing_watch_is_kept_only_while_still_true(bool changed)
    {
        var idle = S("aaaaaaaa-1111", SessionStatus.Idle) with { StatusSince = T.AddMinutes(-21) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, idle);
        Subscribe(Phone);
        sender.Connected = false;
        notifier.NotifyWatch("2 sessions need you", "x", [new WatchNotice(WatchRule.Idle, idle.Id, null, TimeSpan.FromMinutes(21), false) { Since = idle.StatusSince },
            new WatchNotice(WatchRule.Missing, "bbbbbbbb-2222", null, TimeSpan.FromMinutes(1), false)]);
        if (changed)
        {
            source.Sessions.Clear();
            source.Sessions.Add(idle with { Status = SessionStatus.Working });
            source.Sessions.Add(S("bbbbbbbb-2222", SessionStatus.Working));
        }
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();

        if (changed) { Assert.Empty(Received()); return; }
        Assert.Equal("1 idle with work, 1 missing: aaaaaaaa, bbbbbbbb", Assert.Single(Received()).Notification.GetProperty("body").GetString());
    }

    // An idle session with no question is not in Needs you: an R2-only digest opens it, as R4 does.
    [Fact]
    public async Task An_idle_with_work_digest_opens_its_session()
    {
        var idle = S("aaaaaaaa-1111", SessionStatus.Idle) with { StatusSince = T.AddMinutes(-21) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, idle);
        Subscribe(Phone);
        notifier.NotifyWatch("1 session needs you", "1 idle with work: aaaaaaaa",
            [new WatchNotice(WatchRule.Idle, idle.Id, null, TimeSpan.FromMinutes(21), false) { Since = idle.StatusSince }]);
        await notifier.PumpAsync();
        Assert.Equal(PushNotice.Navigate("https://danswett.github.io/agent-bridge/app/", Machine, idle.Id, null),
            Assert.Single(Received()).Notification.GetProperty("navigate").GetString());
    }

    // A queued R3 whose vanish a delayed stop or clean exit now explains is withdrawn, not sent on reconnect.
    [Fact]
    public async Task A_queued_missing_watch_that_is_now_explained_is_not_sent()
    {
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) });
        Subscribe(Phone);
        sender.Connected = false;
        notifier.NotifyWatch("1 session needs you", "1 missing: bbbbbbbb", [new WatchNotice(WatchRule.Missing, "bbbbbbbb-2222", null, TimeSpan.FromMinutes(1), false)]);
        notifier.MissingExplained = id => id == "bbbbbbbb-2222";
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();
        Assert.Empty(Received());
    }

    // #9712 review: a host warning queued while offline is not sent on reconnect once its condition has cleared.
    [Fact]
    public async Task A_queued_host_notice_whose_condition_cleared_is_not_sent()
    {
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) });
        Subscribe(Phone);
        sender.Connected = false;
        notifier.NotifyWatch("This host needs you", "Host CPU high.",
            [new WatchNotice(WatchRule.Host, "", null, TimeSpan.FromMinutes(5), false) { Text = "Host CPU high.", Condition = "cpu" }]);
        notifier.HostStillTrue = _ => false;
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();
        Assert.Empty(Received());
    }

    // #10081: each device gets the watch notices its own filters want: a prompt as a question, an idle, missing or finished
    // session as that session's finished turn. One pass gives two devices with different filters different digests.
    [Fact]
    public async Task Each_device_gets_only_the_watch_notices_its_filters_want()
    {
        var a = S("aaaaaaaa-1111", SessionStatus.Waiting, question: Q("q1")) with { StatusSince = T.AddMinutes(-6) };
        var b = S("bbbbbbbb-2222", SessionStatus.Idle) with { StatusSince = T.AddMinutes(-21) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, a, b);
        Subscribe(Phone, notify: Filters());
        Subscribe(Laptop, notify: Filters(questions: false, pins: [b.Id]));
        notifier.NotifyWatch("2 sessions need you", "x", [
            new WatchNotice(WatchRule.Prompt, a.Id, null, TimeSpan.FromMinutes(6), false) { Since = a.StatusSince, Question = "q1" },
            new WatchNotice(WatchRule.Idle, b.Id, null, TimeSpan.FromMinutes(21), false) { Since = b.StatusSince }]);
        await notifier.PumpAsync();

        var received = Received().ToDictionary(r => r.Device, r => r.Notification.GetProperty("body").GetString());
        Assert.Equal("1 waiting at a prompt: aaaaaaaa", received[Phone]);
        Assert.Equal("1 idle with work: bbbbbbbb", received[Laptop]);
    }

    [Fact]
    public async Task A_device_that_wants_none_of_a_watch_digest_gets_no_push()
    {
        var b = S("bbbbbbbb-2222", SessionStatus.Idle) with { StatusSince = T.AddMinutes(-21) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, b);
        Subscribe(Phone, notify: Filters());
        notifier.NotifyWatch("1 session needs you", "1 idle with work: bbbbbbbb",
            [new WatchNotice(WatchRule.Idle, b.Id, null, TimeSpan.FromMinutes(21), false) { Since = b.StatusSince }]);
        await notifier.PumpAsync();
        Assert.Empty(Received());
    }

    // A queued digest is refreshed against the device's filters too: once the one notice it wants clears, nothing is sent.
    [Fact]
    public async Task A_queued_watch_digest_is_dropped_once_the_notices_the_device_wants_have_cleared()
    {
        var a = S("aaaaaaaa-1111", SessionStatus.Waiting, question: Q("q1")) with { StatusSince = T.AddMinutes(-6) };
        var b = S("bbbbbbbb-2222", SessionStatus.Idle) with { StatusSince = T.AddMinutes(-21) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, a, b);
        Subscribe(Phone, notify: Filters());
        sender.Connected = false;
        notifier.NotifyWatch("2 sessions need you", "x", [
            new WatchNotice(WatchRule.Prompt, a.Id, null, TimeSpan.FromMinutes(6), false) { Since = a.StatusSince, Question = "q1" },
            new WatchNotice(WatchRule.Idle, b.Id, null, TimeSpan.FromMinutes(21), false) { Since = b.StatusSince }]);
        source.Sessions.Remove(a);
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();
        Assert.Empty(Received());
    }

    // A queued digest is refreshed against the device's current filters: a still-true notice the device stopped wanting is dropped.
    [Fact]
    public async Task A_queued_watch_digest_is_dropped_when_the_device_stops_wanting_its_still_current_notice()
    {
        var b = S("bbbbbbbb-2222", SessionStatus.Idle) with { StatusSince = T.AddMinutes(-21) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, b);
        Subscribe(Phone, notify: Filters(pins: [b.Id]));
        sender.Connected = false;
        notifier.NotifyWatch("1 session needs you", "1 idle with work: bbbbbbbb",
            [new WatchNotice(WatchRule.Idle, b.Id, null, TimeSpan.FromMinutes(21), false) { Since = b.StatusSince }]);
        Subscribe(Phone, notify: Filters());
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();
        Assert.Empty(Received());
    }

    [Fact]
    public async Task A_queued_watch_digest_is_rebuilt_with_only_the_prompts_still_waiting()
    {
        var a = S("aaaaaaaa-1111", SessionStatus.Waiting, question: Q("q1"), title: "secret a") with { StatusSince = T.AddMinutes(-6) };
        var b = S("bbbbbbbb-2222", SessionStatus.Waiting, question: Q("q2"), title: "secret b") with { StatusSince = T.AddMinutes(-6) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, a, b);
        Subscribe(Phone);
        sender.Connected = false;
        await QueuePromptWatch();
        source.Sessions.Remove(a);
        sender.Connected = true;
        await notifier.PumpAsync();

        var notice = Assert.Single(Received()).Notification;
        Assert.Equal("1 session needs you", notice.GetProperty("title").GetString());
        Assert.Equal("1 waiting at a prompt: bbbbbbbb", notice.GetProperty("body").GetString());
        Assert.DoesNotContain("secret", notice.GetRawText());
    }
    // #6579 (S5c): a host notice is not about a session, so a rebuilt digest keeps it even after every session part has gone.
    [Fact]
    public async Task A_queued_watch_keeps_its_host_notice_when_the_session_part_has_gone()
    {
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) });
        Subscribe(Phone);
        sender.Connected = false;
        notifier.NotifyWatch("1 session needs you", "x", [new WatchNotice(WatchRule.Missing, "bbbbbbbb-2222", null, TimeSpan.FromMinutes(1), false),
            new WatchNotice(WatchRule.Host, "", null, TimeSpan.FromMinutes(5), false) { Text = "Host CPU high." }]);
        source.Sessions.Add(S("bbbbbbbb-2222", SessionStatus.Working));
        sender.Connected = true;
        notifier.Attach(sender);
        await notifier.PumpAsync();

        var shown = Assert.Single(Received()).Notification;
        Assert.Equal("This host needs you", shown.GetProperty("title").GetString());
        Assert.Equal("Host CPU high.", shown.GetProperty("body").GetString());
    }

    [Fact]
    public async Task A_watch_retry_is_cancelled_when_the_prompt_resolves_after_a_transient_failure()
    {
        var prompt = S("aaaaaaaa-1111", SessionStatus.Waiting, question: Q("q1")) with { StatusSince = T.AddMinutes(-6) };
        Start(new PushOptions { QuestionDelay = TimeSpan.FromHours(1) }, prompt);
        Subscribe(Phone);
        sender.Respond = _ => new PushResult(503, "unavailable");
        await QueuePromptWatch();
        await notifier.PumpAsync();
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(1, notifier.Pending);
        source.Sessions.Clear();
        sender.Respond = null;
        await After(TimeSpan.FromSeconds(5));

        Assert.Equal(1, sender.Attempts);
        Assert.Empty(Received());
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public async Task The_stopped_watch_notice_is_delivered_without_a_live_prompt()
    {
        Start();
        Subscribe(Phone);
        using var cts = new CancellationTokenSource();
        await SessionWatchLoop.StartIfEnabled(true, true, () => throw new IOException("discovery"), () => false,
            new WatchSettings { Rules = new HashSet<WatchRule> { WatchRule.Prompt } },
            notifier.NotifyWatch, logs.Add, cts.Token, () => T, _ => Task.CompletedTask)!;
        await notifier.PumpAsync();

        Assert.Equal("Session watch stopped", Assert.Single(Received()).Notification.GetProperty("title").GetString());
    }

    // Quality, #4335 (mutation survivors): the digest's own slot, tag, topic and time to live, its right to be sent at all, and that it wakes the pump.
    [Fact]
    public async Task A_watch_digest_has_its_own_tag_topic_and_the_question_time_to_live_and_a_newer_one_keeps_the_same_slot()
    {
        Start();
        Subscribe(Phone);

        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        await After(TimeSpan.FromSeconds(1));
        notifier.NotifyWatch("2 sessions need you", "2 waiting at a prompt: a, b");
        await After(TimeSpan.FromSeconds(1));

        var sent = Received();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, r => Assert.Equal(($"{Machine}:~watch", 86400, PushNotice.Topic(Machine, "~watch")), (r.Notification.GetProperty("tag").GetString(), r.Ttl, r.Topic)));
        Assert.NotEqual(PushNotice.Topic(Machine, "~needsyou"), sent[0].Topic);
    }

    // A digest never replaces a notice that has not gone yet: the folder-trust one (its own key) and a session question (its own key).
    [Fact]
    public async Task A_watch_digest_never_replaces_a_pending_folder_trust_or_question_notice()
    {
        Start();
        Subscribe(Phone);
        notifier.TrustQuestions = () => [TrustAsk("t1")];
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        sender.Connected = false;
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromMinutes(2));
        var queued = notifier.Pending;
        Assert.True(queued >= 2, "the trust notice and the second question are waiting");

        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        Assert.Equal(queued + 1, notifier.Pending);
        sender.Connected = true;
        await After(TimeSpan.FromMinutes(1));

        var titles = Received().Select(r => r.Notification.GetProperty("title").GetString()).ToList();
        Assert.Contains("1 session needs you", titles);
        Assert.Contains("Claude on DEV needs a folder-trust answer", titles);
        Assert.Equal(2, titles.Count(x => x == "Fix the login"));
    }

    [Fact]
    public async Task A_watch_digest_is_not_queued_for_a_device_whose_person_grant_has_been_revoked()
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        Start();
        var peer = PinnedPeer(person);
        Subscribe(peer.Device, peer: peer);
        Assert.Single(store.All);

        pins.Revoke(person.Public);
        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        Assert.Equal(0, notifier.Pending);
        await notifier.PumpAsync();

        Assert.Equal(0, notifier.Pending);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task A_watch_digest_wakes_the_running_pump_by_itself()
    {
        Start();
        Subscribe(Phone);
        notifier.Start();
        await Task.Delay(300);

        notifier.NotifyWatch("1 session needs you", "1 waiting at a prompt: a");
        for (var i = 0; i < 100 && sender.Sent.Count == 0; i++) { await Task.Delay(50); }

        Assert.Single(sender.Sent);
        await notifier.DisposeAsync();
    }

    [Fact]
    public async Task A_trust_question_answered_in_time_sends_nothing_and_a_later_question_is_a_new_episode()
    {
        Start();
        Subscribe(Phone);
        var asks = new List<TrustQuestion> { TrustAsk("t1") };
        notifier.TrustQuestions = () => asks;
        await After(TimeSpan.FromSeconds(90));
        asks.Clear();
        await After(TimeSpan.FromMinutes(5));
        Assert.Empty(sender.Sent);

        asks.Add(TrustAsk("t2", time.GetUtcNow()));
        await After(TimeSpan.FromSeconds(119));
        Assert.Empty(sender.Sent);
        await After(TimeSpan.FromSeconds(1));
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task With_no_device_to_tell_a_waiting_trust_question_says_nothing_and_the_first_device_to_subscribe_hears_it()
    {
        Start();
        notifier.TrustQuestions = () => [TrustAsk("t1")];
        await After(TimeSpan.FromMinutes(10));
        Assert.Empty(sender.Sent);

        Subscribe(Phone);
        await After(TimeSpan.Zero);

        Assert.Single(Received(), r => r.Device == Phone);
    }

    // The pump's return value is how long the host's loop sleeps before looking again. A trust question raises no session event, so the loop must wake
    // on its own, every half minute, but only while this host can launch (the hook is set): otherwise an idle notifier sleeps until something happens.
    [Fact]
    public async Task The_pump_asks_to_be_woken_within_half_a_minute_only_while_the_trust_hook_is_set()
    {
        Start();
        Assert.Equal(Timeout.InfiniteTimeSpan, await notifier.PumpAsync());
        notifier.TrustQuestions = () => [];
        Assert.Equal(TimeSpan.FromSeconds(30), await notifier.PumpAsync());
        notifier.TrustQuestions = null;
        Assert.Equal(Timeout.InfiniteTimeSpan, await notifier.PumpAsync());
    }

    [Fact]
    public async Task A_trust_question_that_raises_no_session_event_is_told_by_a_loop_that_sleeps_only_as_long_as_the_pump_asks()
    {
        Start();
        Subscribe(Phone);
        var asks = new List<TrustQuestion>();
        notifier.TrustQuestions = () => asks;
        var wait = await notifier.PumpAsync();
        asks.Add(TrustAsk("t1", time.GetUtcNow()));
        var asked = time.GetUtcNow();
        // The host's loop, on the fake clock: sleep what the pump says, pump again, with no session event at all.
        while (sender.Sent.Count == 0 && time.GetUtcNow() - asked < TimeSpan.FromMinutes(5))
        {
            Assert.InRange(wait, TimeSpan.Zero, TimeSpan.FromSeconds(30));
            time.Advance(wait);
            wait = await notifier.PumpAsync();
        }
        Assert.Single(sender.Sent);
        // Not before two minutes, and no later than the two minutes plus one sleep.
        Assert.InRange(time.GetUtcNow() - asked, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(150));
    }

    [Fact]
    public async Task Once_every_session_is_signed_in_again_a_waiting_sign_in_notice_is_withdrawn_and_the_next_failure_notifies_at_once()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);
        Assert.Equal(1, SignInsSent());
        source.Upsert(S("s1", SessionStatus.Idle, response: "Answered.", turns: 2));
        await After(TimeSpan.Zero);

        // Within the hour, but a new failure after the last was cleared: at once. Cleared again
        // before it could go: withdrawn.
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Idle, response: "Answered.", turns: 3) with { Attention = SignedOut with { Since = T.AddMinutes(1) } });
        await After(TimeSpan.Zero);
        Assert.Equal(1, notifier.Pending);
        source.Upsert(S("s1", SessionStatus.Idle, response: "Answered again.", turns: 3));
        await After(TimeSpan.Zero);
        Assert.Equal(0, notifier.Pending);

        sender.Connected = true;
        source.Upsert(S("s1", SessionStatus.Idle, response: "Answered again.", turns: 4) with { Attention = SignedOut with { Since = T.AddMinutes(2) } });
        await After(TimeSpan.Zero);
        Assert.Equal(2, SignInsSent());
    }

    // A machine stopped on a 401 reads idle and takes every update: each restart re-alerted every
    // phone. When a sign-in notice went is kept with the subscriptions.
    [Fact]
    public async Task A_host_that_restarts_while_sessions_still_need_sign_in_keeps_to_the_hourly_repeat()
    {
        var signedOut = S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut };
        Start(null, signedOut);
        Subscribe(Phone);
        await After(TimeSpan.Zero);
        Assert.Equal(1, SignInsSent());

        await notifier.DisposeAsync();
        time.Advance(TimeSpan.FromMinutes(20));
        Start();
        await After(TimeSpan.Zero);
        Assert.Equal(1, SignInsSent());
        await After(TimeSpan.FromMinutes(40));
        Assert.Equal(2, SignInsSent());
    }

    // Signed in again and failing again while a push is in flight, before the next pump: a new
    // incident, notified at once rather than held for the rest of the hour.
    [Fact]
    public async Task A_sign_in_that_recovers_and_fails_again_while_a_push_is_in_flight_notifies_again_at_once()
    {
        Start();
        Subscribe(Phone);
        var first = true;
        sender.Respond = _ =>
        {
            if (first)
            {
                first = false;
                source.Upsert(S("s1", SessionStatus.Idle, response: "Answered.", turns: 2));
                source.Upsert(S("s1", SessionStatus.Idle, response: "Answered.", turns: 3) with { Attention = SignedOut with { Since = T.AddMinutes(1) } });
            }
            return new PushResult(201, null);
        };
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);
        await After(TimeSpan.Zero);

        Assert.Equal(2, SignInsSent());
    }

    // A notice still waiting for the relay when the host restarted never reached anyone: the next
    // host makes it again rather than counting the hour from it.
    [Fact]
    public async Task A_sign_in_notice_lost_with_a_restart_before_it_went_is_made_again_at_once()
    {
        var signedOut = S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut };
        Start(null, signedOut);
        Subscribe(Phone);
        sender.Connected = false;
        await After(TimeSpan.Zero);
        Assert.Equal(1, notifier.Pending);

        await notifier.DisposeAsync();
        sender.Connected = true;
        Start();
        await After(TimeSpan.Zero);
        Assert.Equal(1, SignInsSent());
    }

    [Fact]
    public async Task A_sign_in_notice_is_not_sent_to_the_next_device_once_the_sessions_are_signed_in_again()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        sender.Respond = _ =>
        {
            source.Upsert(S("s1", SessionStatus.Idle, response: "Answered.", turns: 2));
            return new PushResult(201, null);
        };
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);

        Assert.Equal(1, SignInsSent());
    }

    // Its repeat due with no device left to tell made nothing, and woke the loop at once, forever.
    [Fact]
    public async Task A_sign_in_repeat_with_no_device_to_tell_does_not_spin_the_notifier()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);
        notifier.Handle(Peer(Phone), Ops.PushUnsubscribe, default);

        time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(Timeout.InfiniteTimeSpan, await notifier.PumpAsync());
    }

    // #945: the relay came back a second before the hourly repeat was due, and the push it was
    // waiting for was still in flight when that hour passed. Refused, it left nothing to wake
    // the notifier, and an idle signed-out machine sent no more reminders.
    [Fact]
    public async Task A_sign_in_repeat_that_comes_due_while_a_push_in_flight_is_dropped_still_goes()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);
        await After(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59));
        sender.Connected = true;
        sender.Respond = _ =>
        {
            time.Advance(TimeSpan.FromSeconds(2));
            return new PushResult(400, "bad request");
        };

        var wait = await notifier.PumpAsync();
        Assert.Equal(0, SignInsSent());
        Assert.InRange(wait, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1));

        sender.Respond = null;
        await After(wait);
        Assert.Equal(1, SignInsSent());
    }

    // ...and one that did reach the device counts the next hour from then (v1-sessions.md, Push signIn).
    [Fact]
    public async Task A_sign_in_push_delivered_after_its_repeat_came_due_counts_the_next_hour_from_its_delivery()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);
        await After(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59));
        sender.Connected = true;
        sender.Respond = _ =>
        {
            time.Advance(TimeSpan.FromSeconds(2));
            return new PushResult(201, null);
        };

        await notifier.PumpAsync();
        Assert.Equal(1, SignInsSent());
        sender.Respond = null;
        await After(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59));
        Assert.Equal(1, SignInsSent());
        await After(TimeSpan.FromSeconds(1));
        Assert.Equal(2, SignInsSent());
    }

    // D (#800 P0): Daily's own session at 09:52:24 PT on 2026-11-05, captured read-only from its
    // events.jsonl and redacted (tests/fixtures/copilot/signin-401.jsonl). The CLI wrote turn_end,
    // then session.error 9 ms later, and read between the two the session was idle with the previous
    // answer, exactly as a finished turn. Read by the real SessionSource, one write at a time.
    [Fact]
    public async Task Dailys_captured_401_reads_needs_sign_in_and_sends_one_sign_in_push_and_no_finished_push()
    {
        const string id = "0d800000-0000-4000-8000-0000000000ff";
        using var f = new Fixture();
        var events = f.CopilotSession(id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        Fixture.Append(events, Copilot.User("Ship it", 1), Copilot.TurnStart(2), Copilot.Assistant("Shipped.", 3), Copilot.TurnEnd(4));
        await using var real = f.Source();
        // The notifier hears each change before this test's own handler does: it subscribes first.
        using (var first = new SemaphoreSlim(0))
        {
            void Seen(object? _, SessionChange c) => first.Release();
            real.Changed += Seen;
            await real.RefreshAsync();
            Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10)), "the session was listed");
            real.Changed -= Seen;
        }
        store = PushStore.Load(StorePath, Account);
        notifier = new PushNotifier(real, new MachineInfo(Machine, "DEV", "windows", "0.1.0"), store, null, logs.Add, f.Time);
        notifier.Attach(sender);
        Subscribe(Phone);
        using var changes = new SemaphoreSlim(0);
        real.Changed += (_, c) => { if (c.Id == id) { changes.Release(); } };

        var captured = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "copilot", "signin-401.jsonl"));
        var firstError = Array.FindIndex(captured, l => l.Contains("\"session.error\"", StringComparison.Ordinal));
        async Task Write(params string[] lines)
        {
            f.Time.Advance(TimeSpan.FromSeconds(1));
            Fixture.Append(events, lines);
            await real.RefreshAsync();
            Assert.True(await changes.WaitAsync(TimeSpan.FromSeconds(10)), "the session changed");
            await notifier.PumpAsync();
        }
        await Write(captured[..2]);
        Assert.Equal(SessionStatus.Working, real.Get(id)!.Status);
        await Write(captured[2..firstError]);
        Assert.Equal(SessionStatus.Idle, real.Get(id)!.Status);
        Assert.Null(real.Get(id)!.Attention);
        await Write(captured[firstError]);
        await Write(captured[(firstError + 1)..]);
        f.Time.Advance(TimeSpan.FromMinutes(10));
        await notifier.PumpAsync();

        var session = real.Get(id)!;
        Assert.Equal((SessionStatus.Idle, AttentionKind.SignInNeeded), (session.Status, session.Attention?.Kind));
        Assert.Equal(DateTimeOffset.Parse("2026-11-05T17:53:03.004Z", System.Globalization.CultureInfo.InvariantCulture), session.Attention!.Since);
        // The previous turn's answer is still beside it: the attention says what it is, and no push quotes it.
        Assert.Equal("Shipped.", session.Activity.Response);
        Assert.Equal(["signIn"], Received().Select(r => Kind(r.Notification)));
        await notifier.DisposeAsync();
    }

    // #845: the failed turn leaves the last answer beside a truthful idle; quoted as "finished",
    // it read as the new prompt's answer.
    [Fact]
    public async Task A_new_prompt_that_fails_sign_in_after_an_earlier_answer_sends_no_finished_push()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "The build is green."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Single(sender.Sent);
        await After(new PushOptions().FinishedCollapse);

        source.Upsert(S("s1", SessionStatus.Working, response: "The build is green.", turns: 1));
        source.Upsert(S("s1", SessionStatus.Idle, response: "The build is green.", turns: 2) with { Attention = SignedOut });
        await After(new PushOptions().FinishedCollapse);

        Assert.Equal(["finished"], SessionKinds());
        Assert.Equal(1, SignInsSent());
    }

    [Fact]
    public async Task A_finished_turn_still_queued_when_the_next_prompt_fails_sign_in_is_withdrawn()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "one"));
        await After(TimeSpan.FromSeconds(3));
        source.Upsert(S("s1", SessionStatus.Working, response: "one"));
        source.Upsert(S("s1", SessionStatus.Idle, response: "two", turns: 2));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(1, notifier.Pending);

        source.Upsert(S("s1", SessionStatus.Working, response: "two", turns: 2));
        source.Upsert(S("s1", SessionStatus.Idle, response: "two", turns: 3) with { Attention = SignedOut });
        await After(new PushOptions().FinishedCollapse);

        Assert.Equal(["finished"], SessionKinds());
        Assert.Equal(1, SignInsSent());
        Assert.Equal(0, notifier.Pending);
    }

    // A finished push in flight when the next prompt fails sign-in comes back as a retry: it is
    // checked again as it goes, and not sent while the attention lasts.
    [Fact]
    public async Task A_finished_push_retried_after_the_next_prompt_failed_sign_in_is_not_sent()
    {
        Start();
        Subscribe(Phone);
        var first = true;
        sender.Respond = _ =>
        {
            if (!first) { return new PushResult(201, null); }
            first = false;
            source.Upsert(S("s1", SessionStatus.Working, response: "The build is green.", turns: 1));
            source.Upsert(S("s1", SessionStatus.Idle, response: "The build is green.", turns: 2) with { Attention = SignedOut });
            return new PushResult(503, "unavailable");
        };
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "The build is green."));

        await After(TimeSpan.FromSeconds(3));
        await After(TimeSpan.FromMinutes(1));

        // Only the sign-in notice goes: the finished one was tried once, and never again.
        Assert.Equal(["signIn"], Received().Select(r => Kind(r.Notification)));
        Assert.True(sender.Attempts == 2, $"tried {sender.Attempts} times");
    }

    // A delegate's question still pending returns before the cleanup once did: the finished
    // notice waiting for the relay went out with the stale answer when it came back.
    [Fact]
    public async Task A_finished_push_waiting_for_the_relay_is_withdrawn_when_sign_in_fails_with_a_delegates_question_pending()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "The build is green."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(1, notifier.Pending);

        source.Upsert(S("s1", SessionStatus.Waiting, response: "The build is green.", turns: 2, question: Q("dq") with { Agent = "agent-1" }) with { WaitingOn = "agent-1", Attention = SignedOut });
        Assert.Equal(0, notifier.Pending);
        sender.Connected = true;
        await After(TimeSpan.FromSeconds(3));

        Assert.DoesNotContain(Received(), r => Kind(r.Notification) == "finished");
    }

    // #841: the finished notice that would have replaced an answered question on the phone did
    // not go, so the question's resolution goes instead; the phone never keeps it.
    [Fact]
    public async Task An_answered_question_is_resolved_when_its_finished_push_is_withdrawn_for_a_failed_sign_in()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(1, notifier.Pending);

        source.Upsert(S("s1", SessionStatus.Working, response: "Done.", turns: 1));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        sender.Connected = true;
        await After(TimeSpan.FromSeconds(3));

        Assert.Equal(["question", "resolved"], SessionKinds());
        Assert.Equal(1, SignInsSent());
    }

    [Fact]
    public async Task An_answered_question_is_resolved_when_its_finished_push_in_flight_meets_a_failed_sign_in()
    {
        Start();
        Subscribe(Phone);
        sender.Respond = _ =>
        {
            if (sender.Attempts != 2) { return new PushResult(201, null); }
            source.Upsert(S("s1", SessionStatus.Working, response: "Done.", turns: 1));
            source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
            return new PushResult(503, "unavailable");
        };
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));

        await After(TimeSpan.FromSeconds(3));
        await After(TimeSpan.FromMinutes(1));

        Assert.Equal(["question", "resolved"], SessionKinds());
        Assert.Equal(1, SignInsSent());
    }

    // Refused by one device only: the question is resolved there, while another device's
    // finished push, held by the collapse window, still goes.
    [Fact]
    public async Task An_answered_question_is_resolved_only_on_the_device_that_refused_its_finished_push()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        var laptop = 0;
        sender.Respond = e => e.EndsWith(Laptop) && ++laptop % 2 == 1 ? new PushResult(403, "forbidden") : new PushResult(201, null);
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Earlier.", turns: 1));
        await After(TimeSpan.FromSeconds(3));
        source.Upsert(S("s1", SessionStatus.Waiting, response: "Earlier.", turns: 1, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working, response: "Earlier.", turns: 1));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done.", turns: 2));

        await After(TimeSpan.FromSeconds(3));
        await After(new PushOptions().FinishedCollapse);

        Assert.Equal(["finished", "question", "finished"], Received().Where(r => r.Device == Phone).Select(r => Kind(r.Notification)));
        Assert.Equal(["question", "resolved"], Received().Where(r => r.Device == Laptop).Select(r => Kind(r.Notification)));
    }

    // Still asked: nothing is resolved.
    [Fact]
    public async Task A_question_asked_again_is_not_resolved_when_a_finished_push_is_withdrawn()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));

        source.Upsert(S("s1", SessionStatus.Waiting, response: "Done.", turns: 2, question: Q("q1")) with { Attention = SignedOut });
        sender.Connected = true;
        await After(TimeSpan.FromSeconds(3));

        Assert.Equal(["question"], SessionKinds());
        Assert.Equal(1, SignInsSent());
    }

    [Fact]
    public async Task A_collapsed_finished_turn_is_dropped_if_the_session_is_working_again_when_it_is_due()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        source.Upsert(S("s1", SessionStatus.Idle, response: "one"));
        await After(TimeSpan.FromSeconds(3));
        source.Upsert(S("s1", SessionStatus.Working, response: "one"));
        source.Upsert(S("s1", SessionStatus.Idle, response: "two", turns: 2));
        await After(TimeSpan.FromSeconds(3));
        source.Upsert(S("s1", SessionStatus.Working, response: "two", turns: 2));

        await After(new PushOptions().FinishedCollapse);
        Assert.Single(sender.Sent);
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public async Task A_question_already_pending_when_the_host_starts_is_notified_as_after_a_daemon_restart()
    {
        Start(existing: S("s1", SessionStatus.Waiting, question: Q("q1", "Approve?", QuestionKind.Approval)));
        Subscribe(Phone);
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal("DEV · waiting for your approval\nApprove?", Assert.Single(Received()).Notification.GetProperty("body").GetString());
    }

    [Fact]
    public async Task A_prompt_only_the_machine_can_answer_is_notified_as_waiting_at_the_machine()
    {
        Start(existing: S("s1", SessionStatus.Waiting, question: Q("q1", "Allow **Run a command**?", QuestionKind.Approval) with { AnswerAtMachine = true }));
        Subscribe(Phone);
        await After(TimeSpan.FromSeconds(2));
        var n = Assert.Single(Received()).Notification;
        Assert.Equal("DEV · waiting at the machine\nAllow **Run a command**?", n.GetProperty("body").GetString());
        Assert.Equal("question", Kind(n));
    }

    [Fact]
    public async Task A_delegates_question_names_the_delegate_and_shares_the_sessions_tag()
    {
        Start();
        Subscribe(Phone);
        var delegated = S("s1", SessionStatus.Waiting, question: Q("q1", "Allow **gh pr checks**?", QuestionKind.Approval) with { Agent = "agent-c204" }) with
        {
            WaitingOn = "agent-c204",
            Subagents = [new Subagent { Id = "agent-c204", Kind = SubagentKind.Background, Name = "Read witness shell logic", Status = SubagentStatus.Waiting }],
        };
        source.Upsert(delegated);
        await After(TimeSpan.FromSeconds(2));

        var n = Assert.Single(Received()).Notification;
        Assert.Equal("Delegate Read witness shell logic asks · Fix the login", n.GetProperty("title").GetString());
        Assert.Equal($"{Machine}:s1", n.GetProperty("tag").GetString());
        Assert.Equal("question", Kind(n));
    }

    // #263: the name is the delegate's own words. A look-alike the check misses ("Ma1n agent")
    // still follows the word Delegate, and a bidi override is gone from the title.
    [Theory]
    [InlineData("Ma1n agent", "Delegate Ma1n agent asks · Fix the login")]
    [InlineData("\u202EMain agent\u202C", "Delegate “Main agent” asks · Fix the login")]
    [InlineData("\u200B\uFEFF", "A delegate asks · Fix the login")]
    public async Task A_delegates_question_is_titled_after_the_word_delegate_whatever_its_name(string name, string title)
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1", "Allow **gh pr checks**?", QuestionKind.Approval) with { Agent = "agent-c204" }) with
        {
            WaitingOn = "agent-c204",
            Subagents = [new Subagent { Id = "agent-c204", Kind = SubagentKind.Background, Name = name, Status = SubagentStatus.Waiting }],
        });
        await After(TimeSpan.FromSeconds(2));

        Assert.Equal(title, Assert.Single(Received()).Notification.GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_finished_turn_shows_the_main_agents_own_response_not_a_delegates_written_after_it()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working, turns: 0));
        var finished = S("s1", SessionStatus.Idle, response: "HEAD: 1 failing test.");
        source.Upsert(finished with
        {
            Activity = finished.Activity with
            {
                Source = new ActivitySource { Response = "agent-3a91" },
                Own = new OwnActivity { Response = "Started 2 background agents." },
            },
        });
        await After(TimeSpan.FromSeconds(3));

        Assert.Equal("DEV · finished\nStarted 2 background agents.", Assert.Single(Received()).Notification.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Answering_a_delegates_question_while_the_main_agent_was_idle_all_along_is_no_finished_turn()
    {
        Start(existing: S("s1", SessionStatus.Idle, response: "Started the delegates."));
        Subscribe(Phone);
        var asking = S("s1", SessionStatus.Waiting, response: "Started the delegates.", question: Q("q1", "Allow?", QuestionKind.Approval) with { Agent = "agent-1" }, turns: 0) with { WaitingOn = "agent-1" };
        source.Upsert(asking);
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Started the delegates."));
        await After(TimeSpan.FromSeconds(5));

        Assert.Equal(["question", "resolved"], Received().Select(r => Kind(r.Notification)));

        // The main agent finishing a turn while a delegate's question waited is still news.
        source.Upsert(asking with { Activity = asking.Activity with { Response = "Both are done.", TurnCount = 1 } });
        source.Upsert(S("s1", SessionStatus.Idle, response: "Both are done.", turns: 2));
        await After(TimeSpan.FromSeconds(5));
        Assert.Equal("DEV · finished\nBoth are done.", Received()[^1].Notification.GetProperty("body").GetString());
    }

    [Fact]
    public async Task A_delegates_question_already_pending_when_the_host_starts_ends_no_turn_when_answered()
    {
        var asking = S("s1", SessionStatus.Waiting, response: "Started the delegates.", question: Q("q1", "Allow?", QuestionKind.Approval) with { Agent = "agent-1" }, turns: 0) with { WaitingOn = "agent-1" };
        Start(existing: asking);
        Subscribe(Phone);
        await After(TimeSpan.FromSeconds(2));

        source.Upsert(S("s1", SessionStatus.Idle, response: "Started the delegates."));
        await After(TimeSpan.FromSeconds(5));

        Assert.Equal(["question", "resolved"], Received().Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task A_main_turn_that_gave_its_answer_and_ended_while_a_delegate_asked_is_a_finished_turn()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working, response: "All done.", turns: 0));
        source.Upsert(S("s1", SessionStatus.Waiting, response: "All done.", question: Q("q1", "Allow?", QuestionKind.Approval) with { Agent = "agent-1" }, turns: 0) with { WaitingOn = "agent-1" });
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Idle, response: "All done."));
        await After(TimeSpan.FromSeconds(5));

        Assert.Equal("DEV · finished\nAll done.", Received()[^1].Notification.GetProperty("body").GetString());
    }

    [Fact]
    public async Task A_finished_turn_replaces_the_answered_question_instead_of_adding_a_notice()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "All done."));
        await After(TimeSpan.FromSeconds(3));

        Assert.Equal(["question", "finished"], Received().Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task A_gone_subscription_404_or_410_is_removed_from_the_store_and_its_file()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        sender.Respond = e => e.EndsWith(Phone) ? new PushResult(410, null) : e.EndsWith(Laptop) ? new PushResult(404, null) : new PushResult(201, null);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));

        Assert.Equal(0, store.Count);
        Assert.Equal(0, PushStore.Load(StorePath, Account).Count);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(2, sender.Attempts);
        Assert.Contains(logs, l => l.Contains("is gone (410); removed"));
    }

    [Fact]
    public async Task A_gone_answer_for_an_old_endpoint_keeps_the_subscription_the_device_registered_meanwhile()
    {
        Start();
        Subscribe(Phone, endpoint: "https://web.push.apple.com/old/" + Phone);
        // While the push to the old endpoint is on its way, the browser renews its subscription
        // and the app registers the new one; then the push service says the old one is gone.
        sender.Respond = e =>
        {
            if (!e.Contains("/old/")) { return new PushResult(201, null); }
            Subscribe(Phone, endpoint: "https://web.push.apple.com/new/" + Phone);
            return new PushResult(410, null);
        };
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));

        Assert.Equal("https://web.push.apple.com/new/" + Phone, Assert.Single(store.All).Endpoint);
        Assert.Equal(1, PushStore.Load(StorePath, Account).Count);
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal("https://web.push.apple.com/new/" + Phone, Assert.Single(sender.Sent).Endpoint);
    }

    [Fact]
    public async Task A_notice_lost_to_a_dropped_relay_connection_is_sent_once_after_reconnecting()
    {
        Start();
        Subscribe(Phone);
        sender.Throw = new IOException("relay connection ended");
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromSeconds(30));
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(1, notifier.Pending);

        var next = new FakeSender(Account);
        notifier.Attach(next);
        await notifier.PumpAsync();
        await After(TimeSpan.FromSeconds(30));
        Assert.Single(next.Sent);
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public async Task Nothing_is_sent_while_disconnected_and_only_the_latest_state_of_a_session_goes_on_reconnecting()
    {
        Start();
        Subscribe(Phone);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(0, sender.Attempts);

        var next = new FakeSender(Account);
        notifier.Attach(next);
        await notifier.PumpAsync();
        Assert.Equal("finished", Kind(Decrypt(Assert.Single(next.Sent))));
    }

    JsonElement Decrypt((string Endpoint, byte[] Body, int, string, string?) p)
    {
        var (key, auth) = browsers[p.Endpoint.Split('/')[^1]];
        return JsonDocument.Parse(WebPushCrypto.Decrypt(p.Body, key, auth)).RootElement.GetProperty("notification");
    }

    [Fact]
    public async Task A_push_the_relay_never_answers_is_retried_later_and_holds_up_nothing_else()
    {
        // Two sessions' questions, each to go as itself, not grouped (#913 rule 3).
        Start(new PushOptions { BurstWindow = TimeSpan.Zero });
        Subscribe(Phone);
        sender.Failures.Enqueue(new TimeoutException());
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal((1, 0), (sender.Attempts, sender.Sent.Count));

        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromSeconds(3));
        Assert.Equal(["q2", "q1"], Received().Select(r => r.Notification.GetProperty("data").GetProperty("question").GetString()));
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public async Task A_question_that_flickers_away_and_back_before_its_resolution_goes_is_left_on_the_phone()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));

        // Briefly not pending (an answer being typed), then pending again: still waiting on you.
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(1));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(5));
        Assert.Equal(["question"], Received().Select(r => Kind(r.Notification)));

        // And once it really goes, it is resolved.
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["question", "resolved"], Received().Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task A_resolution_still_waiting_to_be_sent_is_withdrawn_when_its_question_comes_back()
    {
        Start(new PushOptions { MaxPerMinute = 1 });
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        // Gone long enough to be resolved, but the rate limit holds the resolution back...
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(1, notifier.Pending);
        // ...and before it can go, the question is pending again.
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(60));
        Assert.Equal(["question"], Received().Select(r => Kind(r.Notification)));
        Assert.Equal(0, notifier.Pending);

        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["question", "resolved"], Received().Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task A_host_at_the_rate_limit_sleeps_until_the_window_has_room_instead_of_spinning()
    {
        Start(new PushOptions { MaxPerMinute = 1 });
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        time.Advance(TimeSpan.FromSeconds(2));

        var wait = await notifier.PumpAsync();

        Assert.Single(sender.Sent);
        Assert.Equal(TimeSpan.FromMinutes(1), wait);
    }

    [Fact]
    public async Task A_notice_that_cannot_be_encrypted_does_not_consume_the_send_rate_limit()
    {
        Start(new PushOptions { MaxPerMinute = 1 });
        Subscribe(Phone);
        store.Put(store.Get(Phone)! with { P256dh = "invalid" });
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(0, sender.Attempts);

        Subscribe(Laptop);
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));

        Assert.Equal(Laptop, Assert.Single(Received()).Device);
    }

    [Fact]
    public async Task Sends_past_the_rate_limit_wait_for_the_next_minute_rather_than_being_refused()
    {
        Start(new PushOptions { MaxPerMinute = 3, BurstWindow = TimeSpan.Zero });
        Subscribe(Phone);
        for (var i = 0; i < 5; i++) { source.Upsert(S($"s{i}", SessionStatus.Waiting, question: Q($"q{i}"))); }
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(3, sender.Sent.Count);

        await After(TimeSpan.FromSeconds(30));
        Assert.Equal(3, sender.Sent.Count);
        await After(TimeSpan.FromSeconds(31));
        Assert.Equal(5, sender.Sent.Count);
        Assert.Equal(5, Received().Select(r => r.Topic).Distinct().Count());
    }

    [Fact]
    public async Task A_push_service_that_is_briefly_unavailable_is_retried_with_backoff()
    {
        Start();
        Subscribe(Phone);
        var statuses = new Queue<PushResult>([new(503, null), new(0, "rate-limited"), new(201, null)]);
        sender.Respond = _ => statuses.Dequeue();
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(1, sender.Attempts);
        await After(TimeSpan.FromSeconds(5));
        Assert.Equal(2, sender.Attempts);
        await After(TimeSpan.FromSeconds(5));
        Assert.Equal(2, sender.Attempts);
        await After(TimeSpan.FromSeconds(5));
        Assert.Equal(3, sender.Attempts);
        Assert.Equal(0, notifier.Pending);
    }

    [Fact]
    public void Only_a_device_of_the_hosts_own_account_may_register_list_or_remove()
    {
        Start();
        var otherAccount = Assert.Throws<InvalidOperationException>(() => Subscribe(Phone, peer: Peer(Phone, account: "2")));
        Assert.Contains("own account", otherAccount.Message);
        Assert.Throws<InvalidOperationException>(() => Subscribe(Phone, peer: Peer(Phone, inAccount: false)));
        Assert.Throws<InvalidOperationException>(() => notifier.Handle(Peer(Laptop, account: "2"), Ops.PushList, default));
        Assert.Equal(0, store.Count);

        Assert.Equal(new PushSubscribeResult(true, 1), Subscribe(Phone));
    }

    [Fact]
    public async Task Subscriptions_saved_for_another_account_are_neither_loaded_nor_kept()
    {
        Start();
        Subscribe(Phone);
        Assert.Equal(1, PushStore.Load(StorePath, Account).Count);
        Assert.Equal(Account, SavedAccount());

        // The profile now signs in as another account: nothing of the first one's survives.
        notifier.Attach(new FakeSender("2"));
        Assert.Equal(0, store.Count);
        Assert.Equal(0, PushStore.Load(StorePath, Account).Count);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Empty(sender.Sent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Subscriptions_in_flight_are_discarded_after_an_account_switch(bool native, bool switchBack)
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        Action? duringRegistration = null;
        Enforce(host, person, () =>
        {
            duringRegistration?.Invoke();
            return Account;
        });
        Start();
        var peer = PinnedPeer(person);
        duringRegistration = () =>
        {
            duringRegistration = null;
            // Switch after the request's account check, while its person grant is being read.
            notifier.Attach(new FakeSender("2"));
            if (switchBack) { notifier.Attach(sender); }
        };

        var error = Assert.Throws<InvalidOperationException>(() => native
            ? SubscribeApns(peer.Device, "prod", "01020304", peer)
            : Subscribe(peer.Device, peer: peer));

        Assert.Contains("account changed", error.Message);
        Assert.Empty(store.All);
        Assert.Empty(store.AllApns);
        var persisted = PushStore.Load(StorePath, switchBack ? Account : "2");
        Assert.Empty(persisted.All);
        Assert.Empty(persisted.AllApns);
    }

    [Theory]
    [InlineData(ApnsPushRequest.Subscribe, false)]
    [InlineData(ApnsPushRequest.Subscribe, true)]
    [InlineData(ApnsPushRequest.Unsubscribe, true)]
    [InlineData(ApnsPushRequest.List, true)]
    public void In_flight_native_requests_cannot_cross_account_or_person_grant_generations(string op, bool reapprove)
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = reapprove ? Enforce(host, person).Store : null;
        Start();
        var peer = reapprove ? PinnedPeer(person) : Peer(Phone);
        SubscribeApns(peer.Device, "prod", "aabb", peer);
        var registration = Assert.Single(store.AllApns);
        using var captured = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        notifier.BeforeNativeRequest = () =>
        {
            captured.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(5)), "Native request was not released");
        };
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try { _ = op == ApnsPushRequest.Subscribe ? SubscribeApns(peer.Device, "prod", "0102", peer)
                : notifier.Handle(peer, op, JsonSerializer.SerializeToElement(op == ApnsPushRequest.List ? new { } : (object)new { target = "prod" })); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        worker.Start();
        try
        {
            Assert.True(captured.Wait(TimeSpan.FromSeconds(5)), "Native request did not capture its lease");
            if (pins is null) { notifier.Attach(new FakeSender("2")); }
            else
            {
                pins.Revoke(person.Public);
                pins.Put(person.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(1));
                store.PutApns(registration = registration with { Grant = trust!.Lease(person.Public, Account) });
            }
        }
        finally
        {
            resume.Set();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)), "Native request did not finish");
        }
        Assert.Equal(reapprove ? Account : "2", store.Account);
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(reapprove ? [registration] : [], store.AllApns);
        Assert.Equal(store.AllApns, PushStore.Load(StorePath, store.Account).AllApns);
    }

    [Fact]
    public void Native_enrollment_returns_its_count_even_if_the_account_changes_while_logging()
    {
        store = PushStore.Load(StorePath, Account);
        notifier = new PushNotifier(source, new MachineInfo(Machine, "DEV", "windows", "0.1.0"), store, log: _ => store.Bind("2"));
        Assert.Equal(new PushSubscribeResult(true, 1), SubscribeApns(Phone, "prod", "0102"));
        Assert.Equal("2", store.Account);
    }

    [Theory]
    [InlineData(ApnsPushRequest.List, false)]
    [InlineData(ApnsPushRequest.List, true)]
    [InlineData(ApnsPushRequest.Unsubscribe, false)]
    [InlineData(ApnsPushRequest.Unsubscribe, true)]
    public void Native_list_and_removal_cannot_access_registrations_after_an_account_switch(string op, bool switchBack)
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        Action? duringRequest = null;
        Enforce(host, person, () =>
        {
            duringRequest?.Invoke();
            return Account;
        });
        Start();
        var peer = PinnedPeer(person);
        SubscribeApns(peer.Device, "prod", "01020304", peer);
        var registration = Assert.Single(store.AllApns) with { Name = "New binding", Token = "aabbccdd" };
        duringRequest = () =>
        {
            duringRequest = null;
            notifier.Attach(new FakeSender("2"));
            if (switchBack) { notifier.Attach(sender); }
            store.PutApns(registration);
        };
        var data = op == ApnsPushRequest.List
            ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(new { target = "prod" });

        var error = Assert.Throws<InvalidOperationException>(() => notifier.Handle(peer, op, data));

        Assert.Contains("account changed", error.Message);
        Assert.Equal(registration, Assert.Single(store.AllApns));
        Assert.Equal(registration, Assert.Single(PushStore.Load(StorePath, switchBack ? Account : "2").AllApns));
    }

    [Fact]
    public void A_subscription_is_checked_when_it_arrives()
    {
        Start();
        using var key = P256KeyPair.Generate();
        object? Try(string endpoint, string p256dh, string auth, string app) => notifier.Handle(Peer(Phone), Ops.PushSubscribe,
            JsonSerializer.SerializeToElement(new { endpoint, keys = new { p256dh, auth }, app }));
        var good = (E: "https://web.push.apple.com/x", K: B64Url.Encode(key.Public), A: B64Url.Encode(new byte[16]), App: "https://danswett.github.io/agent-bridge/app/");

        Assert.Contains("endpoint", Assert.Throws<ArgumentException>(() => Try("http://web.push.apple.com/x", good.K, good.A, good.App)).Message);
        Assert.Contains("endpoint", Assert.Throws<ArgumentException>(() => Try("https://user:pw@web.push.apple.com/x", good.K, good.A, good.App)).Message);
        Assert.Contains("p256dh", Assert.Throws<ArgumentException>(() => Try(good.E, B64Url.Encode(new byte[65]), good.A, good.App)).Message);
        Assert.Contains("auth", Assert.Throws<ArgumentException>(() => Try(good.E, good.K, B64Url.Encode(new byte[8]), good.App)).Message);
        Assert.Contains("keys", Assert.Throws<ArgumentException>(() => Try(good.E, "not base64!", good.A, good.App)).Message);
        Assert.Contains("app", Assert.Throws<ArgumentException>(() => Try(good.E, good.K, good.A, "javascript:alert(1)")).Message);
        Assert.Throws<ArgumentException>(() => notifier.Handle(Peer(Phone), Ops.PushSubscribe, JsonSerializer.SerializeToElement(new { endpoint = good.E })));
        Assert.Equal(0, store.Count);

        Assert.NotNull(Try(good.E, good.K, good.A, good.App));
        // A test stack's loopback push service is http.
        Assert.NotNull(Try("http://127.0.0.1:5000/push/x", good.K, good.A, "http://127.0.0.1:8080/app/"));
    }

    [Fact]
    public void A_device_lists_the_devices_notified_without_their_endpoints_and_removes_its_own()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop, endpoint: "https://fcm.googleapis.com/fcm/send/" + Laptop);

        var list = Assert.IsType<PushListResult>(notifier.Handle(Peer(Phone), Ops.PushList, default));
        Assert.Equal([(Phone, "iPhone", "web.push.apple.com", true), (Laptop, "Laptop", "fcm.googleapis.com", false)],
            list.Devices.Select(d => (d.Device, d.Name, d.Service, d.Current)));
        Assert.DoesNotContain(Phone, JsonSerializer.Serialize(list.Devices.Select(d => d.Service)));

        Assert.Equal(new PushUnsubscribeResult(true), notifier.Handle(Peer(Phone), Ops.PushUnsubscribe, default));
        Assert.Equal(new PushUnsubscribeResult(false), notifier.Handle(Peer(Phone), Ops.PushUnsubscribe, default));
        Assert.Equal(Laptop, Assert.Single(store.All).Device);
        Assert.Null(notifier.Handle(Peer(Phone), "push.other", default));
    }

    [Theory]
    [InlineData(ApnsPushRequest.Subscribe)]
    [InlineData(ApnsPushRequest.Unsubscribe)]
    [InlineData(ApnsPushRequest.List)]
    public void With_pins_off_a_same_account_host_is_refused_native_ops(string op)
    {
        Start();
        var host = Peer(Laptop, person: false);
        var ex = Assert.Throws<InvalidOperationException>(() => op == ApnsPushRequest.Subscribe
            ? SubscribeApns(Laptop, "prod", "01020304", host)
            : notifier.Handle(host, op, JsonSerializer.SerializeToElement(op == ApnsPushRequest.List ? new { } : (object)new { target = "prod" })));
        Assert.Contains("own phone, browser or app", ex.Message);
        Assert.Equal(0, store.ApnsCount);
        Assert.Equal(new PushSubscribeResult(true, 1), SubscribeApns(Phone, "prod", "01020304"));
    }

    [Fact]
    public void A_native_change_that_cannot_be_saved_is_refused_for_retry_and_leaves_registrations_as_they_were()
    {
        Start();
        Assert.Equal(new PushSubscribeResult(true, 1), SubscribeApns(Phone, "prod", "01020304"));
        var blocker = Directory.CreateDirectory(StorePath + ".tmp");
        try
        {
            Assert.Contains("try again", Assert.Throws<InvalidOperationException>(() => SubscribeApns(Phone, "dev", "11121314")).Message);
            Assert.Contains("try again", Assert.Throws<InvalidOperationException>(() =>
                notifier.Handle(Peer(Phone), ApnsPushRequest.Unsubscribe, JsonSerializer.SerializeToElement(new { target = "prod" }))).Message);
            Assert.Equal([("prod", "01020304")], store.AllApns.Select(r => (r.Target, r.Token)));
            // A revocation's removal is restored and refused for retry too (#2981 review).
            Assert.Contains("try again", Assert.Throws<InvalidOperationException>(() => store.RemoveApns(store.AllApns.Single())).Message);
            Assert.Single(store.AllApns);
        }
        finally { blocker.Delete(); }
        Assert.Equal(1, PushStore.Load(StorePath, Account).ApnsCount);
    }

    [Fact]
    public void A_confirmed_account_switch_at_startup_forgets_the_old_accounts_registrations_for_good()
    {
        var a = PushStore.Load(StorePath, "A");
        a.Bind("A");
        a.PutApns(new ApnsRegistration(Phone, "iPhone", "prod", "01020304", B64Url.Encode(new byte[32]), "p", "q", T));
        _ = PushStore.Load(StorePath, "B");
        Assert.Equal(0, PushStore.Load(StorePath, "A").ApnsCount);
    }

    // #2981 review: an account switch whose save fails still never brings the old account's registrations back.
    [Fact]
    public void An_account_switch_that_cannot_be_saved_still_forgets_the_old_accounts_registrations()
    {
        var registration = new ApnsRegistration(Phone, "iPhone", "prod", "01020304", B64Url.Encode(new byte[32]), "p", "q", T);
        var a = PushStore.Load(StorePath, "A");
        a.Bind("A");
        a.PutApns(registration);
        var blocker = Directory.CreateDirectory(StorePath + ".tmp");
        try { _ = PushStore.Load(StorePath, "B"); }
        finally { blocker.Delete(); }
        Assert.Equal(0, PushStore.Load(StorePath, "A").ApnsCount);

        var again = PushStore.Load(StorePath, "A");
        again.Bind("A");
        again.PutApns(registration);
        blocker = Directory.CreateDirectory(StorePath + ".tmp");
        try { Assert.Equal(1, again.Bind("B")); }
        finally { blocker.Delete(); }
        Assert.Equal(0, PushStore.Load(StorePath, "A").ApnsCount);
    }

    // #2981 review: an account switch whose save and removal both fail still empties the old account's file.
    [Fact]
    public void An_account_switch_that_can_neither_save_nor_remove_still_forgets_the_old_accounts_registrations()
    {
        var a = PushStore.Load(StorePath, "A");
        a.Bind("A");
        a.PutApns(new ApnsRegistration(Phone, "iPhone", "prod", "01020304", B64Url.Encode(new byte[32]), "p", "q", T));
        var blocker = Directory.CreateDirectory(StorePath + ".tmp");
        try
        {
            // Held open without delete sharing: neither the move over it nor its removal can happen.
            using (new FileStream(StorePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.Equal(1, a.Bind("B"));
            }
        }
        finally { blocker.Delete(); }
        Assert.Equal(0, PushStore.Load(StorePath, "A").ApnsCount);
    }

    // #2981 review: with push off, an account switch still forgets the old account's registrations on disk.
    [Fact]
    public void An_account_switch_with_push_off_forgets_the_old_accounts_registrations()
    {
        var a = PushStore.Load(StorePath, "A");
        a.Bind("A");
        a.PutApns(new ApnsRegistration(Phone, "iPhone", "prod", "01020304", B64Url.Encode(new byte[32]), "p", "q", T));
        PushNotifier.AccountChanged(null, StorePath, "B");
        Assert.Equal(0, PushStore.Load(StorePath, "A").ApnsCount);
    }

    // #2981 review: a host started as another account with push off still forgets the old account's registrations.
    [Fact]
    public void A_start_with_push_off_forgets_another_accounts_registrations()
    {
        var a = PushStore.Load(StorePath, "A");
        a.Bind("A");
        a.PutApns(new ApnsRegistration(Phone, "iPhone", "prod", "01020304", B64Url.Encode(new byte[32]), "p", "q", T));
        Assert.Null(PushNotifier.Open(false, StorePath, "B", _ => throw new InvalidOperationException("push is off")));
        Assert.Equal(0, PushStore.Load(StorePath, "A").ApnsCount);
    }

    // #2981 review: a revocation whose removal cannot be saved is retried with a backoff, not on every trust change.
    [Fact]
    public void A_revoked_native_registration_that_cannot_be_removed_is_retried_with_a_backoff()
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        Start();
        var peer = PinnedPeer(person);
        SubscribeApns(peer.Device, "prod", "01020304", peer);
        int Failures() => logs.Count(l => l.Contains("could not remove", StringComparison.Ordinal));
        var blocker = Directory.CreateDirectory(StorePath + ".tmp");
        try
        {
            pins.Revoke(person.Public);
            for (var i = 0; i < 10; i++) { notifier.RevalidateTrust(); }
            Assert.Equal(1, Failures());
            time.Advance(TimeSpan.FromMinutes(6));
            for (var i = 0; i < 10; i++) { notifier.RevalidateTrust(); }
            Assert.Equal(2, Failures());
        }
        finally { blocker.Delete(); }
        Assert.Single(store.AllApns);
        time.Advance(TimeSpan.FromMinutes(6));
        notifier.RevalidateTrust();
        Assert.Empty(store.AllApns);
        Assert.DoesNotContain("01020304", File.ReadAllText(StorePath));
    }

    // #2981 review: a registration whose grant lapsed is never listed, even before its removal is saved.
    [Fact]
    public void Listing_native_registrations_leaves_out_devices_whose_person_grant_lapsed()
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        using var other = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        pins.Put(other.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(1));
        Start();
        var peer = PinnedPeer(person);
        var otherPeer = PinnedPeer(other);
        SubscribeApns(peer.Device, "prod", "01020304", peer);
        SubscribeApns(otherPeer.Device, "prod", "11121314", otherPeer);
        var blocker = Directory.CreateDirectory(StorePath + ".tmp");
        try
        {
            pins.Revoke(other.Public);
            notifier.RevalidateTrust();
            Assert.Equal(2, store.ApnsCount);
            var listed = Assert.IsType<PushListResult>(notifier.Handle(peer, ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { })));
            Assert.Equal(peer.Device, Assert.Single(listed.Devices).Device);
        }
        finally { blocker.Delete(); }
    }

    // #2981 review: a late Attach from the connection before a sign-in never rebinds to the old account.
    [Fact]
    public void A_late_attach_from_the_old_accounts_connection_does_not_undo_a_sign_in()
    {
        Start();
        Subscribe(Phone);
        notifier.AccountChanged("2");
        var stale = new FakeSender(Account);
        notifier.Attach(stale);
        Assert.Equal("2", store.Account);
        notifier.Attach(new FakeSender("2"));
        Assert.Equal("2", store.Account);
        Assert.Empty(store.All);
    }

    // #2981 review: a notice already on its way when the host signs in to another account is never
    // retried, even to the same device enrolled again under the new account.
    [Fact]
    public async Task A_notice_in_flight_across_an_account_switch_is_not_retried_to_the_new_account()
    {
        Start();
        Subscribe(Phone);
        sender.Respond = _ =>
        {
            notifier.AccountChanged("2");
            Subscribe(Phone, peer: Peer(Phone, account: "2"));
            return new PushResult(503, "busy");
        };
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        sender.Respond = null;
        await After(TimeSpan.FromMinutes(10));

        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, notifier.Pending);
    }

    // #2981 review: signing in to another account and back before the relay reconnects discards a request in flight.
    [Fact]
    public void Signing_in_to_another_account_and_back_discards_a_native_request_in_flight()
    {
        Start();
        notifier.BeforeNativeRequest = () => { notifier.AccountChanged("2"); notifier.AccountChanged(Account); };
        Assert.Contains("account changed", Assert.Throws<InvalidOperationException>(() => SubscribeApns(Phone, "prod", "0102")).Message);
        Assert.Equal(0, store.ApnsCount);
    }

    // #2981 review: a browser list or removal authorized under the old binding must not see or touch the new one.
    [Fact]
    public void Signing_in_to_another_account_and_back_discards_a_browser_list_or_removal_in_flight()
    {
        Start();
        Subscribe(Phone);
        notifier.BeforeBrowserRequest = () => { notifier.BeforeBrowserRequest = null; notifier.AccountChanged("2"); notifier.AccountChanged(Account); Subscribe(Phone); };
        Assert.Contains("account changed", Assert.Throws<InvalidOperationException>(() => notifier.Handle(Peer(Phone), Ops.PushList, default)).Message);
        notifier.BeforeBrowserRequest = () => { notifier.BeforeBrowserRequest = null; notifier.AccountChanged("2"); notifier.AccountChanged(Account); Subscribe(Phone); };
        Assert.Contains("account changed", Assert.Throws<InvalidOperationException>(() => notifier.Handle(Peer(Phone), Ops.PushUnsubscribe, default)).Message);
        Assert.Equal(1, store.Count);
    }

    // #2981 review: a fresh credential for the same account is no account change; a request in flight goes through.
    [Fact]
    public void Signing_in_again_to_the_same_account_keeps_a_native_request_in_flight()
    {
        Start();
        notifier.BeforeNativeRequest = () => notifier.AccountChanged(Account);
        Assert.Equal(new PushSubscribeResult(true, 1), SubscribeApns(Phone, "prod", "0102"));
        notifier.BeforeNativeRequest = () => { notifier.AccountChanged(Account); notifier.AccountChanged(Account); };
        Assert.Equal(new PushSubscribeResult(true, 2), SubscribeApns(Phone, "dev", "0304"));
    }

    [Fact]
    public async Task Native_registrations_are_replaced_persisted_listed_without_secrets_and_removed_per_target()
    {
        Start();
        Assert.Throws<InvalidOperationException>(() => SubscribeApns(Phone, "prod", "01020304", Peer(Phone, account: "2")));
        Assert.Equal(new PushSubscribeResult(true, 1), SubscribeApns(Phone, "prod", "01020304"));
        Assert.Equal(new PushSubscribeResult(true, 2), SubscribeApns(Phone, "dev", "11121314"));
        Assert.Equal(new PushSubscribeResult(true, 2), SubscribeApns(Phone, "prod", "aabbccdd", name: "iPhone"));
        Assert.Equal(Account, SavedAccount());

        var listed = Assert.IsType<PushListResult>(notifier.Handle(Peer(Phone), ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { })));
        Assert.Equal([("apns:prod", true), ("apns:dev", true)], listed.Devices.Select(d => (d.Service, d.Current)));
        Assert.DoesNotContain("aabbccdd", JsonSerializer.Serialize(listed));
        Assert.DoesNotContain(B64Url.Encode(new byte[32]), JsonSerializer.Serialize(listed));
        Assert.DoesNotContain("aabbccdd", string.Join('\n', logs));

        await notifier.DisposeAsync();
        store = PushStore.Load(StorePath, Account);
        notifier = new PushNotifier(source, new MachineInfo(Machine, "Fixture", "windows", "0.1.0"), store, null, logs.Add, time);
        var afterRestart = Assert.IsType<PushListResult>(notifier.Handle(Peer(Phone), ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { })));
        Assert.Equal(["apns:prod", "apns:dev"], afterRestart.Devices.Select(d => d.Service));

        Assert.Equal(new PushUnsubscribeResult(true), notifier.Handle(Peer(Phone), ApnsPushRequest.Unsubscribe, JsonSerializer.SerializeToElement(new { target = "dev" })));
        Assert.Equal(new PushUnsubscribeResult(false), notifier.Handle(Peer(Phone), ApnsPushRequest.Unsubscribe, JsonSerializer.SerializeToElement(new { target = "dev" })));
        Assert.Equal("apns:prod", Assert.Single(Assert.IsType<PushListResult>(notifier.Handle(Peer(Phone), ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { }))).Devices).Service);
        Subscribe(Laptop);
        SubscribeApns(Laptop, "prod", "0102");
        Assert.Equal(new PushUnsubscribeResult(true), notifier.Handle(Peer(Phone), ApnsPushRequest.Unsubscribe, JsonSerializer.SerializeToElement(new { target = "prod" })));
        Assert.False(Assert.Single(Assert.IsType<PushListResult>(notifier.Handle(Peer(Phone), ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { }))).Devices).Current);
        Assert.Single(store.All);
        Assert.Equal(2, store.Bind("2"));
        Assert.Empty(Assert.IsType<PushListResult>(notifier.Handle(Peer(Laptop, account: "2"), ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { }))).Devices);
    }

    [Theory]
    [InlineData(ApnsPushRequest.List, """{"device":"other"}""")]
    [InlineData(ApnsPushRequest.List, "[]")]
    [InlineData(ApnsPushRequest.Unsubscribe, """{"target":"prod","target":"dev"}""")]
    [InlineData(ApnsPushRequest.Unsubscribe, """{"target":"https://example.test"}""")]
    [InlineData(ApnsPushRequest.Subscribe, """{"endpoint":"https://example.test","keys":{},"app":"https://example.test"}""")]
    [InlineData(ApnsPushRequest.Subscribe, """{"token":"not-hex","target":"prod"}""")]
    public void Native_requests_reject_malformed_or_cross_client_shapes(string op, string json)
    {
        Start();
        using var request = JsonDocument.Parse(json);
        Assert.Equal("invalid native push request", Assert.Throws<ArgumentException>(() => notifier.Handle(Peer(Phone), op, request.RootElement)).Message);
        Assert.False(File.Exists(StorePath));
    }

    [Theory]
    [InlineData(ApnsPushRequest.Subscribe)]
    [InlineData(ApnsPushRequest.Unsubscribe)]
    [InlineData(ApnsPushRequest.List)]
    public void Native_operations_require_own_account_membership(string op)
    {
        Start();
        Assert.Throws<InvalidOperationException>(() => notifier.Handle(Peer(Phone, account: "2"), op, default));
        Assert.Throws<InvalidOperationException>(() => notifier.Handle(Peer(Phone, inAccount: false), op, default));
    }

    [Fact]
    public void Native_registration_storage_is_bounded_without_evicting_browser_subscriptions()
    {
        Start();
        Subscribe(Phone);
        for (var i = 0; i <= PushStore.MaxSubscribers; i++) { SubscribeApns(Phone, $"target-{i}", "0102"); }
        var listed = Assert.IsType<PushListResult>(notifier.Handle(Peer(Phone), ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { })));
        Assert.Equal(PushStore.MaxSubscribers, listed.Devices.Count);
        Assert.DoesNotContain(listed.Devices, d => d.Service == "apns:target-0");
        Assert.Single(store.All);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("expire")]
    [InlineData("reset")]
    public void Losing_a_person_grant_removes_native_registrations(string change)
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        Start();
        var peer = PinnedPeer(person);
        Assert.IsType<PushSubscribeResult>(SubscribeApns(peer.Device, "prod", "01020304", peer));
        if (change == "revoke") { pins.Revoke(person.Public); }
        else if (change == "expire") { time.Advance(TimeSpan.FromHours(2)); }
        else { pins.Reset(); }
        trust!.Revalidate();
        pins.Put(person.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(1));
        Assert.Empty(Assert.IsType<PushListResult>(notifier.Handle(peer, ApnsPushRequest.List, JsonSerializer.SerializeToElement(new { }))).Devices);
        Assert.DoesNotContain("01020304", File.ReadAllText(StorePath));
    }

    [Fact]
    public void Registering_again_replaces_a_devices_subscription_and_a_reinstalled_apps_old_one()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Phone, endpoint: "https://web.push.apple.com/renewed");
        Assert.Equal("https://web.push.apple.com/renewed", Assert.Single(store.All).Endpoint);

        // The same browser endpoint registered by a new device key (the app was reinstalled).
        Subscribe(Laptop, endpoint: "https://web.push.apple.com/renewed");
        Assert.Equal(Laptop, Assert.Single(store.All).Device);
    }

    // The rebrand (#538) changes the name a device registers with ("iPhone · Agent Bridge" becomes
    // "iPhone · Slipgates") on every installed app's next registration: it must stay the same
    // device with its one subscription, not a second one or a new device to approve.
    [Fact]
    public void A_device_registering_again_under_a_new_name_keeps_its_one_subscription_with_the_new_name()
    {
        Start();
        Subscribe(Phone, name: "iPhone · Agent Bridge");
        var before = Assert.Single(store.All);
        Subscribe(Phone, name: "iPhone · Slipgates");
        var after = Assert.Single(store.All);
        Assert.Equal((Phone, before.Endpoint, before.P256dh, "iPhone · Slipgates"), (after.Device, after.Endpoint, after.P256dh, after.Name));
    }

    RemoteAuthorization Enforce(P256KeyPair host, P256KeyPair person, Func<string?>? account = null)
    {
        var pins = new TrustedPeerStore(folder, host.Public, account ?? (() => Account), time);
        pins.Reset();
        pins.Put(person.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(1));
        return trust = new RemoteAuthorization(true, pins, time);
    }

    static PushPeer PinnedPeer(P256KeyPair key) => new(Wire.DeviceId(key.Public), "Person", Account, true, key.Public);

    [Fact]
    public async Task Enforcing_restart_drops_legacy_subscriptions_even_for_a_currently_pinned_device()
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var peer = PinnedPeer(person);
        Start();
        Subscribe(peer.Device, peer: peer);
        await notifier.DisposeAsync();
        Enforce(host, person);
        Start();
        Assert.Empty(store.All);
        Assert.Equal(0, PushStore.Load(StorePath, Account).Count);
        source.Upsert(S("old", SessionStatus.Waiting, question: Q("q")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Empty(sender.Sent);

        Subscribe(peer.Device, peer: peer);
        var saved = Assert.Single(PushStore.Load(StorePath, Account).All);
        Assert.Equal(B64Url.Encode(person.Public), saved.Grant!.PublicKey);
        source.Upsert(S("new", SessionStatus.Waiting, question: Q("q")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Single(sender.Sent);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("expire")]
    [InlineData("reset")]
    public async Task Losing_a_person_grant_removes_queued_pushes_and_reapproval_cannot_revive_them(string change)
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        Start();
        var peer = PinnedPeer(person);
        Subscribe(peer.Device, peer: peer);
        sender.Connected = false;
        source.Upsert(S("old", SessionStatus.Waiting, question: Q("q")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(1, notifier.Pending);
        if (change == "revoke") { pins.Revoke(person.Public); }
        else if (change == "expire") { time.Advance(TimeSpan.FromHours(1)); }
        else { pins.Reset(); }
        trust!.Revalidate();
        Assert.Empty(store.All);
        Assert.Equal(0, notifier.Pending);
        Assert.Equal(0, PushStore.Load(StorePath, Account).Count);

        pins.Put(person.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(1));
        Subscribe(peer.Device, peer: peer);
        sender.Connected = true;
        await notifier.PumpAsync();
        Assert.Empty(sender.Sent);
        source.Upsert(S("new", SessionStatus.Waiting, question: Q("q")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task A_push_in_flight_at_revocation_cannot_reinsert_a_retry_for_a_new_generation()
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        Start();
        var peer = PinnedPeer(person);
        Subscribe(peer.Device, peer: peer);
        sender.Respond = _ =>
        {
            pins.Revoke(person.Public);
            trust!.Revalidate();
            return new PushResult(503, "unreachable");
        };
        source.Upsert(S("old", SessionStatus.Waiting, question: Q("q")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, notifier.Pending);
        Assert.Empty(store.All);
        pins.Put(person.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(1));
        Subscribe(peer.Device, peer: peer);
        await After(TimeSpan.FromMinutes(1));
        Assert.Equal(1, sender.Attempts);
    }

    [Fact]
    public void Nonperson_pins_and_a_claimed_device_id_cannot_register_standing_access()
    {
        using var host = P256KeyPair.Generate();
        using var person = P256KeyPair.Generate();
        var pins = Enforce(host, person).Store;
        Start();
        var peer = PinnedPeer(person);
        Assert.Throws<InvalidOperationException>(() => Subscribe(Phone, peer: peer with { Device = Phone }));
        foreach (var role in new[] { TrustedPeerStore.Host, TrustedPeerStore.Service })
        {
            pins.Put(person.Public, role, time.GetUtcNow().AddHours(1));
            Assert.Throws<InvalidOperationException>(() => Subscribe(peer.Device, peer: peer));
        }
        Assert.Empty(store.All);
    }

    // ---- #913 rule 5: one reminder ----

    static bool Reminder(JsonElement n) => n.GetProperty("data").TryGetProperty("reminder", out var r) && r.GetBoolean();

    static bool Silent(JsonElement n) => n.TryGetProperty("silent", out var s) && s.GetBoolean();

    static string? QuestionOf(JsonElement n) => n.GetProperty("data").TryGetProperty("question", out var q) ? q.GetString() : null;

    [Fact]
    public async Task A_question_still_unanswered_15_minutes_after_its_notice_alerts_once_more_as_itself_on_every_device()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(2, sender.Sent.Count);

        await After(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.Equal(2, sender.Sent.Count);
        await After(TimeSpan.FromSeconds(1));

        var received = Received();
        Assert.Equal(4, received.Count);
        Assert.All(received.Take(2), r => Assert.False(Reminder(r.Notification)));
        var reminders = received.Skip(2).ToList();
        Assert.Equal([Phone, Laptop], reminders.Select(r => r.Device).Order(StringComparer.Ordinal));
        var original = received.Take(2).Single(r => r.Device == Phone);
        var again = reminders.Single(r => r.Device == Phone);
        Assert.True(Reminder(again.Notification));
        // The question's own notice again, alerting, in its place.
        Assert.Equal(("question", "needsYou", false), (Kind(again.Notification), again.Notification.GetProperty("data").GetProperty("class").GetString(), Silent(again.Notification)));
        foreach (var field in new[] { "title", "body", "tag", "navigate" })
        {
            Assert.Equal(original.Notification.GetProperty(field).GetString(), again.Notification.GetProperty(field).GetString());
        }
        Assert.Equal("q1", QuestionOf(again.Notification));
        Assert.Equal((original.Ttl, original.Urgency, original.Topic), (again.Ttl, again.Urgency, again.Topic));
    }

    [Fact]
    public async Task A_question_answered_within_15_minutes_is_not_reminded()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromMinutes(10));
        notifier.Answered(Laptop, "s1", "q1");
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromMinutes(30));

        Assert.Equal(["question", "question", "resolved"], Received().Select(r => Kind(r.Notification)));
        Assert.DoesNotContain(Received(), r => Reminder(r.Notification));
    }

    [Fact]
    public async Task A_reminder_goes_once_and_a_further_question_while_the_session_still_needs_you_brings_no_second()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromMinutes(15));
        Assert.Equal(1, Received().Count(r => Reminder(r.Notification)));
        await After(TimeSpan.FromMinutes(15));
        await After(TimeSpan.FromHours(2));

        // q1 answered as q2 is asked: still needsYou, the same episode, which has had its reminder.
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q2", "And the cache?")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromMinutes(15));
        await After(TimeSpan.FromMinutes(15));

        Assert.Equal(["q1", "q1", "q2"], Received().Select(r => QuestionOf(r.Notification)));
        Assert.Equal(1, Received().Count(r => Reminder(r.Notification)));
    }

    // sr2-1020: answered (or ending) while its reminder goes out, device by device: the devices still to
    // be reminded are not, of a question nobody waits on any more.
    [Theory]
    [InlineData("answered")]
    [InlineData("ending")]
    public async Task A_reminder_still_queued_for_another_device_is_not_sent_once_the_session_no_longer_needs_you(string change)
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        var reminding = false;
        sender.Respond = _ =>
        {
            if (reminding)
            {
                reminding = false;
                source.Upsert(change == "answered" ? S("s1", SessionStatus.Working) : S("s1", SessionStatus.Waiting, question: Q("q1")) with { Status = SessionStatus.Ending });
            }
            return new PushResult(201, null);
        };

        reminding = true;
        await After(TimeSpan.FromMinutes(15));
        await After(TimeSpan.FromSeconds(1));

        Assert.Single(Received(), r => Reminder(r.Notification));
    }

    // ---- #913 rule 3: bursts group ----

    [Fact]
    public async Task Questions_of_three_sessions_within_30_seconds_go_as_the_first_and_one_grouped_notice()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2", "Allow **Run a command**?", QuestionKind.Approval)));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(10));

        var received = Received();
        Assert.Equal(("question", "q1"), (Kind(received[0].Notification), QuestionOf(received[0].Notification)));
        Assert.DoesNotContain(received, r => QuestionOf(r.Notification) is "q2" or "q3");
        var groups = received.Skip(1).Select(r => r.Notification).ToList();
        Assert.Equal(["group", "group"], groups.Select(Kind));
        // One notice, made by the second question and changed in place, quietly, by the third.
        Assert.All(groups, n => Assert.Equal($"{Machine}:~needsyou", n.GetProperty("tag").GetString()));
        Assert.Equal([false, true], groups.Select(Silent));
        Assert.Equal([2, 3], groups.Select(n => n.GetProperty("data").GetProperty("sessions").GetInt32()));
        Assert.Equal(("high", PushNotice.Topic(Machine, "~needsyou")), (received[1].Urgency, received[1].Topic));
        var last = groups[^1];
        Assert.Equal(("Needs you", "DEV · 3 sessions waiting on you"), (last.GetProperty("title").GetString(), last.GetProperty("body").GetString()));
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}&needsyou=1", last.GetProperty("navigate").GetString());
        // Nothing to answer from it (#253), and nothing of any session's (#263).
        var data = last.GetProperty("data");
        Assert.Equal(("", "needsYou"), (data.GetProperty("session").GetString(), data.GetProperty("class").GetString()));
        Assert.Null(QuestionOf(last));
        Assert.DoesNotContain("Which database?", last.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Fix the login", last.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_first_question_of_a_burst_goes_after_its_usual_delay_not_after_the_window()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(1));
        Assert.Empty(sender.Sent);
        await After(TimeSpan.FromSeconds(1));
        var (_, first, _, urgency, _) = Assert.Single(Received());
        Assert.Equal(("question", "q1", false, "high"), (Kind(first), QuestionOf(first), Silent(first), urgency));

        // A second within the window is grouped: the first, already out, is not held back or taken back.
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["question", "group"], Received().Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task A_question_alone_in_its_window_goes_as_itself()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        // No group of one.
        await After(TimeSpan.FromSeconds(30));
        Assert.Single(sender.Sent);

        // After the first's window: as itself, opening a window of its own.
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        // Within that window, but its question is answered: nothing pending to group the next with.
        source.Upsert(S("s2", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromSeconds(30));

        Assert.Equal(["question", "question", "resolved", "question"], Received().Select(r => Kind(r.Notification)));
        Assert.Equal(["q1", "q2", "q2", "q3"], Received().Select(r => QuestionOf(r.Notification)));
    }

    [Fact]
    public async Task A_sign_in_within_a_burst_goes_as_its_own_notice_and_is_not_counted_in_the_group()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s2", SessionStatus.Idle, response: "Done.", turns: 2) with { Attention = SignedOut });
        await After(TimeSpan.Zero);
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(2));

        var received = Received();
        Assert.Equal(["question", "signIn", "group"], received.Select(r => Kind(r.Notification)));
        var signIn = received[1].Notification;
        Assert.Equal($"{Machine}:{PushNotice.SignInKey(AgentKind.Copilot, null)}", signIn.GetProperty("tag").GetString());
        Assert.Equal(2, received[2].Notification.GetProperty("data").GetProperty("sessions").GetInt32());
    }

    [Fact]
    public async Task A_grouped_notice_changes_quietly_as_its_questions_are_answered_and_is_withdrawn_with_the_last()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));

        source.Upsert(S("s2", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        var fewer = Received()[^1].Notification;
        Assert.Equal(("group", 1, true), (Kind(fewer), fewer.GetProperty("data").GetProperty("sessions").GetInt32(), Silent(fewer)));
        Assert.Equal(("Needs you", "DEV · 1 session waiting on you"), (fewer.GetProperty("title").GetString(), fewer.GetProperty("body").GetString()));

        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));
        var received = Received();
        Assert.Equal(["question", "group", "group", "resolved", "resolved"], received.Select(r => Kind(r.Notification)));
        Assert.Equal($"{Machine}:s1", received[3].Notification.GetProperty("tag").GetString());
        var withdrawn = received[4].Notification;
        Assert.Equal($"{Machine}:~needsyou", withdrawn.GetProperty("tag").GetString());
        Assert.True(Silent(withdrawn));
        Assert.Equal(("", false), (withdrawn.GetProperty("data").GetProperty("session").GetString(), withdrawn.GetProperty("data").TryGetProperty("class", out _)));
        Assert.Equal(0, notifier.Pending);

        await After(TimeSpan.FromMinutes(1));
        Assert.Equal(5, sender.Sent.Count);
    }

    // sr2-1020: a question asked in the same pump as the group's last questions are answered goes as
    // itself, alerting, even from a session first seen before them: once it joined a group about to
    // empty, and was said only by a silent group of one.
    [Fact]
    public async Task A_question_asked_as_its_group_is_answered_alerts_as_itself_whatever_order_the_sessions_were_seen_in()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("c", SessionStatus.Working));
        source.Upsert(S("a", SessionStatus.Waiting, question: Q("qa")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("b", SessionStatus.Waiting, question: Q("qb")));
        await After(TimeSpan.FromSeconds(2));

        source.Upsert(S("a", SessionStatus.Working));
        source.Upsert(S("b", SessionStatus.Working));
        source.Upsert(S("c", SessionStatus.Waiting, question: Q("qc")));
        await After(TimeSpan.FromSeconds(2));

        var received = Received();
        var c = Assert.Single(received, r => QuestionOf(r.Notification) == "qc");
        Assert.Equal(("question", false), (Kind(c.Notification), Silent(c.Notification)));
        Assert.DoesNotContain(received, r => Kind(r.Notification) == "group" && r.Notification.GetProperty("data").GetProperty("sessions").GetInt32() == 1);
    }

    // sr-1020: what a restart found pending was on devices as itself, so it goes again as itself, each
    // under its own tag, never grouped, and an answer elsewhere withdraws it there. Nor do they open a
    // window that groups the next live question.
    [Fact]
    public async Task Questions_pending_when_the_host_starts_each_go_as_themselves_and_are_resolved_on_their_own_tags()
    {
        Start(null, S("s1", SessionStatus.Waiting, question: Q("q1")), S("s2", SessionStatus.Waiting, question: Q("q2")), S("s3", SessionStatus.Waiting, question: Q("q3")));
        Subscribe(Phone);
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s4", SessionStatus.Waiting, question: Q("q4")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["q1", "q2", "q3", "q4"], Received().Select(r => QuestionOf(r.Notification)));
        Assert.Equal([$"{Machine}:s1", $"{Machine}:s2", $"{Machine}:s3", $"{Machine}:s4"], Received().Select(r => r.Notification.GetProperty("tag").GetString()));

        source.Upsert(S("s2", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));

        var received = Received();
        Assert.DoesNotContain(received, r => Kind(r.Notification) == "group");
        var resolved = received[^1].Notification;
        Assert.Equal(("resolved", $"{Machine}:s2", "q2"), (Kind(resolved), resolved.GetProperty("tag").GetString(), QuestionOf(resolved)));
        Assert.Equal(5, received.Count);
    }

    // The group's alert counts once it reaches a device, not once it is made: a session joining while
    // the relay is down replaces the alerting notice still waiting, and its replacement alerts in its
    // place. Once delivered, what changes it is silent.
    [Fact]
    public async Task A_group_whose_alert_never_left_while_the_relay_was_down_still_alerts_once_on_every_device()
    {
        Start();
        Subscribe(Phone);
        Subscribe(Laptop);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Empty(sender.Sent);

        sender.Connected = true;
        await After(TimeSpan.Zero);
        source.Upsert(S("s4", SessionStatus.Waiting, question: Q("q4")));
        await After(TimeSpan.FromSeconds(2));

        foreach (var device in new[] { Phone, Laptop })
        {
            var groups = Received().Where(r => r.Device == device && Kind(r.Notification) == "group").ToList();
            Assert.Equal([(3, false, "high"), (4, true, "normal")],
                groups.Select(g => (g.Notification.GetProperty("data").GetProperty("sessions").GetInt32(), Silent(g.Notification), g.Urgency)));
        }
    }

    // Only a session joining it alerts: one leaving it, after a later question opened a new window,
    // changes it quietly.
    [Fact]
    public async Task A_grouped_notice_that_only_loses_a_question_after_a_later_window_opened_stays_quiet()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        await After(TimeSpan.FromSeconds(60));
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(2));

        source.Upsert(S("s2", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(2));

        var received = Received();
        Assert.Equal(["question", "group", "question", "group"], received.Select(r => Kind(r.Notification)));
        var fewer = received[^1];
        Assert.Equal((1, true, "normal"), (fewer.Notification.GetProperty("data").GetProperty("sessions").GetInt32(), Silent(fewer.Notification), fewer.Urgency));
    }

    sealed class FakeSource : ISessionSource
    {
        public List<Session> Sessions { get; } = [];
        public DiscoveryHeld? Held { get; set; }
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public IReadOnlyList<Session> Snapshot() => Sessions;
        public SessionList List(string? cursor = null) => new(Sessions, 0);
        public Session? Get(string id) => Sessions.FirstOrDefault(s => s.Id == id);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Upsert(Session s) => Changed?.Invoke(this, new SessionChange(SessionChangeKind.Upserted, s.Id, s, 0));
        public void Remove(string id) => Changed?.Invoke(this, new SessionChange(SessionChangeKind.Removed, id, null, 0));
    }

    // Per-device notification filters (push.subscribe notify): the host filters when it sends, so the
    // service worker never has to drop a push. Absent notify means no filtering.
    static object Filters(bool questions = true, bool pinned = true, bool all = false, string[]? pins = null, bool failures = false) =>
        new { questions, pinned, all, deliveryFailures = failures, pinnedSessions = pins ?? [] };

    async Task Finish(string id)
    {
        source.Upsert(S(id, SessionStatus.Working, turns: 0));
        source.Upsert(S(id, SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Questions_off_also_withholds_the_grouped_notice_of_a_burst_of_questions()
    {
        Start();
        Subscribe(Phone, notify: Filters(questions: false, all: true));
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s2", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s3", SessionStatus.Waiting, question: Q("q3")));
        await After(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(Received(), r => r.Device == Phone);
        Assert.Contains(Received(), r => r.Device == Laptop && Kind(r.Notification) == "group");
    }

    // S2b acceptance (#3969): a sender of the Failures kind reuses PushSubscriber.Wants, so it must hold the rule first.
    [Fact]
    public void A_device_that_sent_no_notify_is_told_everything_as_before_except_failures_which_are_off()
    {
        var legacy = new PushSubscriber("d", "iPhone", "https://web.push.apple.com/x", "p", "a", "https://app/", T);
        Assert.False(legacy.Wants(NoticeKind.Failures, ""));
        Assert.All([NoticeKind.Question, NoticeKind.Finished, NoticeKind.Resolved, NoticeKind.SignIn, NoticeKind.Restored, NoticeKind.Group],
            kind => Assert.True(legacy.Wants(kind, "s1"), kind.ToString()));
        Assert.False((legacy with { Notify = new PushNotify() }).Wants(NoticeKind.Failures, ""));
        Assert.True((legacy with { Notify = new PushNotify { DeliveryFailures = true } }).Wants(NoticeKind.Failures, ""));
    }

    [Fact]
    public async Task A_device_without_notify_is_told_of_questions_and_every_finished_turn_as_before()
    {
        Start();
        Subscribe(Phone);
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        await Finish("s2");
        Assert.Equal(["question", "finished"], Received().Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task Questions_off_sends_that_device_no_question_notice_while_another_device_still_gets_it()
    {
        Start();
        Subscribe(Phone, notify: Filters(questions: false));
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal([Laptop], Received().Select(r => r.Device));
        // Its answer withdraws the notice only where it was shown: nothing goes to the filtered device.
        source.Upsert(S("s1", SessionStatus.Working));
        await After(TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(Phone, Received().Select(r => r.Device));
    }

    // S2b-2a: the machine's delivery-failure notice. A count only, one per machine per 60 s window sent at the window's end,
    // to a device that turned it on, always alerting (docs/protocol/v1-sessions.md, the failures notice).
    [Fact]
    public async Task Delivery_failures_in_a_window_go_as_one_count_at_its_end_to_a_device_that_turned_them_on()
    {
        Start();
        Subscribe(Phone, notify: Filters(failures: true));
        notifier.NoteDeliveryFailure();
        await After(TimeSpan.FromSeconds(20));
        notifier.NoteDeliveryFailure(2);
        await After(TimeSpan.FromSeconds(39));
        Assert.Empty(sender.Sent);  // 59 s in: the window is still open
        await After(TimeSpan.FromSeconds(2));
        var (device, n, ttl, urgency, topic) = Assert.Single(Received());
        Assert.Equal(Phone, device);
        Assert.Equal("Messages not delivered", n.GetProperty("title").GetString());
        Assert.Equal("DEV · 3 messages not delivered", n.GetProperty("body").GetString());
        Assert.Equal($"{Machine}:~failures", n.GetProperty("tag").GetString());
        Assert.Equal($"https://danswett.github.io/agent-bridge/app/?host={Machine}", n.GetProperty("navigate").GetString());
        var d = n.GetProperty("data");
        Assert.Equal(("failures", 3, ""), (d.GetProperty("kind").GetString(), d.GetProperty("failures").GetInt32(), d.GetProperty("session").GetString()));
        Assert.False(n.TryGetProperty("silent", out _));  // always a visible notification, never silent
        Assert.Equal((21600, "normal", PushNotice.Topic(Machine, PushNotice.FailuresKey)), (ttl, urgency, topic));
        // A count only: no message id, no text.
        Assert.DoesNotContain("id=", n.GetRawText());
    }

    [Fact]
    public async Task Delivery_failures_go_to_no_device_that_did_not_ask_for_them()
    {
        Start();
        Subscribe(Phone, notify: Filters(failures: true));
        Subscribe(Laptop);  // sent no notify at all
        notifier.NoteDeliveryFailure();
        await After(TimeSpan.FromSeconds(61));
        Assert.Equal([Phone], Received().Select(r => r.Device));
        // A device with the other flags on and failures off gets none either.
        Subscribe(Laptop, notify: Filters(all: true));
        notifier.NoteDeliveryFailure();
        await After(TimeSpan.FromSeconds(61));
        Assert.Equal([Phone, Phone], Received().Select(r => r.Device));
    }

    [Fact]
    public async Task A_failure_after_a_window_closes_opens_the_next_with_only_its_own_count()
    {
        Start();
        Subscribe(Phone, notify: Filters(failures: true));
        notifier.NoteDeliveryFailure(4);
        await After(TimeSpan.FromSeconds(60));
        await After(TimeSpan.FromSeconds(30));
        notifier.NoteDeliveryFailure();
        await After(TimeSpan.FromSeconds(59));
        Assert.Single(Received());  // the second window has not closed
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["DEV · 4 messages not delivered", "DEV · 1 message not delivered"],
            Received().Select(r => r.Notification.GetProperty("body").GetString()));
    }

    [Fact]
    public async Task Delivery_failures_ignore_a_count_below_one_and_a_window_nobody_wants_leaves_no_count_behind()
    {
        Start();
        notifier.NoteDeliveryFailure(0);
        notifier.NoteDeliveryFailure(-3);
        await After(TimeSpan.FromMinutes(2));
        Assert.Empty(sender.Sent);
        Subscribe(Laptop);  // wants none
        notifier.NoteDeliveryFailure(5);
        await After(TimeSpan.FromSeconds(61));
        // A device that turns them on afterwards is not told of the failures of the window that passed.
        Subscribe(Phone, notify: Filters(failures: true));
        await After(TimeSpan.FromMinutes(5));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task A_delivery_failure_notice_goes_even_to_a_device_in_use_and_is_not_collapsed_with_a_session_notice()
    {
        Start();
        Subscribe(Phone, notify: Filters(failures: true, questions: false, pinned: false));
        notifier.Watching = device => device == Phone;
        notifier.NoteDeliveryFailure();
        await After(TimeSpan.FromSeconds(61));
        Assert.Equal("failures", Kind(Assert.Single(Received()).Notification));
    }

    [Fact]
    public async Task A_device_that_filters_finished_turns_still_has_the_answered_question_withdrawn_when_the_turn_ends_at_once()
    {
        Start();
        Subscribe(Phone, notify: Filters(pins: ["other"]));
        Subscribe(Laptop);
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["question", "question"], Received().Select(r => Kind(r.Notification)));
        // Answered and finished inside the resolved delay: the finished notice replaces the question on the
        // laptop, so the phone, which is sent none, must be told it is no longer waiting.
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        var phone = Received().Where(r => r.Device == Phone).Select(r => Kind(r.Notification)).ToList();
        Assert.Equal(["question", "resolved"], phone);
        Assert.Equal(["question", "finished"], Received().Where(r => r.Device == Laptop).Select(r => Kind(r.Notification)));
    }

    [Fact]
    public async Task A_filtering_device_has_the_question_it_was_shown_withdrawn_even_when_a_later_one_was_held_back_and_answered()
    {
        Start();
        Subscribe(Phone, notify: Filters(pins: ["other"]));
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        Assert.Equal(["question"], Received().Select(r => Kind(r.Notification)));
        // The relay goes down: the second question's notice is held, and it is answered and the turn finishes.
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q2")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        sender.Connected = true;
        await notifier.PumpAsync();
        // What it still shows (the first question) is withdrawn; the held second question never goes.
        var kinds = Received().Select(r => (Kind(r.Notification), r.Notification.GetProperty("data").TryGetProperty("question", out var q) ? q.GetString() : null)).ToList();
        Assert.Equal([("question", "q1"), ("resolved", "q1")], kinds);
    }

    [Fact]
    public async Task A_question_still_waiting_to_go_never_goes_to_a_device_that_filters_the_finished_turn_that_follows_it()
    {
        Start();
        Subscribe(Phone, notify: Filters(pins: ["other"]));
        Subscribe(Laptop);
        sender.Connected = false;
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Waiting, question: Q("q1")));
        await After(TimeSpan.FromSeconds(2));
        source.Upsert(S("s1", SessionStatus.Working));
        source.Upsert(S("s1", SessionStatus.Idle, response: "Done."));
        await After(TimeSpan.FromSeconds(3));
        var next = new FakeSender(Account);
        notifier.Attach(next);
        await notifier.PumpAsync();
        Assert.DoesNotContain(next.Sent, p => p.Endpoint.EndsWith(Phone, StringComparison.Ordinal));
        Assert.Contains(next.Sent, p => p.Endpoint.EndsWith(Laptop, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pinned_on_notifies_finished_turns_of_the_pinned_sessions_only()
    {
        Start();
        Subscribe(Phone, notify: Filters(pins: ["s1"]));
        await Finish("s2");
        Assert.Empty(sender.Sent);
        await Finish("s1");
        var (_, n, _, _, _) = Assert.Single(Received());
        Assert.Equal("finished", Kind(n));
        Assert.Equal("s1", n.GetProperty("data").GetProperty("session").GetString());
    }

    [Fact]
    public async Task All_covers_pinned_and_both_off_sends_no_finished_notice()
    {
        Start();
        Subscribe(Phone, notify: Filters(all: true));
        Subscribe(Laptop, notify: Filters(pinned: false, pins: ["s1"]));
        await Finish("s1");
        Assert.Equal([Phone], Received().Select(r => r.Device));
    }

    [Fact]
    public async Task Subscribing_again_replaces_the_filters_so_a_new_pin_takes_effect()
    {
        Start();
        Subscribe(Phone, notify: Filters(pins: ["s1"]));
        await Finish("s2");
        Assert.Empty(sender.Sent);
        Subscribe(Phone, notify: Filters(pins: ["s1", "s3"]));
        await Finish("s3");
        Assert.Single(Received());
    }

    [Fact]
    public async Task Filters_survive_a_restart_with_the_subscription()
    {
        Start();
        Subscribe(Phone, notify: Filters(questions: false, pins: ["s1"]));
        Assert.Equal(Phone, store.Get(Phone)!.Device);
        Start();
        var kept = store.Get(Phone)!.Notify!;
        Assert.False(kept.Questions);
        Assert.Equal(["s1"], kept.PinnedSessions);
    }

    [Fact]
    public void A_notify_with_too_many_or_empty_pinned_ids_is_refused()
    {
        Start();
        var tooMany = Filters(pins: [.. Enumerable.Range(0, PushNotify.MaxPinned + 1).Select(i => $"s{i}")]);
        Assert.Throws<ArgumentException>(() => Subscribe(Phone, notify: tooMany));
        Assert.Throws<ArgumentException>(() => Subscribe(Phone, notify: Filters(pins: [""])));
        Assert.Null(store.Get(Phone));
        Subscribe(Phone, notify: Filters(pins: [.. Enumerable.Range(0, PushNotify.MaxPinned).Select(i => $"s{i}")]));
        Assert.NotNull(store.Get(Phone));
    }

    sealed class FakeSender(string account) : IPushSender
    {
        public string AccountId => account;
        public bool Connected { get; set; } = true;
        public Func<string, PushResult>? Respond { get; set; }
        public Exception? Throw { get; set; }
        public Queue<Exception> Failures { get; } = new();
        public int Attempts { get; private set; }
        public List<(string Endpoint, byte[] Body, int Ttl, string Urgency, string? Topic)> Sent { get; } = [];

        public Task<PushResult> PushAsync(string endpoint, byte[] body, int ttl, string urgency, string? topic)
        {
            Attempts++;
            if (Throw is { } e) { throw e; }
            if (Failures.TryDequeue(out var once)) { throw once; }
            var r = Respond?.Invoke(endpoint) ?? new PushResult(201, null);
            if (r.Status is >= 200 and < 300) { Sent.Add((endpoint, body, ttl, urgency, topic)); }
            return Task.FromResult(r);
        }
    }
}
