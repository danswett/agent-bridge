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
    ReplyClaimLedger Compacting(Action<string, string, string>? replace = null) =>
        new(folder, key, logs.Add, time, null, compactBytes: 1, replace: replace);
    string Journal => Path.Combine(folder, ReplyClaimLedger.FolderName, ReplyClaimLedger.JournalName);
    string Marker => Path.Combine(folder, ReplyClaimLedger.MarkerName);
    Action<string, byte[]> FailAt(int n) { var writes = 0;
        return (path, bytes) => { if (++writes == n) { throw new IOException("fixture interrupted"); } DeviceMacFile.Write(path, bytes, logs.Add); }; }
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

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

    // #7789: the three below each stopped every later person reply until the host restarted.
    [Fact]
    public void A_profile_lock_that_cannot_be_taken_holds_that_reply_only()
    {
        var ledger = Open();
        Assert.True(ledger.Initialize());
        // A directory where the lock file goes refuses the open at once, without the two-second wait a held lock takes.
        var busy = Marker + ".lock";
        File.Delete(busy); Directory.CreateDirectory(busy);
        Assert.Equal(ReplyClaimState.Unavailable, ledger.Acquire("s", "r", Text, Attachments).State);
        Directory.Delete(busy);
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("s", "r", Text, Attachments).State);
        Assert.Contains(logs, line => line.Contains("busy"));
    }

    [Fact]
    public void A_journal_another_process_holds_for_a_moment_is_opened_again_and_the_claim_is_acquired()
    {
        Assert.True(Open().Initialize());
        var scanner = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.None);
        var waits = 0;
        var ledger = new ReplyClaimLedger(folder, key, logs.Add, time, null, wait: _ => { waits++; scanner.Dispose(); });
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("s", "r", Text, Attachments).State);
        Assert.Equal(1, waits);
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("s", "r2", Text, Attachments).State);
    }

    [Fact]
    public void A_journal_held_past_the_bounded_wait_still_holds_delivery()
    {
        Assert.True(Open().Initialize());
        var waits = 0;
        var ledger = new ReplyClaimLedger(folder, key, logs.Add, time, null, wait: _ => waits++);
        using (new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.None))
        { Assert.Equal(ReplyClaimState.Unavailable, ledger.Acquire("s", "r", Text, Attachments).State); }
        Assert.True(waits > 0);
        // The documented hold: a failure inside a transaction latches this ledger; a new host reads the journal again.
        Assert.Equal(ReplyClaimState.Unavailable, ledger.Acquire("s", "r", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Acquired, Open().Acquire("s", "r", Text, Attachments).State);
    }

    [Fact]
    public void Windows_marker_replacement_refused_for_a_moment_is_tried_again_and_the_claim_is_acquired()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.True(Open().Initialize());
        var scanner = new FileStream(Marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        var ledger = new ReplyClaimLedger(folder, key, logs.Add, time, null, wait: _ => scanner.Dispose());
        Assert.Equal(ReplyClaimState.Acquired, ledger.Acquire("s", "r", Text, Attachments).State);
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

    [Theory]
    [InlineData(2), InlineData(14), InlineData(-1)]
    public void A_torn_final_frame_is_dropped_and_replay_continues_from_the_last_whole_frame(int cut)
    {
        Assert.True(Open().Initialize()); _ = Open().Acquire("s", "r1", Text, Attachments);
        var whole = File.ReadAllBytes(Journal);
        using (var stream = new FileStream(Journal, FileMode.Append)) { stream.Write(whole[..(cut < 0 ? whole.Length + cut : cut)]); }
        Assert.Equal(ReplyClaimState.Claimed, Open().Acquire("s", "r1", Text, Attachments).State);
        Assert.Equal(whole, File.ReadAllBytes(Journal));
        Assert.Equal(ReplyClaimState.Acquired, Open().Acquire("s", "r2", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Claimed, Open().Acquire("s", "r2", Text, Attachments).State);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public void Damage_to_a_frame_the_marker_covers_holds_and_preserves_the_journal(bool cut)
    {
        Assert.True(Open().Initialize()); _ = Open().Acquire("s", "r1", Text, Attachments); _ = Open().Acquire("s", "r2", Text, Attachments);
        var bytes = File.ReadAllBytes(Journal);
        if (cut) { bytes = bytes[..^1]; } else { bytes[10] ^= 1; }
        File.WriteAllBytes(Journal, bytes);
        Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("s", "r3", Text, Attachments).State);
        Assert.Equal(bytes, File.ReadAllBytes(Journal));
    }

    ReplyClaimResult SeedHistory()
    {
        Assert.True(Open().Initialize());
        var dead = Open().Acquire("s", "r1", Text, Attachments);
        Assert.Equal(ReplyClaimState.Released, Open().Release("s", "r1", dead.Generation, noKeysSent: true).State);
        var kept = Open().Acquire("s", "r2", Text, Attachments);
        Assert.Equal(ReplyClaimState.Delivered, Open().Complete("s", "r2", kept.Generation, delivered: true).State);
        return kept;
    }

    [Fact]
    public void Compaction_keeps_only_live_claims_and_their_generations()
    {
        var kept = SeedHistory(); var before = new FileInfo(Journal).Length;
        Assert.Equal(ReplyClaimState.Acquired, Compacting().Acquire("s", "r3", Text, Attachments).State);
        Assert.True(new FileInfo(Journal).Length < before);
        Assert.False(File.Exists(Journal + ".compact")); Assert.False(File.Exists(Journal + ".bak"));
        Assert.Equal(ReplyClaimState.Delivered, Open().Complete("s", "r2", kept.Generation, delivered: false).State);
        Assert.Equal(ReplyClaimState.Claimed, Open().Acquire("s", "r3", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Acquired, Open().Acquire("s", "r1", Text, Attachments).State);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Compaction_interrupted_on_either_side_of_the_replace_loses_no_claim(bool replaced)
    {
        var kept = SeedHistory(); var live = File.ReadAllBytes(Journal);
        var crashing = Compacting((source, target, backup) =>
        { if (replaced) { File.Replace(source, target, backup); } throw new IOException("fixture crash"); });
        Assert.Equal(ReplyClaimState.Unavailable, crashing.Acquire("s", "r3", Text, Attachments).State);
        Assert.Equal(replaced, !live.SequenceEqual(File.ReadAllBytes(Journal)));
        Assert.Equal(ReplyClaimState.Delivered, Open().Complete("s", "r2", kept.Generation, delivered: false).State);
        Assert.Equal(ReplyClaimState.Acquired, Open().Acquire("s", "r3", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Acquired, Compacting().Acquire("s", "r4", Text, Attachments).State);
        Assert.Equal(ReplyClaimState.Delivered, Open().Acquire("s", "r2", Text, Attachments).State);
    }

    [Fact]
    public void Hard_bound_pressure_compacts_completed_claims_without_rewriting_a_live_snapshot()
    {
        var session = new string('s', 1024);
        // Retain two superseded frames before pressure compaction, even without a snapshot header.
        ReplyClaimLedger Bounded() => new(folder, key, logs.Add, time, null, compactBytes: 6000, maxBytes: 8192);
        var ledger = Bounded(); Assert.True(ledger.Initialize());
        var first = ledger.Acquire(session, "r1", Text, Attachments);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete(session, "r1", first.Generation, delivered: true).State);
        var second = ledger.Acquire(session, "r2", Text, Attachments);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete(session, "r2", second.Generation, delivered: true).State);
        var before = new FileInfo(Journal).Length;
        Assert.InRange(before, 4096, 8192);
        var third = ledger.Acquire(session, "r3", Text, Attachments);
        Assert.Equal(ReplyClaimState.Acquired, third.State);
        var afterAcquire = new FileInfo(Journal).Length;
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete(session, "r3", third.Generation, delivered: true).State);
        Assert.True(afterAcquire < before);
        var reopened = Bounded(); Assert.True(reopened.Initialize());
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, first.Generation),
            reopened.Acquire(session, "r1", Text, Attachments));
        var snapshot = File.ReadAllBytes(Journal);
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, second.Generation),
            reopened.Acquire(session, "r2", Text, Attachments));
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, third.Generation),
            reopened.Acquire(session, "r3", Text, Attachments));
        Assert.Equal(snapshot, File.ReadAllBytes(Journal));
    }

    [Fact]
    public void Hard_bound_pressure_reclaims_one_superseded_row_without_a_snapshot_header()
    {
        var session = new string('s', 1024);
        long compactedLength = 0;
        ReplyClaimLedger Bounded() => new(folder, key, logs.Add, time, null, compactBytes: 4096, maxBytes: 8192,
            replace: (source, target, backup) =>
            { compactedLength = new FileInfo(source).Length; File.Replace(source, target, backup); });
        var ledger = Bounded(); Assert.True(ledger.Initialize());
        var claims = Enumerable.Range(1, 4).Select(n => ledger.Acquire(session, $"r{n}", Text, Attachments)).ToArray();
        Assert.All(claims, claim => Assert.Equal(ReplyClaimState.Acquired, claim.State));
        Assert.DoesNotContain("reply claim journal compacted", logs);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete(session, "r1", claims[0].Generation, delivered: true).State);
        var before = new FileInfo(Journal).Length;
        Assert.InRange(before, 4096, 8192);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete(session, "r2", claims[1].Generation, delivered: true).State);
        Assert.InRange(compactedLength, 1, before - 1);
        for (var n = 3; n <= 4; n++)
        { Assert.Equal(ReplyClaimState.Delivered, ledger.Complete(session, $"r{n}", claims[n - 1].Generation, delivered: true).State); }
        var reopened = Bounded(); Assert.True(reopened.Initialize());
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, claims[0].Generation),
            reopened.Acquire(session, "r1", Text, Attachments));
        var snapshot = File.ReadAllBytes(Journal);
        for (var n = 2; n <= 4; n++)
        { Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, claims[n - 1].Generation),
            reopened.Acquire(session, $"r{n}", Text, Attachments)); }
        Assert.Equal(snapshot, File.ReadAllBytes(Journal));
    }

    [Fact]
    public void Snapshot_header_does_not_count_as_superseded_claim_history()
    {
        Assert.True(Open().Initialize());
        var claim = Open().Acquire("s", "kept", Text, Attachments);
        var dead = Open().Acquire("s", "dead", Text, Attachments);
        Assert.Equal(ReplyClaimState.Released, Open().Release("s", "dead", dead.Generation, noKeysSent: true).State);
        var ledger = Compacting();
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Claimed, claim.Generation),
            ledger.Acquire("s", "kept", Text, Attachments));
        Assert.Contains("reply claim journal compacted", logs);
        Assert.Equal(ReplyClaimState.Delivered, ledger.Complete("s", "kept", claim.Generation, delivered: true).State);
        var journal = File.ReadAllBytes(Journal);
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, claim.Generation),
            ledger.Acquire("s", "kept", Text, Attachments));
        Assert.Equal(journal, File.ReadAllBytes(Journal));
    }

    [Theory]
    [InlineData(512), InlineData(2048)]
    public void A_nonshrinking_snapshot_preserves_duplicate_reads_and_remaining_append_space(int spareBytes)
    {
        Assert.True(Open().Initialize());
        var claim = Open().Acquire("s", "r1", Text, Attachments);
        Assert.Equal(ReplyClaimState.Acquired, claim.State);
        var first = File.ReadAllBytes(Journal);
        var binding = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (OperatingSystem.IsWindows()) { binding = binding.ToUpperInvariant(); }
        var profileHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(binding)));
        var frameKey = DeviceMacFile.Mac(System.Text.Encoding.UTF8.GetBytes(profileHash), key, "reply-claims-frame"u8);
        // One in-memory fixture crosses the 999 sequence boundary; no repeated ledger writes or load test.
        using (var journal = new MemoryStream())
        {
            journal.Write(first);
            var previous = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first.AsSpan(4, BitConverter.ToInt32(first))));
            for (var sequence = 2; sequence <= 901; sequence++)
            {
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    v = 1, sequence, previous, session = "s",
                    request = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(sequence == 901 ? "r1" : $"r{sequence}"))),
                    text = Text.ToUpperInvariant(), attachments = Attachments.ToUpperInvariant(),
                    generation = sequence == 901 ? claim.Generation : Guid.NewGuid(), first = time.GetUtcNow(),
                    state = sequence == 901 ? ReplyClaimState.Delivered : ReplyClaimState.Claimed
                });
                journal.Write(BitConverter.GetBytes(bytes.Length)); journal.Write(bytes);
                journal.Write(System.Security.Cryptography.HMACSHA256.HashData(frameKey, bytes));
                previous = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            }
            File.WriteAllBytes(Journal, journal.ToArray());
        }
        var before = File.ReadAllBytes(Journal);
        var bound = before.Length + spareBytes;
        ReplyClaimLedger Bounded() => new(folder, key, logs.Add, time, null, compactBytes: 1, maxBytes: bound);
        var ledger = Bounded(); Assert.True(ledger.Initialize());
        var marker = File.ReadAllBytes(Marker);
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, claim.Generation),
            ledger.Acquire("s", "r1", Text, Attachments));
        Assert.Equal(before, File.ReadAllBytes(Journal));
        Assert.Equal(marker, File.ReadAllBytes(Marker));
        Assert.False(File.Exists(Journal + ".compact")); Assert.False(File.Exists(Journal + ".bak"));
        var added = ledger.Acquire("s", "new", Text, Attachments);
        Assert.Equal(ReplyClaimState.Acquired, added.State);
        Assert.InRange(new FileInfo(Journal).Length, before.Length + 1L, bound);
        var reopened = Bounded(); Assert.True(reopened.Initialize());
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Delivered, claim.Generation),
            reopened.Acquire("s", "r1", Text, Attachments));
        Assert.Equal(new ReplyClaimResult(ReplyClaimState.Claimed, added.Generation),
            reopened.Acquire("s", "new", Text, Attachments));
        Assert.DoesNotContain("reply claim journal compacted", logs);
    }

    [Theory]
    [InlineData("older"), InlineData("wrong-hash"), InlineData("incomplete-snapshot")]
    public void Operator_recovery_accepts_only_a_backup_that_covers_the_marker(string kind)
    {
        byte[] backup, covering;
        if (kind == "incomplete-snapshot")
        {
            _ = SeedHistory();
            _ = Compacting((source, target, copy) => { File.Replace(source, target, copy); throw new IOException("fixture crash"); })
                .Acquire("s", "r3", Text, Attachments);
            covering = File.ReadAllBytes(Journal);
            backup = covering[..(4 + BitConverter.ToInt32(covering) + 32)]; // the snapshot frame without the claim it promised
        }
        else
        {
            Assert.True(Open().Initialize());
            var (journal, marker) = (File.ReadAllBytes(Journal), File.ReadAllBytes(Marker));
            _ = Open().Acquire("s", "r1", Text, Attachments); backup = File.ReadAllBytes(Journal);
            if (kind == "wrong-hash") { File.WriteAllBytes(Journal, journal); File.WriteAllBytes(Marker, marker); }
            _ = Open().Acquire("s", "r2", Text, Attachments); covering = File.ReadAllBytes(Journal);
        }
        File.WriteAllBytes(Journal, backup);
        Assert.Equal(ReplyClaimState.Unavailable, Open().Acquire("s", "r9", Text, Attachments).State);
        File.WriteAllBytes(Journal, covering);
        Assert.Equal(ReplyClaimState.Acquired, Open().Acquire("s", "r9", Text, Attachments).State);
    }
}
