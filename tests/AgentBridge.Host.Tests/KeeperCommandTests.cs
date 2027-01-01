using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Keeper;
using Xunit;

// L3c: the keeper verb reads only a well-formed registration ack, and refuses a bad command line before touching the pipe.
public sealed class KeeperCommandTests
{
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    // The ack's paths are Windows paths (Path.IsPathFullyQualified), and the keeper is Windows only.
    [Fact]
    public void A_registered_ack_gives_the_hosts_details_and_a_refusal_gives_its_reason()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (host, refused) = KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" }));
        Assert.Equal((new KeeperHostDetails("acct", @"C:\store", @"C:\tools\copilot.exe"), (string?)null), (host, refused));

        Assert.Equal((null, "version"), KeeperCommand.ReadAck(Json(new { result = "refused", reason = "version", message = "x" })));
    }

    // L1 (Eng R5, Dec 18): forms is additive on the ack, with no version bump; an ack from a host before it means forms on.
    [Fact]
    public void An_ack_without_forms_means_forms_on_and_a_stated_false_turns_them_off()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.True(KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" })).Host!.Forms);
        Assert.True(KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", forms = true })).Host!.Forms);
        Assert.False(KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", forms = false })).Host!.Forms);
    }

    public static TheoryData<object> BadAcks => new()
    {
        new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe", forms = "false" },
        new { result = "registered" },
        new { result = "registered", account = "acct", store = "relative", copilot = @"C:\tools\copilot.exe" },
        new { result = "registered", account = "", store = @"C:\store", copilot = @"C:\tools\copilot.exe" },
        new { result = "registered", account = "acct", store = @"C:\store", copilot = "copilot" },
        new { result = "committed", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" },
        new { result = (string?)null, account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" },
        new { result = 7, account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" },
        new { result = "registered", account = 7, store = @"C:\store", copilot = @"C:\tools\copilot.exe" },
        new { result = "refused", reason = 7 },
    };

    [Theory, MemberData(nameof(BadAcks))]
    public void An_incomplete_relative_or_mistyped_ack_is_refused(object ack)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Equal((null, "bad-ack"), KeeperCommand.ReadAck(Json(ack)));
    }

    // Only the op's own success counts as success; anything else the keeper cannot read is a bad ack, never a pass.
    [Fact]
    public void A_session_ack_must_say_committed()
    {
        Assert.Null(KeeperCommand.Refusal(Json(new { result = "committed" }), "committed"));
        Assert.Equal("taken", KeeperCommand.Refusal(Json(new { result = "refused", reason = "taken", message = "x" }), "committed"));
        Assert.Equal("refused", KeeperCommand.Refusal(Json(new { result = "refused" }), "committed"));
        foreach (var bad in new object[] { new { result = "registered" }, new { result = "ok" }, new { result = (string?)null }, new { result = true }, new { other = 1 } })
        {
            Assert.Equal("bad-ack", KeeperCommand.Refusal(Json(bad), "committed"));
        }
        Assert.Equal("bad-ack", KeeperCommand.Refusal(Json(new[] { 1 }), "committed"));
    }

    [Theory]
    [InlineData("--profile")]
    [InlineData("--profile", "bad/name")]
    [InlineData("--request", "not-a-guid")]
    public async Task A_bad_command_line_is_refused_before_anything_starts(params string[] rest)
    {
        var error = new StringWriter();
        Assert.Equal(2, await KeeperCommand.RunAsync(["keeper", .. rest], Path.GetTempPath(), error));
        Assert.StartsWith("keeper:", error.ToString());
    }

    // #8600: both reports (the watch's line and the host's turn report) count the session's whole backlog, urgent mail with it, only while the
    // runtime holds a prompt; a drain that is gone or fails leaves the runtime's own counts.
    [Fact]
    public void A_turn_holding_mail_reports_the_larger_backlog_with_its_urgent_count_and_an_idle_or_failed_read_keeps_the_runtimes()
    {
        var since = DateTimeOffset.UnixEpoch;
        var reads = 0;
        (int, int, Guid?, DateTimeOffset?)? Five() { reads++; return (5, 2, Guid.NewGuid(), since); }
        Assert.Equal((5, 2), KeeperCommand.Behind(new KeeperTurn("t", since, 1, 0), Five) is { } t ? (t.Held, t.Urgent) : default);
        Assert.Equal(5, KeeperCommand.Behind(("t", since, 1), Five)?.Held);
        Assert.Equal((7, 3), KeeperCommand.Behind(new KeeperTurn("t", since, 7, 3), Five) is { } k ? (k.Held, k.Urgent) : default);
        Assert.Equal(3, reads);

        Assert.Null(KeeperCommand.Behind((KeeperTurn?)null, Five));
        Assert.Equal(0, KeeperCommand.Behind(new KeeperTurn("t", since, 0, 0), Five)?.Held);
        Assert.Equal(0, KeeperCommand.Behind(("t", since, 0), Five)?.Held);
        Assert.Equal(3, reads); // idle: the store is not read

        Assert.Null(KeeperCommand.Read(() => null));
        Assert.Null(KeeperCommand.Read(() => throw new ObjectDisposedException("drain")));
        Assert.Equal(1, KeeperCommand.Behind(new KeeperTurn("t", since, 1, 1), () => KeeperCommand.Read(() => throw new IOException("locked")))?.Held);
    }

    // #10014 (Q28): a hand-resolved main merge once dropped these: the #9043 drain-lock claim and the #8600 transport-close halt.
    [Fact]
    public void Run_keeps_the_drain_lock_claim_and_the_transport_close_halt()
    {
        var source = File.ReadAllText(Path.Combine(AgentPipeLaunchTests.RepositoryRoot(), "src", "AgentBridge.Host", "KeeperCommand.cs"));
        foreach (var wiring in new[] { "KeeperDrain.ClaimAsync(", "drain-lock-held", "acp.Closed +=", "CodexAdapter(launch, runtime, () => shut.TrySetResult())", "KeeperServe.TransportClosed", "claimed?.Dispose()" })
        {
            Assert.Contains(wiring, source, StringComparison.Ordinal);
        }
    }}
