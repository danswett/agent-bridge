using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using Xunit;

public class MainTextReadIssuerTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly MainTextCheckpoint Checkpoint = new(new string('b', 64), 100);
    static MainTextReadEntry Entry(long sequence = 7) => new(new string('a', 32), sequence, 7, Checkpoint,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("A"))));
    sealed class Store : IDisposable
    {
        readonly Fixture fixture = new();
        internal string Path => System.IO.Path.Combine(fixture.Root, "ledger", "read-boundaries-v2.json");
        internal string? Account = "synthetic-account";
        internal readonly List<string> Logs = [];
        internal MainTextReadIssuer Issuer(Action<string>? before = null) => new(Path, () => Account, Logs.Add, before);
        internal byte[] Bytes => File.ReadAllBytes(Path);
        internal void Seed(Dictionary<string, MainTextReadEntry>? entries = null)
        {
            PrivateFolder.Ensure(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllBytes(Path, JsonSerializer.SerializeToUtf8Bytes(new MainTextReadLedger(2, Account!, entries ?? new() { ["s"] = Entry() }), Json));
        }
        public void Dispose() => fixture.Dispose();
    }

    [Fact]
    public void Qualified_replay_preserves_ack_checkpoint_and_bytes_without_a_reservation()
    {
        using var s = new Store();
        s.Seed();
        var bytes = s.Bytes;
        var issuer = s.Issuer(_ => throw new IOException("unexpected write"));
        var envelope = issuer.Issue("s", "A", Checkpoint, MainTextLineage.QualifiedReplay);
        Assert.NotNull(envelope);
        Assert.Equal(new MainTextBoundary(2, new string('a', 32), 7), envelope!.Boundary);
        Assert.Equal(Entry(), issuer.Committed("s"));
        Assert.Equal(bytes, s.Bytes);
        Assert.Empty(s.Logs);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Append")]
    [InlineData("QualifiedReplay")]
    public void Unqualified_cold_matches_rotate_before_fresh_equal_occurrences(string evidence)
    {
        using var s = new Store();
        s.Seed();
        var issuer = s.Issuer();
        var first = issuer.Issue("s", evidence == "QualifiedReplay" ? "B" : "A", Checkpoint, Enum.Parse<MainTextLineage>(evidence))!;
        Assert.NotEqual(Entry().Generation, first.Boundary.Generation);
        Assert.Matches("^[0-9a-f]{32}$", first.Boundary.Generation);
        Assert.Equal(1, first.Boundary.Sequence);
        Assert.Equal(first.Boundary.Generation, JsonSerializer.Deserialize<MainTextReadLedger>(s.Bytes, Json)!.Entries["s"].Generation);
        Assert.Null(issuer.Committed("s")!.Ack);
        foreach (var (text, position) in new[] { ("A", 101), ("B", 102), ("A", 103) })
        {
            var next = issuer.Issue("s", text, Checkpoint with { Position = position }, MainTextLineage.Append)!;
            Assert.Equal(text, next.Text);
            Assert.Equal(first.Boundary.Generation, next.Boundary.Generation);
            Assert.Equal(position - 99, next.Boundary.Sequence);
            Assert.Equal(next.Boundary.Sequence, JsonSerializer.Deserialize<MainTextReadLedger>(s.Bytes, Json)!.Entries["s"].Sequence);
        }
        Assert.DoesNotContain("\"text\":", Encoding.UTF8.GetString(s.Bytes));
    }

    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("replace")]
    [InlineData("account")]
    public void Failed_commit_preserves_committed_memory_ack_checkpoint_and_disk(string failure)
    {
        using var s = new Store();
        s.Seed();
        var bytes = s.Bytes;
        var issuer = s.Issuer(phase =>
        {
            if (phase == failure) { throw new IOException("secret synthetic text"); }
            if (failure == "account" && phase == "replace") { s.Account = "other-account"; }
        });
        Assert.NotNull(issuer.Issue("s", "A", Checkpoint, MainTextLineage.QualifiedReplay));
        Assert.Null(issuer.Issue("s", "B", Checkpoint with { Position = 101 }, MainTextLineage.Append));
        Assert.Equal(Entry(), issuer.Committed("s"));
        Assert.Equal(bytes, s.Bytes);
        Assert.Single(Directory.GetFiles(System.IO.Path.GetDirectoryName(s.Path)!));
        Assert.Single(s.Logs);
        Assert.DoesNotContain("secret", s.Logs[0]);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("missing-account")]
    [InlineData("missing-file")]
    [InlineData("provenance")]
    [InlineData("exhausted")]
    [InlineData("replaced-state")]
    [InlineData("unknown")]
    public void Reset_account_missing_state_and_exhaustion_never_reuse_the_namespace(string reset)
    {
        using var s = new Store();
        s.Seed(new() { ["s"] = Entry(reset == "exhausted" ? MainTextReadIssuer.MaxSequence : 7) });
        var issuer = s.Issuer();
        var old = issuer.Issue("s", "A", Checkpoint, MainTextLineage.QualifiedReplay)!;
        if (reset == "account") { s.Account = "other-account"; }
        if (reset == "missing-file") { File.Delete(s.Path); }
        if (reset == "replaced-state") { s.Seed(new() { ["s"] = Entry(8) }); }
        if (reset == "missing-account") { s.Account = null; }
        if (reset is "missing-account" or "provenance")
        {
            Assert.Null(issuer.Issue("s", "B", null, MainTextLineage.Missing));
            s.Account = "synthetic-account";
        }
        var fresh = issuer.Issue("s", "B", Checkpoint with { Position = 101 }, reset == "unknown" ? MainTextLineage.Unknown : MainTextLineage.Append)!;
        Assert.NotEqual(old.Boundary.Generation, fresh.Boundary.Generation);
        Assert.Equal(1, fresh.Boundary.Sequence);
        Assert.Null(issuer.Committed("s")!.Ack);
        Assert.Equal(fresh.Boundary.Generation, JsonSerializer.Deserialize<MainTextReadLedger>(s.Bytes, Json)!.Entries["s"].Generation);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("legacy")]
    [InlineData("oversize")]
    [InlineData("duplicate")]
    [InlineData("null-entry")]
    [InlineData("missing-field")]
    [InlineData("fraction")]
    [InlineData("unsafe-integer")]
    [InlineData("generation")]
    [InlineData("ack")]
    [InlineData("checkpoint")]
    [InlineData("entry-overflow")]
    public void Invalid_or_oversized_state_is_refused_without_rewriting(string invalid)
    {
        using var s = new Store();
        s.Seed();
        if (invalid == "entry-overflow") { s.Seed(Enumerable.Range(0, 1501).ToDictionary(i => "s" + i, _ => Entry())); }
        var original = Encoding.UTF8.GetString(s.Bytes);
        var text = invalid switch
        {
            "legacy" => "{\"s\":7}", "oversize" => new string(' ', MainTextReadIssuer.MaxBytes + 1),
            "duplicate" => Encoding.UTF8.GetString(s.Bytes).Replace("\"version\":2", "\"version\":1,\"version\":2"),
            "null-entry" => "{\"version\":2,\"account\":\"synthetic-account\",\"entries\":{\"s\":null}}",
            "missing-field" => original.Replace("\"ack\":7,", ""),
            "fraction" => original.Replace("\"sequence\":7", "\"sequence\":7.5"),
            "unsafe-integer" => original.Replace("\"sequence\":7", "\"sequence\":9007199254740992"),
            "generation" => original.Replace(new string('a', 32), new string('A', 32)),
            "ack" => original.Replace("\"ack\":7", "\"ack\":8"),
            "checkpoint" => original.Replace("\"position\":100", "\"position\":0"),
            "entry-overflow" => original,
            _ => "{",
        };
        File.WriteAllText(s.Path, text);
        var bytes = s.Bytes;
        var issuer = s.Issuer();
        Assert.Null(issuer.Issue("s", "A", Checkpoint, MainTextLineage.Unknown));
        Assert.Null(issuer.Committed("s"));
        Assert.Equal(bytes, s.Bytes);
        Assert.Single(s.Logs);
    }

    [Fact]
    public void Entry_limit_allows_1500_but_refuses_1501_without_eviction()
    {
        using var s = new Store();
        s.Seed(Enumerable.Range(0, 1500).ToDictionary(i => "s" + i, _ => Entry()));
        var issuer = s.Issuer();
        Assert.NotNull(issuer.Issue("s0", "A", Checkpoint, MainTextLineage.QualifiedReplay));
        Assert.Equal(8, issuer.Issue("s0", "B", Checkpoint with { Position = 101 }, MainTextLineage.Append)!.Boundary.Sequence);
        var bytes = s.Bytes;
        Assert.Null(issuer.Issue("new", "A", Checkpoint, MainTextLineage.Unknown));
        Assert.Equal(bytes, s.Bytes);
        Assert.Equal(1500, JsonSerializer.Deserialize<MainTextReadLedger>(bytes, Json)!.Entries.Count);
    }

    [Fact]
    public void Actual_total_utf8_limit_bounds_loading_and_candidate_writes()
    {
        using var s = new Store();
        var entries = new Dictionary<string, MainTextReadEntry>();
        string Key(int i) => i.ToString("D4") + new string('\u00e9', 250);
        int Size() => JsonSerializer.SerializeToUtf8Bytes(new MainTextReadLedger(2, s.Account!, entries), Json).Length;
        var empty = Size();
        entries.Add(Key(0), Entry());
        var index = (MainTextReadIssuer.MaxBytes - empty + 1) / (Size() - empty + 1);
        entries.Clear();
        for (var i = 0; i < index; i++) { entries.Add(Key(i), Entry()); }
        Assert.True(Size() <= MainTextReadIssuer.MaxBytes);
        s.Seed(entries);
        var padded = Encoding.UTF8.GetString(s.Bytes) + new string(' ', MainTextReadIssuer.MaxBytes - s.Bytes.Length);
        File.WriteAllText(s.Path, padded, new UTF8Encoding(false));
        var issuer = s.Issuer(_ => throw new IOException("must not write"));
        Assert.NotNull(issuer.Issue(Key(0), "A", Checkpoint, MainTextLineage.QualifiedReplay));
        Assert.Equal(MainTextReadIssuer.MaxBytes, s.Bytes.Length);
        Assert.Null(s.Issuer().Issue(Key(index), "A", Checkpoint, MainTextLineage.Unknown));
        Assert.Equal(Encoding.UTF8.GetBytes(padded), s.Bytes);
        Assert.True(entries.Count < MainTextReadIssuer.MaxEntries);
    }

    [Fact]
    public void Fresh_checkpoint_equality_is_not_replay_and_provenance_loss_requires_fresh_namespace()
    {
        using var s = new Store();
        s.Seed();
        var issuer = s.Issuer();
        var replay = issuer.Issue("s", "A", Checkpoint, MainTextLineage.QualifiedReplay)!;
        var fresh = issuer.Issue("s", "A", Checkpoint, MainTextLineage.Append)!;
        Assert.Equal(replay.Boundary.Generation, fresh.Boundary.Generation);
        Assert.Equal(8, fresh.Boundary.Sequence);
        Assert.Null(issuer.Issue("s", "A", null, MainTextLineage.Missing));
        Assert.NotNull(issuer.Issue("other", "A", Checkpoint, MainTextLineage.Unknown));
        var reset = issuer.Issue("s", "A", Checkpoint, MainTextLineage.QualifiedReplay)!;
        Assert.NotEqual(fresh.Boundary.Generation, reset.Boundary.Generation);
        Assert.Equal(1, reset.Boundary.Sequence);
    }
}
