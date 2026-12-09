using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Xunit;

public sealed class ScratchRecoveryTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-scratch-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    static DeliveryQueueItem Item() => new(Guid.NewGuid(), "s1", "s1", new("sender"), "private words", "account",
        new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);
    static void Crash(string path, int length = 3)
    {
        using var stream = PrivateFolder.CreateNew(path);
        stream.Write([1, 2, 3]);
        stream.SetLength(length);
        stream.Flush(true);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("current")]
    [InlineData("completed")]
    public void Three_crash_reopens_with_typed_history_reclaim_only_proven_scratch_and_bytes_plateau(string history)
    {
        PrivateFolder.Ensure(folder);
        var provenance = Path.Combine(folder, "launches.json");
        File.WriteAllText(provenance, "{}");
        var queue = new DeliveryQueueStore(folder);
        var typed = Item();
        Assert.True(queue.Save(typed));
        List<byte[]> lines = [];
        using (var original = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            var header = new DeliveryHeader("agent:sender", typed.Request.ToString("D"), null, typed.At, "normal", 0);
            original.Write("s1", header, typed.Body, DeliveryState.Enqueued);
            if (history == "completed") { original.Write("s1", header, typed.Body, DeliveryState.Dropped); queue.Remove(typed.Request); }
        }
        var records = lines.Select(line =>
        {
            var node = JsonNode.Parse(line)!.AsObject();
            if (history == "legacy") { node.Remove("scratchHmac"); }
            return node.Deserialize<DeliveryJournalRecord>(ProtocolJson.Options)!;
        }).ToArray();
        var index = PrivateFolder.Ensure(Path.Combine(folder, "mailbox"));
        var foreign = Path.Combine(index, "foreign.tmp");
        Crash(foreign);
        var retainedDebt = TransactionScratch.Debt(index);
        for (var restart = 0; restart < 3; restart++)
        {
            var payload = Path.Combine(folder, "delivery-queue", $"{Guid.NewGuid():N}.bin.{Guid.NewGuid():N}.tmp");
            var cache = Path.Combine(index, $"s1.json.{Guid.NewGuid():N}.tmp");
            var origin = provenance + $".{Guid.NewGuid():N}.tmp";
            Crash(payload, 8192); Crash(cache); Crash(origin);
            var orphan = Item();
            var body = Path.Combine(folder, "delivery-queue", $"{orphan.Request:N}.bin");
            var pending = Path.Combine(index, $"{orphan.Request:N}.pending");
            Crash(body); Crash(pending);
            using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, records);
            var offer = Item();
            var store = new MailboxStore(folder, journal, queue, _ => { }, caps: new(MailboxStore.Charge(offer) + retainedDebt, 0, 0));
            _ = new LaunchProvenance(provenance, _ => { });
            Assert.False(File.Exists(payload));
            Assert.False(File.Exists(cache));
            Assert.False(File.Exists(origin));
            Assert.False(File.Exists(body));
            Assert.False(File.Exists(pending));
            Assert.Null(store.Fits(offer, "agent"));
            Assert.True(queue.Save(Item() with { Body = new string('x', 120 * 1024) }));
            Assert.Equal(3, Directory.EnumerateFiles(folder, "*.tmp", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length));
        }
        Assert.True(File.Exists(foreign));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("uncertain")]
    [InlineData("referenced")]
    [InlineData("damaged")]
    public void Missing_uncertain_referenced_or_damaged_history_never_reclaims_a_possible_body(string history)
    {
        var item = Item();
        List<byte[]> lines = [];
        using (var original = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        { original.Mailboxed(item, "agent", "normal", MailboxStore.Charge(item)); }
        var record = JsonSerializer.Deserialize<DeliveryJournalRecord>(lines[0], ProtocolJson.Options)!;
        using var journal = new DeliveryJournal(new byte[32], _ => throw new IOException("fake append failure"), _ => { },
            history == "missing" ? null : history == "referenced" ? [record] : history == "damaged" ? [record with { Hmac = "bad" }] : []);
        if (history == "uncertain")
        { Assert.Throws<IOException>(() => journal.Mailboxed(Item(), "agent", "normal", 1)); }
        var queue = new DeliveryQueueStore(folder);
        var body = Path.Combine(folder, "delivery-queue", $"{item.Request:N}.bin");
        var scratch = body + $".{Guid.NewGuid():N}.tmp";
        Crash(body); Crash(scratch);
        var index = PrivateFolder.Ensure(Path.Combine(folder, "mailbox"));
        Crash(Path.Combine(index, $"{item.Request:N}.pending"));
        _ = new MailboxStore(folder, journal, queue, _ => { });
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(body));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(history == "missing" ? Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(scratch)!, "*.held.tmp")) : scratch));
    }

    [Fact]
    public void Artifacts_seen_without_history_survive_a_later_restart_after_an_unrelated_append_recreates_the_journal()
    {
        var item = Item();
        var queue = new DeliveryQueueStore(folder);
        var body = Path.Combine(folder, "delivery-queue", $"{item.Request:N}.bin");
        var scratch = Path.Combine(folder, "delivery-queue", $"{item.Request:N}.bin.stage.tmp");
        Crash(body); Crash(scratch);
        var pending = Path.Combine(PrivateFolder.Ensure(Path.Combine(folder, "mailbox")), $"{item.Request:N}.pending"); Crash(pending);
        List<byte[]> lines = [];
        using (var lost = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            // A busy scratch or marker during the first start is still held, and every later start retries before collecting.
            using (new FileStream(scratch, FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(pending, FileMode.Open, FileAccess.Read, FileShare.None)) { _ = new MailboxStore(folder, lost, queue, _ => { }); }
            var unrelated = Item();
            lost.Mailboxed(unrelated, "agent", "normal", MailboxStore.Charge(unrelated));
        }
        using var recreated = new DeliveryJournal(new byte[32], _ => { }, _ => { },
            lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!));
        _ = new MailboxStore(folder, recreated, queue, _ => { });
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(body));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(body)!, "*.tmp"))));
        Assert.True(queue.ScratchDebt > 0);
    }

    [Theory]
    [InlineData("queue-lock", false)]
    [InlineData("queue-mark", false)]
    [InlineData("pending-hold", false)]
    [InlineData("queue-lock", true)]
    [InlineData("queue-mark", true)]
    [InlineData("pending-hold", true)]
    public void Failed_missing_history_protection_blocks_every_append_until_a_safe_reopen(string fault, bool typed)
    {
        var item = Item();
        var queue = new DeliveryQueueStore(folder);
        var queueFolder = Path.Combine(folder, "delivery-queue");
        var body = Path.Combine(queueFolder, $"{item.Request:N}.bin");
        var scratch = body + ".stage.tmp";
        Crash(body); Crash(scratch);
        var index = PrivateFolder.Ensure(Path.Combine(folder, "mailbox"));
        Crash(Path.Combine(index, $"{item.Request:N}.pending"));
        var locks = PrivateFolder.Ensure(Path.Combine(queueFolder, ".transactions"));
        var obstruction = fault == "queue-mark" ? Path.Combine(locks, "quarantine") : Path.Combine(index, $"{item.Request:N}.held");
        using var owner = fault == "queue-lock" ? new FileStream(Path.Combine(locks, "lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
        if (owner is null) { Directory.CreateDirectory(obstruction); }
        List<byte[]> lines = [];
        using (var lost = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            _ = Record.Exception(() => new MailboxStore(folder, lost, queue, _ => { }));
            owner?.Dispose();
            if (owner is null) { Directory.Delete(obstruction); }
            var unrelated = Item();
            var refused = Record.Exception(() =>
            {
                if (typed)
                {
                    lost.Write("s1", new("agent:sender", unrelated.Request.ToString("D"), null,
                    unrelated.At, "normal", 0), unrelated.Body, DeliveryState.Enqueued);
                }
                else { lost.Mailboxed(unrelated, "agent", "normal", MailboxStore.Charge(unrelated)); }
            });
            Assert.True(refused is IOException or InvalidOperationException);
            Assert.True(lost.Uncertain);
            Assert.Empty(lines);
        }
        using (var retry = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            _ = new MailboxStore(folder, retry, queue, Assert.Fail);
            var unrelated = Item();
            retry.Mailboxed(unrelated, "agent", "normal", MailboxStore.Charge(unrelated));
        }
        using var recreated = new DeliveryJournal(new byte[32], _ => { }, _ => { },
            lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!));
        _ = new MailboxStore(folder, recreated, queue, Assert.Fail);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(body));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Assert.Single(Directory.EnumerateFiles(queueFolder, "*.held.tmp"))));
    }

    [Fact]
    public void Missing_history_quarantine_does_not_rename_recognized_foreign_destinations()
    {
        var queue = new DeliveryQueueStore(folder);
        var queueFolder = Path.Combine(folder, "delivery-queue");
        var paths = new[] { Path.Combine(queueFolder, "foreign.json.stage.tmp"),
            Path.Combine(queueFolder, $"foreign.json.{Guid.NewGuid():N}.tmp") };
        foreach (var path in paths) { Crash(path); }
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        queue.CollectScratch(journal, Assert.Fail);
        foreach (var path in paths) { Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unavailable_mailbox_folder_blocks_typed_fallback_only_when_history_is_missing(bool present)
    {
        PrivateFolder.Ensure(folder);
        Crash(Path.Combine(folder, "mailbox"));
        List<byte[]> lines = [];
        using var journal = new DeliveryJournal(new byte[32], lines.Add, _ => { }, present ? [] : null);
        Assert.Throws<IOException>(() => new MailboxStore(folder, journal, _ => true, _ => true, _ => { }, () => long.MaxValue, _ => { }));
        var item = Item();
        var refused = Record.Exception(() => journal.Write("s1", new("agent:sender", item.Request.ToString("D"),
            null, item.At, "normal", 0), item.Body, DeliveryState.Enqueued));
        if (present) { Assert.Null(refused); Assert.Single(lines); Assert.False(journal.Uncertain); }
        else { Assert.IsType<IOException>(refused); Assert.Empty(lines); Assert.True(journal.Uncertain); }
    }

    [Theory]
    [InlineData("gone", false)]
    [InlineData("gone", true)]
    [InlineData("same", false)]
    [InlineData("same", true)]
    [InlineData("different", false)]
    [InlineData("different", true)]
    public void A_pending_hold_is_removed_only_after_its_body_is_routed_or_gone(string route, bool orphanedHold)
    {
        var item = Item();
        var queue = new DeliveryQueueStore(folder);
        Assert.True(queue.Save(item));
        var pending = Path.Combine(PrivateFolder.Ensure(Path.Combine(folder, "mailbox")), $"{item.Request:N}.pending");
        Crash(pending);
        List<byte[]> lines = [];
        using (var lost = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            _ = new MailboxStore(folder, lost, queue, _ => { });
            if (route != "gone")
            {
                lost.Mailboxed(route == "same" ? item : item with { Body = "other words" },
                "agent", "normal", MailboxStore.Charge(item));
            }
            else { queue.Remove(item.Request); }
        }
        if (orphanedHold) { File.Delete(pending); }
        using var restored = new DeliveryJournal(new byte[32], _ => { }, _ => { },
            lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!));
        _ = new MailboxStore(folder, restored, queue, _ => { });
        Assert.Equal(route == "different", File.Exists(Path.ChangeExtension(pending, ".held")));
        Assert.Equal(route == "different" && !orphanedHold, File.Exists(pending));
        Assert.Equal(route != "gone", queue.Exists(item.Request));
    }

    [Fact]
    public void A_non_io_scratch_protection_failure_also_blocks_every_later_append()
    {
        List<byte[]> lines = [];
        using var journal = new DeliveryJournal(new byte[32], lines.Add, _ => { });
        var failure = new InvalidOperationException("fake protection failure");
        Assert.Same(failure, Record.Exception(() => journal.ProtectScratch(() => throw failure)));
        var item = Item();
        Assert.Throws<IOException>(() => journal.Write("s1", new("agent:sender", item.Request.ToString("D"),
            null, item.At, "normal", 0), item.Body, DeliveryState.Enqueued));
        Assert.Throws<InvalidOperationException>(() => journal.Mailboxed(item, "agent", "normal", MailboxStore.Charge(item)));
        Assert.True(journal.Uncertain);
        Assert.Empty(lines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Quarantined_scratch_is_released_only_against_a_matching_authenticated_durable_body(bool matching)
    {
        var item = Item() with { Body = new string('x', 8192) };
        var queue = new DeliveryQueueStore(folder);
        Assert.True(queue.Save(item));
        var alternate = new DeliveryQueueStore(Path.Combine(folder, "alternate"));
        Assert.True(alternate.Save(item with { Body = new string('y', 8192) }));
        var queueFolder = Path.Combine(folder, "delivery-queue");
        File.Copy(Path.Combine(matching ? queueFolder : Path.Combine(folder, "alternate", "delivery-queue"),
            $"{item.Request:N}.bin"), Path.Combine(queueFolder, $"{item.Request:N}.bin.stage.tmp"));
        List<byte[]> lines = [];
        using (var lost = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            _ = new MailboxStore(folder, lost, queue, _ => { });
            lost.Mailboxed(item, "agent", "normal", MailboxStore.Charge(item));
        }
        using var recreated = new DeliveryJournal(new byte[32], _ => { }, _ => { },
            lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!));
        _ = new MailboxStore(folder, recreated, queue, _ => { });
        Assert.Equal(!matching, Directory.EnumerateFiles(queueFolder, "*.held.tmp").Any());
        Assert.Equal(item, queue.TryLoad(item.Request));
        if (matching) { Assert.Equal(0, queue.ScratchDebt); Assert.True(queue.Save(Item() with { Body = new string('x', 120 * 1024) })); }
        else { Assert.True(queue.ScratchDebt > 0); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Body_records_with_an_unverifiable_uuid_never_authorize_scratch_or_pending_collection(bool legacy)
    {
        var item = Item();
        List<byte[]> lines = [];
        using (var original = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            original.Write("s1", new("agent:sender", item.Request.ToString("D"), null, DateTimeOffset.UnixEpoch, "normal", 0),
                "private words", DeliveryState.Enqueued);
        }
        var record = JsonSerializer.Deserialize<DeliveryJournalRecord>(lines[0], ProtocolJson.Options)!;
        if (legacy) { record = record with { ScratchHmac = null }; }
        Assert.True(record.Header.N > 0);
        // Neither the metadata proof nor the unavailable body can authenticate a damaged UUID.
        var damaged = record with { Header = record.Header with { Id = Guid.NewGuid().ToString("D") } };
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, [damaged]);
        var queue = new DeliveryQueueStore(folder);
        var scratch = Path.Combine(folder, "delivery-queue", $"{item.Request:N}.bin.stage.tmp");
        Crash(scratch); Crash(scratch[..^10]);
        Crash(Path.Combine(PrivateFolder.Ensure(Path.Combine(folder, "mailbox")), $"{item.Request:N}.pending"));
        _ = new MailboxStore(folder, journal, queue, _ => { });
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(scratch));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(scratch[..^10]));
    }

    [Fact]
    public void Uncollectable_index_scratch_is_charged_before_another_transaction_is_staged()
    {
        var index = PrivateFolder.Ensure(Path.Combine(folder, "mailbox"));
        using (var debt = PrivateFolder.CreateNew(Path.Combine(index, "foreign.tmp"))) { debt.SetLength(1024 * 1024); }
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, []);
        List<string> logs = [];
        var store = new MailboxStore(folder, journal, _ => true, _ => true, _ => { }, () => long.MaxValue, logs.Add);
        Assert.Equal(MailboxAdmission.Queued, store.Accept(Item(), "agent", "normal"));
        Assert.False(File.Exists(Path.Combine(index, "s1.json")));
        Assert.Contains(logs, l => l.Contains("index write failed", StringComparison.Ordinal));
        Assert.Equal(1024 * 1024, new FileInfo(Path.Combine(index, "foreign.tmp")).Length);
    }

    [Fact]
    public void Staging_debt_blocks_growth_and_a_busy_or_foreign_slot_is_never_overwritten_or_collected()
    {
        PrivateFolder.Ensure(folder);
        var path = Path.Combine(folder, "owned.json");
        var slot = path + ".stage.tmp";
        Crash(slot);
        Assert.Throws<IOException>(() => TransactionScratch.Write(path, [4], 4099));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(slot));
        // Even with budget available, CreateNew must not erase a transaction we did not create.
        Assert.Throws<IOException>(() => TransactionScratch.Write(path, [4], 16384));
        Assert.True(File.Exists(slot));
        List<string> logs = [];
        using (var busy = new FileStream(slot, FileMode.Open, FileAccess.Read, FileShare.None))
        { TransactionScratch.Collect(folder, t => t == "owned.json", logs.Add); Assert.True(File.Exists(slot)); }
        Assert.NotEmpty(logs);
        var foreign = Path.Combine(folder, "owned.json." + new string('z', 32) + ".tmp");
        Crash(foreign);
        TransactionScratch.Collect(folder, t => t == "owned.json", Assert.Fail);
        Assert.False(File.Exists(slot));
        Assert.True(File.Exists(foreign));
        TransactionScratch.Write(path, [4], 16384);
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(path));
        Assert.Throws<IOException>(() => TransactionScratch.Write(path, new byte[32], 16));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void Damaged_provenance_keeps_staging_and_never_promotes_it_to_authority()
    {
        PrivateFolder.Ensure(folder);
        var path = Path.Combine(folder, "launches.json");
        File.WriteAllText(path, "damaged");
        var scratch = path + ".stage.tmp";
        Crash(scratch);
        var provenance = new LaunchProvenance(path, _ => { });
        Assert.Throws<InvalidOperationException>(() => provenance.Preparing(Guid.NewGuid()));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(scratch));
        Assert.Equal("damaged", File.ReadAllText(path));
    }

    [Fact]
    public void Retained_queue_scratch_counts_against_the_body_cap_even_without_journal_history()
    {
        var item = Item();
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var queue = new DeliveryQueueStore(folder);
        Crash(Path.Combine(folder, "delivery-queue", $"{Guid.NewGuid():N}.bin.stage.tmp"));
        var store = new MailboxStore(folder, journal, queue, _ => { }, caps: new(MailboxStore.Charge(item), 0, 0));
        Assert.Equal(MailboxAdmission.StoreFull, store.Accept(item, "agent", "normal"));
        Assert.Empty(journal.Mailbox());
        Assert.False(queue.Exists(item.Request));
    }

    [Fact]
    public void Another_transaction_owner_blocks_both_writes_and_collection()
    {
        PrivateFolder.Ensure(folder);
        var path = Path.Combine(folder, "owned.json");
        Crash(path + ".stage.tmp");
        var locks = PrivateFolder.Ensure(Path.Combine(folder, ".transactions"));
        using var owner = new FileStream(Path.Combine(locks, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => TransactionScratch.Write(path, [4], 16384));
        List<string> logs = [];
        TransactionScratch.Collect(folder, _ => true, logs.Add);
        Assert.Single(logs);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path + ".stage.tmp"));
    }

    [Fact]
    public void The_first_provenance_commit_recovers_its_crash_slot_without_charging_other_profile_writers()
    {
        PrivateFolder.Ensure(folder);
        var path = Path.Combine(folder, "launches.json");
        Crash(path + ".stage.tmp");
        var unrelated = Path.Combine(folder, "unrelated.tmp");
        using (var other = PrivateFolder.CreateNew(unrelated)) { other.SetLength(4 * 1024 * 1024 + 4096); }
        var provenance = new LaunchProvenance(path, _ => { });
        var id = Guid.NewGuid();
        provenance.Preparing(id, "s1");
        var process = new SessionProcess(42, DateTimeOffset.UnixEpoch);
        provenance.Bound(id, "s1", process);
        Assert.True(new LaunchProvenance(path, _ => { }).Matches(id, "s1", process));
        Assert.False(File.Exists(path + ".stage.tmp"));
        Assert.Equal(4 * 1024 * 1024 + 4096, new FileInfo(unrelated).Length);
    }
}
