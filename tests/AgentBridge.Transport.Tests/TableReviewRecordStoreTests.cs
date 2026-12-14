using AgentBridge.Relay;
using Xunit;
using static AgentBridge.Relay.TableReviewRecordStore;

namespace AgentBridge.Transport.Tests;

// S2 (f-chain gap slices; Eng ruling Dec 14): durable review records in their own table, one per (repository, PR, exact head,
// family), claimed by compare-and-swap with a lease and written once by the live claim's holder.
public sealed class TableReviewRecordStoreTests
{
    const string Account = "account-a", Repo = "danswett/agent-bridge", A = "device-a/reader-1", B = "device-b/reader-2";
    static readonly string Head = new('a', 40), Next = new('b', 40);
    static readonly Key Gpt = new(Repo, 7278, Head, "gpt"), Claude = new(Repo, 7278, Head, "claude");
    readonly RoleSeatTestTable table = new();
    readonly TableReviewRecordStore store;

    public TableReviewRecordStoreTests() => store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));

    Task<ReviewResult> Claim(Key key, string holder) => store.ClaimAsync(Account, key, holder, "reader-session", "gpt-6.1-sol");

    [Fact]
    public async Task One_reader_claims_a_family_at_a_head_until_its_lease_ends_and_only_it_writes_the_verdict_once()
    {
        Assert.Null((await Claim(Gpt, A)).Error);
        Assert.Equal("held", (await Claim(Gpt, B)).Error);
        Assert.Null((await Claim(Claude, B)).Error); // another family is its own record
        Assert.Equal("stale", (await store.WriteVerdictAsync(Account, Gpt, B, "CLEAN", null)).Error);

        // The holder renews; once the lease has lapsed by store time, another reader may claim it.
        table.Now += Lease - TimeSpan.FromMinutes(1);
        Assert.Null((await Claim(Gpt, A)).Error);
        table.Now += Lease - TimeSpan.FromMinutes(1);
        Assert.Equal("held", (await Claim(Gpt, B)).Error);
        table.Now += TimeSpan.FromMinutes(2);
        Assert.Null((await Claim(Gpt, B)).Error);
        Assert.Equal("stale", (await store.WriteVerdictAsync(Account, Gpt, A, "CLEAN", null)).Error);

        var written = await store.WriteVerdictAsync(Account, Gpt, B, "NOT CLEAN", "P1: seat-end needs the published session.");
        Assert.Equal(("NOT CLEAN", B, "reader-session", "gpt-6.1-sol"), (written.Record!.Verdict, written.Record.Writer, written.Record.ReaderSession, written.Record.Model));
        Assert.Equal("final", (await store.WriteVerdictAsync(Account, Gpt, B, "CLEAN", null)).Error);
        Assert.Equal("final", (await Claim(Gpt, A)).Error);

        // Bound to the exact head: a new head is a fresh record, and a read shows each family at one head only.
        Assert.Null((await Claim(Gpt with { Head = Next }, A)).Error);
        var read = await store.ReadAsync(Account, Repo, 7278, Head);
        Assert.Equal([("claude", null, false), ("gpt", "NOT CLEAN", false)], // claude's claim has lapsed by now
            read.Records!.Select(r => (r.Key.Family, r.Verdict, r.Claimed(table.Now))));
    }

    // Review: an expiry seen by a read or a refusal is committed, so a store clock that steps back cannot revive the holder.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lapse_once_seen_stays_lapsed_when_the_store_clock_steps_back(bool byRead)
    {
        Assert.Null((await Claim(Gpt, A)).Error);
        table.Now += Lease + TimeSpan.FromMinutes(1);
        if (byRead) { Assert.False((await store.ReadAsync(Account, Repo, 7278, Head)).Records!.Single().Claimed(table.Now)); }
        else { Assert.Equal("stale", (await store.WriteVerdictAsync(Account, Gpt, B, "CLEAN", null)).Error); }
        table.Now -= TimeSpan.FromMinutes(2);
        Assert.Equal("stale", (await store.WriteVerdictAsync(Account, Gpt, A, "CLEAN", null)).Error);
    }

    // The two families' reads stay independent: a reader holding one family at a head cannot claim the other.
    [Fact]
    public async Task A_reader_holding_one_family_cannot_claim_the_other_at_that_head()
    {
        Assert.Null((await Claim(Gpt, A)).Error);
        Assert.Equal("conflict", (await Claim(Claude, A)).Error);
        Assert.Null((await Claim(Claude with { Head = Next }, A)).Error); // another head is another review
        Assert.Null((await Claim(Claude, B)).Error);
    }

    [Fact]
    public async Task A_release_frees_the_claim_and_bad_input_or_a_refused_caller_writes_nothing()
    {
        Assert.Null((await Claim(Gpt, A)).Error);
        Assert.Equal("stale", (await store.ReleaseAsync(Account, Gpt, B)).Error);
        Assert.Null((await store.ReleaseAsync(Account, Gpt, A)).Error);
        Assert.Null((await Claim(Gpt, B)).Error);

        Assert.Equal("bad-request", (await store.WriteVerdictAsync(Account, Gpt, B, "FULL CLEAN", null)).Error);
        Assert.Equal("bad-request", (await store.WriteVerdictAsync(Account, Gpt, B, "CLEAN", new string('x', MaxSummary + 1))).Error);
        Assert.Equal("bad-request", (await Claim(Gpt with { Head = Head.ToUpperInvariant() }, A)).Error);
        Assert.Equal("bad-request", (await Claim(Gpt with { Repository = "no-slash" }, A)).Error);
        // Kill and revocation reach the store as the authorized callback, asked inside every fenced attempt.
        Assert.Equal("not-allowed", (await store.WriteVerdictAsync(Account, Gpt, B, "CLEAN", null, _ => Task.FromResult(false))).Error);
        Assert.Equal("not-allowed", (await store.ClaimAsync(Account, Claude, A, "s", "m", _ => Task.FromResult(false))).Error);
        Assert.Null((await store.ReadAsync(Account, Repo, 7278, Head)).Records!.Single().Verdict);
    }

    [Fact]
    public async Task A_head_takes_a_bounded_number_of_families_and_an_unreadable_record_is_unavailable()
    {
        for (var i = 0; i < MaxFamilies; i++) { Assert.Null((await Claim(Gpt with { Family = $"f{i}" }, $"device/reader-{i}")).Error); }
        Assert.Equal("too-many", (await Claim(Gpt, A)).Error);
        // A final record whose verdict is outside the vocabulary.
        Assert.Null((await store.WriteVerdictAsync(Account, Gpt with { Family = "f0" }, "device/reader-0", "CLEAN", null)).Error);
        var row = table.Rows.Single(r => r.Value.GetString("verdict") is not null).Value;
        row["verdict"] = "MAYBE";
        Assert.Equal("unavailable", (await store.ReadAsync(Account, Repo, 7278, Head)).Error);
    }
    // Retention: a record goes RecordRetention after its verdict, or after its last change with none; a needed marker once it
    // expires. A live claim is never pruned, and a row retention cannot age is kept.
    [Fact]
    public async Task Retention_deletes_old_records_and_expired_markers_and_keeps_everything_younger_or_live()
    {
        Assert.Null((await Claim(Gpt, A)).Error);
        Assert.Null((await store.WriteVerdictAsync(Account, Gpt, A, "NOT CLEAN", "P1")).Error);
        Assert.Null((await Claim(Claude, B)).Error);                       // never written, lease lapses
        Assert.Null(await store.MarkNeededAsync(Account, Repo, 7278, Head));
        table.Now += RecordRetention - TimeSpan.FromMinutes(1);
        var young = new Key(Repo, 7279, Next, "gpt");
        Assert.Null((await Claim(young, A)).Error);                        // live claim, changed just now
        Assert.Null(await store.MarkNeededAsync(Account, Repo, 7279, Next)); // a marker not yet expired
        // A live lease keeps a row whatever its change time says.
        table.Rows.Values.Single(e => e.GetInt32("pr") == 7279 && e.GetString("family") == "gpt")["changedAt"] = table.Now - RecordRetention * 2;
        Assert.Equal(1, await store.PruneAsync(Account));                  // only the expired marker so far
        Assert.Equal(2, (await store.ReadAsync(Account, Repo, 7278, Head)).Records!.Count);

        table.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(2, await store.PruneAsync(Account));                  // both old records of the old head
        Assert.Empty((await store.ReadAsync(Account, Repo, 7278, Head)).Records!);
        Assert.Single((await store.ReadAsync(Account, Repo, 7279, Next)).Records!);
        Assert.Equal(0, await store.PruneAsync(Account));

        var row = table.Rows.Values.Single(e => e.GetString("family") == "gpt" && e.GetInt32("pr") == 7279);
        row.Remove("changedAt");
        table.Now += RecordRetention * 2;
        Assert.Equal(1, await store.PruneAsync(Account));                  // the now-expired marker; with no time to age it by, the row stays
        Assert.Contains(table.Rows.Values, e => e.GetInt32("pr") == 7279 && e.GetString("family") == "gpt");
    }

    [Fact]
    public async Task One_pass_deletes_at_most_a_batch_and_a_relay_starts_one_pass_an_hour_per_account()
    {
        for (var pr = 1; pr <= 9; pr++)
        {
            for (var f = 0; f < MaxFamilies; f++) { Assert.Null((await Claim(new Key(Repo, pr, Head, $"f{f}"), $"device/reader-{pr}-{f}")).Error); }
        }
        table.Now += RecordRetention + Lease;
        Assert.Equal(PruneBatch, await store.PruneAsync(Account));
        Assert.Equal(9 * MaxFamilies - PruneBatch, await store.PruneAsync(Account));

        Assert.True(store.PruneDue(Account, 0));
        Assert.False(store.PruneDue(Account, (long)PruneEvery.TotalMilliseconds - 1));
        Assert.True(store.PruneDue("account-b", 1));
        Assert.True(store.PruneDue(Account, (long)PruneEvery.TotalMilliseconds));
    }
}

// gpt #7379 P1: the account kill lives on the seat fence, and review writes commit on their own table's fence. The kill is mirrored
// onto the review fence before it completes, and the review fence refuses row writes while it says killed, in each attempt.
public sealed class ReviewRecordKillFenceTests
{
    const string Account = "account-a", Reader = "device-a/reader-1";
    static readonly Key Gpt = new("danswett/agent-bridge", 7278, new('a', 40), "gpt");
    readonly RoleSeatTestTable seatTable = new(), reviewTable = new();
    readonly TableRoleSeatStore seats;
    readonly TableReviewRecordStore reviews;

    public ReviewRecordKillFenceTests()
    {
        seats = new(new RoleSeatFence(seatTable, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        reviews = new(new RoleSeatFence(reviewTable, [.. Enumerable.Range(2, 32).Select(i => (byte)i)]) { RefuseKilled = true });
        seats.AuthorityChanged = (account, ct) => RoleSeatBackend.MirrorAsync(seats, reviews, account, ct);
    }

    [Fact]
    public async Task A_kill_completed_between_a_writes_authorization_and_its_commit_refuses_the_write()
    {
        Assert.Null((await reviews.ClaimAsync(Account, Gpt, Reader, "reader-session", "gpt-6.1-sol")).Error);
        string? killed = "not run";
        reviewTable.BeforeSubmit = async () => killed = (await seats.KillAsync(Account, "host-a", 1)).Error;

        Assert.Equal("not-allowed", (await reviews.WriteVerdictAsync(Account, Gpt, Reader, "CLEAN", null)).Error);
        Assert.Null(killed);
        Assert.False((await reviews.ReadAsync(Account, Gpt.Repository, Gpt.Pr, Gpt.Head)).Records!.Single().Final);
        Assert.Equal("not-allowed", (await reviews.ClaimAsync(Account, Gpt with { Family = "claude" }, "device-b/reader-2", "s", "m")).Error);

        // A person's unkill is mirrored too, and review writes resume.
        Assert.Null((await seats.UnkillAsync(Account)).Error);
        Assert.Null((await reviews.WriteVerdictAsync(Account, Gpt, Reader, "CLEAN", null)).Error);
    }

    // gpt #7288 P1: a host revocation completed between a write's admission check and its commit is ordered against the review fence
    // too (the authority version is mirrored), so the write loses its CAS, re-checks admission and is refused.
    [Fact]
    public async Task A_revocation_completed_between_a_writes_authorization_and_its_commit_refuses_the_write()
    {
        var admitted = true;
        Task<bool> Admitted(CancellationToken _) => Task.FromResult(admitted);
        Assert.Null((await reviews.ClaimAsync(Account, Gpt, Reader, "reader-session", "gpt-6.1-sol", Admitted)).Error);
        string? revoked = "not run";
        reviewTable.BeforeSubmit = async () => { admitted = false; revoked = (await seats.RevokeHostAsync(Account, "device-a")).Error; };

        Assert.Equal("not-allowed", (await reviews.WriteVerdictAsync(Account, Gpt, Reader, "CLEAN", null, Admitted)).Error);
        Assert.Null(revoked);
        Assert.False((await reviews.ReadAsync(Account, Gpt.Repository, Gpt.Pr, Gpt.Head)).Records!.Single().Final);
    }

    [Fact]
    public async Task Mirrors_that_cross_settle_on_the_latest_kill_state_and_a_failed_mirror_fails_the_kill()
    {
        Assert.True(await reviews.MirrorAuthorityAsync(Account, true, 2));
        Assert.True(await reviews.MirrorAuthorityAsync(Account, false, 1));                  // older: ignored
        Assert.Equal("not-allowed", (await reviews.ClaimAsync(Account, Gpt, Reader, "reader-session", "gpt-6.1-sol")).Error);

        var other = new ReviewRecordKillFenceTests();
        other.seats.AuthorityChanged = (_, _) => Task.FromResult(false);
        Assert.Equal("unavailable", (await other.seats.KillAsync(Account, "host-a", 1)).Error);
        other.seats.AuthorityChanged = (account, ct) => RoleSeatBackend.MirrorAsync(other.seats, other.reviews, account, ct);
        Assert.Null((await other.seats.KillAsync(Account, "host-a", 1)).Error);       // the retry is a no-op on seats and mirrors
        Assert.Equal("not-allowed", (await other.reviews.ClaimAsync(Account, Gpt, Reader, "reader-session", "gpt-6.1-sol")).Error);
    }
}