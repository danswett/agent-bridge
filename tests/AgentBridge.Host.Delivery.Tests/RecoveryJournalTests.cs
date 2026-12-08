using System.Text.Json.Nodes;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed class RecoveryJournalTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "recovery-" + Guid.NewGuid().ToString("N"));
    readonly Clock time = new();
    readonly List<string> logs = [];
    readonly Guid session = Guid.NewGuid();
    readonly Guid error = Guid.NewGuid();
    readonly Guid request = Guid.NewGuid();
    readonly Guid next = Guid.NewGuid();
    string PathOf => Path.Combine(folder, "recovery.json");
    RecoveryJournal Open(bool createNew = false) => new(PathOf, time, logs.Add, createNew);
    static string Fingerprint(char value = 'A') => new(value, 64);
    public RecoveryJournalTests() { Directory.CreateDirectory(folder); }
    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void A_flushed_claim_survives_restart_and_can_never_be_replayed()
    {
        var journal = Open(createNew: true);
        Assert.Equal(RecoveryDenial.None, journal.Observe(session, error, Fingerprint(), time.Now).Stop);
        Assert.Equal(new(RecoveryDenial.None, 1), journal.Claim(session, error, request));
        var restarted = Open();
        Assert.Equal(RecoveryDenial.None, restarted.Observe(session, error, Fingerprint(), time.Now).Stop);
        Assert.Equal(RecoveryDenial.Unconfirmed, restarted.Claim(session, error, Guid.NewGuid()).Stop);
        Assert.Equal(RecoveryDenial.None, restarted.Complete(request, AnswerOutcome.Delivered).Stop);
        Assert.Equal(RecoveryDenial.Duplicate, Open().Claim(session, error, Guid.NewGuid()).Stop);
        Assert.Equal(RecoveryDenial.Duplicate, restarted.Complete(request, AnswerOutcome.Unconfirmed).Stop);
    }

    [Fact]
    public void A_distinct_identical_failure_stays_repeated_after_progress_and_restart()
    {
        var journal = Open(createNew: true);
        Assert.Equal(RecoveryDenial.None, journal.Observe(session, error, Fingerprint(), time.Now).Stop);
        Assert.Equal(RecoveryDenial.None, journal.Claim(session, error, request).Stop);
        Assert.Equal(RecoveryDenial.None, journal.Complete(request, AnswerOutcome.Delivered).Stop);
        time.Now += TimeSpan.FromSeconds(1799);
        Assert.Equal(RecoveryDenial.Repeated, Open().Observe(session, next, Fingerprint('a'), time.Now).Stop);
        time.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(RecoveryDenial.Repeated, Open().Claim(session, next, Guid.NewGuid()).Stop);
    }

    [Fact]
    public void Three_distinct_claims_share_one_rolling_budget_across_restarts_and_failed_deliveries()
    {
        Open(createNew: true);
        foreach (var number in Enumerable.Range(1, 3))
        {
            var journal = Open();
            var error = Guid.NewGuid();
            var request = Guid.NewGuid();
            Assert.Equal(RecoveryDenial.None, journal.Observe(session, error, Fingerprint((char)('A' + number)), time.Now.AddMinutes(number == 1 ? -4 : 0)).Stop);
            Assert.Equal(new(RecoveryDenial.None, number), journal.Claim(session, error, request));
            Assert.Equal(RecoveryDenial.None, journal.Complete(request, AnswerOutcome.Unconfirmed).Stop);
        }
        time.Now += TimeSpan.FromMinutes(27);
        var fourth = Guid.NewGuid();
        Assert.Equal(RecoveryDenial.None, Open().Observe(session, fourth, Fingerprint('F'), time.Now).Stop);
        Assert.Equal(RecoveryDenial.Exhausted, Open().Claim(session, fourth, Guid.NewGuid()).Stop);
        var other = Guid.NewGuid();
        Assert.Equal(RecoveryDenial.None, Open().Observe(other, fourth, Fingerprint('F'), time.Now).Stop);
        Assert.Equal(new(RecoveryDenial.None, 1), Open().Claim(other, fourth, Guid.NewGuid()));
        time.Now += TimeSpan.FromMinutes(31);
        var later = Guid.NewGuid();
        Assert.Equal(RecoveryDenial.None, Open().Observe(session, later, Fingerprint('B'), time.Now).Stop);
        Assert.Equal(new(RecoveryDenial.None, 1), Open().Claim(session, later, Guid.NewGuid()));
        Assert.Single(JsonNode.Parse(File.ReadAllText(PathOf))!["Rows"]!.AsArray());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("version")]
    [InlineData("duplicate")]
    [InlineData("nestedDuplicate")]
    [InlineData("missingField")]
    [InlineData("unknown")]
    [InlineData("outcome")]
    [InlineData("claim")]
    [InlineData("identity")]
    [InlineData("duplicateRows")]
    [InlineData("duplicateRequests")]
    [InlineData("oversized")]
    [InlineData("full")]
    [InlineData("overfull")]
    [InlineData("locked")]
    [InlineData("write")]
    [InlineData("rollback")]
    [InlineData("localRollback")]
    [InlineData("rereadRollback")]
    [InlineData("staleRollback")]
    [InlineData("rereadWrite")]
    [InlineData("staleWrite")]
    public void Unsafe_or_full_history_refuses_without_reset_eviction_or_raw_logging(string fault)
    {
        var journal = Open(createNew: true);
        var at = time.Now;
        Assert.Equal(RecoveryDenial.None, journal.Observe(session, error, Fingerprint(), at).Stop);
        var root = JsonNode.Parse(File.ReadAllText(PathOf))!;
        var row = root["Rows"]![0]!;
        var text = File.ReadAllText(PathOf);
        switch (fault)
        {
            case "missing": File.Delete(PathOf); break;
            case "corrupt": File.WriteAllText(PathOf, "synthetic_secret"); break;
            case "duplicate": File.WriteAllText(PathOf, "{\"Version\":1," + text[1..]); break;
            case "nestedDuplicate": File.WriteAllText(PathOf, text.Replace("\"Session\":", $"\"Session\":\"{session}\",\"Session\":")); break;
            case "oversized": File.AppendAllText(PathOf, new string(' ', RecoveryJournal.MaxBytes)); break;
            case "write": Directory.CreateDirectory(PathOf + ".tmp"); break;
            case "rollback": time.Now -= TimeSpan.FromSeconds(1); journal = Open(); break;
            case "localRollback" or "rereadRollback" or "staleRollback":
                var stale = fault == "staleRollback";
                time.Now += stale ? TimeSpan.FromMinutes(6) : TimeSpan.FromSeconds(10);
                Assert.Equal(stale ? RecoveryDenial.Stale : RecoveryDenial.None, stale
                    ? journal.Claim(session, error, request).Stop : journal.Observe(session, error, Fingerprint(), at).Stop);
                time.Now -= stale ? TimeSpan.FromMinutes(4) : TimeSpan.FromSeconds(5);
                if (fault != "localRollback") { journal = Open(); }
                break;
            case "rereadWrite" or "staleWrite":
                time.Now += fault == "staleWrite" ? TimeSpan.FromMinutes(6) : TimeSpan.FromSeconds(10);
                Directory.CreateDirectory(PathOf + ".tmp");
                Assert.Equal(RecoveryDenial.Audit, fault == "staleWrite"
                    ? journal.Claim(session, error, request).Stop : journal.Observe(session, error, Fingerprint(), at).Stop);
                break;
            default:
                switch (fault)
                {
                    case "version": root["Version"] = 2; break;
                    case "unknown": root["synthetic_secret"] = true; break;
                    case "missingField": row.AsObject().Remove("Repeated"); break;
                    case "outcome": row["Request"] = Guid.NewGuid(); row["ClaimedAt"] = at; row["Outcome"] = 999; break;
                    case "claim": row["Request"] = Guid.NewGuid(); break;
                    case "identity": row["Error"] = Guid.Empty; break;
                    case "duplicateRows": root["Rows"]!.AsArray().Add(row.DeepClone()); break;
                    case "duplicateRequests":
                        row["Request"] = Guid.NewGuid(); row["ClaimedAt"] = at;
                        var copy = row.DeepClone(); copy["Error"] = Guid.NewGuid(); copy["Fingerprint"] = Fingerprint('B');
                        root["Rows"]!.AsArray().Add(copy); break;
                    case "full" or "overfull":
                        root["Rows"] = new JsonArray(Enumerable.Range(0, RecoveryJournal.MaxEntries + (fault == "overfull" ? 1 : 0))
                            .Select(_ => { var clone = row.DeepClone(); clone["Error"] = Guid.NewGuid(); return clone; }).ToArray()); break;
                }
                if (fault != "locked") { File.WriteAllText(PathOf, root.ToJsonString()); }
                break;
        }
        using var lease = fault == "locked" ? new FileStream(PathOf + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite) : null;
        var before = File.Exists(PathOf) ? File.ReadAllBytes(PathOf) : [];
        var decision = fault is "rereadRollback" or "staleRollback"
            ? journal.Claim(session, error, request) : journal.Observe(session, Guid.NewGuid(), Fingerprint('F'), time.Now);
        Assert.Equal(fault == "full" ? RecoveryDenial.Full : RecoveryDenial.Audit, decision.Stop);
        Assert.Equal(before, File.Exists(PathOf) ? File.ReadAllBytes(PathOf) : []);
        Assert.DoesNotContain(logs, text => text.Contains("synthetic_secret", StringComparison.Ordinal));
        Assert.NotEmpty(logs);
    }

    [Fact]
    public void A_failed_outcome_write_keeps_the_claim_uncertain_and_latches_the_failed_writer()
    {
        var journal = Open(createNew: true);
        journal.Observe(session, error, Fingerprint(), time.Now);
        Assert.Equal(RecoveryDenial.None, journal.Claim(session, error, request).Stop);
        Directory.CreateDirectory(PathOf + ".tmp");
        Assert.Equal(RecoveryDenial.Audit, journal.Complete(request, AnswerOutcome.Delivered).Stop);
        Directory.Delete(PathOf + ".tmp");
        Assert.Equal(RecoveryDenial.Audit, journal.Observe(session, Guid.NewGuid(), Fingerprint('B'), time.Now).Stop);
        Assert.Equal(RecoveryDenial.Unconfirmed, Open().Claim(session, error, Guid.NewGuid()).Stop);
    }

    [Fact]
    public void Stale_unobserved_or_reused_requests_cannot_be_claimed_or_reprovisioned()
    {
        var journal = Open(createNew: true);
        Assert.Equal(RecoveryDenial.Invalid, journal.Claim(session, error, request).Stop);
        Assert.Equal(RecoveryDenial.None, journal.Observe(session, error, Fingerprint(), time.Now).Stop);
        Assert.Equal(RecoveryDenial.None, journal.Claim(session, error, request).Stop);
        var other = Guid.NewGuid();
        journal.Observe(other, next, Fingerprint('C'), time.Now);
        Assert.Equal(RecoveryDenial.Duplicate, journal.Claim(other, next, request).Stop);
        time.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(RecoveryDenial.Stale, journal.Claim(other, next, Guid.NewGuid()).Stop);
        var bytes = File.ReadAllBytes(PathOf);
        Assert.Equal(RecoveryDenial.Audit, Open(createNew: true).Observe(session, next, Fingerprint('D'), time.Now).Stop);
        Assert.Equal(bytes, File.ReadAllBytes(PathOf));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("event")]
    [InlineData("fingerprint")]
    [InlineData("request")]
    [InlineData("outcome")]
    [InlineData("collision")]
    [InlineData("default")]
    [InlineData("future")]
    [InlineData("old")]
    public void Invalid_identity_fingerprints_and_times_never_admit_a_claim(string change)
    {
        var journal = Open(createNew: true);
        journal.Observe(session, error, Fingerprint(), time.Now);
        if (change == "outcome") { journal.Claim(session, error, request); }
        var result = change switch
        {
            "request" => journal.Claim(session, error, Guid.Empty),
            "outcome" => journal.Complete(request, (AnswerOutcome)999),
            "collision" => journal.Observe(session, error, Fingerprint('B'), time.Now),
            _ => journal.Observe(change == "session" ? Guid.Empty : session, change == "event" ? Guid.Empty : Guid.NewGuid(),
                change == "fingerprint" ? "synthetic_secret" : Fingerprint(),
                change switch { "default" => default, "future" => time.Now.AddSeconds(1), "old" => time.Now.AddMinutes(-31), _ => time.Now }),
        };
        Assert.Equal(change == "collision" ? RecoveryDenial.Audit : change is "default" or "future" or "old" ? RecoveryDenial.Stale : RecoveryDenial.Invalid, result.Stop);
    }

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
