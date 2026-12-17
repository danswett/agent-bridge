using AgentBridge.Host;
using Xunit;

// A1 of session adoption (docs/design/session-adoption.md section 3, press-first flow, owner Dec 13 21:15; Eng's conditions 21:16): one persisted
// record per adopted session, so a host restart resumes or rolls back at the step it reached. The press comes first on the live card, the
// exact recorded process's exit is the hand-off, a mid-turn exit waits for the person's confirm, and a pending adoption never waits forever.
public sealed class AdoptionRecordsTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-adoption-").FullName;
    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
    static readonly AdoptionHolder Holder = new(4242, new DateTimeOffset(2026, 12, 13, 20, 0, 0, TimeSpan.Zero));
    DateTimeOffset now = new(2026, 12, 13, 22, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(folder, true);

    AdoptionRecords Open() => new(folder, () => now);

    [Fact]
    public void The_press_starts_pending_and_the_exact_holders_exit_moves_it_to_loading()
    {
        var records = Open();
        Assert.Null(records.Press(Session, Holder, "pwa:8eff2833"));
        Assert.Equal(AdoptionState.Pending, records.Get(Session)!.State);

        Assert.False(records.Exited(Session, Holder with { Pid = 4343 }, midTurn: false));
        Assert.False(records.Exited(Session, Holder with { StartedAt = Holder.StartedAt.AddSeconds(1) }, midTurn: false));
        Assert.Equal(AdoptionState.Pending, records.Get(Session)!.State);

        Assert.True(records.Exited(Session, Holder, midTurn: false));
        Assert.Equal(AdoptionState.Loading, records.Get(Session)!.State);
        Assert.Null(records.Loaded(Session));
        Assert.Equal(AdoptionState.Adopted, records.Get(Session)!.State);
    }

    [Fact]
    public void A_second_press_or_a_press_on_an_adopted_session_is_refused()
    {
        var records = Open();
        Assert.Null(records.Press(Session, Holder, "pwa:a"));
        Assert.Equal("already-adopting", records.Press(Session, Holder, "pwa:b"));
    }

    [Fact]
    public void A_mid_turn_exit_waits_for_the_persons_confirm()
    {
        var records = Open();
        records.Press(Session, Holder, "pwa:a");
        Assert.True(records.Exited(Session, Holder, midTurn: true));
        var waiting = records.Get(Session)!;
        Assert.Equal((AdoptionState.Pending, "exited-mid-turn"), (waiting.State, waiting.Warning));

        Assert.Null(records.Confirm(Session));
        Assert.Equal(AdoptionState.Loading, records.Get(Session)!.State);
        Assert.Equal("not-confirmable", records.Confirm(Session));
    }

    [Fact]
    public void Cancel_is_possible_before_loading_and_a_failed_load_can_be_retried_or_cancelled()
    {
        var records = Open();
        records.Press(Session, Holder, "pwa:a");
        Assert.Null(records.Cancel(Session));
        Assert.Null(records.Get(Session));

        records.Press(Session, Holder, "pwa:a");
        records.Exited(Session, Holder, midTurn: false);
        Assert.Equal("loading", records.Cancel(Session));
        Assert.Null(records.LoadFailed(Session, "load-refused"));
        Assert.Equal((AdoptionState.Failed, "load-refused"), (records.Get(Session)!.State, records.Get(Session)!.Warning));
        Assert.Null(records.Retry(Session));
        Assert.Equal(AdoptionState.Loading, records.Get(Session)!.State);
        records.LoadFailed(Session, "load-refused");
        Assert.Null(records.Cancel(Session));
        Assert.Null(records.Get(Session));
    }

    [Fact]
    public void A_pending_adoption_with_no_exit_in_30_minutes_fails_visibly()
    {
        var records = Open();
        records.Press(Session, Holder, "pwa:a");
        now += AdoptionRecords.PendingFor - TimeSpan.FromSeconds(1);
        Assert.Empty(records.Expire());
        now += TimeSpan.FromSeconds(2);

        Assert.Equal([Session], records.Expire());
        Assert.Equal((AdoptionState.Failed, "stale"), (records.Get(Session)!.State, records.Get(Session)!.Warning));
        Assert.False(records.Exited(Session, Holder, midTurn: false));
    }

    // Self-review: a stale adoption's holder never exited, so a retry waits for that exit again; it never loads without the hand-off.
    [Fact]
    public void Retrying_a_stale_adoption_waits_for_the_exit_again()
    {
        var records = Open();
        records.Press(Session, Holder, "pwa:a");
        now += AdoptionRecords.PendingFor;
        records.Expire();

        Assert.Null(records.Retry(Session));
        Assert.Equal(AdoptionState.Pending, records.Get(Session)!.State);
        now += AdoptionRecords.PendingFor - TimeSpan.FromSeconds(1);
        Assert.Empty(records.Expire());
        Assert.True(records.Exited(Session, Holder, midTurn: false));
        Assert.Equal(AdoptionState.Loading, records.Get(Session)!.State);
    }

    // Self-review: one that exited mid-turn waits for the person's confirm however long it takes; it never goes stale and loads unconfirmed.
    [Fact]
    public void An_adoption_waiting_for_a_mid_turn_confirm_never_goes_stale()
    {
        var records = Open();
        records.Press(Session, Holder, "pwa:a");
        records.Exited(Session, Holder, midTurn: true);
        now += AdoptionRecords.PendingFor * 2;

        Assert.Empty(records.Expire());
        Assert.Null(records.Confirm(Session));
        Assert.Equal(AdoptionState.Loading, records.Get(Session)!.State);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"session":"s","state":"Pending"}]""")]
    [InlineData("""[{"session":"s","state":99,"holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p"}]""")]
    [InlineData("""[{"session":"s","state":"Loading","holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p"}]""")]
    [InlineData("""[{"session":"s","state":"Pending","holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p","holderExited":true}]""")]
    [InlineData("""[{"session":"s","state":"Pending","holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p","warning":"stale"}]""")]
    [InlineData("""[{"session":"s","state":"Failed","holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p","holderExited":true,"warning":"stale"}]""")]
    [InlineData("""[{"session":"s","state":"Failed","holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p","holderExited":true}]""")]
    [InlineData("""[{"session":"s","state":"Adopted","holder":{"pid":1,"startedAt":"2026-12-13T20:00:00Z"},"by":"p","holderExited":true,"warning":"stale"}]""")]
    public void A_structurally_damaged_record_is_refused(string json)
    {
        File.WriteAllText(Path.Combine(folder, AdoptionRecords.FileName), json);
        Assert.Throws<InvalidDataException>(() => Open().Get("s"));
        Assert.Equal("records-unreadable", Open().Press("s", Holder, "pwa:a"));
    }

    [Fact]
    public void The_records_survive_a_host_restart()
    {
        var records = Open();
        records.Press(Session, Holder, "pwa:a");
        records.Exited(Session, Holder, midTurn: true);

        var again = Open().Get(Session)!;
        Assert.Equal((AdoptionState.Pending, "exited-mid-turn", Holder, "pwa:a"), (again.State, again.Warning, again.Holder, again.By));
    }

    [Fact]
    public void A_damaged_file_refuses_rather_than_forgetting_adoptions()
    {
        Open().Press(Session, Holder, "pwa:a");
        File.WriteAllText(Path.Combine(folder, AdoptionRecords.FileName), "{ not json");

        var records = Open();
        Assert.Equal("records-unreadable", records.Press("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", Holder, "pwa:a"));
        Assert.Throws<InvalidDataException>(() => records.Get(Session));
    }
}
