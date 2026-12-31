using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// launch.trust end to end: a person answering a launched agent's folder-trust question from their
// phone, through the relay, with a command it signed. The agent is played by the fake screens and
// starter: what it draws, and what it does with keys that reach it.
// A class of its own beside LaunchFlowTests, on its fixture, so that the two run side by side (#479).
[Trait("Category", "Network")]
public sealed class LaunchTrustFlowTests : LaunchFlowFixture
{
    // Codex's question as 0.165 drew it on the test VM (2026-10-31), blank rows and all.
    string[] CodexAsks(string root) =>
    [
        "",
        "  Folder access",
        $"  {app}",
        "",
        "  Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:",
        $"  {root}",
        "",
        "  Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. Folder settings",
        "  can run code automatically, even without a model request. Continue only if you trust these files. Your trust",
        "  decision will be saved.",
        "",
        "› 1. Trust and continue",
        "  2. Quit",
        "",
        "  enter continue · esc quit",
    ];

    // Claude's, as 2.x drew it there: "No, exit" first, and highlighted.
    string[] ClaudeAsks(bool onYes = false) =>
    [
        "────────────────────",
        " Accessing workspace:",
        "",
        $" {app}",
        "",
        " Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source",
        " project, or work from your team). If not, take a moment to review what's in this folder first.",
        "",
        " Claude Code'll be able to read, edit, and execute files here.",
        "",
        " Security guide",
        "",
        onYes ? "   No, exit" : " > No, exit",
        onYes ? " > Yes, I trust this folder" : "   Yes, I trust this folder",
        "",
        " Enter to confirm · Esc to cancel",
    ];

    string[] CopilotAsks() =>
    [
        "╭──────────────────────────╮",
        "│ Confirm folder trust     │",
        "│ ╭──────────────────────╮ │",
        $"│ │ {app} │ │",
        "│ ╰──────────────────────╯ │",
        "│                          │",
        "│ Copilot can read files in this folder and, with your permission, edit them or run code and shell commands. It will   │",
        "│ remember your permissions for the rest of this session.                                                              │",
        "│                          │",
        "│ Do you trust the files in this folder?                                                                               │",
        "│                          │",
        "│ ❯ 1. Yes                 │",
        "│   2. Yes, and remember this folder for future sessions │",
        "│   3. No (Esc)            │",
        "│                          │",
        "│ ↑/↓ to navigate · enter to select · esc to cancel │",
        "╰──────────────────────────╯",
    ];

    FolderTrustAnswers ServeTrust(LaunchConfig config, TimeSpan? trustConfirm = null, TimeSpan? follow = null, TimeProvider? time = null)
    {
        var launcher = trustLauncher = Launcher(config, trustConfirm: trustConfirm, follow: follow);
        var answers = new FolderTrustAnswers(host.Key, launcher, time: time);
        answers.Attach(host.Relay);
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: launcher) { TrustAnswers = answers }.HandleAsync;
        return answers;
    }

    LaunchService trustLauncher = null!;

    // Allowed, with the phone approved at the machine.
    LaunchConfig Trusting() => Config(c => c with { RemoteFolderTrust = true, RemoteFolderTrustDevices = [Wire.DeviceId(client.Key.Public)] });

    // What the phone sends: the question, the choice, and a command it signed for exactly that.
    static object Answer(SecureChannel ch, string question, string choice, P256KeyPair signer, string? signedChoice = null, string? request = null, string? signedQuestion = null)
    {
        var now = DateTimeOffset.UtcNow;
        var command = SignedCommands.Sign(signer, ch.PeerStatic!, new CommandBody
        {
            V = 1,
            Action = TrustProtocol.Action(signedChoice ?? choice),
            Request = request ?? Guid.NewGuid().ToString(),
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(signer.Public) },
            Target = new CommandTarget { Machine = ch.PeerId, Session = signedQuestion ?? question },
            To = ch.PeerId,
            IssuedAt = now.ToUnixTimeSeconds(),
            ExpiresAt = now.AddMinutes(5).ToUnixTimeSeconds(),
        });
        return new { question, choice, command };
    }

    static async Task<(string Outcome, string? Reason, string? Session)> AnswerAsync(SecureChannel ch, object answer)
    {
        var r = await RequestAsync(ch, TrustProtocol.Answer, answer);
        return (r.GetProperty("outcome").GetString()!, r.TryGetProperty("reason", out var why) ? why.GetString() : null, r.TryGetProperty("session", out var s) ? s.GetString() : null);
    }

    static async Task<JsonElement> LaunchTrustAsync(SecureChannel ch, object settings)
    {
        var data = JsonSerializer.SerializeToNode(settings, ProtocolJson.Options)!.AsObject();
        data["request"] = Guid.NewGuid().ToString();
        return await RequestAsync(ch, LaunchProtocol.Launch, data);
    }

    [Fact]
    public async Task A_person_trusts_a_waiting_Codex_folder_from_their_phone_and_the_launch_completes()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        var root = Path.GetDirectoryName(app)!.ToLowerInvariant();
        screens.Rows = CodexAsks(root);
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        Assert.Contains(TrustProtocol.Capability, await CapabilitiesAsync(ch));

        var launched = await LaunchTrustAsync(ch, new { agent = "codex", workspace = "App", prompt = "add pagination" });
        Assert.Equal("unconfirmed", launched.GetProperty("outcome").GetString());
        Assert.Contains("A person can answer that here or at the machine", launched.GetProperty("reason").GetString());
        var q = launched.GetProperty("trust");
        Assert.True(q.GetProperty("answerable").GetBoolean());
        Assert.Equal(("codex", "codex", "Codex", "App", app), (q.GetProperty("agent").GetString(), q.GetProperty("kind").GetString(), q.GetProperty("label").GetString(), q.GetProperty("workspace").GetString(), q.GetProperty("folder").GetString()));
        Assert.Equal(root, q.GetProperty("root").GetString());
        Assert.Equal("Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:", q.GetProperty("rootNote").GetString());
        Assert.Equal("Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. Folder settings can run code automatically, even without a model request. Continue only if you trust these files. Your trust decision will be saved.",
            q.GetProperty("warning").GetString());
        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.Equal(q.GetProperty("id").GetString(), Assert.Single(options.GetProperty("trust").EnumerateArray()).GetProperty("id").GetString());
        Assert.True(options.TryGetProperty("busy", out _));

        // Codex takes the Enter, its question goes, and its session starts.
        screens.OnTyped = plan =>
        {
            screens.Rows = ["› add pagination"];
            starter.RegisterCodex(starter.Specs[0], starter.Pids[0], 7001, starter.CodexId);
        };
        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "trust", client.Key));

        Assert.Equal(("started", null, starter.CodexId), answer);
        var typed = Assert.Single(screens.Plans);
        var send = Assert.Single(typed.Sends);
        Assert.Equal(("", true), (send.Text, send.Enter));
        // Only while the folder, root, words and options read exactly as they were, highlight and all.
        Assert.Equal(Enumerable.Range(2, 11), send.Expect!.Select(e => e.Row));
        Assert.Equal(starter.Pids[0], Assert.Single(screens.Typed));
        await WaitAsync(async () =>
        {
            var now = await RequestAsync(ch, LaunchProtocol.Options, new { });
            return !now.TryGetProperty("busy", out _) && !now.TryGetProperty("trust", out _);
        });
    }

    // #7697 H2: a trust question is worded for the device that asks, so an answer that carries one is sent whole.
    [Fact]
    public async Task An_ask_while_a_folder_trust_question_waits_gets_the_whole_answer()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        screens.Rows = CodexAsks(Path.GetDirectoryName(app)!);
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        await LaunchTrustAsync(ch, new { agent = "codex", workspace = "App", prompt = "go" });
        // Asked until two answers running carry one version, so the next read is the same as the one answered (not a moved one).
        var version = 0;
        await WaitAsync(async () => version == (version = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32()));

        var again = await RequestAsync(ch, LaunchProtocol.Options, new { ifVersion = version });

        Assert.Equal(version, again.GetProperty("version").GetInt32());
        Assert.True(again.TryGetProperty("trust", out _));
    }

    [Theory]
    [InlineData(TrustedPeerStore.Person, false, false)]
    [InlineData(TrustedPeerStore.Service, false, false)]
    [InlineData(TrustedPeerStore.Host, false, false)]
    [InlineData(TrustedPeerStore.Person, true, false)]
    [InlineData(TrustedPeerStore.Person, false, true)]
    public async Task Folder_trust_requires_a_current_person_pin_for_the_peer_and_signer(string role, bool revoked, bool otherSigner)
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        screens.Rows = CodexAsks(Path.GetDirectoryName(app)!);
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { agent = "codex", workspace = "App", prompt = "go" })).GetProperty("trust");

        var store = new TrustedPeerStore(Path.Combine(f.Root, "trust"), host.Key.Public, () => host.Relay.AccountId);
        store.Reset();
        store.Put(client.Key.Public, role, DateTimeOffset.UtcNow.AddHours(1));
        using var authorization = new RemoteAuthorization(true, store);
        authorization.Attach(host.Hub);
        var answers = new FolderTrustAnswers(host.Key, trustLauncher) { Trust = authorization };
        answers.Attach(host.Relay);
        if (revoked) { store.Revoke(client.Key.Public); }
        using var unapproved = P256KeyPair.Generate();
        var request = Answer(ch, q.GetProperty("id").GetString()!, "trust", otherSigner ? unapproved : client.Key);
        screens.OnTyped = _ =>
        {
            screens.Rows = ["› go"];
            starter.RegisterCodex(starter.Specs[0], starter.Pids[0], 7001, starter.CodexId);
        };

        // Exercise the nested boundary directly; the outer role allowlist must not mask it.
        var result = await AnswerTrustAsync(answers, client.Id, request);

        if (role == TrustedPeerStore.Person && !revoked && !otherSigner)
        {
            Assert.Equal(TrustAnswerOutcome.Started, result.Outcome);
            Assert.Equal(starter.CodexId, result.Session);
            Assert.Null(result.Reason);
            var send = Assert.Single(Assert.Single(screens.Plans).Sends);
            Assert.Equal(("", true), (send.Text, send.Enter));
            Assert.Equal(starter.Pids[0], Assert.Single(screens.Typed));
        }
        else
        {
            Assert.Equal(TrustAnswerOutcome.Refused, result.Outcome);
            Assert.Equal("only an independently pinned person key may answer folder trust", result.Reason);
            Assert.Null(result.Session);
            Assert.Empty(screens.Plans);
            Assert.Empty(screens.Typed);
        }
    }

    [Fact]
    public async Task A_trust_answer_whose_session_never_appears_fails_and_names_what_the_host_logged_instead_of_hanging()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        screens.Rows = CodexAsks(Path.GetDirectoryName(app)!);
        var answers = ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { agent = "codex", workspace = "App", prompt = "go" })).GetProperty("trust");
        // The question goes, but no session ever registers: with time frozen, the confirmation looks for it for ever.
        screens.OnTyped = _ => screens.Rows = ["› go"];

        var miss = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() =>
            AnswerTrustAsync(answers, client.Id, Answer(ch, q.GetProperty("id").GetString()!, "trust", client.Key), TimeSpan.FromMilliseconds(500)));

        Assert.Contains("did not return within 0.5 s", miss.Message);
        // A line logged before the answer was given: the answer's own lines are logged from the thread pool, and may come after the bound.
        Assert.Contains("is asking whether to trust the folder", miss.Message);
    }

    [Fact]
    public async Task Trusting_from_a_phone_moves_Claudes_highlight_to_trust_and_sees_it_there_before_Enter()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust");
        Assert.Equal("Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source project, or work from your team). If not, take a moment to review what's in this folder first.\nClaude Code'll be able to read, edit, and execute files here.",
            q.GetProperty("warning").GetString());
        Assert.False(q.TryGetProperty("root", out _));

        screens.OnTyped = plan =>
        {
            if (!plan.Sends[0].Enter) { screens.Rows = ClaudeAsks(onYes: true); return; }
            screens.Rows = ["> go"];
            starter.Register(starter.Specs[0]);
        };
        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "trust", client.Key));

        Assert.Equal("started", answer.Outcome);
        Assert.Equal(2, screens.Plans.Count);
        Assert.Equal((KeyPlan.Down, false), (screens.Plans[0].Sends[0].Text, screens.Plans[0].Sends[0].Enter));
        Assert.Equal(("", true), (screens.Plans[1].Sends[0].Text, screens.Plans[1].Sends[0].Enter));
        // The Enter waited for the highlight to be seen on "Yes, I trust this folder".
        Assert.Contains(screens.Plans[1].Sends[0].Expect!, e => e.Text == " > Yes, I trust this folder");
    }

    [Fact]
    public async Task Claudes_Bypass_Permissions_warning_is_said_for_what_it_is_and_is_never_offered_as_a_folder_trust_question()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        // As Claude draws it for Allow all (--dangerously-skip-permissions), #149.
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " In Bypass Permissions mode, Claude Code will not ask for your approval before running potentially dangerous commands.",
            "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var launched = await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" });
        Assert.Equal("unconfirmed", launched.GetProperty("outcome").GetString());
        Assert.Equal("Claude started in App, and is asking you to confirm Bypass Permissions mode (Allow all). Only a person at the machine can answer that; the session appears here once they do",
            launched.GetProperty("reason").GetString());
        Assert.False(launched.TryGetProperty("trust", out _));

        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.False(options.TryGetProperty("trust", out _));
        // What the machine lists says what it is waiting on; a launch turned away says it was (#122).
        Assert.Equal("Claude in App is asking whether to allow Bypass Permissions. New launches wait until it's answered.",
            options.GetProperty("busy").GetString());
        var busy = await LaunchTrustAsync(ch, new { workspace = "API" });
        Assert.Equal("busy", busy.GetProperty("outcome").GetString());
        Assert.Equal("Busy: Claude in App is waiting for a person at the machine to confirm Bypass Permissions mode (Allow all), so nothing was launched. Try again in a couple of minutes.",
            busy.GetProperty("reason").GetString());
        Assert.False(busy.TryGetProperty("trust", out _));
        Assert.Empty(screens.Typed);
    }

    // #7698 S2b: nothing happens when a trust question stops making the machine busy, so that moment is timed.
    [Fact]
    public async Task A_trust_question_that_stops_making_the_machine_busy_moves_the_options_version_when_it_does()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        Assert.True((await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).TryGetProperty("trust", out _));
        var told = new List<int>();
        trustLauncher.OptionsChanged += v => { lock (told) { told.Add(v); } };
        var asked = await NoticeAsync(told, () => clock.Advance(TimeSpan.FromSeconds(2)));
        var busy = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.True(busy.TryGetProperty("busy", out _));
        Assert.Equal(asked, busy.GetProperty("version").GetInt32());

        clock.Advance(TimeSpan.FromSeconds(121));

        // The notice is armed when the busy expiry fires, on the clock's own thread: time is moved on until it has gone.
        Assert.Equal(asked + 1, await NoticeAsync(told, () => clock.Advance(TimeSpan.FromSeconds(2))));
        var free = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.False(free.TryGetProperty("busy", out _));
        Assert.Equal(asked + 1, free.GetProperty("version").GetInt32());
    }

    static async Task<int> NoticeAsync(List<int> told, Action nudge)
    {
        var until = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < until)
        {
            lock (told) { if (told.Count > 0) { var v = told[^1]; told.Clear(); return v; } }
            nudge();
            await Task.Delay(100);
        }
        throw new TimeoutException("no launch.options change notice");
    }

    [Fact]
    public async Task Trusting_Claude_from_a_phone_says_its_Bypass_Permissions_warning_is_waiting_next_and_types_nothing_into_it()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust");

        // Trusted, and Allow all's warning comes next (#158).
        screens.OnTyped = plan =>
        {
            screens.Rows = !plan.Sends[0].Enter ? ClaudeAsks(onYes: true)
                : [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        };
        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "trust", client.Key));

        Assert.Equal(("unconfirmed", "Not confirmed: the folder was trusted, and Claude is now asking in its window to confirm Bypass Permissions mode (Allow all). Only a person at the machine can answer that; the session appears here once they do.", null), answer);
        // Only the trust answer's two keys went; nothing into the warning.
        Assert.Equal(2, screens.Plans.Count);
        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.False(options.TryGetProperty("trust", out _));
        Assert.StartsWith("Claude in App is asking whether to allow Bypass Permissions", options.GetProperty("busy").GetString());
    }

    [Fact]
    public async Task Quitting_from_a_phone_closes_the_agent_and_the_launch_reads_declined()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust");
        Assert.Equal("Copilot can read files in this folder and, with your permission, edit them or run code and shell commands. It will remember your permissions for the rest of this session.\nDo you trust the files in this folder?",
            q.GetProperty("warning").GetString());

        screens.OnTyped = _ => starter.Exit(starter.Pids[0]);
        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "quit", client.Key));

        Assert.Equal(("declined", "Copilot was not trusted with App, and closed; nothing was launched", null), answer);
        var send = Assert.Single(Assert.Single(screens.Plans).Sends);
        Assert.Equal((KeyPlan.Escape, false), (send.Text, send.Enter));
        // Asked again on that outcome: no longer busy, and the question is gone.
        var after = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.False(after.TryGetProperty("busy", out _));
        Assert.False(after.TryGetProperty("trust", out _));

        // Nor once the host has looked again and let the launch go: it was busy again then, when
        // it took the closed agent for one that had handed its session on and was still asking
        // (#416, whenever the question above came after that look).
        await WaitForLogAsync("closed: a person declined to trust the folder");
        var later = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.False(later.TryGetProperty("busy", out _));
        Assert.False(later.TryGetProperty("trust", out _));
    }

    [Fact]
    public async Task A_launch_closed_by_the_Quit_that_was_still_being_typed_is_logged_as_declined_not_as_exited()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust");

        // The agent closes on Esc and the host's own follow-up look sees it gone before the typing
        // call has returned: whichever look logs the end must already know it was a Quit (#1372).
        // The wait is only an alarm for a look that never comes; the look itself is what is waited for.
        screens.OnTyped = _ =>
        {
            starter.Exit(starter.Pids[0]);
            SpinWait.SpinUntil(() => logged.Any(l => l.Contains("closed", StringComparison.Ordinal) || l.Contains("exited before", StringComparison.Ordinal)), Patience);
        };
        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "quit", client.Key));

        Assert.Equal("declined", answer.Item1);
        Assert.Contains(logged, l => l.Contains("closed: a person declined to trust the folder", StringComparison.Ordinal));
        Assert.DoesNotContain(logged, l => l.Contains("exited before its session registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_look_at_the_window_begun_before_a_Quit_and_done_after_it_does_not_ask_the_question_again()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust");

        // The host's next look at the window reads the question, and is still on its way when the
        // Quit goes, and when the agent is seen to close.
        var holding = 1;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        screens.Reading = async () =>
        {
            if (Interlocked.Exchange(ref holding, 0) == 0) { return; }
            held.SetResult();
            await release.Task;
        };
        await held.Task.WaitAsync(Patience);
        screens.OnTyped = _ => starter.Exit(starter.Pids[0]);
        Assert.Equal("declined", (await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "quit", client.Key))).Outcome);

        // That look comes back with the question it read, and the host's following goes on to its
        // next look, where it is held while the launch options are asked for.
        var looking = 1;
        using var looked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        starter.Looking = () =>
        {
            if (Interlocked.Exchange(ref looking, 0) == 0) { return; }
            looked.Set();
            resume.Wait(Patience);
        };
        try
        {
            release.SetResult();
            Assert.True(looked.Wait(Patience), "the host's next look");
            var after = await RequestAsync(ch, LaunchProtocol.Options, new { });
            Assert.False(after.TryGetProperty("busy", out _));
            Assert.False(after.TryGetProperty("trust", out _));
        }
        finally { resume.Set(); }
    }

    [Fact]
    public async Task With_the_setting_off_a_trust_question_is_shown_read_only_and_answering_it_is_refused()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Config());
        var ch = await OpenAsync();
        var launched = await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" });
        Assert.Contains("Only a person at the machine can answer that", launched.GetProperty("reason").GetString());
        var q = launched.GetProperty("trust");
        Assert.False(q.GetProperty("answerable").GetBoolean());
        Assert.Contains("agent-bridge-host config set launch.remoteFolderTrust true", q.GetProperty("atMachine").GetString());
        Assert.Equal(app, q.GetProperty("folder").GetString());

        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "trust", client.Key));
        Assert.Equal("refused", answer.Outcome);
        Assert.StartsWith("Answer at the machine. To answer from your devices", answer.Reason);
        Assert.Empty(screens.Typed);

        // Allowed from the app at the machine while it waits (HostControl applies it at once), but
        // from no device until one is approved there.
        trustLauncher.RemoteFolderTrust = true;
        var allowed = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0];
        Assert.False(allowed.GetProperty("answerable").GetBoolean());
        Assert.Contains("No device is approved yet", allowed.GetProperty("atMachine").GetString());
        Assert.Equal("refused", (await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "trust", client.Key))).Outcome);
        trustLauncher.TrustDevices = [Wire.DeviceId(client.Key.Public)];
        Assert.True((await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0].GetProperty("answerable").GetBoolean());
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task A_device_that_only_says_it_is_a_phone_cannot_answer_until_a_person_approves_it_at_the_machine()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        // Anything holding the account's token can connect as "pwa" with a key of its own: an
        // agent on another machine, say.
        await using var posing = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "Not a phone", "pwa");
        await posing.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        var ch = await posing.Hub.OpenAsync(host.Id);
        var posingId = Wire.DeviceId(posing.Key.Public);

        var q = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust");
        Assert.False(q.GetProperty("answerable").GetBoolean());
        Assert.Contains($"approve this device ({posingId[..8]})", q.GetProperty("atMachine").GetString());
        var answer = await AnswerAsync(ch, Answer(ch, q.GetProperty("id").GetString()!, "trust", posing.Key));
        Assert.Equal(("refused", LaunchService.NotApproved(posingId), null), answer);
        Assert.Empty(screens.Typed);

        // The approved phone sees the same question as answerable.
        var phone = await OpenAsync();
        Assert.True((await RequestAsync(phone, LaunchProtocol.Options, new { })).GetProperty("trust")[0].GetProperty("answerable").GetBoolean());
    }

    [Fact]
    public async Task Only_the_persons_own_device_with_a_command_for_that_choice_and_question_can_answer()
    {
        screens.Rows = CopilotAsks();
        var answers = ServeTrust(Trusting());
        await using var other = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "Other host", "host");
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        // Signed for quit, sent as trust; signed for another question.
        Assert.Equal(("refused", "the command is for launch.trust:quit, not launch.trust:trust", null), await AnswerAsync(ch, Answer(ch, id, "trust", client.Key, signedChoice: "quit")));
        Assert.Equal(("refused", "the command is for another question", null), await AnswerAsync(ch, Answer(ch, id, "trust", client.Key, signedQuestion: Guid.NewGuid().ToString())));

        // Another machine of the account: carrying the phone's command, or signing its own.
        await other.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        var fromOther = await other.Hub.OpenAsync(host.Id);
        Assert.Equal(("refused", "the command must come from the device that signed it", null), await AnswerAsync(fromOther, Answer(ch, id, "trust", client.Key)));
        Assert.Equal(("refused", "only a person's phone, browser or Windows app can answer a folder-trust question", null), await AnswerAsync(fromOther, Answer(fromOther, id, "trust", other.Key)));
        // Even approved, a machine is shown the question read-only, saying why.
        trustLauncher.TrustDevices = [Wire.DeviceId(client.Key.Public), Wire.DeviceId(other.Key.Public)];
        var shownToMachine = (await RequestAsync(fromOther, LaunchProtocol.Options, new { })).GetProperty("trust")[0];
        Assert.False(shownToMachine.GetProperty("answerable").GetBoolean());
        Assert.Equal("Answer at the machine: only a person's phone, browser or Windows app can answer a folder-trust question.", shownToMachine.GetProperty("atMachine").GetString());

        // Not through anything but the relay: this machine's pipe is where agents and the MCP server are.
        var piped = await new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0")) { TrustAnswers = answers }.HandleAsync(new PipeChannel(), TrustProtocol.Answer, JsonSerializer.SerializeToElement(Answer(ch, id, "trust", client.Key), ProtocolJson.Options));
        Assert.Equal(TrustAnswerOutcome.Refused, Assert.IsType<TrustAnswerResult>(piped).Outcome);

        // Nor while agent-ha-bridge runs here (or the machine is read-only).
        probe.Reason = "agent-ha-bridge is running for this user";
        Assert.Equal("refused", (await AnswerAsync(ch, Answer(ch, id, "trust", client.Key))).Outcome);
        Assert.DoesNotContain(TrustProtocol.Capability, await CapabilitiesAsync(ch));
        Assert.Empty(screens.Typed);
    }

    // #1008: what a phone sends with a Claude launch once its person has said yes to the Bypass Permissions warning it showed.
    static SignedCommand Bypass(SecureChannel ch, P256KeyPair signer, string request, string? action = null, string? shown = null, string? launch = null)
    {
        var now = DateTimeOffset.UtcNow;
        return SignedCommands.Sign(signer, ch.PeerStatic!, new CommandBody
        {
            V = 1,
            Action = action ?? TrustProtocol.Bypass,
            Request = launch ?? request,
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(signer.Public) },
            Target = new CommandTarget { Machine = ch.PeerId, Session = request, Shown = shown ?? TrustProtocol.BypassShown },
            To = ch.PeerId,
            IssuedAt = now.ToUnixTimeSeconds(),
            ExpiresAt = now.AddMinutes(5).ToUnixTimeSeconds(),
        });
    }

    static JsonElement ClaudeLaunch(string request, SignedCommand? bypass)
    {
        var data = JsonSerializer.SerializeToNode(new { agent = "claude", workspace = "App", prompt = "go", permissions = LaunchProtocol.AllowAll }, ProtocolJson.Options)!.AsObject();
        data["request"] = request;
        if (bypass is not null) { data["bypass"] = JsonSerializer.SerializeToNode(bypass, ProtocolJson.Options); }
        return JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
    }

    [Fact]
    public async Task Claude_starts_without_its_Bypass_Permissions_warning_only_on_the_persons_own_yes_from_an_approved_device_for_that_launch()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        var answers = ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = Guid.NewGuid().ToString();
        async Task<string?> Refusal(SignedCommand bypass)
        {
            var r = await RequestAsync(ch, LaunchProtocol.Launch, ClaudeLaunch(id, bypass));
            return r.GetProperty("outcome").GetString() == "refused" ? r.GetProperty("reason").GetString() : null;
        }

        Assert.Equal("the command is for launch.trust:trust, not launch.bypass:accept", await Refusal(Bypass(ch, client.Key, id, action: TrustProtocol.Action(TrustProtocol.Trust))));
        Assert.Equal("the command is for another launch", await Refusal(Bypass(ch, client.Key, id, launch: Guid.NewGuid().ToString())));
        Assert.Equal("the command is not for the Bypass Permissions warning this machine shows", await Refusal(Bypass(ch, client.Key, id, shown: EscapedApproval.Shown("Allow all"))));
        trustLauncher.TrustDevices = [];
        Assert.Equal(LaunchService.NotApproved(Wire.DeviceId(client.Key.Public)), await Refusal(Bypass(ch, client.Key, id)));
        trustLauncher.TrustDevices = [Wire.DeviceId(client.Key.Public)];
        trustLauncher.RemoteFolderTrust = false;
        Assert.StartsWith("Bypass Permissions is confirmed from a device only while launch.remoteFolderTrust is on", await Refusal(Bypass(ch, client.Key, id)));
        trustLauncher.RemoteFolderTrust = true;
        // Never through this machine's pipe, where agents and the MCP server are.
        var piped = await new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: trustLauncher) { TrustAnswers = answers }
            .HandleAsync(new PipeChannel(), LaunchProtocol.Launch, ClaudeLaunch(id, Bypass(ch, client.Key, id)));
        Assert.Equal((LaunchOutcome.Refused, "Claude's Bypass Permissions warning is confirmed only from a person's device, through the relay"),
            (Assert.IsType<LaunchResult>(piped).Outcome, ((LaunchResult)piped!).Reason));
        Assert.Empty(starter.Specs);

        await RequestAsync(ch, LaunchProtocol.Launch, ClaudeLaunch(id, Bypass(ch, client.Key, id)));
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Equal(["--dangerously-skip-permissions", "--settings", Launchers.SkipBypassWarning], args.SkipWhile(a => a != "--dangerously-skip-permissions").Take(3));
    }

    // #9086 review: the yes lives 5 minutes, a client resends for longer. A resend of a launch that already started, its answer lost, gets
    // that launch's outcome once the yes has expired; a new launch with an expired yes is still refused.
    [Fact]
    public async Task A_resend_after_the_Bypass_yes_expired_gets_the_launchs_own_outcome_and_a_new_launch_is_still_refused()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        ServeTrust(Trusting(), time: time);
        var ch = await OpenAsync();
        var id = Guid.NewGuid().ToString();
        var launch = ClaudeLaunch(id, Bypass(ch, client.Key, id));
        var first = await RequestAsync(ch, LaunchProtocol.Launch, launch);
        Assert.NotEqual("refused", first.GetProperty("outcome").GetString());

        time.Advance(TimeSpan.FromMinutes(6));
        var again = await RequestAsync(ch, LaunchProtocol.Launch, launch);
        Assert.Equal(first.GetProperty("outcome").GetString(), again.GetProperty("outcome").GetString());
        Assert.Single(starter.Specs);

        // Only for its age, and only the request word for word: the same UUID asking for something else, or a yes refused for anything
        // but its age, is refused as ever (Copilot on #9086).
        var changed = JsonSerializer.SerializeToNode(launch, ProtocolJson.Options)!.AsObject();
        changed["prompt"] = "something else";
        var swapped = await RequestAsync(ch, LaunchProtocol.Launch, JsonSerializer.SerializeToElement(changed, ProtocolJson.Options));
        Assert.Equal(("refused", "the command has expired; press again"), (swapped.GetProperty("outcome").GetString(), swapped.GetProperty("reason").GetString()));
        var stranger = await RequestAsync(ch, LaunchProtocol.Launch, ClaudeLaunch(id, Bypass(ch, P256KeyPair.Generate(), id)));
        Assert.Equal("refused", stranger.GetProperty("outcome").GetString());
        Assert.Single(starter.Specs);

        var other = Guid.NewGuid().ToString();
        var late = await RequestAsync(ch, LaunchProtocol.Launch, ClaudeLaunch(other, Bypass(ch, client.Key, other)));
        Assert.Equal(("refused", "the command has expired; press again"), (late.GetProperty("outcome").GetString(), late.GetProperty("reason").GetString()));
        Assert.Single(starter.Specs);
    }

    // #9076 review: an otherwise valid yes carried into an agent's launch still leaves the warning for a person at the machine. A fleet
    // launch is always an agent's (its principal is the agent principal); a restore cannot carry one, as its request is built from a ResumeAsk.
    [Theory]
    [InlineData("a-device", true)]
    [InlineData("agent:worker", false)]
    public async Task Only_a_persons_launch_skips_Claudes_Bypass_Permissions_warning(string principal, bool skipped)
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        var launcher = Launcher(Config());
        launcher.RemoteFolderTrust = true;
        launcher.TrustDevices = [principal];
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "claude", Workspace = "App", Prompt = "go", Permissions = LaunchProtocol.AllowAll, BypassBy = principal };

        var result = skipped ? await launcher.LaunchAsync(request, principal) : await launcher.LaunchWorkerAuditedAsync(request, principal, _ => _ => { }, () => null);

        Assert.True(starter.Specs.Count == 1, result.Reason);
        var args = starter.Specs[0].Arguments;
        Assert.Contains("--dangerously-skip-permissions", args);
        Assert.Equal(skipped, args.Contains(Launchers.SkipBypassWarning));
    }

    // #9076 review: a pin revoked after the yes was taken, before the launch starts, keeps the warning for a person at the machine.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_person_pin_revoked_before_the_start_keeps_Claudes_Bypass_Permissions_warning(bool revoked, bool skipped)
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        var store = new TrustedPeerStore(Path.Combine(f.Root, "bypass-start"), host.Key.Public, () => host.Relay.AccountId);
        store.Reset();
        store.Put(client.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
        using var pins = new RemoteAuthorization(true, store);
        var device = Wire.DeviceId(client.Key.Public);
        var launcher = Launcher(Config());
        launcher.RemoteFolderTrust = true;
        launcher.TrustDevices = [device];
        launcher.BypassPerson = d => pins.HasRole(d, TrustedPeerStore.Person);
        if (revoked) { store.Revoke(client.Key.Public); }
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "claude", Workspace = "App", Prompt = "go", Permissions = LaunchProtocol.AllowAll, BypassBy = device };

        var result = await launcher.LaunchAsync(request, device);

        Assert.True(starter.Specs.Count == 1, result.Reason);
        var args = starter.Specs[0].Arguments;
        Assert.Contains("--dangerously-skip-permissions", args);
        Assert.Equal(skipped, args.Contains(Launchers.SkipBypassWarning));
    }

    // #9518 review: a pin revoked during the starter's own waits, after the launch's last look, starts nothing: the arguments
    // already carry the yes, so the starter's final fence asks again and the launch is refused before the agent runs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_person_pin_revoked_while_the_starter_waits_starts_no_Claude_with_its_warning_skipped(bool revoked)
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        var store = new TrustedPeerStore(Path.Combine(f.Root, "bypass-starter"), host.Key.Public, () => host.Relay.AccountId);
        store.Reset();
        store.Put(client.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
        using var pins = new RemoteAuthorization(true, store);
        var device = Wire.DeviceId(client.Key.Public);
        var launcher = Launcher(Config());
        launcher.RemoteFolderTrust = true;
        launcher.TrustDevices = [device];
        launcher.BypassPerson = d => pins.HasRole(d, TrustedPeerStore.Person);
        starter.Connecting = _ => { if (revoked) { store.Revoke(client.Key.Public); } };
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "claude", Workspace = "App", Prompt = "go", Permissions = LaunchProtocol.AllowAll, BypassBy = device };

        var result = await launcher.LaunchAsync(request, device);

        if (revoked)
        {
            Assert.Equal(LaunchOutcome.Refused, result.Outcome);
            Assert.Contains("Bypass Permissions", result.Reason);
            Assert.Empty(starter.Specs);
        }
        else { Assert.Contains(Launchers.SkipBypassWarning, Assert.Single(starter.Specs).Arguments); }
    }

    [Fact]
    public async Task A_Claude_launch_with_no_yes_from_a_device_keeps_its_Bypass_Permissions_warning()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = [" WARNING: Claude Code running in Bypass Permissions mode", "", " ❯ 1. No, exit", "   2. Yes, I accept"];
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        await RequestAsync(ch, LaunchProtocol.Launch, ClaudeLaunch(Guid.NewGuid().ToString(), null));
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Contains("--dangerously-skip-permissions", args);
        Assert.DoesNotContain("--settings", args);
    }

    // #1008: launch.options says bypass only to a caller whose yes would be taken, so no device offers a warning whose yes refuses the launch.
    [Fact]
    public async Task Launch_options_offer_the_Bypass_Permissions_warning_only_to_a_persons_approved_device_while_the_setting_is_on()
    {
        var answers = ServeTrust(Trusting());
        await using var other = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "Other host", "host");
        var ch = await OpenAsync();
        async Task<bool> Offered(SecureChannel c) => (await RequestAsync(c, LaunchProtocol.Options, new { })).TryGetProperty("bypass", out var b) && b.GetBoolean();

        Assert.True(await Offered(ch));
        trustLauncher.RemoteFolderTrust = false;
        Assert.False(await Offered(ch));
        trustLauncher.RemoteFolderTrust = true;
        trustLauncher.TrustDevices = [];
        Assert.False(await Offered(ch));
        // Even approved, a machine of the account is not a person's device.
        await other.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        trustLauncher.TrustDevices = [Wire.DeviceId(client.Key.Public), Wire.DeviceId(other.Key.Public)];
        Assert.False(await Offered(await other.Hub.OpenAsync(host.Id)));
        Assert.True(await Offered(ch));
        var piped = await new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: trustLauncher) { TrustAnswers = answers }
            .HandleAsync(new PipeChannel(), LaunchProtocol.Options, JsonSerializer.SerializeToElement(new { }));
        Assert.Null(Assert.IsType<LaunchOptions>(piped).Bypass);
        // The same digest the PWA's BYPASS.shown pins (pwa/test/unit/transfer.test.mjs), so a device never signs other words.
        Assert.Equal("f393d5816894840d6761ac363bc00517e4167be73f44358bbda66b5053082f11", TrustProtocol.BypassShown);
    }

    // #7697 H2, Copilot r5090092446: what a link is offered (Bypass, which questions it may answer) follows the relay's presence, which
    // no version tracks, so a link that opened before its device was listed is sent the whole answer once it is.
    [Fact]
    public async Task An_ask_naming_its_version_gets_the_whole_answer_once_its_device_is_listed_on_the_relay()
    {
        ServeTrust(Trusting());
        var answers = new FolderTrustAnswers(host.Key, trustLauncher);
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: trustLauncher) { TrustAnswers = answers }.HandleAsync;
        var ch = await OpenAsync();
        var first = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.False(first.TryGetProperty("bypass", out _));
        answers.Attach(host.Relay);

        var again = await RequestAsync(ch, LaunchProtocol.Options, new { ifVersion = first.GetProperty("version").GetInt32() });

        Assert.False(again.TryGetProperty("unchanged", out _));
        Assert.True(again.GetProperty("bypass").GetBoolean());
    }

    // #10595: replies go out after their handlers return, so two whole answers on one link can be sent in either order. A link that had
    // whole answers overlap is sent the whole answer next, whichever went last. r5095917712: with the device's listing unchanged, the
    // first answer's late stamp would match the ask's version and link, so only the overlap rule keeps it from being answered unchanged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ask_after_whole_answers_overlapped_on_its_link_gets_the_whole_answer(bool listedBetween)
    {
        ServeTrust(Trusting());
        var answers = new FolderTrustAnswers(host.Key, trustLauncher);
        var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: trustLauncher) { TrustAnswers = answers };
        var (bSent, aSent, asked, wrapped) = (new TaskCompletionSource(), new TaskCompletionSource(), 0, false);
        host.Hub.Handler = async (c, op, data) =>
        {
            var result = await service.HandleAsync(c, op, data);
            if (result is not ChannelReply r || ++asked > 2) { return result; }
            wrapped = true;
            return asked == 1 ? r with { Then = async x => { await bSent.Task; await r.Then(x); aSent.SetResult(); } }
                : r with { Then = async x => { await r.Then(x); bSent.SetResult(); } };
        };
        var ch = await OpenAsync();
        var version = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32();
        if (listedBetween) { answers.Attach(host.Relay); }
        var second = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.Equal(listedBetween, second.TryGetProperty("bypass", out _));
        Assert.Equal(version, second.GetProperty("version").GetInt32());
        if (wrapped) { await aSent.Task.WaitAsync(Patience); }

        var again = await RequestAsync(ch, LaunchProtocol.Options, new { ifVersion = version });

        Assert.False(again.TryGetProperty("unchanged", out _));
    }
    // #1008, Phase 1: with key pins off (restrictions off, the default) a person's device is any device of the account the relay lists as a
    // phone, browser or Windows app; no pin is needed for the offer. Pins on, the same unpinned device is not offered it.
    [Fact]
    public async Task With_pins_off_any_signed_in_persons_device_is_offered_Bypass_without_a_pin()
    {
        ServeTrust(Trusting());
        var pins = new TrustedPeerStore(Path.Combine(f.Root, "bypass-pins"), host.Key.Public, () => host.Relay.AccountId);
        pins.Reset();
        async Task<bool> Offered(bool pinsOn)
        {
            using var trust = new RemoteAuthorization(pinsOn, pins);
            var answers = new FolderTrustAnswers(host.Key, trustLauncher) { Trust = trust };
            answers.Attach(host.Relay);
            host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: trustLauncher) { TrustAnswers = answers }.HandleAsync;
            return (await RequestAsync(await OpenAsync(), LaunchProtocol.Options, new { })).TryGetProperty("bypass", out var b) && b.GetBoolean();
        }

        Assert.True(await Offered(pinsOn: false));
        Assert.False(await Offered(pinsOn: true));
    }

    // #995, Creative 6680283740: a worker that did not start is not a window that changed. The
    // refusal says so in fixed words, never the exception's, and the question stays answerable.
    [Fact]
    public async Task A_folder_trust_answer_whose_injector_did_not_start_says_the_machine_couldnt_deliver_it()
    {
        screens.Rows = CopilotAsks();
        // No budget is named: a refusal before any key goes never reaches the confirm loop, and
        // naming one ran the launch on the real clock, where a loaded machine missed the question.
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        screens.Fails = new InjectionResult(InjectionStatus.NothingTyped, AgentBridge.Host.Delivery.Windows.WorkerInjector.NotStarted);
        var refused = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));

        Assert.Equal(("refused", "the machine couldn't deliver it; answer at the machine"), (refused.Outcome, refused.Reason));
    }

    [Fact]
    public async Task A_window_that_changed_before_the_key_went_is_refused_and_an_answer_not_seen_to_work_is_never_typed_again()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting(), trustConfirm: TimeSpan.FromMilliseconds(500));
        // The 500 ms budget is about the typed-but-unconfirmed step below. Run from the start, a loaded machine lets it run out
        // before the host's first look at the window, so the launch never carries its trust question (#421).
        clock.Freeze();
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        screens.Fails = new InjectionResult(InjectionStatus.NothingTyped, "fail screen 0");
        var changed = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));
        Assert.Equal("refused", changed.Outcome);
        Assert.Contains("its window changed before anything was typed", changed.Reason);

        // Typed, but the question stays: said so, and left for the machine.
        screens.Fails = null;
        clock.Run();
        var request = Guid.NewGuid().ToString();
        var stuck = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key, request: request));
        Assert.Equal(("unconfirmed", "Not confirmed: answer at the machine. The question is still in Copilot's window.", null), stuck);
        Assert.Equal(2, screens.Plans.Count);
        // The same press again gets the same outcome, and types nothing; nor does a new one.
        Assert.Equal(stuck, await AnswerAsync(ch, Answer(ch, id, "trust", client.Key, request: request)));
        Assert.Equal(("refused", "an answer was already typed into its window; answer at the machine", null), await AnswerAsync(ch, Answer(ch, id, "quit", client.Key)));
        Assert.Equal(2, screens.Plans.Count);
        // And the card no longer offers buttons for it.
        var shown = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0];
        Assert.False(shown.GetProperty("answerable").GetBoolean());
        Assert.Contains("an answer was already typed into its window", shown.GetProperty("atMachine").GetString());
    }

    [Fact]
    public async Task A_question_that_changes_while_the_highlight_moves_never_gets_Enter()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        // The highlight lands on trust, but the words above it are no longer the ones shown.
        screens.OnTyped = _ => screens.Rows = [.. ClaudeAsks(onYes: true).Select(r => r.Replace("Claude Code'll be able", "Claude Code will be able"))];
        var answer = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));

        Assert.Equal(("unconfirmed", "Not confirmed: answer at the machine. The question in its window changed after the highlight moved, so Enter was not pressed.", null), answer);
        Assert.False(Assert.Single(screens.Plans).Sends[0].Enter);
    }

    [Fact]
    public async Task A_device_unapproved_after_the_highlight_moved_does_not_get_Enter_pressed()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        // Another device stays approved: the list is not empty, but this one is not on it.
        screens.OnTyped = _ =>
        {
            screens.Rows = ClaudeAsks(onYes: true);
            trustLauncher.TrustDevices = [new string('b', 32)];
        };
        var answer = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));

        Assert.Equal(("unconfirmed", "Not confirmed: answer at the machine. The highlight was moved, but Enter was not pressed: this device is no longer approved to answer from.", null), answer);
        Assert.False(Assert.Single(screens.Plans).Sends[0].Enter);
    }

    [Fact]
    public async Task What_changes_while_an_answer_waits_for_the_typing_slot_stops_it_before_any_key()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        // Another delivery held the slot, and agent-ha-bridge started meanwhile.
        screens.BeforeTyping = () => probe.Reason = "agent-ha-bridge is running for this user";
        var typed = false;
        screens.OnTyped = _ => typed = true;
        var answer = await AnswerAsync(ch, Answer(ch, id, "quit", client.Key));

        Assert.Equal("refused", answer.Outcome);
        Assert.Contains("agent-ha-bridge is running for this user", answer.Reason);
        Assert.False(typed);
    }

    [Fact]
    public async Task A_Quit_whose_Esc_closed_the_agent_before_the_worker_said_so_is_still_seen_as_declined()
    {
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        screens.OnTyped = _ => starter.Exit(starter.Pids[0]);
        screens.Then = new InjectionResult(InjectionStatus.Interrupted, "the console closed");
        var answer = await AnswerAsync(ch, Answer(ch, id, "quit", client.Key));

        Assert.Equal("declined", answer.Outcome);
    }

    [Fact]
    public async Task An_answer_still_being_seen_to_work_is_followed_past_the_follow_deadline()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        screens.Rows = CodexAsks(Path.GetDirectoryName(app)!.ToLowerInvariant());
        ServeTrust(Trusting(), trustConfirm: TimeSpan.FromSeconds(8), follow: TimeSpan.FromSeconds(2));
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { agent = "codex", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        // Codex takes the Enter, but its session appears only after the follow deadline has passed.
        screens.OnTyped = _ =>
        {
            screens.Rows = ["› go"];
            Task.Delay(TimeSpan.FromSeconds(3), clock).ContinueWith(_ => starter.RegisterCodex(starter.Specs[0], starter.Pids[0], 7001, starter.CodexId), TaskScheduler.Default);
        };
        var answer = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));

        Assert.Equal(("started", null, starter.CodexId), answer);
    }

    [Fact]
    public async Task Agent_ha_bridge_starting_after_the_highlight_moved_stops_the_answer_before_Enter()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        screens.OnTyped = _ =>
        {
            screens.Rows = ClaudeAsks(onYes: true);
            probe.Reason = "agent-ha-bridge is running for this user";
        };
        var answer = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));

        Assert.Equal("unconfirmed", answer.Outcome);
        Assert.Contains("Enter was not pressed", answer.Reason);
        Assert.Contains("agent-ha-bridge is running for this user", answer.Reason);
        // The move went; Enter never did.
        Assert.False(Assert.Single(screens.Plans).Sends[0].Enter);
    }

    [Fact]
    public async Task A_Copilot_that_handed_its_session_on_is_answered_in_the_sessions_own_window_and_seen_to_close()
    {
        starter.ExitsAtOnce = true;
        starter.HandsOn = true;
        // Only the session's own window can be read; the launcher's went with it.
        screens.Unreadable = pid => starter.Pids.Contains(pid);
        screens.Rows = CopilotAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var q = (await LaunchTrustAsync(ch, new { workspace = "App", prompt = "go" })).GetProperty("trust");
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0].GetProperty("answerable").GetBoolean());

        screens.OnTyped = _ => starter.Exit(starter.Pids[0] + 3000);
        var answer = await AnswerAsync(ch, Answer(ch, (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0].GetProperty("id").GetString()!, "quit", client.Key));

        Assert.Equal("declined", answer.Outcome);
        Assert.Equal(starter.Pids[0] + 3000, Assert.Single(screens.Typed));
    }

    [Fact]
    public async Task A_question_whose_words_change_is_another_question_and_a_command_for_the_first_does_not_answer_it()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        var root = Path.GetDirectoryName(app)!.ToLowerInvariant();
        screens.Rows = CodexAsks(root);
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var first = (await LaunchTrustAsync(ch, new { agent = "codex", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        // Now it says trusting applies to a wider folder.
        screens.Rows = CodexAsks(Path.GetDirectoryName(root)!);
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0].GetProperty("id").GetString() != first);

        var answer = await AnswerAsync(ch, Answer(ch, first, "trust", client.Key));
        Assert.Equal("refused", answer.Outcome);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task A_trust_answer_that_fails_before_anything_is_typed_is_refused_in_fixed_words_with_the_exception_only_in_the_log()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;
        // Only the answer's own look at whether the agent still runs fails; the host's following of it, on other threads, is left alone.
        starter.Looking = () =>
        {
            if (new System.Diagnostics.StackTrace().ToString().Contains("AnswerTrustOnceAsync")) { throw new InvalidOperationException("SECRET-C:\\Users\\someone\\denied.dll"); }
        };

        var answer = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));

        Assert.Equal(("refused", "nothing was typed; answer at the machine"), (answer.Outcome, answer.Reason));
        Assert.Empty(screens.Typed);
        Assert.Contains(logged, line => line.Contains("before anything was typed") && line.Contains("SECRET-C:\\Users\\someone\\denied.dll"));
    }

    [Fact]
    public async Task A_highlight_moved_whose_Enter_could_not_go_or_a_worker_that_failed_part_way_is_unconfirmed_never_refused()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        screens.Rows = ClaudeAsks();
        ServeTrust(Trusting());
        var ch = await OpenAsync();
        var id = (await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "go" })).GetProperty("trust").GetProperty("id").GetString()!;

        screens.OnTyped = _ =>
        {
            screens.Rows = ClaudeAsks(onYes: true);
            screens.Fails = new InjectionResult(InjectionStatus.NothingTyped, "fail screen 0");
        };
        var moved = await AnswerAsync(ch, Answer(ch, id, "trust", client.Key));
        Assert.Equal(("unconfirmed", "Not confirmed: answer at the machine. The highlight was moved, but its window changed before Enter, so Enter was not pressed.", null), moved);

        // Another launch, whose worker dies typing: the same press again gets the same outcome.
        starter.Exit(starter.Pids[0]);
        screens.Rows = ClaudeAsks(onYes: true);
        screens.Fails = null;
        screens.OnTyped = null;
        await WaitAsync(async () => !(await RequestAsync(ch, LaunchProtocol.Options, new { })).TryGetProperty("trust", out _));
        await LaunchTrustAsync(ch, new { agent = "claude", workspace = "App", prompt = "again" });
        screens.Rows = ClaudeAsks(onYes: true);
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).TryGetProperty("trust", out _));
        var other = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("trust")[0].GetProperty("id").GetString()!;
        screens.Throws = new IOException("the worker went away");
        var request = Guid.NewGuid().ToString();
        var broken = await AnswerAsync(ch, Answer(ch, other, "trust", client.Key, request: request));
        Assert.Equal("unconfirmed", broken.Outcome);
        Assert.Contains("may not have reached", broken.Reason);
        Assert.DoesNotContain("the worker went away", broken.Reason);
        Assert.Contains(logged, line => line.Contains("failed part way") && line.Contains("the worker went away"));
        Assert.Equal(broken, await AnswerAsync(ch, Answer(ch, other, "trust", client.Key, request: request)));
    }

    // A channel on this machine's pipe, as an agent or the MCP server would open one.
    sealed class PipeChannel : IProtocolChannel
    {
        public string PeerId => "local-1234";
        public string PeerName => "agent";
        public string PeerKind => "local";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    // #4229: waiting for a line the host logs is driven by the line itself, not polled on the wall clock, so a slow machine cannot run a poll
    // out before the host's follow gets round to logging it; and a miss says what the host did log.
    [Fact]
    public async Task Waiting_for_a_logged_line_ends_when_it_is_logged_and_not_before()
    {
        Log("launch a: earlier line");
        var waiting = WaitForLogAsync("closed: a person declined");
        Assert.False(waiting.IsCompleted);
        Log("launch a: something else");
        Assert.False(waiting.IsCompleted);
        Log("launch a: Copilot in App closed: a person declined to trust the folder (from phone)");
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForLogAsync("earlier line");   // already logged: returns at once
    }

    [Fact]
    public async Task A_line_that_is_never_logged_fails_the_wait_and_names_the_lines_the_host_did_log()
    {
        Log("launch a: seen line one");
        Log("launch a: seen line two");
        var miss = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => WaitForLogAsync("never logged", TimeSpan.FromMilliseconds(200)));
        Assert.Contains("never logged", miss.Message);
        Assert.Contains("seen line one", miss.Message);
        Assert.Contains("seen line two", miss.Message);
    }}
