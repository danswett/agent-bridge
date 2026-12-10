using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed class DeliveryJournalTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-delivery-" + Guid.NewGuid().ToString("N"));
    static readonly DeliveryHeader Header = DeliveryEnvelope.Prepare(new("agent:user", "r-1", "q1",
        DateTimeOffset.UtcNow, "normal", 0), "secret words").Header;
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    [Fact]
    public void Historical_handoff_MACs_remain_verifiable_with_no_priority_fields()
    {
        var legacy = new { Session = "s", Header, State = "handoff", RecordedAt = DateTimeOffset.UtcNow, Hmac = "",
            InjectorResult = (int?)null, BoxClear = (bool?)null, Reason = (string?)null };
        var key = RandomNumberGenerator.GetBytes(32);
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(legacy, ProtocolJson.Options) + "\nsecret words"));
        var record = new DeliveryJournalRecord("s", Header, "handoff", legacy.RecordedAt, Convert.ToBase64String(mac));
        using var reopened = new DeliveryJournal(key, _ => { }, _ => { }, [record]);
        Assert.True(reopened.VerifyHandoff("s", Header, "secret words"));
    }

    [Fact]
    public void Journal_records_are_ordered_metadata_only_and_only_handoff_verifies()
    {
        var lines = new List<byte[]>();
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), lines.Add, _ => { });
        Assert.False(journal.VerifyHandoff("session", Header, "secret words"));
        foreach (var state in new[] { DeliveryState.Enqueued, DeliveryState.Handoff, DeliveryState.Typed, DeliveryState.Delivered, DeliveryState.Acked })
        {
            Assert.Equal(state, journal.Write("session", state == DeliveryState.Enqueued ? Header with { Seq = null } : Header, "secret words", state));
        }
        Assert.Equal(new[] { "enqueued", "handoff", "typed", "delivered", "acked" },
            lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("state").GetString()));
        Assert.All(lines, line => Assert.DoesNotContain("secret words", Encoding.UTF8.GetString(line)));
        Assert.True(journal.VerifyHandoff("session", Header, "secret words"));
        Assert.False(journal.VerifyHandoff("session", Header with { Priority = "urgent" }, "secret words"));
        Assert.False(journal.VerifyHandoff("other", Header, "secret words"));
        Assert.False(journal.VerifyHandoff("session", Header with { From = "owner:user" }, "secret words"));
        Assert.False(journal.VerifyHandoff("session", Header, "forged words"));
        Assert.Null(Assert.Single(DeliveryEnvelope.Parse("other", DeliveryEnvelope.Format(Header, "secret words"), journal.VerifyHandoff)).Header);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(7, false)]
    [InlineData(3, true)]
    public void Replay_logs_one_summary_of_state_and_unavailable_body_record_counts(int deliveries, bool emptyBody)
    {
        var lines = new List<byte[]>();
        var body = emptyBody ? "" : "secret words";
        var states = new[] { DeliveryState.Enqueued, DeliveryState.Handoff, DeliveryState.Typed, DeliveryState.Delivered, DeliveryState.Acked };
        var headers = Enumerable.Range(0, deliveries)
            .Select(i => DeliveryEnvelope.Prepare(Header with { Id = $"private-request-{i}", Seq = $"q{i + 1}" }, body).Header).ToArray();
        using (var journal = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            foreach (var header in headers)
            {
                foreach (var state in states)
                { journal.Write("private-session", state == DeliveryState.Enqueued ? header with { Seq = null } : header, body, state); }
            }
        }
        var logs = new List<string>();
        using var replay = new DeliveryJournal(new byte[32], _ => Assert.Fail("Replay must not append records."), logs.Add,
            lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!));
        var summary = Assert.Single(logs);
        Assert.Contains($"records={deliveries * states.Length};", summary);
        foreach (var state in states) { Assert.Contains($"{state.ToString().ToLowerInvariant()}={deliveries}", summary); }
        Assert.Contains($"body unavailable={(emptyBody ? 0 : deliveries * 4)};", summary);
        Assert.Contains("replay is unconfirmed and inert for authority", summary);
        Assert.DoesNotContain("secret words", summary);
        Assert.DoesNotContain("private-", summary);
        Assert.DoesNotContain('\n', summary);
        Assert.DoesNotContain('\r', summary);
        foreach (var header in headers)
        {
            Assert.Equal(DeliveryState.Unconfirmed, replay.State("private-session", header.Id));
            Assert.True(replay.VerifyHandoff("private-session", header, body));
            Assert.Throws<InvalidOperationException>(() => replay.ReserveHandoff("private-session", header, body, 'q'));
        }
        Assert.Empty(replay.PendingRecords());
    }

    [Fact]
    public void A_fresh_journal_has_no_replay_summary()
    {
        var logs = new List<string>();
        using var journal = new DeliveryJournal(new byte[32], _ => Assert.Fail("Nothing is written."), logs.Add, []);
        Assert.Empty(logs);
    }

    // #6414: only a marked reservation without possible-send evidence can recover under its original UUID.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void Only_a_keys_marked_handoff_with_no_later_record_returns_to_pending_after_restart(bool marked, bool typed, bool pending)
    {
        var lines = new List<byte[]>();
        var request = Guid.NewGuid();
        var header = Header with { Id = request.ToString("D"), Seq = null };
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            var reserved = writer.ReserveHandoff("s", header, "secret words", 'q', marked);
            if (typed) { Assert.Equal(DeliveryState.Typed, writer.Write("s", reserved, "secret words", DeliveryState.Typed)); }
        }
        var logs = new List<string>();
        using var replay = new DeliveryJournal(new byte[32], _ => { }, logs.Add,
            lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!));
        Assert.Equal(pending, replay.PendingRecords().Any(r => r.Header.Id == header.Id));
        Assert.Equal(pending, replay.RecoverPending("s", request, "secret words", out var recovered));
        Assert.Contains($"keys-marked restored={(pending ? 1 : 0)}", Assert.Single(logs));
        if (!pending)
        {
            Assert.Equal(DeliveryState.Unconfirmed, replay.State("s", header.Id));
            Assert.Throws<InvalidOperationException>(() => replay.ReserveHandoff("s", header, "secret words", 'q'));
            return;
        }
        Assert.Equal(header, recovered);
        // The crashed reservation's sequence number stays spent.
        Assert.Equal("q2", replay.ReserveHandoff("s", recovered!, "secret words", 'q', marked: true).Seq);
    }

    [Fact]
    public void A_second_pre_key_crash_after_recovery_returns_the_item_to_pending_again_but_a_forged_mark_never_recovers()
    {
        var lines = new List<byte[]>();
        var request = Guid.NewGuid();
        var header = Header with { Id = request.ToString("D"), Seq = null };
        DeliveryJournal Replay(IEnumerable<DeliveryJournalRecord> records) => new(new byte[32], lines.Add, _ => { }, records.ToArray());
        IEnumerable<DeliveryJournalRecord> Read() => lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!);
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            writer.ReserveHandoff("s", header, "secret words", 'q', marked: true);
        }
        using (var first = Replay(Read()))
        {
            Assert.True(first.RecoverPending("s", request, "secret words", out var recovered));
            Assert.Equal("q2", first.ReserveHandoff("s", recovered!, "secret words", 'q', marked: true).Seq);
        }
        using (var second = Replay(Read()))
        {
            Assert.True(second.RecoverPending("s", request, "secret words", out _));
            Assert.Equal("q3", second.ReserveHandoff("s", header, "secret words", 'q', marked: true).Seq);
        }
        // A handoff the lane never marked cannot be relabelled into a resend: its MAC covers the reason.
        lines.Clear();
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            writer.ReserveHandoff("s", header, "secret words", 'q');
        }
        var forged = Read().Select(r => r.State == "handoff" ? r with { Reason = DeliveryJournal.KeysMarked } : r).ToList();
        using var tampered = Replay(forged);
        Assert.Contains(tampered.PendingRecords(), r => r.Header.Id == header.Id);
        Assert.False(tampered.RecoverPending("s", request, "secret words", out _));
        Assert.Equal(DeliveryState.Unconfirmed, tampered.State("s", header.Id));
        var scheduler = new DeliveryLaneScheduler(tampered, new(), _ => (true, true),
            (_, _, _) => throw new InvalidOperationException("No resend."), _ => { }, TimeProvider.System);
        Assert.Equal(DeliveryOfferState.Unconfirmed, scheduler.Query(request, "s", new("user")).State);
        var writes = lines.Count;
        Assert.Equal(DeliveryOfferState.Refused, scheduler.Offer(request, "s", new("user"), "secret words", () => true).State);
        Assert.Equal(DeliveryState.Unconfirmed, tampered.State("s", header.Id));
        Assert.Null(tampered.Terminal(request, "s", new("user")));
        Assert.Equal(writes, lines.Count);
    }

    [Theory]
    [InlineData(DeliveryState.Handoff)]
    [InlineData(DeliveryState.Typed)]
    [InlineData(DeliveryState.Unconfirmed)]
    public void Possible_send_or_repeated_reservations_never_return_to_pending(DeliveryState state)
    {
        var lines = new List<byte[]>();
        var request = Guid.NewGuid();
        var header = Header with { Id = request.ToString("D"), Seq = null };
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            var reserved = writer.ReserveHandoff("s", header, "secret words", 'q', marked: true);
            if (state != DeliveryState.Handoff) { writer.Write("s", reserved, "secret words", state); }
        }
        if (state != DeliveryState.Handoff)
        {
            using var neverTyped = new DeliveryJournal(new byte[32], lines.Add, _ => { },
                lines.Take(2).Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray());
            Assert.True(neverTyped.RecoverPending("s", request, "secret words", out _));
            neverTyped.ReserveHandoff("s", header, "secret words", 'q', marked: true);
        }
        var records = lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray();
        using var replay = new DeliveryJournal(new byte[32], _ => Assert.Fail("No append."), _ => { },
            state == DeliveryState.Handoff ? records.Append(records[1]) : records);
        Assert.Equal(DeliveryState.Unconfirmed, replay.State("s", header.Id));
        Assert.False(replay.RecoverPending("s", request, "secret words", out _));
        Assert.Empty(replay.PendingRecords());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Recovered_pre_key_chains_keep_demotion_and_verify_the_latest_typed_reservation(bool demote, bool marked)
    {
        var lines = new List<byte[]>();
        var request = Guid.NewGuid();
        var header = Header with { Id = request.ToString("D"), Seq = null, Priority = demote ? "urgent" : "normal" };
        DeliveryJournal Replay() => new(new byte[32], lines.Add, _ => { },
            lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray());
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            writer.ReserveHandoff("s", header, "secret words", demote ? 'u' : 'q', marked: true);
        }
        using (var first = Replay())
        {
            Assert.True(first.RecoverPending("s", request, "secret words", out _));
            if (demote)
            {
                header = header with { Priority = "normal" };
                first.Write("s", header, "secret words", DeliveryState.Demoted, reason: "expired");
            }
        }
        DeliveryHeader reserved;
        using (var second = Replay())
        {
            Assert.True(second.RecoverPending("s", request, "secret words", out var recovered));
            Assert.Equal(header, recovered);
            reserved = second.ReserveHandoff("s", header, "secret words", 'q', marked: true);
        }
        using (var third = Replay())
        {
            Assert.True(third.RecoverPending("s", request, "secret words", out _));
            reserved = third.ReserveHandoff("s", header, "secret words", 'q', marked);
            third.Write("s", reserved, "secret words", DeliveryState.Typed);
        }
        using var final = Replay();
        Assert.True(final.VerifyHandoff("s", reserved, "secret words"));
        Assert.Equal(DeliveryState.Delivered, final.Write("s", reserved, "secret words", DeliveryState.Delivered));
        Assert.Equal(DeliveryState.Acked, final.Write("s", reserved, "secret words", DeliveryState.Acked));
    }

    [Fact]
    public void Repeated_authentic_metadata_never_reopens_a_possible_send_or_reuses_a_reservation()
    {
        var lines = new List<byte[]>();
        var request = Guid.NewGuid();
        var header = Header with { Id = request.ToString("D"), Seq = null };
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            var handoff = writer.ReserveHandoff("s", header, "secret words", 'q', marked: true);
            writer.Write("s", handoff, "secret words", DeliveryState.Typed);
            writer.Write("s", handoff, "secret words", DeliveryState.Unconfirmed);
        }
        var records = lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray();
        var next = new List<DeliveryJournalRecord>();
        using (var retry = new DeliveryJournal(new byte[32], b => next.Add(JsonSerializer.Deserialize<DeliveryJournalRecord>(b, ProtocolJson.Options)!), _ => { }, records.Take(2)))
        {
            Assert.True(retry.RecoverPending("s", request, "secret words", out _));
            retry.ReserveHandoff("s", header, "secret words", 'q', marked: true);
        }
        foreach (var history in new[] { records.Concat(records.Take(2)), records.Append(records[0]).Concat(next),
            records.Take(2).Append(records[1]), new[] { records[2], records[0], records[1] }, new[] { records[3], records[0], records[1] } })
        {
            using var replay = new DeliveryJournal(new byte[32], _ => Assert.Fail("No replay writes."), _ => { }, history);
            Assert.False(replay.RecoverPending("s", request, "secret words", out _));
            Assert.Equal(DeliveryState.Unconfirmed, replay.State("s", header.Id));
        }
    }

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(true, true)]
    public void Pre_key_lineage_survives_demotion_and_verifies_the_final_typed_reservation(bool reserve, bool typed)
    {
        var lines = new List<byte[]>();
        var request = Guid.NewGuid();
        var header = Header with { Id = request.ToString("D"), Seq = null, Priority = "urgent" };
        DeliveryJournal Replay() => new(new byte[32], lines.Add, _ => { },
            lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray());
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", header, "secret words", DeliveryState.Enqueued);
            writer.ReserveHandoff("s", header, "secret words", 'u', marked: true);
        }
        DeliveryHeader? final = null;
        using (var first = Replay())
        {
            Assert.True(first.RecoverPending("s", request, "secret words", out _));
            header = header with { Priority = "normal" };
            first.Write("s", header, "secret words", DeliveryState.Demoted, reason: "expired");
            if (reserve) { final = first.ReserveHandoff("s", header, "secret words", 'q', marked: true); }
            if (typed) { first.Write("s", final!, "secret words", DeliveryState.Typed); }
        }
        using var second = Replay();
        Assert.Equal(!typed, second.RecoverPending("s", request, "secret words", out var pending));
        if (!typed) { Assert.Equal(header, pending); return; }
        Assert.True(second.VerifyHandoff("s", final!, "secret words"));
        Assert.Equal(DeliveryState.Delivered, second.Write("s", final!, "secret words", DeliveryState.Delivered));
        Assert.Equal(DeliveryState.Acked, second.Write("s", final!, "secret words", DeliveryState.Acked));
    }

    [Fact]
    public void A_restored_pre_key_crash_keeps_its_lane_position_and_its_original_enqueue_for_migration()
    {
        var lines = new List<byte[]>();
        var a = Header with { Id = Guid.NewGuid().ToString("D"), Seq = null };
        var b = Header with { Id = Guid.NewGuid().ToString("D"), Seq = null };
        var c = Header with { Id = Guid.NewGuid().ToString("D"), Seq = null };
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", a, "secret words", DeliveryState.Enqueued);
            writer.Write("s", b, "other words", DeliveryState.Enqueued);
            writer.Write("s", c, "late words", DeliveryState.Enqueued);
            writer.Write("s", c, "late words", DeliveryState.Demoted, reason: "expired");
            writer.ReserveHandoff("s", a, "secret words", 'q', marked: true);
            writer.ReserveHandoff("s", c, "late words", 'q', marked: true);
        }
        using var replay = new DeliveryJournal(new byte[32], _ => { }, _ => { },
            lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!));
        Assert.Equal([a.Id, b.Id, c.Id], replay.PendingRecords("s").Select(r => r.Header.Id));
        var item = new DeliveryQueueItem(Guid.Parse(c.Id), "s", "s", new("user"), "late words", "account",
            new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);
        Assert.True(replay.Migratable("s", item, "agent"));
    }

    [Fact]
    public void Inline_batch_headers_require_an_authenticated_exact_length_predecessor_and_their_own_MAC()
    {
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), _ => { }, _ => { });
        var second = Header with { Id = "r-2", Seq = "q2", From = "agent:other" };
        foreach (var header in new[] { Header, second })
        {
            journal.Write("session", header with { Seq = null }, "secret words", DeliveryState.Enqueued);
            journal.Write("session", header, "secret words", DeliveryState.Handoff);
        }
        string Frame(DeliveryHeader h) => DeliveryEnvelope.Format(h, "secret words");
        int Count(string turn) => DeliveryEnvelope.Parse("session", turn, journal.VerifyHandoff).Count(e => e.Header is not null);
        Assert.Equal(2, Count(Frame(Header) + "  " + Frame(second)));
        Assert.Equal(0, Count(Frame(Header with { From = "owner:forged" }) + "  " + Frame(second)));
        Assert.Equal(1, Count(Frame(Header) + "  " + Frame(second with { From = "owner:forged" })));
        Assert.Equal(0, Count("prefix " + Frame(Header) + "  " + Frame(second)));
    }

    [Fact]
    public void A_transcript_emoji_cannot_alias_a_handed_off_replacement_character()
    {
        var prepared = DeliveryEnvelope.Prepare(Header, "\uFFFD");
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), _ => { }, _ => { });
        journal.Write("session", prepared.Header with { Seq = null }, prepared.Body, DeliveryState.Enqueued);
        journal.Write("session", prepared.Header, prepared.Body, DeliveryState.Handoff);
        var frame = DeliveryEnvelope.Format(prepared.Header, prepared.Body);
        Assert.Equal(prepared.Header,
            Assert.Single(DeliveryEnvelope.Parse("session", frame, journal.VerifyHandoff)).Header);
        var forged = frame[..^prepared.Body.Length] + "\U0001F600";
        var entry = Assert.Single(DeliveryEnvelope.Parse("session", forged, journal.VerifyHandoff));
        Assert.Null(entry.Header);
        Assert.Equal(forged, entry.Text);
        Assert.True(journal.VerifyHandoff("session", prepared.Header, prepared.Body));
    }

    [Theory]
    [InlineData("\uFFFD")]
    [InlineData("\U0001F600")]
    [InlineData("h\u00E9llo \U0001F44D")]
    public void Valid_Unicode_bodies_verify_through_the_real_parser(string body)
    {
        var prepared = DeliveryEnvelope.Prepare(Header, body);
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), _ => { }, _ => { });
        journal.Write("session", prepared.Header, prepared.Body, DeliveryState.Enqueued);
        journal.Write("session", prepared.Header, prepared.Body, DeliveryState.Handoff);
        var entry = Assert.Single(DeliveryEnvelope.Parse("session",
            DeliveryEnvelope.Format(prepared.Header, prepared.Body), journal.VerifyHandoff));
        Assert.Equal(prepared.Header, entry.Header);
        Assert.Equal(prepared.Body, entry.Text);
    }

    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    public void Isolated_surrogates_are_refused_without_losing_the_handoff(int codeUnit)
    {
        var body = ((char)codeUnit).ToString();
        var prepared = DeliveryEnvelope.Prepare(Header, "\uFFFD");
        var logs = new List<string>();
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), _ => { }, logs.Add);
        journal.Write("session", prepared.Header, prepared.Body, DeliveryState.Enqueued);
        journal.Write("session", prepared.Header, prepared.Body, DeliveryState.Handoff);
        Assert.False(journal.VerifyHandoff("session", prepared.Header, body));
        Assert.Single(logs);
        Assert.Equal(DeliveryState.Handoff, journal.State("session", prepared.Header.Id));
        Assert.True(journal.VerifyHandoff("session", prepared.Header, prepared.Body));
    }

    [Fact]
    public void Full_disk_refuses_enqueue_and_permits_no_ack()
    {
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), _ => throw new IOException("full"), _ => { });
        Assert.Throws<IOException>(() => journal.Write("s", Header, "secret words", DeliveryState.Enqueued));
        Assert.Null(journal.State("s", Header.Id));
        Assert.Empty(journal.PendingRecords("s"));
        Assert.Throws<InvalidOperationException>(() => journal.Write("s", Header, "secret words", DeliveryState.Acked));
    }

    [Fact]
    public void Post_key_write_failure_keeps_handoff_unconfirmed_never_acknowledged()
    {
        var lines = new List<byte[]>();
        var logs = new List<string>();
        var fail = false;
        using var journal = new DeliveryJournal(RandomNumberGenerator.GetBytes(32), b =>
        {
            if (fail) { throw new IOException("full"); }
            lines.Add(b);
        }, logs.Add);
        journal.Write("s", Header, "secret words", DeliveryState.Enqueued);
        journal.Write("s", Header, "secret words", DeliveryState.Handoff);
        fail = true;
        Assert.Equal(DeliveryState.Unconfirmed, journal.Write("s", Header, "secret words", DeliveryState.Typed));
        Assert.Equal(DeliveryState.Unconfirmed, journal.State("s", Header.Id));
        Assert.Empty(journal.PendingRecords("s"));
        Assert.Equal(2, lines.Count);
        Assert.Single(logs);
        Assert.Throws<InvalidOperationException>(() => journal.Write("s", Header, "secret words", DeliveryState.Acked));
        Assert.True(journal.VerifyHandoff("s", Header, "secret words"));
        fail = false;
        Assert.Equal(DeliveryState.Unconfirmed, journal.Write("s", Header, "secret words", DeliveryState.Unconfirmed));
        Assert.Equal(DeliveryState.Delivered, journal.Write("s", Header, "secret words", DeliveryState.Delivered));
        Assert.Equal(DeliveryState.Acked, journal.Write("s", Header, "secret words", DeliveryState.Acked));
    }

    [Fact]
    public void Session_pending_index_preserves_lane_entry_order_through_demotion_handoff_drop_and_replay()
    {
        var lines = new List<byte[]>();
        using var journal = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail);
        var first = Header with { Id = "first", Seq = null, Priority = "urgent" };
        var second = Header with { Id = "second", Seq = null };
        var third = Header with { Id = "third", Seq = null };
        void Check(DeliveryJournal current, params string[] ids)
        {
            Assert.Equal(ids, current.PendingRecords("s").Select(r => r.Header.Id));
            Assert.Equal(current.PendingRecords().Where(r => r.Session == "s"), current.PendingRecords("s"));
            Assert.Single(current.PendingRecords("other"));
            Assert.Empty(current.PendingRecords("missing"));
        }
        journal.Write("other", first, "secret words", DeliveryState.Enqueued);
        journal.Write("s", first, "secret words", DeliveryState.Enqueued);
        journal.Write("s", second, "secret words", DeliveryState.Enqueued);
        Check(journal, "first", "second");
        first = first with { Priority = "normal" };
        journal.Write("s", first, "secret words", DeliveryState.Demoted, reason: "expired");
        Check(journal, "second", "first");
        var replayLogs = new List<string>();
        using (var replay = new DeliveryJournal(new byte[32], _ => { }, replayLogs.Add,
            lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!)))
        { Check(replay, "second", "first"); }
        var summary = Assert.Single(replayLogs);
        Assert.Contains("enqueued=3", summary);
        Assert.Contains("demoted=1", summary);
        Assert.Contains("body unavailable=0;", summary);
        journal.ReserveHandoff("s", second, "secret words", 'q');
        Check(journal, "first");
        journal.Write("s", third, "secret words", DeliveryState.Enqueued);
        journal.Write("s", first, "secret words", DeliveryState.Dropped);
        Check(journal, "third");
        journal.Write("s", third, "secret words", DeliveryState.Dropped);
        Check(journal);
        journal.Write("s", Header with { Id = "later" }, "secret words", DeliveryState.Enqueued);
        Check(journal, "later");
    }

    [Fact]
    public void Journal_is_beside_diagnostics_and_reopens_its_DPAPI_key_without_replacement()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var diagnostics = Path.Combine(folder, "diagnostics.jsonl");
        using (var journal = new DeliveryJournal(diagnostics, _ => { }))
        {
            journal.Write("s", Header, "secret words", DeliveryState.Enqueued);
        }
        using (var reopened = new DeliveryJournal(diagnostics, _ => { }))
        {
            reopened.Write("s", Header, "secret words", DeliveryState.Dropped);
        }
        var lines = File.ReadAllLines(Path.Combine(folder, "delivery.jsonl"));
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line => Assert.DoesNotContain("secret words", line));
    }

    [Fact]
    public void A_damaged_DPAPI_key_is_refused_not_regenerated()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(folder);
        var key = Path.Combine(folder, "delivery.key");
        File.WriteAllBytes(key, [1, 2, 3]);
        Assert.Throws<CryptographicException>(() => new DeliveryJournal(Path.Combine(folder, "diagnostics.jsonl"), _ => { }));
        Assert.Equal(3, new FileInfo(key).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_drop_requires_a_matching_durable_enqueue(bool enqueued)
    {
        var lines = new List<byte[]>();
        using var journal = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail);
        if (enqueued) { journal.Write("s", Header, "secret words", DeliveryState.Enqueued); }
        var count = lines.Count;
        var offered = enqueued ? Header with { From = "agent:other" } : Header;
        Assert.Throws<InvalidOperationException>(() => journal.Write("s", offered, "secret words", DeliveryState.Dropped));
        Assert.Equal(count, lines.Count);
        Assert.Equal(enqueued ? DeliveryState.Enqueued : (DeliveryState?)null, journal.State("s", Header.Id));
        if (!enqueued) { return; }
        Assert.Throws<InvalidOperationException>(() => journal.Write("s", Header, "changed body", DeliveryState.Dropped));
        Assert.Equal(count, lines.Count);
        Assert.Equal(DeliveryState.Dropped, journal.Write("s", Header, "secret words", DeliveryState.Dropped));
    }

    [Theory]
    [InlineData(DeliveryState.Handoff, DeliveryState.Dropped)]
    [InlineData(DeliveryState.Delivered, DeliveryState.Typed)]
    [InlineData(DeliveryState.Delivered, DeliveryState.Unconfirmed)]
    [InlineData(DeliveryState.Acked, DeliveryState.Dropped)]
    [InlineData(DeliveryState.Acked, DeliveryState.Typed)]
    [InlineData(DeliveryState.Dropped, DeliveryState.Delivered)]
    [InlineData(DeliveryState.Dropped, DeliveryState.Enqueued)]
    public void Legacy_terminal_history_cannot_regress_or_begin_a_delivery_cycle(DeliveryState prior, DeliveryState next)
    {
        var lines = new List<byte[]>();
        using (var writer = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            writer.Write("s", Header, "", DeliveryState.Enqueued);
            if (prior == DeliveryState.Dropped) { writer.Write("s", Header, "", prior); }
            else
            {
                writer.Write("s", Header, "", DeliveryState.Handoff);
                if (prior is DeliveryState.Delivered or DeliveryState.Acked)
                { writer.Write("s", Header, "", DeliveryState.Delivered); }
                if (prior == DeliveryState.Acked) { writer.Write("s", Header, "", prior); }
            }
        }
        var records = lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!
            with { TerminalHmac = null }).ToArray();
        var appended = new List<byte[]>();
        using var replay = new DeliveryJournal(new byte[32], appended.Add, _ => { }, records);
        var before = replay.State("s", Header.Id);
        Assert.Throws<InvalidOperationException>(() => replay.Write("s", Header, "", next));
        Assert.Equal(before, replay.State("s", Header.Id));
        Assert.Empty(appended);
        Assert.Throws<InvalidOperationException>(() => replay.ReserveHandoff("s", Header, "", 'q'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_key_beside_existing_journal_evidence_fails_closed_without_replacement(bool malformed)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var diagnostics = Path.Combine(folder, "diagnostics.jsonl");
        using (var journal = new DeliveryJournal(diagnostics, _ => { }))
        { journal.Write("s", Header, "secret words", DeliveryState.Enqueued); }
        var file = Path.Combine(folder, "delivery.jsonl");
        if (malformed) { File.WriteAllText(file, "{partial\n"); }
        var evidence = File.ReadAllBytes(file);
        var key = Path.Combine(folder, "delivery.key");
        File.Delete(key);
        var error = Assert.Throws<InvalidDataException>(() => new DeliveryJournal(diagnostics, Assert.Fail));
        Assert.Contains("reason=missingKey", error.Message);
        Assert.False(File.Exists(key));
        Assert.Equal(evidence, File.ReadAllBytes(file));
    }

    [Fact]
    public void An_empty_journal_can_create_a_new_key()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "delivery.jsonl"), "");
        using var journal = new DeliveryJournal(Path.Combine(folder, "diagnostics.jsonl"), Assert.Fail);
        Assert.Equal(DeliveryState.Enqueued, journal.Write("s", Header, "secret words", DeliveryState.Enqueued));
        Assert.True(File.Exists(Path.Combine(folder, "delivery.key")));
    }

    [Fact]
    public void An_incomplete_disk_record_refuses_enqueue_without_appending_over_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var journal = new DeliveryJournal(Path.Combine(folder, "diagnostics.jsonl"), _ => { });
        var file = Path.Combine(folder, "delivery.jsonl");
        File.WriteAllText(file, "{partial");
        Assert.Throws<InvalidDataException>(() => journal.Write("s", Header, "secret words", DeliveryState.Enqueued));
        Assert.Equal("{partial", File.ReadAllText(file));
    }

    // #6403: an append cut by power loss or a full disk was never acknowledged, so reopening drops only it and keeps
    // every complete record; a cut terminal after a handoff leaves the delivery unconfirmed, never dropped or delivered.
    [Theory]
    [InlineData("half")]
    [InlineData("unterminated")]
    [InlineData("zeros")]
    [InlineData("carriage-return")]
    public void A_torn_final_append_is_dropped_on_reopen_and_every_complete_record_is_kept(string tail)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var diagnostics = Path.Combine(folder, "diagnostics.jsonl");
        var file = Path.Combine(folder, "delivery.jsonl");
        using (var journal = new DeliveryJournal(diagnostics, _ => { }))
        {
            journal.Write("s", Header with { Seq = null }, "secret words", DeliveryState.Enqueued);
            journal.Write("s", Header, "secret words", DeliveryState.Handoff);
        }
        var complete = File.ReadAllBytes(file);
        var handoff = File.ReadAllLines(file)[^1].Replace("\"handoff\"", "\"delivered\"", StringComparison.Ordinal);
        var torn = tail switch
        {
            "half" => Encoding.UTF8.GetBytes(handoff[..(handoff.Length / 2)]),
            "unterminated" => Encoding.UTF8.GetBytes(handoff),
            "carriage-return" => Encoding.UTF8.GetBytes("{partial\rmore"),
            _ => new byte[512],
        };
        File.WriteAllBytes(file, [.. complete, .. torn]);
        var log = new List<string>();
        using (var reopened = new DeliveryJournal(diagnostics, log.Add))
        {
            Assert.Equal(DeliveryState.Unconfirmed, reopened.State("s", Header.Id));
            Assert.Equal(complete, File.ReadAllBytes(file));
            Assert.Contains(log, l => l.Contains($"torn tail dropped (bytes={torn.Length})", StringComparison.Ordinal));
            Assert.Equal(DeliveryState.Enqueued, reopened.Write("s", Header with { Id = "next", Seq = null }, "more words", DeliveryState.Enqueued));
        }
        var reopenLog = new List<string>();
        using var again = new DeliveryJournal(diagnostics, reopenLog.Add);
        Assert.NotNull(again.State("s", "next"));
        Assert.Equal(3, File.ReadAllLines(file).Length);
        Assert.DoesNotContain(reopenLog, l => l.Contains("torn tail", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("interior")]
    [InlineData("interior-and-torn")]
    [InlineData("oversized")]
    [InlineData("replay-refused-and-torn")]
    public void Damage_that_is_not_one_cut_record_still_refuses_and_changes_nothing(string damage)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var diagnostics = Path.Combine(folder, "diagnostics.jsonl");
        var file = Path.Combine(folder, "delivery.jsonl");
        using (var journal = new DeliveryJournal(diagnostics, _ => { }))
        { journal.Write("s", Header, "secret words", DeliveryState.Enqueued); }
        var line = File.ReadAllText(file);
        File.WriteAllText(file, damage switch
        {
            "interior" => "{partial\n" + line,
            "interior-and-torn" => "{partial\n" + line + "{\"torn\":",
            // Every line parses, but replay refuses the record: the tail must still be there for review.
            "replay-refused-and-torn" => line.Replace("\"enqueued\"", "\"bogus\"", StringComparison.Ordinal) + "{\"torn\":",
            _ => line + new string('x', 64 * 1024 + 1),
        });
        var evidence = File.ReadAllBytes(file);
        Assert.ThrowsAny<Exception>(() => new DeliveryJournal(diagnostics, _ => { }));
        Assert.Equal(evidence, File.ReadAllBytes(file));
    }
}
