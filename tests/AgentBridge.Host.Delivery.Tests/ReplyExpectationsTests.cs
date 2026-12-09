using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed class ReplyExpectationsTests
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Machine = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Sender = "11111111-1111-4111-8111-111111111111", Addressee = "22222222-2222-4222-8222-222222222222";
    static readonly SessionProcess Process = new(41, DateTimeOffset.UnixEpoch.AddDays(1));
    static readonly ReplyEvidence Reply = new(Guid.NewGuid(), Account, Machine, Addressee, Sender, Process);
    static ReplyMarker Expect(ReplyExpectations store, SessionProcess? process = null) =>
        store.Expect(Account, Sender, process ?? Process, Machine, Addressee);

    [Fact]
    public void Queued_or_held_replies_survive_restart_and_only_delivered_then_attributed_Working_clears()
    {
        using var f = new Fixture();
        ReplyMarker marker;
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            Assert.False(store.HasOutstanding(Account, Sender, Process));
            marker = Expect(store);
            Assert.True(store.HasOutstanding(Account, Sender, Process));
            Assert.False(store.HasOutstanding("other", Sender, Process));
            Assert.False(store.HasOutstanding(Account, Addressee, Process));
            Assert.False(store.HasOutstanding(Account, Sender, Process with { Id = 42 }));
            Assert.False(store.HasOutstanding(Account, Sender, Process with { StartedAt = Process.StartedAt!.Value.AddSeconds(1) }));
            Assert.Null(store.HasOutstanding(Account, Sender, Process with { StartedAt = null }));
            Assert.False(store.Observe(marker.Correlation, Reply, SessionStatus.Working));
        }
        f.Time.Advance(TimeSpan.FromHours(12));
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            Assert.Equal(marker, Assert.Single(store.All()));
            Assert.True(store.HasOutstanding(Account, Sender, Process));
            Assert.True(store.Delivered(marker.Correlation, Reply));
            Assert.False(store.Observe(marker.Correlation, Reply, SessionStatus.Idle));
        }
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            Assert.Single(store.All());
            Assert.True(store.Observe(marker.Correlation, Reply, SessionStatus.Working));
        }
        using var reopened = new ReplyExpectations(f.Root, f.Time);
        Assert.Empty(reopened.All());
        Assert.False(reopened.HasOutstanding(Account, Sender, Process));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("machine")]
    [InlineData("session")]
    [InlineData("target")]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("unknown-start")]
    [InlineData("empty-request")]
    public void Foreign_or_old_incarnation_evidence_never_records_delivery_or_clears(string changed)
    {
        using var f = new Fixture();
        using var store = new ReplyExpectations(f.Root, f.Time);
        var marker = Expect(store);
        var wrong = changed switch
        {
            "account" => Reply with { Account = new string('c', 32) },
            "machine" => Reply with { FromMachine = new string('c', 32) },
            "session" => Reply with { FromSession = Sender },
            "target" => Reply with { Target = Addressee },
            "pid" => Reply with { Incarnation = Process with { Id = 42 } },
            "start" => Reply with { Incarnation = Process with { StartedAt = Process.StartedAt!.Value.AddSeconds(1) } },
            "unknown-start" => Reply with { Incarnation = Process with { StartedAt = null } },
            _ => Reply with { Request = Guid.Empty },
        };
        Assert.False(store.Delivered(marker.Correlation, wrong));
        Assert.False(store.Observe(marker.Correlation, Reply, SessionStatus.Working));
        Assert.True(store.Delivered(marker.Correlation, Reply));
        Assert.False(store.Observe(marker.Correlation, wrong, SessionStatus.Working));
        Assert.Equal(marker, Assert.Single(store.All()));
    }

    [Fact]
    public void Correlation_and_exact_delivered_request_are_required_and_multiple_replies_do_not_erase_proof()
    {
        using var f = new Fixture();
        using var store = new ReplyExpectations(f.Root, f.Time);
        var marker = Expect(store);
        Assert.False(store.Delivered(Guid.NewGuid(), Reply));
        Assert.True(store.Delivered(marker.Correlation, Reply));
        Assert.True(store.Delivered(marker.Correlation, Reply));
        var second = Reply with { Request = Guid.NewGuid() };
        Assert.False(store.Observe(marker.Correlation, second, SessionStatus.Working));
        Assert.True(store.Delivered(marker.Correlation, second));
        Assert.True(store.Observe(marker.Correlation, Reply, SessionStatus.Working));
        Assert.False(store.Observe(marker.Correlation, second, SessionStatus.Working));
    }

    [Fact]
    public void Explicit_person_stop_clears_only_the_exact_account_session_and_incarnation()
    {
        using var f = new Fixture();
        var other = Process with { StartedAt = Process.StartedAt!.Value.AddSeconds(1) };
        ReplyMarker retained;
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            Expect(store); Expect(store); retained = Expect(store, other);
            Assert.Equal(0, store.PersonStopped("other", Sender, Process));
            Assert.Equal(0, store.PersonStopped(Account, Addressee, Process));
            Assert.Equal(0, store.PersonStopped(Account, Sender, Process with { StartedAt = null }));
            Assert.Equal(2, store.PersonStopped(Account, Sender, Process));
            Assert.False(store.HasOutstanding(Account, Sender, Process));
            Assert.True(store.HasOutstanding(Account, Sender, other));
        }
        using var reopened = new ReplyExpectations(f.Root, f.Time);
        Assert.Equal(retained, Assert.Single(reopened.All()));
    }

    // S12b (#5658): a send proven not to have left withdraws its own marker; delivery evidence never does.
    [Fact]
    public void Not_sent_withdraws_only_its_own_marker_and_never_one_with_delivery_evidence()
    {
        using var f = new Fixture();
        ReplyMarker kept, delivered;
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            var withdrawn = Expect(store);
            kept = Expect(store);
            delivered = Expect(store);
            Assert.True(store.Delivered(delivered.Correlation, Reply));
            Assert.False(store.NotSent(Guid.NewGuid()));
            Assert.False(store.NotSent(delivered.Correlation));
            Assert.True(store.NotSent(withdrawn.Correlation));
            Assert.False(store.NotSent(withdrawn.Correlation));
        }
        using var reopened = new ReplyExpectations(f.Root, f.Time);
        Assert.Equal(new[] { kept, delivered }, reopened.All().OrderBy(m => m.Correlation == delivered.Correlation));
    }

    [Theory]
    [InlineData("expect")]
    [InlineData("delivery")]
    [InlineData("consumption")]
    [InlineData("person")]
    [InlineData("not-sent")]
    public void Failed_persistence_never_changes_the_live_or_restarted_marker(string operation)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "reply-expectations", "markers.json");
        ReplyMarker marker;
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            marker = Expect(store);
            if (operation == "consumption") { Assert.True(store.Delivered(marker.Correlation, Reply)); }
            File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
            try
            {
                var error = Record.Exception(() =>
                {
                    if (operation == "expect") { Expect(store); }
                    else if (operation == "delivery") { store.Delivered(marker.Correlation, Reply); }
                    else if (operation == "consumption") { store.Observe(marker.Correlation, Reply, SessionStatus.Working); }
                    else if (operation == "not-sent") { store.NotSent(marker.Correlation); }
                    else { store.PersonStopped(Account, Sender, Process); }
                });
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
                Assert.Equal(marker, Assert.Single(store.All()));
            }
            finally { Directory.Delete(path); File.Move(path + ".saved", path); }
            if (operation == "delivery") { Assert.False(store.Observe(marker.Correlation, Reply, SessionStatus.Working)); }
        }
        using var reopened = new ReplyExpectations(f.Root, f.Time);
        Assert.Equal(marker, Assert.Single(reopened.All()));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("process")]
    [InlineData("request")]
    public void Damaged_durable_state_is_preserved_and_never_opens_as_an_empty_store(string damage)
    {
        using var f = new Fixture();
        using (var store = new ReplyExpectations(f.Root, f.Time)) { Expect(store); }
        var path = Path.Combine(f.Root, "reply-expectations", "markers.json");
        var doc = JsonNode.Parse(File.ReadAllText(path))!;
        if (damage == "version") { doc["version"] = 2; }
        else if (damage == "duplicate") { doc["entries"]!.AsArray().Add(doc["entries"]![0]!.DeepClone()); }
        else if (damage == "missing") { doc["entries"]![0]!.AsObject().Remove("marker"); }
        else if (damage == "process") { doc["entries"]![0]!["marker"]!["incarnation"]!["startedAt"] = null; }
        else { doc["entries"]![0]!["delivered"]!.AsArray().Add(Guid.Empty); }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc);
        File.WriteAllBytes(path, bytes);
        var error = Record.Exception(() => { using var store = new ReplyExpectations(f.Root, f.Time); });
        Assert.True(error is InvalidDataException or JsonException, error?.ToString());
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void Missing_incarnation_and_unreadable_or_oversized_state_never_become_empty_success()
    {
        using var f = new Fixture();
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            Assert.Throws<ArgumentException>(() => Expect(store, Process with { StartedAt = null }));
            Assert.Throws<ArgumentException>(() => Expect(store, Process with { Id = 0 }));
            Assert.Empty(store.All());
            Expect(store);
        }
        var path = Path.Combine(f.Root, "reply-expectations", "markers.json");
        File.WriteAllText(path, "{");
        Assert.Throws<JsonException>(() => { using var store = new ReplyExpectations(f.Root, f.Time); });
        Assert.Equal("{", File.ReadAllText(path));
        using (var file = File.OpenWrite(path)) { file.SetLength(4 * 1024 * 1024 + 1); }
        Assert.Throws<InvalidDataException>(() => { using var store = new ReplyExpectations(f.Root, f.Time); });
        Assert.Equal(4 * 1024 * 1024 + 1, new FileInfo(path).Length);
    }

    // #6430: an unsettled marker past its one-day expiry is reclaimed from disk on open; a pending one inside it is kept.
    [Fact]
    public void An_unsettled_marker_past_expiry_is_reclaimed_on_reopen_while_a_pending_one_is_kept()
    {
        using var f = new Fixture();
        ReplyMarker expired, pending;
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            expired = Expect(store);
            f.Time.Advance(TimeSpan.FromHours(13));
            pending = Expect(store);
        }
        f.Time.Advance(TimeSpan.FromHours(11));
        using (var store = new ReplyExpectations(f.Root, f.Time))
        {
            Assert.Equal(pending, Assert.Single(store.All()));
            Assert.True(store.HasOutstanding(Account, Sender, Process));
        }
        var onDisk = File.ReadAllText(Path.Combine(f.Root, "reply-expectations", "markers.json"));
        Assert.DoesNotContain(expired.Correlation.ToString(), onDisk);
        Assert.Contains(pending.Correlation.ToString(), onDisk);
    }

    [Fact]
    public void A_full_marker_file_reclaims_expired_markers_instead_of_refusing_but_never_evicts_pending_ones()
    {
        using var f = new Fixture();
        int two;
        using (var sizing = new Fixture())
        {
            using (var store = new ReplyExpectations(sizing.Root, sizing.Time)) { Expect(store); Expect(store); }
            two = (int)new FileInfo(Path.Combine(sizing.Root, "reply-expectations", "markers.json")).Length;
        }
        using var bounded = new ReplyExpectations(f.Root, f.Time, maxBytes: two + 16);
        var old = Expect(bounded);
        f.Time.Advance(TimeSpan.FromHours(13));
        var pending = Expect(bounded);
        Assert.Throws<IOException>(() => Expect(bounded));
        Assert.Equal(new[] { old, pending }, bounded.All().OrderBy(m => m.At));
        f.Time.Advance(TimeSpan.FromHours(11));
        var next = Expect(bounded);
        Assert.Equal(new[] { pending, next }, bounded.All().OrderBy(m => m.At));
    }

    [Fact]
    public void Temporary_marker_writes_left_by_a_crash_are_removed_on_open_and_nothing_else_is()
    {
        using var f = new Fixture();
        ReplyMarker marker;
        using (var store = new ReplyExpectations(f.Root, f.Time)) { marker = Expect(store); }
        var folder = Path.Combine(f.Root, "reply-expectations");
        var leaked = Path.Combine(folder, "markers.json." + Guid.NewGuid().ToString("N") + ".tmp");
        var unrelated = Path.Combine(folder, "other.tmp");
        File.WriteAllText(leaked, "{");
        File.WriteAllText(unrelated, "keep");
        using var reopened = new ReplyExpectations(f.Root, f.Time);
        Assert.False(File.Exists(leaked));
        Assert.True(File.Exists(unrelated));
        Assert.Equal(marker, Assert.Single(reopened.All()));
    }

    [Fact]
    public void A_second_store_cannot_overwrite_a_live_owner_and_disposal_releases_ownership()
    {
        using var f = new Fixture();
        var first = new ReplyExpectations(f.Root, f.Time);
        var marker = Expect(first);
        Assert.Throws<IOException>(() => { using var second = new ReplyExpectations(f.Root, f.Time); });
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.All());
        Assert.Throws<ObjectDisposedException>(() => first.HasOutstanding(Account, Sender, Process));
        using var reopened = new ReplyExpectations(f.Root, f.Time);
        Assert.Equal(marker, Assert.Single(reopened.All()));
    }
}
