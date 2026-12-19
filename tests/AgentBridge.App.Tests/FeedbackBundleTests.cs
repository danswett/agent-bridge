using System.Text;
using System.Text.Json;
using AgentBridge.App.Core.Feedback;
using Xunit;

namespace AgentBridge.App.Tests;

public class FeedbackBundleTests
{
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    // Built from pieces so the repository's secret scanner never sees a whole token.
    static readonly string Pat = "gh" + "p_" + new string('A', 36);
    static readonly string Aws = "AK" + "IA" + "ABCDEFGHIJKLMNOP";
    static readonly string Jwt = "ey" + "JhbGciOiJIUzI1NiJ9." + "eyJzdWIiOiIxMjM0NTY3ODkwIn0." + "abcdefghij";

    sealed class Fake : IFeedbackSources
    {
        public string Secret = "";
        public bool FailJournal;
        public bool Hang;
        public bool Junk;
        public bool IgnoreCancel;
        public bool FailTurns;
        public IReadOnlyList<string>? Journal;
        public IReadOnlyList<string>? WideJournal;
        public string? LastState;
        public IReadOnlyList<string>? Crashes;
        public IReadOnlyList<string>? Wer;
        public IReadOnlyList<string>? Events;
        public FeedbackLogTail? UpdateLog;
        public FeedbackLogTail? HostLog;
        public IReadOnlyList<FeedbackSessionTurn>? Turns;
        public FeedbackEnvironment? Env;
        public IReadOnlyList<FeedbackAgent>? Agents;
        public IReadOnlyDictionary<string, string>? Config;
        public FeedbackEnvironment Environment() => Env ?? new("0.1.42", "beta", "Windows 11", "x64", 1, ["0.1.42", "0.1.41"]);
        public Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackAgent>>(Agents ?? [new("Copilot", "1.0.107"), new("Claude", null)]);
        public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(Config ?? new Dictionary<string, string>
        {
            ["theme"] = "dark",
            ["relayToken"] = Secret,
            ["homeAssistant.url"] = "http://192.168.1.5:8123",
            ["notifications"] = "on " + Secret,
        });
        public async Task<IReadOnlyList<string>> JournalTailAsync(int max, CancellationToken ct)
        {
            if (Hang) { await Task.Delay(Timeout.Infinite, ct); }
            if (IgnoreCancel) { await Task.Delay(Timeout.Infinite); }
            if (Junk) { return Enumerable.Repeat(string.Join(' ', Enumerable.Repeat(new string('\u0378', 99), 4)), 200).ToList(); }
            if (FailJournal) { throw new IOException(@"C:\Users\alice\secret.log"); }
            if (Journal is not null) { return Journal; }
            return ["connected", $"Authorization: Bearer {Secret}", @"opened C:\Users\alice\repos\x", "mail bob@example.com"];
        }
        public async Task<FeedbackLogWindow?> LogWindowAsync(DateTimeOffset at, bool wide, CancellationToken ct) => new(wide && WideJournal is not null ? WideJournal : await JournalTailAsync(FeedbackLimits.MaxJournalLines, ct), LastState);
        public Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Crashes ?? (Junk ? Enumerable.Repeat(new string((char)1, 8000), 5).ToList() : [$"2026-11-08T01:59:00.0000000-08:00 System.InvalidOperationException 0x80131509\n   at AgentBridge.App.Core.Feedback.Probe.Run(String x) in C:\\Users\\alice\\a.cs:line 4\nboom token={Secret}"]));
        public Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string id, int max, CancellationToken ct) => FailTurns ? throw new IOException("x") : Task.FromResult(Turns);
        public Task<IReadOnlyList<string>?> WerRecordsAsync(int max, CancellationToken ct) => Task.FromResult(Wer);
        public Task<IReadOnlyList<string>?> EventLogRecordsAsync(int max, CancellationToken ct) => Task.FromResult(Events);
        public Task<FeedbackLogTail?> UpdateLogAsync(CancellationToken ct) => Task.FromResult(UpdateLog);
        public Task<FeedbackLogTail?> HostLogAsync(CancellationToken ct) => Task.FromResult(HostLog);
    }

    static Task<FeedbackGatherResult> Gather(Fake f, FeedbackRequest? r = null, TimeSpan? timeout = null, CancellationToken ct = default)
        => new FeedbackBundleSource(f, () => new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero), timeout).GatherAsync(r ?? new FeedbackRequest(), null, ct);

    static FeedbackBundle Ready(FeedbackGatherResult r) => Assert.IsType<FeedbackGatherResult.Ready>(r).Bundle;

    static string[] Journal(JsonDocument doc) => [.. doc.RootElement.GetProperty("journal").EnumerateArray().Select(l => l.GetString()!)];

    [Fact]
    public async Task A_random_bundle_id_that_spells_a_credential_is_replaced_before_preview()
    {
        var rejected = Convert.FromBase64String("pwd+AAAAAAAAAAAAAAAAAA==");
        var accepted = new byte[16];
        var ids = new Queue<byte[]>([rejected, accepted]);
        var source = new FeedbackBundleSource(new Fake()) { NewBundleId = () => ids.Dequeue() };

        var bundle = Ready(await source.GatherAsync(new FeedbackRequest(), null, default));

        Assert.Equal(accepted, bundle.BundleId);
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal("AAAAAAAAAAAAAAAAAAAAAA", doc.RootElement.GetProperty("bundleId").GetString());
        Assert.False(FeedbackRedactor.BundleHasSecret(bundle.Text));
    }

    [Fact]
    public async Task Repeated_credential_shaped_bundle_ids_fail_gathering_explicitly()
    {
        var rejected = Convert.FromBase64String("pwd+AAAAAAAAAAAAAAAAAA==");
        var source = new FeedbackBundleSource(new Fake()) { NewBundleId = () => rejected };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.GatherAsync(new FeedbackRequest(), null, default));
    }

    [Fact]
    public async Task A_secret_shaped_string_in_any_source_or_in_the_note_never_reaches_the_bytes()
    {
        foreach (var secret in new[] { Pat, Aws, Jwt })
        {
            var f = new Fake { Secret = secret, Turns = [new("user", $"my key is {secret}", DateTimeOffset.UnixEpoch)] };
            var bundle = Ready(await Gather(f, new FeedbackRequest { Note = $"it broke, token {secret} sorry bob@example.com", SessionTurnsFor = "s1" }));
            var text = Encoding.UTF8.GetString(bundle.CanonicalBytes.Span);
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain("alice", text);
            Assert.DoesNotContain("bob@example.com", text);
            Assert.DoesNotContain("192.168.1.5", text);
        }
    }

    [Fact]
    public async Task Only_allow_listed_settings_are_shown_and_the_rest_are_counted()
    {
        using var doc = JsonDocument.Parse((await Gather(new Fake { Secret = Pat })).Pipe(Ready).Text);
        var config = doc.RootElement.GetProperty("config");
        Assert.Equal("dark", config.GetProperty("theme").GetString());
        Assert.False(config.TryGetProperty("relayToken", out _));
        Assert.Equal(2, config.GetProperty("otherSettingsNotIncluded").GetInt32());
        Assert.Contains("[redacted]", config.GetProperty("notifications").GetString());
    }

    [Fact]
    public async Task The_preview_text_is_the_exact_bytes_that_are_sent()
    {
        var bundle = Ready(await Gather(new Fake { Secret = Pat }, new FeedbackRequest { Note = "hello" }));
        Assert.Equal(bundle.CanonicalBytes.ToArray(), Encoding.UTF8.GetBytes(bundle.Text));
        Assert.NotEqual(0xEF, bundle.CanonicalBytes.Span[0]);
        Assert.DoesNotContain('\r', bundle.Text);
        Assert.Equal(16, bundle.BundleId.Length);
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(Convert.ToBase64String(bundle.BundleId).TrimEnd('=').Replace('+', '-').Replace('/', '_'), doc.RootElement.GetProperty("bundleId").GetString());
        Assert.Equal(bundle.Length, bundle.CanonicalBytes.Length);
    }

    [Fact]
    public async Task Session_turns_and_screenshot_are_off_unless_asked_for_and_listed_as_optional_when_on()
    {
        var off = Ready(await Gather(new Fake()));
        Assert.DoesNotContain("sessionTurns", off.Text);
        Assert.DoesNotContain("screenshotPng", off.Text);
        Assert.DoesNotContain(off.Items, i => i.Optional);

        var on = Ready(await Gather(new Fake { Turns = [new("user", "hi", DateTimeOffset.UnixEpoch)] }, new FeedbackRequest { SessionTurnsFor = "s1", ScreenshotPng = Png }));
        Assert.Equal(["screenshot", "sessionTurns"], on.Items.Where(i => i.Optional).Select(i => i.Id));
    }

    [Fact]
    public async Task One_source_failing_leaves_that_item_unavailable_and_leaks_nothing_of_the_error()
    {
        var bundle = Ready(await Gather(new Fake { FailJournal = true }));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal("unavailable", doc.RootElement.GetProperty("journal").GetString());
        Assert.DoesNotContain("alice", bundle.Text);
    }

    [Fact]
    public async Task Sensitive_journal_entries_are_masked_in_place_and_crash_records_send_no_free_text()
    {
        var source = new Fake
        {
            Journal = ["connected", "token expired\nstill connected"],
            Crashes = ["failure\npassword=TAIL\nstack frame", "before\n-----BEGIN PRIVATE KEY-----\nq7R2\n-----END PRIVATE KEY-----\nafter", "failure\nsafe stack frame"],
        };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        // Untimed lines are one entry, so the whole of it is masked.
        Assert.Equal([FeedbackBundleSource.LineMasked], Journal(doc));
        Assert.All(doc.RootElement.GetProperty("crashes").EnumerateArray(), c => Assert.Equal("time unknown\nno exception recognized", c.GetString()));
        Assert.DoesNotContain("safe stack frame", bundle.Text);
        Assert.Contains("app's own code", bundle.Items.Single(i => i.Id == "crashes").Summary);
        Assert.DoesNotContain("TAIL", bundle.Text);
        Assert.DoesNotContain("q7R2", bundle.Text);
        Assert.False(FeedbackRedactor.BundleHasSecret(bundle.Text));
    }

    [Fact]
    public async Task A_sensitive_name_masks_its_whole_log_entry_with_its_continuation_lines()
    {
        var source = new Fake { Journal = ["password=", "MapleBoat7!", .. Enumerable.Repeat("connected", 250)] };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal([FeedbackBundleSource.LineMasked], Journal(doc));
        Assert.DoesNotContain("MapleBoat7!", bundle.Text);
    }

    [Fact]
    public async Task A_sensitive_name_in_dropped_crash_context_omits_the_retained_records()
    {
        var source = new Fake { Journal = [], Crashes = ["MapleBoat7!", "safe", "safe", "safe", "safe", "password="] };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(FeedbackBundleSource.CrashOmitted, doc.RootElement.GetProperty("crashes").GetString());
        Assert.DoesNotContain("MapleBoat7!", bundle.Text);
    }

    [Fact]
    public async Task A_credential_continuation_in_a_separate_crash_record_is_not_sent()
    {
        var source = new Fake { Journal = [], Crashes = ["failure\npassword=", "MapleBoat7!", "safe"] };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(3, doc.RootElement.GetProperty("crashes").GetArrayLength());
        Assert.DoesNotContain("MapleBoat7!", bundle.Text);
    }

    [Fact]
    public async Task Sensitive_names_split_across_adjacent_items_are_not_sent()
    {
        var source = new Fake
        {
            Journal = ["connected", "pass", "word=journal-value"],
            Crashes = ["failure\npass", "word=crash-value"],
            Turns = [new("user", "pass", DateTimeOffset.UnixEpoch),
                new("assistant", "word=turn-value", DateTimeOffset.UnixEpoch)],
        };
        var bundle = Ready(await Gather(source, new FeedbackRequest { SessionTurnsFor = "s" }));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal([FeedbackBundleSource.LineMasked], Journal(doc));
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, doc.RootElement.GetProperty("sessionTurns").GetString());
        Assert.DoesNotContain("journal-value", bundle.Text);
        Assert.DoesNotContain("crash-value", bundle.Text);
        Assert.DoesNotContain("turn-value", bundle.Text);
    }

    [Fact]
    public async Task The_turn_class_is_omitted_if_any_item_exceeds_its_bound_and_a_long_log_line_is_masked_and_cut()
    {
        var source = new Fake
        {
            Journal = ["connected", new string('a', 401)],
            Crashes = ["safe", new string('b', 8001)],
            Turns = [new("user", new string('c', FeedbackLimits.MaxTurnChars + 1), DateTimeOffset.UnixEpoch)],
        };
        var bundle = Ready(await Gather(source, new FeedbackRequest { SessionTurnsFor = "s" }));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(["connected", "[redacted]"], Journal(doc));
        Assert.DoesNotContain("bbbb", bundle.Text);
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, doc.RootElement.GetProperty("sessionTurns").GetString());
        Assert.Contains("left out", bundle.Items.Single(i => i.Id == "sessionTurns").Summary);
    }

    [Fact]
    public async Task Sensitive_notes_and_turns_are_left_out_with_plain_rewording_guidance()
    {
        var turns = new[] { new FeedbackSessionTurn("user", "password=", DateTimeOffset.UnixEpoch),
            new FeedbackSessionTurn("assistant", "MapleBoat7!", DateTimeOffset.UnixEpoch) }
            .Concat(Enumerable.Repeat(new FeedbackSessionTurn("user", "connected", DateTimeOffset.UnixEpoch), 19)).ToArray();
        var bundle = Ready(await Gather(new Fake { Turns = turns }, new FeedbackRequest { Note = "passwordValue -> MapleBoat7!", SessionTurnsFor = "s" }));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(FeedbackBundleSource.NoteOmitted, doc.RootElement.GetProperty("note").GetString());
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, doc.RootElement.GetProperty("sessionTurns").GetString());
        Assert.Equal(FeedbackBundleSource.NoteOmitted, bundle.Items.Single(i => i.Id == "note").Summary);
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, bundle.Items.Single(i => i.Id == "sessionTurns").Summary);
        Assert.DoesNotContain("MapleBoat7!", bundle.Text);
    }

    [Fact]
    public async Task Every_metadata_value_uses_the_same_suffix_aware_detector_before_truncation()
    {
        var unsafeText = "passwordValue -> MapleBoat7!";
        var source = new Fake
        {
            Env = new(unsafeText, "beta", unsafeText, "x64", 1, [unsafeText]),
            Agents = [new(unsafeText, unsafeText)],
            Config = new Dictionary<string, string> { ["theme"] = unsafeText },
            Journal = ["connected"],
            Crashes = [],
        };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(FeedbackBundleSource.TextOmitted, doc.RootElement.GetProperty("versions").GetProperty("app").GetString());
        Assert.Equal(FeedbackBundleSource.TextOmitted, doc.RootElement.GetProperty("agents")[0].GetProperty("version").GetString());
        Assert.Equal(FeedbackBundleSource.TextOmitted, doc.RootElement.GetProperty("config").GetProperty("theme").GetString());
        Assert.All(bundle.Items.Where(i => i.Id is "versions" or "agents" or "config"), item => Assert.Contains("left out", item.Summary));
        Assert.DoesNotContain("MapleBoat7!", bundle.Text);
    }

    [Theory]
    [InlineData("password=")]
    [InlineData("password:   ")]
    [InlineData("password: |")]
    [InlineData("\"password\":")]
    [InlineData("passwordValue ->")]
    [InlineData("passwordValue=")]
    [InlineData("Authorization:")]
    [InlineData("connection string:")]
    [InlineData("ｐａｓｓｗｏｒｄ：")]
    [InlineData("pass\u200bword=")]
    [InlineData("\\u0070assword\\u003d")]
    public async Task Sensitive_names_mask_their_log_entry_and_never_reach_the_crash_fields(string key)
    {
        var source = new Fake
        {
            Journal = ["connected", key, "", "  ", "journal-value", "still connected"],
            Crashes = ["failure\r\n" + key + "\r\n\r\n  crash-value\r\nstack frame"],
        };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal([FeedbackBundleSource.LineMasked], Journal(doc));
        Assert.Equal("time unknown\nno exception recognized", doc.RootElement.GetProperty("crashes")[0].GetString());
        Assert.DoesNotContain("journal-value", bundle.Text);
        Assert.DoesNotContain("crash-value", bundle.Text);
        Assert.False(FeedbackRedactor.BundleHasSecret(bundle.Text));
    }

    [Fact]
    public async Task Items_without_sensitive_names_keep_line_redaction()
    {
        var source = new Fake { Journal = ["connected", "mail person@example.com"] };
        var bundle = Ready(await Gather(source));
        using var doc = JsonDocument.Parse(bundle.Text);
        var journal = doc.RootElement.GetProperty("journal");
        Assert.Equal("connected", journal[0].GetString());
        Assert.Equal("mail <email>", journal[1].GetString());
    }

    [Fact]
    public async Task Refusals_cover_a_long_note_a_bad_or_huge_screenshot_an_unknown_session_and_an_oversize_bundle()
    {
        Assert.Equal(FeedbackRefusalReason.NoteTooLong, Assert.IsType<FeedbackGatherResult.Refused>(await Gather(new Fake(), new FeedbackRequest { Note = new string('x', 1001) })).Reason);
        Assert.Equal(FeedbackRefusalReason.ScreenshotNotPng, Assert.IsType<FeedbackGatherResult.Refused>(await Gather(new Fake(), new FeedbackRequest { ScreenshotPng = [1, 2, 3, 4, 5, 6, 7, 8, 9] })).Reason);
        Assert.Equal(FeedbackRefusalReason.ScreenshotTooLarge, Assert.IsType<FeedbackGatherResult.Refused>(await Gather(new Fake(), new FeedbackRequest { ScreenshotPng = new byte[FeedbackLimits.MaxScreenshotBytes + 1] })).Reason);
        Assert.Equal(FeedbackRefusalReason.SessionNotFound, Assert.IsType<FeedbackGatherResult.Refused>(await Gather(new Fake { Turns = null }, new FeedbackRequest { SessionTurnsFor = "nope" })).Reason);
        var unavailable = Ready(await Gather(new Fake { FailTurns = true }, new FeedbackRequest { SessionTurnsFor = "s" }));
        using var doc = JsonDocument.Parse(unavailable.Text);
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, doc.RootElement.GetProperty("sessionTurns").GetString());
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, unavailable.Items.Single(i => i.Id == "sessionTurns").Summary);
    }

    [Fact]
    public async Task A_bundle_over_the_cap_is_refused_as_too_large()
    {
        // Control characters stay as they are when redacted but take six bytes each as JSON escapes; the log, which masking
        // strips of them, is filled with an unassigned character, which JSON also escapes in six bytes.
        var big = new byte[FeedbackLimits.MaxScreenshotBytes];
        Array.Copy(Png, big, Png.Length);
        var turns = Enumerable.Range(0, 20).Select(i => new FeedbackSessionTurn("user", new string((char)1, 2000), DateTimeOffset.UnixEpoch)).ToList();
        var result = await Gather(new Fake { Junk = true, Turns = turns }, new FeedbackRequest { ScreenshotPng = big, SessionTurnsFor = "s" });
        Assert.Equal(FeedbackRefusalReason.BundleTooLarge, Assert.IsType<FeedbackGatherResult.Refused>(result).Reason);
    }
    [Fact]
    public async Task Oversize_turn_is_omitted_and_a_lone_surrogate_in_the_note_is_sanitized()
    {
        // "ab " filler matches no redaction rule, so the 2000-char cut really lands inside the emoji.
        var filler = string.Concat(Enumerable.Repeat("ab ", 666)) + "a";
        Assert.Equal(1999, filler.Length);
        var f = new Fake { Turns = [new("user", filler + "😀 tail", DateTimeOffset.UnixEpoch)] };
        var bundle = Ready(await Gather(f, new FeedbackRequest { Note = "bad \ud83d half", SessionTurnsFor = "s" }));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Contains("\uFFFD", doc.RootElement.GetProperty("note").GetString());
        Assert.Equal(FeedbackBundleSource.TurnsOmitted, doc.RootElement.GetProperty("sessionTurns").GetString());
    }

    [Fact]
    public async Task A_source_that_ignores_cancellation_cannot_hang_gathering()
    {
        var gather = Gather(new Fake { IgnoreCancel = true }, timeout: TimeSpan.FromMilliseconds(100));
        Assert.Same(gather, await Task.WhenAny(gather, Task.Delay(5000)));
        await Assert.ThrowsAsync<TimeoutException>(() => gather);
    }

    [Fact]
    public async Task The_machine_and_user_names_are_cut_from_free_text()
    {
        var bundle = Ready(await new FeedbackBundleSource(new Fake(), null, null, ["Swett", "DAN-PC"]).GatherAsync(new FeedbackRequest { Note = "swett on dan-pc broke" }, null, default));
        Assert.DoesNotContain("wett", bundle.Text);
        Assert.DoesNotContain("DAN-PC", bundle.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_finished_bundle_passes_the_same_secret_check_the_sender_uses()
    {
        var f = new Fake { Secret = Pat, Turns = [new("user", Pat, DateTimeOffset.UnixEpoch)] };
        var big = new byte[5000];
        Array.Copy(Png, big, Png.Length);
        var bundle = Ready(await Gather(f, new FeedbackRequest { Note = "key " + Pat, ScreenshotPng = big, SessionTurnsFor = "s" }));
        Assert.False(FeedbackRedactor.BundleHasSecret(bundle.Text));
        Assert.True(FeedbackRedactor.BundleHasSecret(bundle.Text.Replace("\"note\": \"", "\"note\": \"" + Pat + " ")));
    }
    [Theory]
    [InlineData("{\"password\":\"hunter2\"}", true)]
    [InlineData("{\"x\":{\"api_key\":\"abc def ghi\"}}", true)]
    [InlineData("{\"token\":12345678}", true)]
    [InlineData("{\"password\":\"[redacted]\"}", true)]
    [InlineData("{\"password\":\"\"}", true)]
    [InlineData("{\"name\":\"hunter2\"}", false)]
    public void BundleHasSecret_sees_name_value_pairs_split_across_json_tokens(string json, bool expected)
        => Assert.Equal(expected, FeedbackRedactor.BundleHasSecret(json));

    [Fact]
    public async Task A_failing_environment_source_becomes_unavailable_instead_of_throwing()
    {
        var bundle = Ready(await new FeedbackBundleSource(new ThrowingEnv()).GatherAsync(new FeedbackRequest(), null, default));
        Assert.Contains("unavailable", bundle.Text);
    }

    sealed class ThrowingEnv : IFeedbackSources
    {
        public FeedbackEnvironment Environment() => throw new InvalidOperationException(@"C:\Users\alice");
        public Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackAgent>>([]);
        public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<IReadOnlyList<string>> JournalTailAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string id, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackSessionTurn>?>(null);
    }

    // The owner's hang (#6312): the dialog gathers from the UI thread; with a long session's turns included, no read,
    // redaction or encoding may run there.
    [Fact]
    public async Task Gathering_with_a_huge_session_never_runs_on_the_callers_ui_thread()
    {
        using var ui = new UiThread();
        var sources = new Watched(ui.Thread);
        var gathered = new TaskCompletionSource<Task<FeedbackGatherResult>>();
        ui.Post(_ => gathered.SetResult(new FeedbackBundleSource(sources).GatherAsync(
            new FeedbackRequest { Note = "Testing feedbac", ScreenshotPng = Png, SessionTurnsFor = "s54" }, null, default)), null);
        var result = await (await gathered.Task.WaitAsync(TimeSpan.FromSeconds(10))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsType<FeedbackGatherResult.Ready>(result);
        Assert.Equal(6, sources.Reads);
        Assert.False(sources.OnUi);
    }

    sealed class UiThread : SynchronizationContext, IDisposable
    {
        readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> queue = new();
        public Thread Thread { get; }
        public UiThread()
        {
            Thread = new Thread(() => { SetSynchronizationContext(this); foreach (var (d, s) in queue.GetConsumingEnumerable()) { d(s); } }) { IsBackground = true };
            Thread.Start();
        }
        public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));
        public void Dispose() => queue.CompleteAdding();
    }

    sealed class Watched(Thread ui) : IFeedbackSources
    {
        int reads;
        public int Reads => reads;
        public bool OnUi { get; private set; }
        void Read() { Interlocked.Increment(ref reads); OnUi |= Thread.CurrentThread == ui; }
        public FeedbackEnvironment Environment() { Read(); return new("0.1.42", "beta", "Windows 11", "x64", 1, []); }
        public Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken ct) { Read(); return Task.FromResult<IReadOnlyList<FeedbackAgent>>([]); }
        public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken ct) { Read(); return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()); }
        public Task<IReadOnlyList<string>> JournalTailAsync(int max, CancellationToken ct) { Read(); return Task.FromResult<IReadOnlyList<string>>(Enumerable.Repeat("connected to the host", max).ToList()); }
        public Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken ct) { Read(); return Task.FromResult<IReadOnlyList<string>>([]); }
        public Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string id, int max, CancellationToken ct)
        {
            Read();
            return Task.FromResult<IReadOnlyList<FeedbackSessionTurn>?>(Enumerable.Range(0, max)
                .Select(i => new FeedbackSessionTurn(i % 2 == 0 ? "user" : "assistant", string.Join(' ', Enumerable.Repeat("words of a long turn", FeedbackLimits.MaxTurnChars / 21)), DateTimeOffset.UnixEpoch.AddMinutes(i))).ToList());
        }
    }

    [Fact]
    public async Task A_hung_source_times_out_and_cancellation_is_passed_on()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => Gather(new Fake { Hang = true }, timeout: TimeSpan.FromMilliseconds(50)));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Gather(new Fake { Hang = true }, ct: cts.Token));
    }

    [Theory]
    [InlineData(@"opened C:\Users\Dan Swett\x", "Swett")]
    [InlineData("file:///home/dan/x", "dan")]
    [InlineData("sent Bearer opaque.session-value1 to server", "opaque.session")]
    [InlineData("connection_string: Server=db;Pwd=hunter2;AccountKey=acckey9z", "acckey9z")]
    [InlineData("--access-token tok99abc and --client-secret sec88xyz", "tok99abc")]
    [InlineData("--client-secret sec88xyz", "sec88xyz")]
    [InlineData("Pwd=hunter2", "hunter2")]
    [InlineData("{\"p\":\"C:\\\\Users\\\\Dan Swett\\\\x\"}", "Swett")]
    [InlineData("{\"p\":\"\\\\\\\\FILESRV01\\\\share\"}", "FILESRV01")]
    [InlineData("-----BEGIN PGP PRIVATE KEY BLOCK-----\nlQdGBF\n-----END PGP PRIVATE KEY BLOCK-----", "lQdGBF")]
    [InlineData(@"open \\FILESRV01\share\x", "FILESRV01")]
    [InlineData("/mnt/c/Users/alice/y", "alice")]
    [InlineData("Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNz")]
    [InlineData("password: \"horse battery staple\"", "battery")]
    [InlineData("run --token abcd1234efgh now", "abcd1234efgh")]
    [InlineData("run --password x now", " x ")]
    [InlineData("API_KEY=zzz111 AUTHORIZATION=qqq222", "zzz111")]
    [InlineData("see /home/dan/.ssh", "dan")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----", "abc")]
    [InlineData("password=hunter2hunter2", "hunter2")]
    [InlineData("{\\\"password\\\":\\\"hunter2\\\"}", "hunter2")]
    [InlineData("{\"password\":\"ab\\\"cdSECRET\"}", "SECRET")]
    [InlineData("password='it\\'sSECRET'", "SECRET")]
    [InlineData("https://user:pw1234@example.com/x", "pw1234")]
    [InlineData("key AAAAB3NzaC1yc2EAAAADAQABAAABAQC7vbqajDhA9bP8f0dQ1c2e3f4g5h6i7j8k9l0m", "AAAAB3NzaC1")]
    public void Redaction_removes_these_shapes(string input, string gone)
    {
        Assert.DoesNotContain(gone, FeedbackRedactor.Redact(input));
    }

    [Fact]
    public void A_secret_in_a_query_string_is_redacted_fail_closed()
    {
        var r = FeedbackRedactor.Redact("https://h/x?token=abc123def&page=2&password=zzz999");
        Assert.DoesNotContain("abc123def", r);
        Assert.DoesNotContain("zzz999", r);
        Assert.Equal(FeedbackRedactor.EscapedMark, r);
    }

    [Fact]
    public void Redaction_is_case_insensitive_under_the_turkish_culture()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            Assert.DoesNotContain("SILVIA", FeedbackRedactor.Redact("SILVIA broke it", ["silvia"]));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Hostile_long_input_finishes_quickly()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var s in new[] { string.Concat(Enumerable.Repeat("a-", 40_000)), string.Concat(Enumerable.Repeat("connection_string", 5000)), new string('a', 80_000) + "@", string.Concat(Enumerable.Repeat("a://", 20_000)) })
        {
            FeedbackRedactor.Redact(s);
            FeedbackRedactor.ContainsSecret(s);
        }
        // Generous on purpose: CI coverage is slow, and a quadratic redactor on this input would take far longer.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), sw.Elapsed.ToString());
    }

    public static TheoryData<string> OneSamplePerRule => new()
    {
        "ghp_" + "abcdefghijklmnopqrstuvwxyz0123456789",
        "eyJhbGciOiJIUzI1" + "NiJ9.eyJzdWIiOiIxMjM0NTY3ODkw.SflKxwRJSMeKKF2QT4fwpM",
        "sent Bearer opaque.session-value1 to server",
        "Authorization: Basic dXNlcjpwYXNzd29yZA==",
        "password: \"horse battery staple\"",
        "run --token abcd1234efgh now",
        "connection_string: Server=db;Password=secret",
        "connection_string: Server=db;Pwd=hunter2;AccountKey=acckey9z",
        "https://h/x?token=abc123def&page=2&password=zzz999",
        "https://user:pw1234@example.com/x",
        "-----BEGIN PGP PRIVATE KEY BLOCK-----\nlQdGBF\n-----END PGP PRIVATE KEY BLOCK-----",
        @"open \\FILESRV01\share\x",
        @"opened C:\Users\Dan Swett\x",
        @"{""p"":""C:\\Users\\Dan Swett\\x""}",
        "see /home/dan/.ssh and file:///home/dan/x",
        "/mnt/c/Users/alice/y",
        "mail bob@example.com",
        "API_KEY=zzz111 AUTHORIZATION=qqq222",
        "{\\\"password\\\":\\\"hunter2\\\"}",
        "key AAAAB3NzaC1yc2EAAAADAQABAAABAQC7vbqajDhA9bP8f0dQ1c2e3f4g5h6i7j8k9l0m",
        "{\"msg\":\"{\\u0022password\\u0022:\\u0022hunter2\\u0022}\"}",
        "{\"msg\":\"--password\\u0020hunter2\"}",
        "{\"password\":\"ab\\\"cdSECRET\"}",
        "password='it\\'sSECRET'",
        "{\"msg\":\"password\\u003Dhunter2\"}",
        "{\"msg\":\"--token\\u0020hunter2zz\"}",
        "\\u005cu0070assword=hunter2",
        "\\u005cu005cu0070assword=hunter2",
        "\\u005c\\u0075\\u0030\\u0030\\u0037\\u0030assword=hunter2",
        "password=\\u0022hun\\u0022ter2",
        "caf\\u00e9 and plain text",
    };

    [Theory]
    [MemberData(nameof(OneSamplePerRule))]
    public void Redaction_is_idempotent_and_leaves_nothing_for_the_sender_to_refuse(string sample)
    {
        var once = FeedbackRedactor.Redact(sample);
        Assert.Equal(once, FeedbackRedactor.Redact(once));
        Assert.False(FeedbackRedactor.ContainsSecret(once), once);
        Assert.False(FeedbackRedactor.BundleHasSecret(System.Text.Json.JsonSerializer.Serialize(new { text = once })), once);
    }

    [Theory]
    [InlineData("pass\u200Bword=TAIL")]
    [InlineData("p\u0301assword=TAIL")]
    [InlineData("ｐａｓｓｗｏｒｄ=TAIL")]
    [InlineData("pass\\u200Bword=TAIL")]
    [InlineData("ｐａｓｓｗｏｒｄ reset failed")]
    public void Normalized_sensitive_key_mentions_fail_closed_in_every_view(string input)
    {
        var redacted = FeedbackRedactor.Redact(input);
        Assert.Equal(FeedbackRedactor.EscapedMark, redacted);
        Assert.DoesNotContain("TAIL", redacted);
        Assert.True(FeedbackRedactor.ContainsSecret(input));
        Assert.True(FeedbackRedactor.BundleHasSecret(JsonSerializer.Serialize(new { note = input })));
        Assert.False(FeedbackRedactor.ContainsSecret(redacted));
        Assert.Equal(redacted, FeedbackRedactor.Redact(redacted));
    }

    [Fact]
    public void BundleHasSecret_inspects_credential_names_and_values()
    {
        Assert.False(FeedbackRedactor.BundleHasSecret("{\"tokenCount\":5,\"max_tokens\":100,\"secretsEnabled\":\"yes\"}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"password\":\"[redacted]\",\"apiKey\":\"[redacted]\"}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"password\":\"see [redacted]\"}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"apiKey\":\"abc\"}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"password\":\"'hunter2\"}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"password\":\",x\"}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"token\":[\"abc\"]}"));
        Assert.True(FeedbackRedactor.BundleHasSecret("{\"token\":[\"" + FeedbackRedactor.EscapedMark + "\"]}"));
        Assert.True(FeedbackRedactor.ContainsSecret("token hunter2"));
        Assert.True(FeedbackRedactor.ContainsSecret("token\\u0020hunter2"));
    }

    [Fact]
    public void A_clean_bundle_with_redacted_values_round_trips()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["detail"] = FeedbackRedactor.Mark,
            ["tokenCount"] = 3,
            ["note"] = FeedbackRedactor.Redact("password=hunter2 and tokenCount=3 see Authorization: Basic dXNlcjpwYXNz"),
        });
        Assert.False(FeedbackRedactor.BundleHasSecret(json), json);
    }

    [Theory]
    [InlineData("{\"token\":true}")]
    [InlineData("{\"token\":false}")]
    [InlineData("{\"token\":{\"v\":\"abc\"}}")]
    [InlineData("{\"token\":[{\"a\":\"abc\"}]}")]
    [InlineData("{\"a\":{\"password\":{\"b\":{\"c\":1}}}}")]
    public void BundleHasSecret_refuses_any_value_nested_under_a_credential_key(string json)
        => Assert.True(FeedbackRedactor.BundleHasSecret(json));

    [Fact]
    public void A_unicode_escaped_key_inside_a_string_is_still_a_credential()
    {
        const string line = "event {\"pass\\u0077ord\":\"hunter2\"}";
        Assert.DoesNotContain("hunter2", FeedbackRedactor.Redact(line));
        Assert.True(FeedbackRedactor.ContainsSecret(line));
        Assert.True(FeedbackRedactor.BundleHasSecret(System.Text.Json.JsonSerializer.Serialize(new { text = line })));
        Assert.False(FeedbackRedactor.ContainsSecret("caf\\u00e9 is fine"));
    }

    [Theory]
    [InlineData("{\"password\":\"first\\\"second\"}", "second")]
    [InlineData("{\"password\":\"hun\\u0022ter2\"}", "ter2")]
    [InlineData("{\"password\":\"abc\\u0022tail-secret\"}", "tail-secret")]
    [InlineData("'password':'x\\u0027y-secret'", "y-secret")]
    [InlineData("{\"password\":\"hun\\u000ater2 more\"}", "more")]
    [InlineData("{\"msg\":\"{\\u0022password\\u0022:\\u0022hunter2\\u0022}\"}", "hunter2")]
    [InlineData("{\"msg\":\"password\\u003Dhunter2\"}", "hunter2")]
    [InlineData("{\"msg\":\"password\\u003Ahunter2\"}", "hunter2")]
    [InlineData("{\"msg\":\"--password\\u0020hunter2\"}", "hunter2")]
    [InlineData("{\"msg\":\"--token\\u0020hunter2zz\"}", "hunter2zz")]
    [InlineData("\\u005cu0070assword=hunter2", "hunter2")]
    [InlineData("\\u005cu005cu0070assword=hunter2", "hunter2")]
    [InlineData("\\u005c\\u0075\\u0030\\u0030\\u0037\\u0030assword=hunter2", "hunter2")]
    [InlineData("{\"msg\":\"password\\u003D\\u0022hunter2 more\\u0022\"}", "hunter2")]
    public void An_escaped_quote_or_control_char_inside_a_value_does_not_end_it(string input, string gone)
    {
        var r = FeedbackRedactor.Redact(input);
        Assert.DoesNotContain(gone, r);
        Assert.DoesNotContain('\n', r);
        Assert.False(FeedbackRedactor.ContainsSecret(r));
        Assert.Equal(r, FeedbackRedactor.Redact(r));
        Assert.True(FeedbackRedactor.ContainsSecret(input));
    }

    public static IEnumerable<object[]> AmbiguousQuotedValues()
    {
        string[] keys = ["password", "secret", "token", "api_key"];
        string[] values =
        [
            "'first\\'TAIL'",
            "'first\\x22TAIL'",
            "'first\\u0027TAIL'",
            "'first'TAIL'",
            "'first' TAIL'",
            "\"first'TAIL",
            "'first\\qTAIL'",
            "'first TAIL",
        ];
        foreach (var key in keys)
        foreach (var value in values)
        foreach (var (before, after) in new[] { ("", " suffix"), ("prefix ", " suffix"), ("prefix ", "") })
        {
            yield return [before + key + "=" + value + after];
        }
    }

    [Theory]
    [MemberData(nameof(AmbiguousQuotedValues))]
    public void Ambiguous_quoted_credentials_never_leave_the_tail(string input)
    {
        var result = FeedbackRedactor.Redact(input);
        Assert.DoesNotContain("TAIL", result);
        Assert.True(FeedbackRedactor.ContainsSecret(input));
        Assert.True(FeedbackRedactor.BundleHasSecret(System.Text.Json.JsonSerializer.Serialize(new { text = input })));
        Assert.False(FeedbackRedactor.ContainsSecret(result));
        Assert.Equal(result, FeedbackRedactor.Redact(result));
    }

    [Theory]
    [InlineData("prefix password='ordinary' suffix")]
    [InlineData("prefix token=\"ordinary\" suffix")]
    public void Quoted_credentials_fail_closed_for_the_whole_text(string input)
        => Assert.Equal(FeedbackRedactor.EscapedMark, FeedbackRedactor.Redact(input));

    [Theory]
    [InlineData("pass\\x77ord=hunter2")]
    [InlineData("secret=\\x27hunter2\\x27")]
    [InlineData("secret=\\'hunter2\\'")]
    public void Hex_and_single_quote_escapes_are_checked_in_the_decoded_view(string input)
    {
        Assert.Equal(FeedbackRedactor.EscapedMark, FeedbackRedactor.Redact(input));
        Assert.True(FeedbackRedactor.ContainsSecret(input));
    }

    [Theory]
    [InlineData("{\"pass\\u0077ord\":\"\\nTAIL\"}")]
    [InlineData("password=first'TAIL")]
    public void Sensitive_key_variants_never_leave_the_credential_tail(string input)
    {
        var result = FeedbackRedactor.Redact(input);
        Assert.DoesNotContain("TAIL", result);
        Assert.True(FeedbackRedactor.ContainsSecret(input));
        Assert.True(FeedbackRedactor.WouldRedact(input));
        Assert.True(FeedbackRedactor.BundleHasSecret(JsonSerializer.Serialize(new { text = input })));
        Assert.False(FeedbackRedactor.ContainsSecret(result));
        Assert.Equal(result, FeedbackRedactor.Redact(result));
    }

    public static IEnumerable<object[]> CredentialTailMatrix()
    {
        string[] keys = ["password", "secret", "token", "authorization", "api_key", "apiKey", "pwd", "connectionString"];
        string[] values =
        [
            "TAIL", "first'TAIL", "first\"TAIL", "'TAIL'", "\"TAIL\"",
            "'first\\'TAIL'", "\"first\\\"TAIL\"", "'first\\x22TAIL'", "'first\\x27TAIL'",
            "'first\\u0027TAIL'", "\"first\\u0022TAIL\"", "'first'TAIL'", "'first' TAIL'",
            "\"first'TAIL", "'first\"TAIL", "'first\\qTAIL'", "\"first\\qTAIL\"",
            "'first TAIL", "\"first TAIL", "\\nTAIL", "\"\\nTAIL\"", "'\\rTAIL'",
            "'\\tTAIL'", "\\u0022TAIL", "\\x27TAIL", "[redacted]TAIL",
        ];
        (string Before, string After)[] positions =
        [
            ("", ""), ("", " suffix"), ("prefix ", ""), ("prefix ", " suffix"),
            ("prefix\n", "\nsuffix"), ("{", "}"),
        ];
        foreach (var key in keys)
        {
            string[] forms =
            [
                key, key.ToUpperInvariant(), "'" + key + "'", "\"" + key + "\"",
                $"\\u{(int)key[0]:x4}" + key[1..], $"\\x{(int)key[0]:x2}" + key[1..],
            ];
            foreach (var form in forms)
            foreach (var value in values)
            foreach (var (before, after) in positions)
            {
                yield return [before + form + "=" + value + after];
            }
        }
    }

    [Theory]
    [MemberData(nameof(CredentialTailMatrix))]
    public void Credential_key_matrix_redacts_and_refuses_every_tail(string input)
    {
        var result = FeedbackRedactor.Redact(input);
        Assert.DoesNotContain("TAIL", result);
        Assert.True(FeedbackRedactor.ContainsSecret(input));
        Assert.True(FeedbackRedactor.WouldRedact(input));
        Assert.True(FeedbackRedactor.BundleHasSecret(JsonSerializer.Serialize(new { text = input })));
        Assert.False(FeedbackRedactor.ContainsSecret(result));
        Assert.Equal(result, FeedbackRedactor.Redact(result));
    }

    [Fact]
    public void Escaped_input_stays_fast_in_both_views()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var big = string.Concat(Enumerable.Repeat("\\u0061-", 350_000));
        FeedbackRedactor.Redact(big);
        FeedbackRedactor.ContainsSecret(big);
        // Generous on purpose: CI coverage is slow, and a quadratic redactor on this input would take far longer.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), sw.Elapsed.ToString());
    }

    [Fact]
    public void Ordinary_escapes_are_not_rewritten()
        => Assert.Equal("caf\\u00e9 \\u0041", FeedbackRedactor.Redact("caf\\u00e9 \\u0041"));

    [Theory]
    [InlineData("password='hunter2", "hunter2")]
    [InlineData("password=\"hunter2", "hunter2")]
    public void An_unterminated_quote_still_redacts_the_value(string input, string gone)
        => Assert.DoesNotContain(gone, FeedbackRedactor.Redact(input));

    [Fact]
    public void A_regex_timeout_fails_closed()
    {
        FeedbackRedactor.SecretPassOverride = _ => throw new System.Text.RegularExpressions.RegexMatchTimeoutException();
        try
        {
            Assert.Equal(FeedbackRedactor.Mark, FeedbackRedactor.Redact("anything"));
            Assert.True(FeedbackRedactor.ContainsSecret("anything"));
            Assert.True(FeedbackRedactor.BundleHasSecret("{\"a\":\"anything\"}"));
        }
        finally { FeedbackRedactor.SecretPassOverride = null; }
    }

    public static TheoryData<string, string> SecretKindsToCut => new()
    {
        { "password=hunter2", "hunter2" },
        { "Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNz" },
        { "tok ghp_" + "abcdefghijklmnopqrstuvwxyz0123456789", "abcdefghij" },
        { "jwt eyJhbGciOiJIUzI1" + "NiJ9.eyJzdWIiOiIxMjM0NTY3ODkw.SflKxwRJSMeKKF2QT4fwpM", "SflKxwRJ" },
        { "mail bob@example.com", "bob@" },
        { @"at C:\Users\alice\x", "alice" },
        { "connection_string: Server=db;Pwd=hunter2;AccountKey=acckey9z", "acckey9z" },
        { "run --token abcd1234efgh now", "abcd1234efgh" },
        { "{\"msg\":\"{\\u0022password\\u0022:\\u0022hunter2\\u0022}\"}", "hunter2" },
        { "{\"msg\":\"password\\u003Dhunter2\"}", "hunter2" },
        { "{\"msg\":\"--token\\u0020hunter2zz\"}", "hunter2zz" },
        { "\\u005cu0070assword=hunter2", "hunter2" },
    };

    [Theory]
    [MemberData(nameof(SecretKindsToCut))]
    public void Truncation_never_leaves_text_the_sender_would_refuse(string secret, string leak)
    {
        var line = "start " + new string('x', 40) + " " + secret + " " + new string('y', 150) + " token=zzz999 end";
        var source = new FeedbackBundleSource(new Fake(), null, null, ["zzzzzz"]);
        for (var max = 1; max < line.Length; max++)
        {
            var cleaned = source.Clean(line, max);
            Assert.False(FeedbackRedactor.ContainsSecret(cleaned), $"{max}: {cleaned}");
            Assert.False(FeedbackRedactor.BundleHasSecret(System.Text.Json.JsonSerializer.Serialize(new { journal = new[] { cleaned } })), $"{max}: {cleaned}");
            Assert.DoesNotContain(leak, cleaned);
            Assert.DoesNotContain("zzz999", cleaned);
        }
    }

    [Fact]
    public void Two_MiB_runs_of_a_backslash_escape_and_a_letter_escape_stay_fast()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var unit in new[] { "a", "\\u005c", "\\u0061" })
        {
            var big = string.Concat(Enumerable.Repeat(unit, 2 * 1024 * 1024 / unit.Length));
            FeedbackRedactor.Redact(big);
            FeedbackRedactor.ContainsSecret(big);
        }
        // Generous on purpose: CI coverage is slow, and a quadratic redactor on 2 MiB would take far longer than this.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(90), sw.Elapsed.ToString());
    }

    [Fact]
    public async Task A_private_key_spread_over_journal_lines_is_hidden_to_its_end_marker()
    {
        var f = new Fake { Journal = ["start", "-----BEGIN RSA PRIVATE KEY-----", "MIIEowIBAAKCAQEAxampleOnly", "shortTailKEYMATERIAL", "-----END RSA PRIVATE KEY-----", "after"] };
        var text = Encoding.UTF8.GetString(Ready(await Gather(f)).CanonicalBytes.Span);
        Assert.DoesNotContain("KEYMATERIAL", text);
        Assert.DoesNotContain("xampleOnly", text);
    }

    [Fact]
    public async Task The_default_report_has_every_field_the_diagnostics_ruling_lists()
    {
        var f = new Fake { Journal = ["2026-11-08T09:59:30.0000000+00:00 relay connected"], LastState = "UI hang: the last UI state, 3 s before the freeze was seen: Settings" };
        var bundle = Ready(await Gather(f, new FeedbackRequest { Note = "it froze" }));
        using var doc = JsonDocument.Parse(bundle.Text);
        var root = doc.RootElement;
        Assert.Equal("2026-11-08T10:00:00Z", root.GetProperty("createdAt").GetString());
        Assert.Equal("0.1.42", root.GetProperty("versions").GetProperty("app").GetString());
        Assert.Equal("Windows 11", root.GetProperty("versions").GetProperty("os").GetString());
        Assert.Equal("it froze", root.GetProperty("note").GetString());
        Assert.Equal(f.LastState, root.GetProperty("lastState").GetString());
        Assert.Equal(["2026-11-08T09:59:30.0000000+00:00 relay connected"], Journal(doc));
        Assert.True(root.TryGetProperty("diagnostics", out _));
        Assert.Contains("200 lines", bundle.Items.Single(i => i.Id == "journal").Summary);
        Assert.Contains("60 s before", bundle.Items.Single(i => i.Id == "journal").Summary);
        Assert.Equal("none recorded", JsonDocument.Parse(Ready(await Gather(new Fake { Journal = [] })).Text).RootElement.GetProperty("lastState").GetString());
    }

    [Fact]
    public async Task A_log_full_of_paths_emails_and_tokens_has_none_left_after_masking()
    {
        string[] originals = [@"C:\Users\alice\repos\x\a.cs", "bob@example.com", Pat, Aws, Jwt, "https://example.com/a?b=c", "10.1.2.3", "ALICE-PC"];
        var f = new Fake { Journal = [.. originals.Select((o, i) => $"2026-11-08T09:59:{i:00}.0000000+00:00 saw {o} here")] };
        var source = new FeedbackBundleSource(f, () => new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero), null, ["alice", "ALICE-PC"]);
        var bundle = Ready(await source.GatherAsync(new FeedbackRequest(), null, default));
        foreach (var original in originals) { Assert.DoesNotContain(original, bundle.Text, StringComparison.OrdinalIgnoreCase); }
        Assert.DoesNotContain("alice", bundle.Text, StringComparison.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(originals.Length, Journal(doc).Length);
        Assert.All(Journal(doc), l => Assert.Matches(@"saw (<\w+>|\[redacted\]).* here$", l));
        Assert.False(FeedbackRedactor.BundleHasSecret(bundle.Text));
    }

    [Fact]
    public async Task A_masking_failure_refuses_the_report_and_nothing_is_built()
    {
        var source = new FeedbackBundleSource(new Fake { Journal = ["connected"] }) { Masker = _ => throw new InvalidOperationException("mask broke") };
        var result = await source.GatherAsync(new FeedbackRequest { Note = "hello" }, null, default);
        Assert.Equal(FeedbackRefusalReason.RedactionFailed, Assert.IsType<FeedbackGatherResult.Refused>(result).Reason);
    }

    const string Busy = "busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy busy";

    [Fact]
    public async Task Additional_diagnostic_data_adds_only_the_additional_log_and_its_caps_hold()
    {
        var wide = Enumerable.Range(0, 2600).Select(i => $"2026-11-08T09:{i / 60 % 60:00}:{i % 60:00}.0000000+00:00 step {i} at C:\\Users\\alice\\x " + Busy).ToList();
        var off = Ready(await Gather(new Fake { WideJournal = wide }));
        var on = Ready(await Gather(new Fake { WideJournal = wide }, new FeedbackRequest { IncludeAdditional = true }));

        Assert.Equal(["additionalLog", "werRecords", "eventLog", "updateLog", "hostLog"], on.Items.Select(i => i.Id).Except(off.Items.Select(i => i.Id)));
        Assert.True(on.Items.Single(i => i.Id == "additionalLog").Optional);
        using var offDoc = JsonDocument.Parse(off.Text);
        using var onDoc = JsonDocument.Parse(on.Text);
        Assert.False(offDoc.RootElement.TryGetProperty("additionalLog", out _));
        Assert.False(offDoc.RootElement.GetProperty("additionalDiagnostics").GetBoolean());
        Assert.True(onDoc.RootElement.GetProperty("additionalDiagnostics").GetBoolean());
        Assert.Equal(offDoc.RootElement.EnumerateObject().Select(p => p.Name).Append("additionalLog").Append("werRecords").Append("eventLog").Append("updateLog").Append("hostLog"), onDoc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("unavailable", onDoc.RootElement.GetProperty("werRecords").GetString());
        Assert.Equal("unavailable", onDoc.RootElement.GetProperty("eventLog").GetString());
        Assert.Equal("unavailable", onDoc.RootElement.GetProperty("updateLog").GetString());
        Assert.Equal("unavailable", onDoc.RootElement.GetProperty("hostLog").GetString());
        var lines = onDoc.RootElement.GetProperty("additionalLog").EnumerateArray().Select(l => l.GetString()!).ToList();
        Assert.InRange(lines.Count, 1, FeedbackLimits.MaxAdditionalLogLines - 1);
        Assert.EndsWith("step 2599 at <path> " + Busy, lines[^1]);
        Assert.InRange(Encoding.UTF8.GetByteCount(onDoc.RootElement.GetProperty("additionalLog").GetRawText()), 0, FeedbackLimits.MaxAdditionalLogBytes);
        Assert.DoesNotContain("alice", on.Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(FeedbackRedactor.BundleHasSecret(on.Text));
    }

    [Fact]
    public async Task Additional_diagnostic_data_that_exactly_fills_256_KB_of_lines_still_fits_with_its_brackets()
    {
        // 1024 lines of 248 characters: 256 bytes each as written, so the array's brackets leave room for only 1023.
        var body = string.Concat(Enumerable.Repeat(" busy", 41)) + " end";
        var wide = Enumerable.Range(0, 1100).Select(i => $"2026-11-08T09:00:00.0000000+00:00 s{i:0000}" + body).ToList();
        Assert.All(wide, l => Assert.Equal(248, l.Length));
        // The public mask's credential patterns stop after 1 s of wall time and then refuse the report (fail closed). Masking
        // 1100 lines on a loaded Arm runner once ran one out and the report came back Refused (#8024,
        // https://github.com/danswett/agent-bridge/issues/8024). These lines have nothing to mask, and this test is of the byte budget.
        var source = new FeedbackBundleSource(new Fake { WideJournal = wide }, () => new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero)) { Masker = line => line };
        var on = Ready(await source.GatherAsync(new FeedbackRequest { IncludeAdditional = true }, null, default));
        using var doc = JsonDocument.Parse(on.Text);
        var log = doc.RootElement.GetProperty("additionalLog");
        Assert.Equal(1023, log.GetArrayLength());
        Assert.All(log.EnumerateArray(), l => Assert.Equal(248, l.GetString()!.Length));
        Assert.InRange(Encoding.UTF8.GetByteCount(log.GetRawText()), FeedbackLimits.MaxAdditionalLogBytes - 256, FeedbackLimits.MaxAdditionalLogBytes);
    }

    [Fact]
    public async Task Additional_diagnostic_data_with_a_line_cap_only_keeps_the_newest_2000_lines()
    {
        var wide = Enumerable.Range(0, 2600).Select(i => $"2026-11-08T09:00:00.0000000+00:00 s{i}").ToList();
        var on = Ready(await Gather(new Fake { WideJournal = wide }, new FeedbackRequest { IncludeAdditional = true }));
        using var doc = JsonDocument.Parse(on.Text);
        var lines = doc.RootElement.GetProperty("additionalLog").EnumerateArray().Select(l => l.GetString()!).ToList();
        Assert.Equal(FeedbackLimits.MaxAdditionalLogLines, lines.Count);
        Assert.EndsWith(" s600", lines[0]);
    }

    [Fact]
    public async Task Additional_diagnostic_data_masks_a_credential_entry_and_the_entry_after_it()
    {
        var wide = new List<string> { "2026-11-08T09:00:00.0000000+00:00 started", "2026-11-08T09:00:01.0000000+00:00 password=", "  MapleBoat7!", "2026-11-08T09:00:02.0000000+00:00 connected" };
        var on = Ready(await Gather(new Fake { WideJournal = wide }, new FeedbackRequest { IncludeAdditional = true }));
        using var doc = JsonDocument.Parse(on.Text);
        var lines = doc.RootElement.GetProperty("additionalLog").EnumerateArray().Select(l => l.GetString()!).ToList();
        Assert.Equal(3, lines.Count);
        Assert.EndsWith(" started", lines[0]);
        Assert.Equal(FeedbackBundleSource.LineMasked, lines[1]);
        Assert.Equal(FeedbackBundleSource.LineMasked, lines[2]);
        Assert.DoesNotContain("MapleBoat7", on.Text);
    }

    // A Report.wer as Windows writes it, with the paths, modules and UI text that must never leave the machine.
    internal static string WerText(string program = "AgentBridge.exe", string type = "APPCRASH", long eventTime = 134101188000000000, string module = "KERNELBASE.dll") => string.Join("\r\n",
        "Version=1", $"EventType={type}", $"EventTime={eventTime}", "ReportIdentifier=0f0e0d0c-0b0a-4908-0706-050403020100",
        $"NsAppName={program}", "Sig[0].Name=Application Name", $"Sig[0].Value={program}", "Sig[1].Name=Application Version", "Sig[1].Value=0.1.13795.0",
        "Sig[3].Name=Fault Module Name", $"Sig[3].Value={module}", "Sig[6].Name=Exception Code", "Sig[6].Value=e0434352",
        "Sig[7].Name=Exception Offset", "Sig[7].Value=000000000003a839", "Sig[8].Name=Custom Field", "Sig[8].Value=zelda-secret-value",
        "DynamicSig[1].Name=OS Version", "DynamicSig[1].Value=10.0.26100.2.0.0.256.48", @"LoadedModule[0]=C:\Users\zelda\AppData\Local\Slipgates\AgentBridge.exe",
        @"AppPath=C:\Users\zelda\AppData\Local\Slipgates\AgentBridge.exe", "UI[2]=Slipgates stopped working for zelda", "");

    [Fact]
    public async Task Additional_diagnostic_data_keeps_only_closed_fields_of_windows_error_reports()
    {
        var on = Ready(await Gather(new Fake { Wer = [WerText(), WerText("notepad.exe", "Exotic", 0, @"C:\Users\zelda\x.dll")] }, new FeedbackRequest { IncludeAdditional = true }));
        using var doc = JsonDocument.Parse(on.Text);
        var records = doc.RootElement.GetProperty("werRecords").EnumerateArray().Select(r => r.GetString()!).ToList();
        Assert.Equal(["2025-12-13T17:00:00Z APPCRASH AgentBridge.exe\n  Application Version: 0.1.13795.0\n  Fault Module Name: KERNELBASE.dll\n  Exception Code: e0434352\n  Exception Offset: 000000000003a839",
            "time unknown <type masked> <program masked>\n  Application Version: 0.1.13795.0\n  Fault Module Name: <value masked>\n  Exception Code: e0434352\n  Exception Offset: 000000000003a839"], records);
        Assert.DoesNotContain("zelda", on.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.0.26100", on.Text);
        Assert.Contains("2 recent Windows error reports", on.Items.Single(i => i.Id == "werRecords").Summary);
        Assert.False(JsonDocument.Parse(Ready(await Gather(new Fake { Wer = [WerText()] })).Text).RootElement.TryGetProperty("werRecords", out _));
    }

    [Theory]
    [InlineData("ContosoPayrollPlugin.dll", "<value masked>")]
    [InlineData("zelda.dll", "<value masked>")]
    [InlineData("Microsoft.ContosoPayroll.dll", "<value masked>")]
    [InlineData("System.Contoso.dll", "<value masked>")]
    [InlineData("StackHash_7a1f", "StackHash_7a1f")]
    [InlineData("ntdll.dll", "ntdll.dll")]
    [InlineData("AgentBridge.App.Core.dll", "AgentBridge.App.Core.dll")]
    [InlineData("System.Private.CoreLib.dll", "System.Private.CoreLib.dll")]
    public void Windows_error_reports_name_only_slipgates_windows_and_dotnet_modules(string module, string expected)
    {
        var clr = string.Join("\n", "EventType=CLR20r3", "NsAppName=AgentBridge.exe", "Sig[3].Name=Problem Signature 04", $"Sig[3].Value={module}",
            "Sig[7].Name=Problem Signature 08", "Sig[7].Value=1f", "Sig[8].Name=Problem Signature 09", "Sig[8].Value=Contoso.Payroll.SalaryException");
        Assert.Contains($"  Fault Module Name: {expected}", WerReport.Fields(WerText(module: module)));
        Assert.Equal($"time unknown CLR20r3 AgentBridge.exe\n  Problem Signature 04: {expected}\n  Problem Signature 08: 1f\n  Problem Signature 09: <value masked>", WerReport.Fields(clr));
        Assert.EndsWith("Problem Signature 09: System.IO.IOException", WerReport.Fields(clr.Replace("Contoso.Payroll.SalaryException", "System.IO.IOException")));
    }

    // Application event-log XML as Windows renders it, with the paths, ids and message text that must never leave the machine.
    internal static string EventXml(string provider, int id, params string[] data) =>
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System>"
        + $"<Provider Name='{provider}'/><EventID Qualifiers='0'>{id}</EventID><TimeCreated SystemTime='2026-12-14T09:30:00.1234567Z'/>"
        + "<Computer>ZELDA-PC</Computer><Security UserID='S-1-5-21-1-2-3-1001'/></System><EventData>"
        + string.Concat(data.Select(d => $"<Data>{System.Security.SecurityElement.Escape(d)}</Data>")) + "</EventData></Event>";

    internal static string AppError(string program = "AgentBridge.exe", string module = "KERNELBASE.dll") => EventXml("Application Error", 1000,
        program, "0.1.13795.0", "6750a1b2", module, "10.0.26100.1", "f1e2d3c4", "0xc0000005", "0x000000000003a839", "0x1f2c", "0x01db4e0a",
        @"C:\Users\zelda\AppData\Local\Slipgates\AgentBridge.exe", @"C:\Users\zelda\x.dll", "0f0e0d0c-0b0a-4908-0706-050403020100", "", "");

    internal static string RuntimeError(string program = "AgentBridge.exe", string type = "System.InvalidOperationException") => EventXml(".NET Runtime", 1026,
        $"Application: {program}\nCoreCLR Version: 10.0.125.57005\n.NET Version: 10.0.1\nDescription: The process was terminated due to an unhandled exception.\n"
        + $"Exception Info: {type}: zelda's token=MapleBoat7! at C:\\Users\\zelda\n   at AgentBridge.App.Core.Hidden.Spin()\n");

    [Fact]
    public async Task Additional_diagnostic_data_keeps_only_closed_fields_of_event_log_entries()
    {
        var events = new[] { AppError(), EventXml("Application Hang", 1002, "agent-bridge-host.exe", "0.1.13795.0", "1f2c", "01db4e0a", "4294967295", @"C:\Users\zelda\h.exe", "id", "", "", "Cross-thread"),
            RuntimeError(), RuntimeError(type: "Contoso.Payroll.SalaryException"), AppError("notepad.exe", @"C:\Users\zelda\x.dll"), AppError(module: "ContosoPayroll.dll"), "<Event><broken" };
        var on = Ready(await Gather(new Fake { Events = events }, new FeedbackRequest { IncludeAdditional = true }));
        using var doc = JsonDocument.Parse(on.Text);
        Assert.Equal([
            "2026-12-14T09:30:00Z Application Error 1000 AgentBridge.exe\n  Application Version: 0.1.13795.0\n  Application Timestamp: 6750a1b2\n  Fault Module Name: KERNELBASE.dll\n  Fault Module Version: 10.0.26100.1\n  Fault Module Timestamp: f1e2d3c4\n  Exception Code: 0xc0000005\n  Fault Offset: 0x000000000003a839",
            "2026-12-14T09:30:00Z Application Hang 1002 agent-bridge-host.exe\n  Application Version: 0.1.13795.0",
            "2026-12-14T09:30:00Z .NET Runtime 1026 AgentBridge.exe\n  CoreCLR Version: 10.0.125.57005\n  .NET Version: 10.0.1\n  Exception Type: System.InvalidOperationException",
            "2026-12-14T09:30:00Z .NET Runtime 1026 AgentBridge.exe\n  CoreCLR Version: 10.0.125.57005\n  .NET Version: 10.0.1\n  Exception Type: <value masked>",
            "2026-12-14T09:30:00Z <event masked>",
            "2026-12-14T09:30:00Z Application Error 1000 AgentBridge.exe\n  Application Version: 0.1.13795.0\n  Application Timestamp: 6750a1b2\n  Fault Module Name: <value masked>\n  Fault Module Version: 10.0.26100.1\n  Fault Module Timestamp: f1e2d3c4\n  Exception Code: 0xc0000005\n  Fault Offset: 0x000000000003a839",
            "<entry masked>"], doc.RootElement.GetProperty("eventLog").EnumerateArray().Select(r => r.GetString()!));
        foreach (var leak in new[] { "zelda", "MapleBoat", "Hidden.Spin", "Contoso", "0x1f2c", "S-1-5", "0f0e0d0c", "Cross-thread" }) { Assert.DoesNotContain(leak, on.Text, StringComparison.OrdinalIgnoreCase); }
        Assert.Contains("7 recent Windows event-log entries", on.Items.Single(i => i.Id == "eventLog").Summary);
        Assert.False(JsonDocument.Parse(Ready(await Gather(new Fake { Events = events })).Text).RootElement.TryGetProperty("eventLog", out _));
        Assert.Equal(FeedbackLimits.MaxEventLogRecords, JsonDocument.Parse(Ready(await Gather(new Fake { Events = [.. Enumerable.Repeat(AppError(), 12)] },
            new FeedbackRequest { IncludeAdditional = true })).Text).RootElement.GetProperty("eventLog").GetArrayLength());
    }

    // Velopack's line format, with the paths and names that must not leave the machine.
    internal static FeedbackLogTail UpdateLines() => new(
    [
        @"[update:14208] [07:11:42] [INFO] Update.exe is already in the correct location: C:\Users\zelda\AppData\Local\AgentBridgeApp\Update.exe",
        @"[update:14208] [07:11:42] [INFO] Running: C:\Users\Jane Mary Doe\AppData\Local\AgentBridgeApp\Update.exe apply",
        "[update:14208] [07:11:42] [INFO] Starting \"C:\\Users\\Jane Mary Doe\\AppData\\Local\\AgentBridgeApp\\current\\AgentBridge.exe\" again",
        "[update:14208] [07:11:42] [INFO] No staging userId in file 'C:\\Users\\Jane O'Brien Mary Doe\\AppData\\Local\\velopack\\.betaId'",
        "[update:14208] [07:11:42] [INFO] Package version 0.1.14021 applied successfully.",
        "[lib-csharp:14540] [09:12:00] [Information] Initialized WindowsVelopackLocator for AgentBridgeApp v0.1.14021",
    ], false);

    // HostLog lines as the host writes them, with a GitHub login, device and machine names, ids and addresses in them.
    internal static FeedbackLogTail HostLines() => new(
    [
        "2026-12-15 10:31:07 watching 3 live session(s) as \"Home workstation\" (a92902d6); local pipe agent-bridge-zelda; 1 device(s) to notify",
        "2026-12-15 10:31:08 connected as zelda-codes on relay.contoso.example, reconnect 2",
        "2026-12-15 10:31:09 channel from PersonalPhone (pwa, 5d0a2593)",
        "2026-12-15 10:31:10 inbox reader registered: session=a92902d6-a52b-4a20-9322-20df7b5089ea",
        "2026-12-15 10:31:11 connection ended after 12,5 min: 1011 zelda-codes went away",
        "   at AgentBridge.Host.Relay.Run() in C:\\Users\\zelda\\r.cs",
        "2026-12-15 10:31:12 connection failed: HttpRequestException: No such host is known. (relay.contoso.example:443)",
        "2026-12-15 10:31:13 connection failed: Contoso.Payroll: zelda",
        "2026-12-15 10:31:14 signed in as zelda-codes by another process",
        "2026-12-15 10:31:14 restarting: asked by the app",
        "2026-12-15 10:31:14 stopping: asked by the app",
        "2026-12-15 10:31:15 stopped",
        "2026-12-15 10.31.16 hook intake is off",
        "2026-12-15 10:31:17 connection ended after 3\u066b0 min: 1000 zelda-codes left",
    ], false);

    [Fact]
    public async Task Additional_diagnostic_data_keeps_the_update_log_masked_and_only_the_host_state_lines()
    {
        var f = new Fake { UpdateLog = UpdateLines(), HostLog = HostLines() };
        var on = Ready(await Gather(f, new FeedbackRequest { IncludeAdditional = true }));
        using var doc = JsonDocument.Parse(on.Text);
        var update = doc.RootElement.GetProperty("updateLog").EnumerateArray().Select(l => l.GetString()!).ToList();

        Assert.Equal(6, update.Count);
        Assert.Contains("<path>", update[0]);
        Assert.Equal("[update:14208] [07:11:42] [INFO] Running: <path>", update[1]);
        Assert.Equal("[update:14208] [07:11:42] [INFO] Starting <path> again", update[2]);
        Assert.Equal("[update:14208] [07:11:42] [INFO] No staging userId in file '<path>", update[3]);
        Assert.Equal("[update:14208] [07:11:42] [INFO] Package version 0.1.14021 applied successfully.", update[4]);
        Assert.Equal([
            "2026-12-15 10:31:07 serving",
            "2026-12-15 10:31:08 connected, reconnect 2",
            "2026-12-15 10:31:11 connection ended after 12.5 min: close code 1011",
            "2026-12-15 10:31:12 connection failed: HttpRequestException",
            "2026-12-15 10:31:13 connection failed",
            "2026-12-15 10:31:14 signed in by another process",
            "2026-12-15 10:31:14 restarting, asked by the app",
            "2026-12-15 10:31:14 stopping, asked by the app",
            "2026-12-15 10:31:15 stopped",
            "2026-12-15 10:31:16 hook intake off",
            "2026-12-15 10:31:17 connection ended after 3.0 min: close code 1000"], doc.RootElement.GetProperty("hostLog").EnumerateArray().Select(l => l.GetString()!));
        foreach (var leak in new[] { "zelda", "Mary", "Jane", "Brien", "contoso", "Home workstation", "PersonalPhone", "a92902d6", "5d0a2593", "No such host" })
        {
            Assert.DoesNotContain(leak, on.Text, StringComparison.OrdinalIgnoreCase);
        }
        Assert.False(FeedbackRedactor.BundleHasSecret(on.Text));
        Assert.StartsWith("The last 6 of up to 200 lines", on.Items.Single(i => i.Id == "updateLog").Summary);
        Assert.StartsWith("The last 11 of up to 200 state lines", on.Items.Single(i => i.Id == "hostLog").Summary);
        Assert.True(on.Items.Single(i => i.Id == "hostLog").Optional);

        using var offDoc = JsonDocument.Parse(Ready(await Gather(f)).Text);
        Assert.False(offDoc.RootElement.TryGetProperty("updateLog", out _));
        Assert.False(offDoc.RootElement.TryGetProperty("hostLog", out _));

        var many = new FeedbackLogTail([.. Enumerable.Range(0, 300).Select(i => $"[update:1] [07:11:42] [INFO] step {i} " + Busy + Busy + Busy)], false);
        using var capped = JsonDocument.Parse(Ready(await Gather(new Fake { UpdateLog = many, HostLog = new([.. Enumerable.Repeat("2026-12-15 10:31:15 stopped", 300)], false) },
            new FeedbackRequest { IncludeAdditional = true })).Text);
        var kept = capped.RootElement.GetProperty("updateLog").EnumerateArray().Select(l => l.GetString()!).ToList();
        Assert.InRange(kept.Count, 1, FeedbackLimits.MaxStateLogLines);
        Assert.StartsWith("[update:1] [07:11:42] [INFO] step 299 ", kept[^1]);
        Assert.InRange(Encoding.UTF8.GetByteCount(capped.RootElement.GetProperty("updateLog").GetRawText()), 0, FeedbackLimits.MaxStateLogBytes);
        Assert.Equal(FeedbackLimits.MaxStateLogLines, capped.RootElement.GetProperty("hostLog").GetArrayLength());
    }

    [Fact]
    public async Task The_update_log_is_masked_before_its_line_cap_and_at_the_start_of_a_partial_read()
    {
        // A credential's name just past the newest 200 lines still masks its value, logged as the entry after it.
        var quiet = Enumerable.Range(0, FeedbackLimits.MaxStateLogLines - 1).Select(i => $"[update:1] [07:11:44] [INFO] idle {i}");
        var update = new FeedbackLogTail(["[update:1] [07:11:42] [INFO] client secret is", "[update:1] [07:11:43] [INFO] MapleBoat7", .. quiet], false);
        var cut = Ready(await Gather(new Fake { UpdateLog = update }, new FeedbackRequest { IncludeAdditional = true }));
        Assert.DoesNotContain("MapleBoat", cut.Text);
        using (var doc = JsonDocument.Parse(cut.Text))
        {
            Assert.Equal(FeedbackLimits.MaxStateLogLines, doc.RootElement.GetProperty("updateLog").GetArrayLength());
            Assert.Equal(FeedbackBundleSource.LineMasked, doc.RootElement.GetProperty("updateLog")[0].GetString());
        }

        // A read that starts inside the file: the unread entry before it may have named a credential.
        async Task<IEnumerable<string>> Inside(params string[] lines)
        {
            using var doc = JsonDocument.Parse(Ready(await Gather(new Fake { UpdateLog = new(lines, true) }, new FeedbackRequest { IncludeAdditional = true })).Text);
            return [.. doc.RootElement.GetProperty("updateLog").EnumerateArray().Select(l => l.GetString()!)];
        }
        Assert.Equal([FeedbackBundleSource.LineMasked, "[update:1] [07:11:43] [INFO] applied"], await Inside("[update:1] [07:11:42] [INFO] PineLake5", "[update:1] [07:11:43] [INFO] applied"));
        Assert.Equal([FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, "[update:1] [07:11:44] [INFO] applied"],
            await Inside("   MapleBoat7", "[update:1] [07:11:43] [INFO] OakRiver3", "[update:1] [07:11:44] [INFO] applied"));
    }

    [Fact]
    public async Task Additional_diagnostic_data_sends_at_most_ten_windows_error_reports()
    {
        var on = Ready(await Gather(new Fake { Wer = [.. Enumerable.Repeat(WerText(), 12)] }, new FeedbackRequest { IncludeAdditional = true }));
        Assert.Equal(FeedbackLimits.MaxWerRecords, JsonDocument.Parse(on.Text).RootElement.GetProperty("werRecords").GetArrayLength());
    }

    [Fact]
    public async Task Windows_error_reports_read_only_in_part_say_so_in_the_summary_and_the_bundle()
    {
        var partial = Ready(await Gather(new Fake { Wer = [WerText(), FeedbackBundleSource.WerUnreadable] }, new FeedbackRequest { IncludeAdditional = true }));
        var records = JsonDocument.Parse(partial.Text).RootElement.GetProperty("werRecords").EnumerateArray().Select(r => r.GetString()).ToList();
        Assert.Equal(2, records.Count);
        Assert.StartsWith("2025-12-13T17:00:00Z APPCRASH AgentBridge.exe", records[0]);
        Assert.Equal(FeedbackBundleSource.WerUnreadable, records[1]);
        Assert.Matches(@"^1 recent .*Partial: some reports could not be read$", partial.Items.Single(i => i.Id == "werRecords").Summary);

        var whole = Ready(await Gather(new Fake { Wer = [WerText()] }, new FeedbackRequest { IncludeAdditional = true }));
        Assert.DoesNotContain("Partial", whole.Items.Single(i => i.Id == "werRecords").Summary);
        Assert.DoesNotContain(FeedbackBundleSource.WerUnreadable, whole.Text);
    }

    [Fact]
    public async Task Additional_diagnostic_data_that_cannot_be_masked_refuses_the_report()
    {
        var calls = 0;
        var source = new FeedbackBundleSource(new Fake { Journal = ["connected"], WideJournal = ["older", "connected"] }) { Masker = s => ++calls > 1 ? throw new InvalidOperationException("mask broke") : s };
        var result = await source.GatherAsync(new FeedbackRequest { IncludeAdditional = true }, null, default);
        Assert.Equal(FeedbackRefusalReason.RedactionFailed, Assert.IsType<FeedbackGatherResult.Refused>(result).Reason);
    }

    [Fact]
    public async Task A_credential_entry_and_the_entry_after_it_are_masked_in_place()
    {
        var f = new Fake { Journal = ["2026-11-08T09:59:01.0000000+00:00 password=", "  continued", $"2026-11-08T09:59:02.0000000+00:00 {Jwt}", "2026-11-08T09:59:03.0000000+00:00 connected"] };
        var bundle = Ready(await Gather(f));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal([FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, "2026-11-08T09:59:03.0000000+00:00 connected"], Journal(doc));
        Assert.DoesNotContain(Jwt, bundle.Text);
    }

    [Fact]
    public async Task A_value_logged_as_its_own_entry_after_its_name_is_not_sent()
    {
        var f = new Fake { Journal = ["2026-11-08T09:59:01.0000000+00:00 password:", "2026-11-08T09:59:01.5000000+00:00 tulip-harbor-91", "2026-11-08T09:59:03.0000000+00:00 connected"] };
        var bundle = Ready(await Gather(f));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal([FeedbackBundleSource.LineMasked, FeedbackBundleSource.LineMasked, "2026-11-08T09:59:03.0000000+00:00 connected"], Journal(doc));
        Assert.DoesNotContain("tulip-harbor-91", bundle.Text);
    }

    [Fact]
    public async Task Crash_records_send_only_time_types_codes_and_the_apps_own_frames()
    {
        var record = "2026-11-08T01:59:00.0000000-08:00 System.InvalidOperationException 0x80131509\n"
            + "   at AgentBridge.App.Core.Feedback.Probe.Run(String path) in C:\\Users\\alice\\repos\\a.cs:line 4\n"
            + "   at AgentBridge.App.Core.Feedback.Probe.<RunAsync>b__0_0()\n"
            + "   at AgentBridge.App.Core.Feedback.Probe.Wait(CancellationToken ct)\n"
            + "   at AgentBridge.App.Core.Feedback.Probe.ReadToken()\n"
            + "   at System.Threading.Tasks.Task.Run(Action a)\n"
            + "Contoso.Private.Failure 0x80004005\n"
            + "mail bob@example.com secret plans";
        var bundle = Ready(await Gather(new Fake { Crashes = [record] }));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(string.Join('\n',
            "2026-11-08T09:59:00Z",
            "System.InvalidOperationException 0x80131509",
            "  at AgentBridge.App.Core.Feedback.Probe.Run",
            "  at AgentBridge.App.Core.Feedback.Probe.<RunAsync>b__0_0",
            "  at AgentBridge.App.Core.Feedback.Probe.Wait",
            "  at <frame masked>",
            "<type masked> 0x80004005"), doc.RootElement.GetProperty("crashes")[0].GetString());
        Assert.DoesNotContain("alice", bundle.Text);
        Assert.DoesNotContain("Contoso", bundle.Text);
        Assert.DoesNotContain("bob", bundle.Text);
        Assert.DoesNotContain("System.Threading", bundle.Text);
        Assert.False(FeedbackRedactor.BundleHasSecret(bundle.Text));
    }

    [Fact]
    public async Task The_log_window_is_anchored_at_the_click_and_its_actual_end_is_recorded()
    {
        var clicked = new DateTimeOffset(2026, 11, 8, 9, 59, 55, TimeSpan.Zero);
        DateTimeOffset? asked = null;
        var clock = new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero);
        // The read itself takes 3 s, so the recorded end is when the read finished.
        var f = new WindowFake(at => { asked = at; clock = clock.AddSeconds(3); });
        var bundle = Ready(await new FeedbackBundleSource(f, () => clock, null).GatherAsync(new FeedbackRequest { ReportedAt = clicked }, null, default));
        using var doc = JsonDocument.Parse(bundle.Text);
        Assert.Equal(clicked, asked);
        Assert.Equal("2026-11-08T09:59:55Z", doc.RootElement.GetProperty("createdAt").GetString());
        Assert.Equal("2026-11-08T09:58:55Z", doc.RootElement.GetProperty("logWindow").GetProperty("from").GetString());
        Assert.Equal("2026-11-08T10:00:03Z", doc.RootElement.GetProperty("logWindow").GetProperty("to").GetString());
    }

    sealed class WindowFake(Action<DateTimeOffset> seen) : IFeedbackSources
    {
        public FeedbackEnvironment Environment() => new("0.1.42", "beta", "Windows 11", "x64", 1, ["0.1.42"]);
        public Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackAgent>>([]);
        public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<IReadOnlyList<string>> JournalTailAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<FeedbackLogWindow?> LogWindowAsync(DateTimeOffset at, bool wide, CancellationToken ct) { seen(at); return Task.FromResult<FeedbackLogWindow?>(new(["connected"], null)); }
        public Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string id, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackSessionTurn>?>(null);
    }

    [Fact]
    public void An_ordinary_line_is_truncated_as_before()
        => Assert.Equal("hello worl…", new FeedbackBundleSource(new Fake(), null, null, ["zzzzzz"]).Clean("hello world, plain text", 10));

    [Fact]
    public void Redaction_leaves_ordinary_text_alone()
    {
        const string text = "connection.reconnecting after 3 attempts; host 0.1.42";
        Assert.Equal(text, FeedbackRedactor.Redact(text));
    }
}

static class PipeExt
{
    public static TOut Pipe<TIn, TOut>(this TIn x, Func<TIn, TOut> f) => f(x);
}
