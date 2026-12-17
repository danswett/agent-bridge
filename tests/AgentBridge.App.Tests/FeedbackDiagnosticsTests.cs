using System.Text;
using System.Text.Json;
using AgentBridge.App.Core.Feedback;
using AgentBridge.FeedbackEnvelope;
using AgentBridge.Local;
using AgentBridge.Protocol;
using NSec.Cryptography;
using Xunit;

namespace AgentBridge.App.Tests;

// #737 slice 2: Send feedback carries the app's diagnostics journal, as the journal's own closed records (JournalCodec), so a
// report says what happened (crashes, update steps) with no text. A record the sender's checks would refuse is left out and
// counted, never sent, and never allowed to refuse the whole report.
public sealed class FeedbackDiagnosticsTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    // The product's frames are named, as in the app (its journal trusts them as it starts).
    static FeedbackDiagnosticsTests() => AgentBridge.Host.Core.Diagnostics.ExceptionShape.TrustProduct();

    // A source with no diagnostics of its own: the interface's default.
    class NoJournal : IFeedbackSources
    {
        public FeedbackEnvironment Environment() => new("0.1.42", "beta", "Windows 11", "x64", 1, []);
        public Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackAgent>>([]);
        public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<IReadOnlyList<string>> JournalTailAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string id, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<FeedbackSessionTurn>?>(null);
    }

    sealed class Sources(IReadOnlyList<JournalEntry> diagnostics, int omitted = 0) : NoJournal, IFeedbackSources
    {
        public Task<FeedbackDiagnostics?> DiagnosticsAsync(int max, CancellationToken ct) =>
            Task.FromResult<FeedbackDiagnostics?>(new(diagnostics, omitted));
    }

    sealed class Uplink : IFeedbackUplink
    {
        public long MaxBytes => 8 * 1024 * 1024;
        public readonly List<byte[]> Uploaded = [];
        public Task<string> RequestSlotAsync(long bytes, CancellationToken ct) => Task.FromResult("/v1/feedback/test");
        public Task UploadAsync(string url, byte[] bytes, CancellationToken ct) { Uploaded.Add(bytes); return Task.CompletedTask; }
    }

    static JournalEntry Fit(long seq, JournalEntry draft) => JournalContract.Fit(draft with { Seq = seq, AtUtc = T0.AddMinutes(seq) })!;

    static JournalEntry Crash(long seq, params JournalFrame[] frames) =>
        Fit(seq, JournalContract.Draft(JournalKind.UnhandledException, JournalOutcome.Failed, version: "0.1.42",
            exception: new JournalException("System.InvalidOperationException", frames)));

    static async Task<(FeedbackBundle Bundle, JsonElement Diagnostics)> GatherAsync(IFeedbackSources sources, string[]? privateNames = null)
    {
        var result = await new FeedbackBundleSource(sources, () => T0, privateNames: privateNames ?? []).GatherAsync(new(), null, default);
        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(result).Bundle;
        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        return (bundle, doc.RootElement.GetProperty("diagnostics").Clone());
    }

    static async Task<FeedbackSendResult> SendAsync(FeedbackBundle bundle)
    {
        using var key = Key.Create(KeyAgreementAlgorithm.X25519);
        return await new FeedbackSender(new Uplink(), new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey))).SendAsync(bundle, default);
    }

    [Fact]
    public async Task The_report_carries_the_journals_closed_records_newest_first_and_the_sender_accepts_them()
    {
        JournalEntry[] entries =
        [
            Fit(3, JournalContract.Draft(JournalKind.UpdateStep, JournalOutcome.Ok, 1, "0.1.43", 420)),
            Crash(2, new JournalFrame(JournalContract.External, JournalContract.External)),
            Fit(1, JournalContract.Draft(JournalKind.RelayClosed, JournalOutcome.Refused, 4001, "0.1.42", 1000)),
        ];

        var (bundle, diagnostics) = await GatherAsync(new Sources(entries));

        Assert.Equal(entries.Select(e => Encoding.UTF8.GetString(JournalCodec.Write(e))),
            diagnostics.GetProperty("entries").EnumerateArray().Select(e => e.GetRawText()));
        Assert.Equal(0, diagnostics.GetProperty("omitted").GetInt32());
        var item = Assert.Single(bundle.Items, i => i.Id == "diagnostics");
        Assert.False(item.Optional);
        Assert.Contains("3", item.Summary, StringComparison.Ordinal);
        Assert.IsType<FeedbackSendResult.Sent>(await SendAsync(bundle));
    }

    [Fact]
    public async Task A_record_the_senders_checks_would_refuse_is_left_out_and_counted_and_the_report_still_sends()
    {
        // A real product frame whose name reads as a credential field ("...Credentials"): the sender would refuse it.
        var flagged = Crash(2, new JournalFrame("AgentBridge.Host.Core.Usage.CopilotCredentials", "LooksLikeToken"));
        Assert.Equal("AgentBridge.Host.Core.Usage.CopilotCredentials", Assert.Single(flagged.Exception!.Frames).Type);

        var (bundle, diagnostics) = await GatherAsync(new Sources([flagged, Crash(1)]));

        Assert.Single(diagnostics.GetProperty("entries").EnumerateArray());
        Assert.Equal(1, diagnostics.GetProperty("omitted").GetInt32());
        Assert.DoesNotContain("Credentials", Encoding.UTF8.GetString(bundle.CanonicalBytes.Span), StringComparison.Ordinal);
        Assert.IsType<FeedbackSendResult.Sent>(await SendAsync(bundle));
    }

    // A name of this machine or person that happens to be one of our identifiers: that record is left out too.
    [Fact]
    public async Task A_record_naming_a_private_name_is_left_out()
    {
        var (_, diagnostics) = await GatherAsync(new Sources([Crash(2, new JournalFrame("AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal", "Record")), Crash(1)]), ["Record"]);

        Assert.Single(diagnostics.GetProperty("entries").EnumerateArray());
        Assert.Equal(1, diagnostics.GetProperty("omitted").GetInt32());
    }

    [Fact]
    public async Task The_records_are_bounded_by_count_and_bytes_with_the_rest_counted()
    {
        var many = Enumerable.Range(1, FeedbackLimits.MaxDiagnosticsEntries + 50).Select(i => Fit(i,
            JournalContract.Draft(JournalKind.UpdateStep, JournalOutcome.Ok, 2, "0.1.42", i))).Reverse().ToList();
        var (_, counted) = await GatherAsync(new Sources(many, omitted: 7));
        Assert.Equal(FeedbackLimits.MaxDiagnosticsEntries, counted.GetProperty("entries").GetArrayLength());
        // The 50 past the count and the 7 the journal kept beyond what was read.
        Assert.Equal(57, counted.GetProperty("omitted").GetInt32());

        var frames = Enumerable.Repeat(new JournalFrame("AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal", "Record"), JournalContract.MaxFrames).ToArray();
        var large = Enumerable.Range(1, FeedbackLimits.MaxDiagnosticsEntries).Select(i => Crash(i, frames)).ToList();
        var (_, sized) = await GatherAsync(new Sources(large));
        var kept = sized.GetProperty("entries").EnumerateArray().ToList();
        // The whole item as sent, not only its records.
        Assert.InRange(Encoding.UTF8.GetByteCount(sized.GetRawText()), FeedbackLimits.MaxDiagnosticsBytes - 2048, FeedbackLimits.MaxDiagnosticsBytes);
        Assert.Equal(large.Count, kept.Count + sized.GetProperty("omitted").GetInt32());
        Assert.NotEmpty(kept);
        Assert.True(sized.GetProperty("omitted").GetInt32() > 0);
    }

    // Records of one length chosen so the item's wrapper and commas are what decide the last record: it must still fit.
    [Fact]
    public async Task The_item_with_its_wrapper_and_commas_stays_within_the_byte_bound_at_the_edge()
    {
        var max = FeedbackLimits.MaxDiagnosticsBytes;
        List<JournalEntry> Records(int frames) => [.. Enumerable.Range(100, 300).Select(i => Crash(i,
            [.. Enumerable.Repeat(new JournalFrame("AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal", "Record"), frames)]))];
        var frames = Enumerable.Range(3, JournalContract.MaxFrames - 2).First(k =>
        {
            var length = JournalCodec.Write(Records(k)[0]).Length;
            var fitsWithoutWrapper = max / (length + 1);
            return fitsWithoutWrapper <= FeedbackLimits.MaxDiagnosticsEntries && 34 + fitsWithoutWrapper * (length + 1) > max;
        });

        var (_, diagnostics) = await GatherAsync(new Sources(Records(frames)));

        Assert.InRange(Encoding.UTF8.GetByteCount(diagnostics.GetRawText()), max - 2048, max);
    }

    [Fact]
    public async Task The_apps_sources_read_its_journal_newest_first_and_without_one_say_unavailable()
    {
        var journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0));
        journal.Record(JournalContract.Draft(JournalKind.UpdateStep, JournalOutcome.Ok, 1));
        journal.Record(JournalContract.Draft(JournalKind.UpdateStep, JournalOutcome.Failed, 2));
        AppFeedbackSources App(Func<AgentBridge.Host.Core.Diagnostics.IDiagnosticsJournalReader?>? open) =>
            new(() => new("0.1.42", "beta", "Windows 11", "x64", 1, []), Path.GetTempPath(), "missing.json",
                _ => Task.FromResult<AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null)) { Diagnostics = open };

        Assert.Equal([2, 1], (await App(() => journal).DiagnosticsAsync(10, default))!.Entries.Select(e => e.Code));
        var one = (await App(() => journal).DiagnosticsAsync(1, default))!;
        Assert.Equal((1, 1), (one.Entries.Count, one.Omitted));
        Assert.Null(await App(null).DiagnosticsAsync(10, default));
    }

    // Opening the journal loads its file: never on the caller's thread, and a cancelled gather stops waiting for it.
    [Fact]
    public async Task Opening_the_apps_journal_never_blocks_the_caller_and_is_cancelled_with_the_gather()
    {
        using var opened = new ManualResetEventSlim();
        var sources = new AppFeedbackSources(() => new("0.1.42", "beta", "Windows 11", "x64", 1, []), Path.GetTempPath(), "missing.json",
            _ => Task.FromResult<AgentReadinessReport?>(null), (_, _, _) => Task.FromResult<HistoryResult?>(null))
        { Diagnostics = () => { opened.Wait(); return null; } };
        using var cancel = new CancellationTokenSource();

        var read = sources.DiagnosticsAsync(10, cancel.Token);
        Assert.False(read.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        opened.Set();
    }

    [Fact]
    public async Task A_source_without_a_journal_says_unavailable()
    {
        var (bundle, diagnostics) = await GatherAsync(new NoJournal());
        Assert.Equal("unavailable", diagnostics.GetString());
        Assert.Equal("Unavailable", Assert.Single(bundle.Items, i => i.Id == "diagnostics").Summary);
    }
}