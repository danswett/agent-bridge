using System.Text;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.FeedbackEnvelope;
using NSec.Cryptography;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class RecoveryPrivacyTests
{
    const string Id = "AAAAAAAAAAAAAAAAAAAAAA";
    const string RecoveryJson = """
        {"schema":"slipgates-feedback.v1","bundleId":"AAAAAAAAAAAAAAAAAAAAAA","createdAt":"2026-11-18T12:00:00Z","recovery":{"Version":"1.2.3","Stage":"hang","StartedAt":null,"HangAt":null,"SecondsStalled":15,"ExceptionType":null,"HResult":null}}
        """;

    sealed class Uplink : IFeedbackUplink
    {
        public long MaxBytes => 8 * 1024 * 1024;
        public int Slots;
        public readonly List<byte[]> Uploaded = [];
        public Task<string> RequestSlotAsync(long bytes, CancellationToken ct) { Slots++; return Task.FromResult("/v1/feedback/test"); }
        public Task UploadAsync(string url, byte[] bytes, CancellationToken ct) { Uploaded.Add(bytes); return Task.CompletedTask; }
    }

    [Fact]
    public async Task Sender_refuses_an_innocuous_extra_recovery_field_before_requesting_a_slot()
    {
        var json = RecoveryJson.Replace("\"Version\":", "\"Extra\":0,\"Version\":", StringComparison.Ordinal);
        using var key = Key.Create(KeyAgreementAlgorithm.X25519);
        var uplink = new Uplink();
        var bundle = new FeedbackBundle(Encoding.UTF8.GetBytes(json), new byte[16], DateTimeOffset.UnixEpoch, []);

        var result = await new FeedbackSender(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey))).SendAsync(bundle, default);

        Assert.Equal(new FeedbackSendResult.Failed(FeedbackFailureReason.BadRequest, FeedbackRetry.Never), result);
        Assert.Equal(0, uplink.Slots);
        Assert.Empty(uplink.Uploaded);
    }

    static (string[] Lines, string Needle) PrivateText(int kind)
    {
        var value = kind switch
        {
            0 => "word=MapleBoat7!",
            1 => "https://example.invalid/upload?sig=maple-seven",
            2 => new string(("gh" + "p_" + new string('x', 36)).Select(c => (char)(c + 0xFEE0)).ToArray()),
            3 => @"C:\private-fixture\report.txt",
            4 => "BUILD_MODE=private-build",
            _ => "unknown-private-node",
        };
        return (kind == 0 ? ["pass", value] : [value], kind == 0 ? "MapleBoat7!" : value);
    }

    static IEnumerable<string> Text(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => [e.GetString()!],
        JsonValueKind.Array => e.EnumerateArray().SelectMany(Text),
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Text(p.Value)),
        _ => [],
    };

    sealed class NoReads : IFeedbackSources
    {
        public int Reads;
        Exception Read() { Reads++; return new InvalidOperationException(); }
        public FeedbackEnvironment Environment() => throw Read();
        public Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken ct) => throw Read();
        public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken ct) => throw Read();
        public Task<IReadOnlyList<string>> JournalTailAsync(int n, CancellationToken ct) => throw Read();
        public Task<IReadOnlyList<string>> CrashRecordsAsync(int n, CancellationToken ct) => throw Read();
        public Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string id, int n, CancellationToken ct) => throw Read();
    }

    [Fact]
    public async Task A_layout_cycle_crash_keeps_its_exception_type()
    {
        var run = new PreviousRun(true, "1.2.3", DateTimeOffset.UnixEpoch, "Microsoft.UI.Xaml.LayoutCycleException 0x802B0014\n   at AgentBridge.App.SessionView.Measure()");
        using var doc = JsonDocument.Parse((await Gather(run)).Text);
        Assert.Equal("Microsoft.UI.Xaml.LayoutCycleException", doc.RootElement.GetProperty("recovery").GetProperty("ExceptionType").GetString());
    }

    static async Task<FeedbackBundle> Gather(PreviousRun run, string[]? lines = null)
    {
        var sources = new NoReads();
        var request = new FeedbackRequest
        {
            Recovery = new(run, "private-machine", "private-session", lines ?? []),
            Note = "private note", ScreenshotPng = [1, 2, 3], SessionTurnsFor = "private-session",
        };
        var result = await new FeedbackBundleSource(sources, now: () => DateTimeOffset.UnixEpoch, privateNames: []).GatherAsync(request, null, default);
        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(result).Bundle;
        Assert.Equal(0, sources.Reads);
        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        Assert.Equal(["schema", "bundleId", "createdAt", "recovery"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["Version", "Stage", "StartedAt", "HangAt", "SecondsStalled", "ExceptionType", "HResult", "UncleanExits"],
            doc.RootElement.GetProperty("recovery").EnumerateObject().Select(p => p.Name));
        var item = Assert.Single(bundle.Items);
        Assert.Contains("structured metadata only", item.Summary, StringComparison.OrdinalIgnoreCase);
        foreach (var exclusion in new[] { "diagnostic", "names", "machine", "session", "notes", "images", "turns" })
        {
            Assert.Contains(exclusion, item.Summary, StringComparison.OrdinalIgnoreCase);
        }
        return bundle;
    }

    [Fact]
    public async Task The_automatic_recovery_upload_carries_no_token_message_text_or_user_path()
    {
        const string token = "ghp_0123456789abcdefABCDEF0123456789abcd";
        const string message = "please summarise my private chat";
        const string path = @"C:\Users\private-person\secret.txt";
        var folder = Path.Combine(Path.GetTempPath(), "ab-recovery-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var marker = RunMarker.Start(folder, "1.2.3"))
            {
                marker.RecordHang(7, TimeSpan.FromSeconds(12), [message, token, path]);
                marker.RecordCrash(new InvalidOperationException($"{message} {token} {path}"));
            }
            using var restarted = RunMarker.Start(folder, "1.2.4");
            using var key = Key.Create(KeyAgreementAlgorithm.X25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
            var uplink = new Uplink();
            var send = new FeedbackSendViewModel(new FeedbackSender(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey))));
            var review = new FeedbackReviewViewModel(new FeedbackBundleSource(new NoReads(), privateNames: []), send, "private-session", "private title", recovery: restarted.Previous);

            review.Start();
            for (var i = 0; i < 100 && send.State != FeedbackSendState.Sent; i++) { await Task.Delay(50); }

            Assert.Equal(FeedbackSendState.Sent, send.State);
            var opened = Encoding.UTF8.GetString(FeedbackEnvelopeV1.Open(Assert.Single(uplink.Uploaded), key.Export(KeyBlobFormat.RawPrivateKey)));
            using var doc = JsonDocument.Parse(opened);
            Assert.Equal("crash", doc.RootElement.GetProperty("recovery").GetProperty("Stage").GetString());
            Assert.Equal("1.2.3", doc.RootElement.GetProperty("recovery").GetProperty("Version").GetString());
            foreach (var excluded in new[] { token, "ghp_", message, "private chat", path, "private-person", "private-session", "private title" })
            {
                Assert.DoesNotContain(excluded, opened, StringComparison.OrdinalIgnoreCase);
            }
            restarted.Complete();
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-2147467259)]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public async Task Recovery_upload_retains_the_typed_hresult_from_the_crashed_run(int hresult)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-recovery-hresult-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var marker = RunMarker.Start(folder, "1.2.3"))
            {
                marker.RecordCrash(new System.Runtime.InteropServices.COMException("private crash message", hresult));
            }
            using var restarted = RunMarker.Start(folder, "1.2.4");
            var bundle = await Gather(restarted.Previous);
            using var key = Key.Create(KeyAgreementAlgorithm.X25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
            var uplink = new Uplink();

            Assert.IsType<FeedbackSendResult.Sent>(await new FeedbackSender(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey))).SendAsync(bundle, default));
            var opened = FeedbackEnvelopeV1.Open(Assert.Single(uplink.Uploaded), key.Export(KeyBlobFormat.RawPrivateKey));

            Assert.Equal(bundle.CanonicalBytes.ToArray(), opened);
            using var doc = JsonDocument.Parse(opened);
            var recovery = doc.RootElement.GetProperty("recovery");
            Assert.Equal("1.2.3", recovery.GetProperty("Version").GetString());
            Assert.Equal("crash", recovery.GetProperty("Stage").GetString());
            Assert.Equal("System.Runtime.InteropServices.COMException", recovery.GetProperty("ExceptionType").GetString());
            Assert.Equal(JsonValueKind.Number, recovery.GetProperty("HResult").ValueKind);
            Assert.Equal(hresult, recovery.GetProperty("HResult").GetInt32());
            Assert.DoesNotContain("private crash message", bundle.Text, StringComparison.Ordinal);
            Assert.Equal(1, uplink.Slots);
            restarted.Complete();
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Decrypted_recovery_uploads_exclude_every_diagnostic_text_class(int kind)
    {
        var (lines, needle) = PrivateText(kind);
        var at = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.FromHours(-8));
        var run = new PreviousRun(true, "v1.2.3-beta+" + needle, at,
            RunMarker.DescribeCrash(new InvalidOperationException(needle)) + "\n" + string.Join('\n', lines), new(at.AddSeconds(15), 42, 15, lines));
        var bundle = await Gather(run, lines);
        using var key = Key.Create(KeyAgreementAlgorithm.X25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        var uplink = new Uplink();

        Assert.IsType<FeedbackSendResult.Sent>(await new FeedbackSender(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey))).SendAsync(bundle, default));
        var opened = FeedbackEnvelopeV1.Open(Assert.Single(uplink.Uploaded), key.Export(KeyBlobFormat.RawPrivateKey));

        Assert.Equal(bundle.CanonicalBytes.ToArray(), opened);
        using var doc = JsonDocument.Parse(opened);
        var r = doc.RootElement.GetProperty("recovery");
        Assert.Equal("1.2.3", r.GetProperty("Version").GetString());
        Assert.Equal("crash", r.GetProperty("Stage").GetString());
        Assert.Equal(at, r.GetProperty("StartedAt").GetDateTimeOffset());
        Assert.Equal(at.AddSeconds(15), r.GetProperty("HangAt").GetDateTimeOffset());
        Assert.Equal(15, r.GetProperty("SecondsStalled").GetDouble());
        Assert.Equal("System.InvalidOperationException", r.GetProperty("ExceptionType").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("HResult").ValueKind);
        var text = string.Join('\n', Text(doc.RootElement));
        foreach (var excluded in new[] { needle, "private-machine", "private-session", "private note", "LastLogLines", "ThreadId" })
        {
            Assert.DoesNotContain(excluded, text, StringComparison.Ordinal);
        }
        Assert.Equal(1, uplink.Slots);
    }

    [Fact]
    public async Task The_recovery_report_carries_the_versions_unclean_exit_count()
    {
        var bundle = await Gather(new(true, "1.2.3") { UncleanExits = 4 });
        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        Assert.Equal(4, doc.RootElement.GetProperty("recovery").GetProperty("UncleanExits").GetInt32());
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    public async Task Unvalidated_metadata_and_invalid_durations_are_not_exported(double seconds)
    {
        var bundle = await Gather(new(true, "BUILD_MODE=private", Crash: "unknown-private-type",
            Hang: new(DateTimeOffset.UnixEpoch, 42, seconds, ["private log"])));
        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        var r = doc.RootElement.GetProperty("recovery");
        foreach (var field in new[] { "Version", "ExceptionType", "SecondsStalled", "HResult" })
        {
            Assert.Equal(JsonValueKind.Null, r.GetProperty(field).ValueKind);
        }
    }

    [Theory]
    [InlineData("\"schema\":", "\"Extra\":0,\"schema\":")]
    [InlineData("\"schema\":", "\"Schema\":")]
    [InlineData("\"recovery\":", "\"Recovery\":")]
    [InlineData("\"Stage\":", "\"stage\":")]
    [InlineData("\"schema\":", "\"schema\":\"slipgates-feedback.v1\",\"schema\":")]
    [InlineData("\"recovery\":", "\"recovery\":{},\"recovery\":")]
    [InlineData("\"Stage\":", "\"Stage\":\"hang\",\"Stage\":")]
    [InlineData("\"Version\":\"1.2.3\"", "\"Version\":\"1.2.3-beta\"")]
    [InlineData("\"SecondsStalled\":15", "\"SecondsStalled\":-1")]
    [InlineData("\"SecondsStalled\":15", "\"SecondsStalled\":1e999")]
    [InlineData("\"StartedAt\":null", "\"StartedAt\":\"not-a-date\"")]
    [InlineData("\"HangAt\":null", "\"HangAt\":\"not-a-date\"")]
    [InlineData("\"createdAt\":\"2026-11-18T12:00:00Z\"", "\"createdAt\":\"not-a-date\"")]
    [InlineData("\"HResult\":null", "\"HResult\":1.5")]
    [InlineData("\"HResult\":null", "\"HResult\":\"-1\"")]
    [InlineData("\"HResult\":null", "\"HResult\":2147483648")]
    [InlineData("\"Stage\":\"hang\"", "\"Stage\":\"unknown\"")]
    [InlineData("\"ExceptionType\":null", "\"ExceptionType\":\"System.Exception: details\"")]
    [InlineData("\"ExceptionType\":null", "\"ExceptionType\":\"System.InvalidOperationException 0x80131509\"")]
    [InlineData("\"ExceptionType\":null", "\"ExceptionType\":\"Unknown.Type\"")]
    [InlineData("\"HResult\":null", "\"HResult\":null,\"UncleanExits\":0")]
    [InlineData("\"HResult\":null", "\"HResult\":null,\"UncleanExits\":10000")]
    [InlineData("\"HResult\":null", "\"HResult\":null,\"UncleanExits\":\"3\"")]
    [InlineData("\"HResult\":null", "\"HResult\":null,\"UncleanExits\":1.5")]
    [InlineData("\"HResult\":null", "\"HResult\":null,\"UncleanExits\":1,\"UncleanExits\":1")]
    [InlineData("\"bundleId\":\"" + Id + "\"", "\"bundleId\":0")]
    [InlineData("\"bundleId\":\"" + Id + "\"", "\"bundleId\":\"AQAAAAAAAAAAAAAAAAAAAA\"")]
    [InlineData("\"bundleId\":\"" + Id + "\"", "\"bundleId\":\"" + Id + "==\"")]
    public async Task Raw_json_mutations_are_refused_before_any_slot_or_upload(string from, string to)
    {
        using var key = Key.Create(KeyAgreementAlgorithm.X25519);
        var uplink = new Uplink();
        var json = RecoveryJson.Replace(from, to, StringComparison.Ordinal);
        Assert.NotEqual(RecoveryJson, json);
        using var validJson = JsonDocument.Parse(json);
        var bundle = new FeedbackBundle(Encoding.UTF8.GetBytes(json), new byte[16], DateTimeOffset.UnixEpoch, []);

        var result = await new FeedbackSender(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey)), bundleScan: _ => false).SendAsync(bundle, default);

        Assert.Equal(new FeedbackSendResult.Failed(FeedbackFailureReason.BadRequest, FeedbackRetry.Never), result);
        Assert.Equal(0, uplink.Slots);
        Assert.Empty(uplink.Uploaded);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("-2147467259")]
    [InlineData("null,\"UncleanExits\":9999")]
    [InlineData("null,\"UncleanExits\":null")]
    public async Task Allowed_structured_values_continue_through_the_existing_sender(string hresult)
    {
        using var key = Key.Create(KeyAgreementAlgorithm.X25519);
        var uplink = new Uplink();
        var json = RecoveryJson.Replace("\"HResult\":null", "\"HResult\":" + hresult, StringComparison.Ordinal);
        var bundle = new FeedbackBundle(Encoding.UTF8.GetBytes(json), new byte[16], DateTimeOffset.UnixEpoch, []);
        Assert.IsType<FeedbackSendResult.Sent>(await new FeedbackSender(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey))).SendAsync(bundle, default));
        Assert.Single(uplink.Uploaded);
    }

    [Fact]
    public async Task Recovery_cancellation_reads_nothing_and_ordinary_invalid_input_still_refuses_first()
    {
        var sources = new NoReads();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var gatherer = new FeedbackBundleSource(sources, privateNames: []);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gatherer.GatherAsync(
            new() { Recovery = new(new(true), "", null, []) }, null, cancel.Token));
        Assert.Equal(new FeedbackGatherResult.Refused(FeedbackRefusalReason.NoteTooLong),
            await gatherer.GatherAsync(new() { Note = new('x', FeedbackLimits.MaxNoteChars + 1) }, null, cancel.Token));
        Assert.Equal(0, sources.Reads);
    }
}
