using AgentBridge.Host;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReplyClaimLedgerTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-reply-claims-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly FakeTimeProvider time = new(new(2026, 12, 5, 22, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];
    static readonly string Text = new('a', 64), Attachments = new('b', 64);
    ReplyClaimLedger Open(Action<string, byte[]>? write = null) => new(folder, key, logs.Add, time, write);
    Action<string, byte[]> FailAt(int n) { var writes = 0;
        return (path, bytes) => { if (++writes == n) { throw new IOException("fixture interrupted"); } DeviceMacFile.Write(path, bytes, logs.Add); }; }
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }
    ReplyClaimLedger Small(Action<string, byte[]>? write = null) => new(folder, key, logs.Add, time, write, maxBytes: 40_000);
    string Journal => Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName);

    [Theory]
    [InlineData(false), InlineData(true)]
    public void New_and_existing_profiles_initialize_once_before_claim_admission(bool existing)
    {
        if (existing) { File.WriteAllText(Path.Combine(folder, "config.json"), "{}"); }
        Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("session", "rid", Text, Attachments).State);
        var ledger = Open();
        Assert.True(ledger.Initialize());
        var migration = File.ReadAllBytes(Path.Combine(folder, ReplyClaimLedger.MigrationName));
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("session", "rid", Text, Attachments).State);
        Assert.True(Open().Initialize());
        Assert.Equal(migration, File.ReadAllBytes(Path.Combine(folder, ReplyClaimLedger.MigrationName)));
        Assert.Equal(ReplyClaimState.Claimed, Open().Acquire("session", "rid", Text, Attachments).State);
    }

    [Theory]
    [InlineData("marker"), InlineData("journal"), InlineData("both")]
    public void Completed_migration_never_recreates_missing_claim_evidence(string missing)
    {
        Assert.True(Open().Initialize());
        var marker = Path.Combine(folder, ReplyClaimLedger.MarkerName);
        var journal = Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName);
        if (missing != "journal") { File.Delete(marker); }
        if (missing != "marker") { File.Delete(journal); }
        Assert.False(Open().Initialize());
        Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("s", "r", Text, Attachments).State);
        if (missing != "journal") { Assert.False(File.Exists(marker)); }
        if (missing != "marker") { Assert.False(File.Exists(journal)); }
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void Interrupted_initialization_resumes_only_its_empty_genesis(int failAt)
    {
        Assert.False(Open(FailAt(failAt)).Initialize());
        Assert.True(Open().Initialize());
        Assert.Equal(ReplyClaimState.Acquired, Open().Acquire("s", "r", Text, Attachments).State);
    }

    [Fact]
    public void Same_key_content_conflicts_refuse_and_stale_release_cannot_clear_a_new_generation()
    {
        var ledger = Open(); Assert.True(ledger.Initialize());
        var first = ledger.Acquire("s", "private-request", Text, Attachments);
        Assert.Equal(ReplyClaimState.RequestReused, Open().Acquire("s", "private-request", new('c', 64), Attachments).State);
        Assert.Equal(ReplyClaimState.RequestReused, Open().Acquire("s", "private-request", Text, new('c', 64)).State);
        Assert.Equal(ReplyClaimState.Released, ledger.Release("s", "private-request", first.Generation, noKeysSent: true).State);
        var next = Open().Acquire("s", "private-request", Text, Attachments);
        Assert.NotEqual(first.Generation, next.Generation);
        Assert.Equal(ReplyClaimState.Stale, ledger.Release("s", "private-request", first.Generation, noKeysSent: true).State);
        Assert.Equal(ReplyClaimState.Stale, ledger.Complete("s", "private-request", first.Generation, delivered: true).State);
        Assert.Equal(next.Generation, Open().Acquire("s", "private-request", Text, Attachments).Generation);
        Assert.Equal(ReplyClaimState.Unconfirmed, ledger.Release("s", "private-request", next.Generation, noKeysSent: false).State);
        Assert.Equal(ReplyClaimState.Unconfirmed, ledger.Release("s", "private-request", next.Generation, noKeysSent: true).State);
        Assert.Equal(ReplyClaimState.Unconfirmed, Open().Acquire("s", "private-request", Text, Attachments).State);
        Assert.DoesNotContain("private-request", System.Text.Encoding.UTF8.GetString(
            File.ReadAllBytes(Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName))));
    }

    [Fact]
    public void Duplicates_do_not_extend_expiry_and_delivered_cannot_regress()
    {
        var ledger = Open(); Assert.True(ledger.Initialize());
        var claim = ledger.Acquire("s", "r", Text, Attachments);
        Assert.Equal(ReplyClaimState.Unconfirmed, ledger.Complete("s", "r", claim.Generation, delivered: false).State);
        Assert.Equal(ReplyClaimState.Unconfirmed, ledger.Release("s", "r", claim.Generation, noKeysSent: true).State);
        Assert.Equal(ReplyClaimState.Unconfirmed, Open().Acquire("s", "r", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete("s", "r", claim.Generation, delivered: true).State);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete("s", "r", claim.Generation, delivered: false).State);
        time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(ReplyClaimState.Delivered, Open().Acquire("s", "r", Text, Attachments).State);
        time.Advance(TimeSpan.FromHours(1));
        var next = Open().Acquire("s", "r", Text, Attachments);
        Assert.Equal(ReplyClaimState.Acquired, next.State); Assert.NotEqual(claim.Generation, next.Generation);
    }

    [Fact]
    public async Task Independent_instances_serialize_the_same_claim()
    {
        Assert.True(Open().Initialize());
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(
            () => Open().Acquire("s", "r", Text, Attachments))));
        Assert.Single(results, r => r.State == ReplyClaimState.Acquired);
        Assert.Single(results, r => r.State == ReplyClaimState.Claimed);
        Assert.Equal(results[0].Generation, results[1].Generation);
    }

    [Fact]
    public void Failed_claim_marker_write_never_acquires_and_restart_preserves_the_uncertain_claim()
    {
        Assert.True(Open().Initialize());
        var ledger = Open((_, _) => throw new IOException("fixture full disk"));
        Assert.Equal(ReplyClaimState.Unavailable, ledger.Acquire("s", "r", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Claimed, Open().Acquire("s", "r", Text, Attachments).State);
        var claim = Open().Acquire("s", "r", Text, Attachments);
        Assert.Equal(ReplyClaimState.Unconfirmed,
            Open((_, _) => throw new IOException("fixture full disk")).Complete("s", "r", claim.Generation, delivered: true).State);
    }

    [Fact]
    public void Windows_marker_replacement_that_cannot_write_through_never_acquires()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.True(Open().Initialize());
        using (new FileStream(Path.Combine(folder, ReplyClaimLedger.MarkerName), FileMode.Open, FileAccess.Read, FileShare.Read))
        { Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("s", "r", Text, Attachments).State); }
        Assert.Equal(ReplyClaimState.Claimed, Open().Acquire("s", "r", Text, Attachments).State);
    }

    [Fact]
    public void Capacity_is_per_target_and_never_evicts_live_claims()
    {
        var ledger = new ReplyClaimLedger(folder, key, logs.Add, time, null, maxClaims: 1);
        Assert.True(ledger.Initialize());
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("s", "r1", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Full, ledger.Acquire("s", "r2", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("other", "r2", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Claimed, ledger.Acquire("s", "r1", Text, Attachments).State);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public void A_truncated_or_corrupt_journal_cannot_rollback_the_marker(bool truncated)
    {
        Assert.True(Open().Initialize()); _ = Open().Acquire("s", "r", Text, Attachments);
        var path = Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName);
        var bytes = File.ReadAllBytes(path);
        if (truncated) { bytes = []; } else { bytes[^1] ^= 1; }
        File.WriteAllBytes(path, bytes);
        Assert.False(Open().Initialize());
        Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("s", "r", Text, Attachments).State);
    }

    [Fact]
    public void A_forged_frame_beyond_the_marker_cannot_release_a_delivered_claim()
    {
        Assert.True(Open().Initialize());
        var claim = Open().Acquire("s", "r", Text, Attachments);
        Assert.Equal(ReplyClaimState.Delivered, Open().Complete("s", "r", claim.Generation, delivered: true).State);
        var path = Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName);
        var journal = File.ReadAllBytes(path);
        int at = 0, last = 0;
        while (at < journal.Length) { last = at; at += 4 + BitConverter.ToInt32(journal, at) + 32; }
        var tip = journal[(last + 4)..(at - 32)];
        var row = System.Text.Json.Nodes.JsonNode.Parse(tip)!;
        row["sequence"] = row["sequence"]!.GetValue<long>() + 1; row["state"] = (int)ReplyClaimState.Released;
        row["previous"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(tip));
        var forged = System.Text.Encoding.UTF8.GetBytes(row.ToJsonString());
        using (var stream = new FileStream(path, FileMode.Append))
        { stream.Write(BitConverter.GetBytes(forged.Length)); stream.Write(forged); stream.Write(System.Security.Cryptography.SHA256.HashData(forged)); }
        Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("s", "r", Text, Attachments).State);
    }

    [Fact]
    public void Control_replacements_and_journal_creation_sync_their_directories_before_admitting_claims()
    {
        List<string> synced = [];
        var ledger = new ReplyClaimLedger(folder, key, logs.Add, time, null, sync: synced.Add);
        Assert.True(ledger.Initialize());
        Assert.Equal(new[] { folder, folder, Path.Combine(folder, ReplyClaimLedger.FolderName), folder, folder, folder }, synced);
        synced.Clear(); Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("s", "r", Text, Attachments).State);
        Assert.Equal(new[] { folder }, synced);
        Assert.Equal(ReplyClaimState.Unavailable,
            new ReplyClaimLedger(folder, key, logs.Add, time, null, sync: _ => throw new IOException("fixture")).Acquire("s", "r2", Text, Attachments).State);
    }

    [Fact]
    public void Interrupted_genesis_with_nonempty_journal_holds_without_completing_migration()
    {
        Assert.False(Open(FailAt(3)).Initialize());
        File.WriteAllBytes(Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName), [1]);
        Assert.False(Open().Initialize());
    }

    [Fact]
    public void Compaction_keeps_live_claims_bounds_the_journal_and_refuses_a_rolled_back_copy()
    {
        var ledger = Small(); Assert.True(ledger.Initialize());
        var kept = ledger.Acquire("s", "kept", Text, Attachments);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete("s", "kept", kept.Generation, delivered: true).State);
        byte[]? before = null;
        for (var i = 0; i < 100; i++)
        {
            var claim = ledger.Acquire("s", $"r{i}", Text, Attachments);
            Assert.Equal(ReplyClaimState.Acquired, claim.State);
            Assert.Equal(ReplyClaimState.Released, ledger.Release("s", $"r{i}", claim.Generation, noKeysSent: true).State);
            Assert.True(new FileInfo(Journal).Length <= 40_000);
            if (i == 10) { before = File.ReadAllBytes(Journal); }
        }
        Assert.Equal(ReplyClaimState.Delivered, Small().Acquire("s", "kept", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Acquired, Small().Acquire("s", "r0", Text, Attachments).State);
        File.WriteAllBytes(Journal, before!);
        Assert.Equal(ReplyClaimState.Unavailable, Small().Acquire("s", "kept", Text, Attachments).State);
    }

    [Fact]
    public void Compaction_interrupted_before_its_marker_resumes_from_the_snapshot_link()
    {
        long last = 0; var crashed = false;
        var ledger = Small((file, bytes) =>
        {
            var length = File.Exists(Journal) ? new FileInfo(Journal).Length : 0;
            if (file.EndsWith(ReplyClaimLedger.MarkerName) && length < last && !crashed) { crashed = true; throw new IOException("fixture crash"); }
            last = length; DeviceMacFile.Write(file, bytes, logs.Add);
        });
        Assert.True(ledger.Initialize());
        var kept = ledger.Acquire("s", "kept", Text, Attachments);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete("s", "kept", kept.Generation, delivered: true).State);
        for (var i = 0; !crashed && i < 100; i++)
        { var claim = ledger.Acquire("s", $"r{i}", Text, Attachments); ledger.Release("s", $"r{i}", claim.Generation, noKeysSent: true); }
        Assert.True(crashed);
        var whole = File.ReadAllBytes(Journal);
        File.WriteAllBytes(Journal, whole[..(4 + BitConverter.ToInt32(whole) + 32)]); // snapshot header only
        Assert.Equal(ReplyClaimState.Unavailable, Small().Acquire("s", "kept", Text, Attachments).State);
        File.WriteAllBytes(Journal, whole);
        Assert.Equal(ReplyClaimState.Delivered, Small().Acquire("s", "kept", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Acquired, Small().Acquire("s", "fresh", Text, Attachments).State);
    }
}
