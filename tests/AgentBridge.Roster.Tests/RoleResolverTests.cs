using AgentBridge.Roster;

public class RoleResolverTests
{
    static readonly RoleId Role = RoleId.Parse("6f1c2a4e-3b5d-4c7e-9f80-1a2b3c4d5e6f", "role");
    static readonly RoleId OtherRole = RoleId.Parse("ef26d292-4c74-4b6e-a113-63efa70f0b40", "other role");
    static readonly SessionId Session = SessionId.Parse("0f8fad5b-d9cb-469f-a165-70867728950e", "session");
    static readonly SessionId OtherSession = SessionId.Parse("3a565bee-a4d5-4f78-9a5f-f33bedf3c748", "other session");
    static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddSeconds(1000);

    static LocalRoleEvidence Claim() => new(Role, Session, RoleEvidenceSource.Person,
        Now.AddSeconds(-1), Now.AddMinutes(1), false);

    static RoleResolveResult Resolve(params LocalRoleEvidence[] entries) =>
        RoleResolver.Resolve(Role, new FakeEvidence(entries), new FakeClock(Now));

    static void Refused(RoleResolveRefusal expected, RoleResolveResult result) =>
        Assert.Equal(expected, Assert.IsType<RoleResolveResult.Refused>(result).Reason);

    [Theory]
    [InlineData(RoleEvidenceSource.Person)]
    [InlineData(RoleEvidenceSource.Host)]
    public void A_fresh_host_observed_assignment_returns_the_exact_holder_not_the_role(RoleEvidenceSource source)
    {
        var result = Resolve(Claim() with { Source = source });
        Assert.Equal(Session, Assert.IsType<RoleResolveResult.Holder>(result).SessionId);
    }

    [Fact]
    public void An_unrelated_seat_cannot_supply_or_conflict_with_the_requested_holder()
    {
        var other = Claim() with { RoleId = OtherRole, HolderSessionId = OtherSession };
        Refused(RoleResolveRefusal.UnknownRole, Resolve(other));
        Assert.Equal(Session, Assert.IsType<RoleResolveResult.Holder>(Resolve(other, Claim())).SessionId);
    }

    [Fact]
    public void An_absent_role_and_a_known_vacant_role_have_distinct_refusals()
    {
        Refused(RoleResolveRefusal.UnknownRole, Resolve());
        Refused(RoleResolveRefusal.NoHolder, Resolve(Claim() with { HolderSessionId = null }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_holders_refuse_in_either_order_even_when_one_is_ended(bool reverse)
    {
        var second = Claim() with { HolderSessionId = OtherSession, HolderEnded = true };
        Refused(RoleResolveRefusal.Ambiguous, reverse ? Resolve(second, Claim()) : Resolve(Claim(), second));
    }

    [Fact]
    public void Duplicate_or_vacant_conflicting_records_are_not_arbitrarily_selected()
    {
        Refused(RoleResolveRefusal.Ambiguous, Resolve(Claim(), Claim()));
        Refused(RoleResolveRefusal.Ambiguous, Resolve(Claim(), Claim() with { HolderSessionId = null }));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("session")]
    [InlineData("invalid-interval")]
    public void Conflicting_evidence_is_not_discarded_for_freshness_or_trust(string kind)
    {
        var second = Claim() with { HolderSessionId = OtherSession };
        second = kind switch
        {
            "stale" => second with { ObservedAt = Now.AddSeconds(-60) },
            "expired" => second with { ExpiresAt = Now },
            "future" => second with { ObservedAt = Now.AddSeconds(1) },
            "session" => second with { Source = RoleEvidenceSource.Session },
            "invalid-interval" => second with { ExpiresAt = second.ObservedAt },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        Refused(RoleResolveRefusal.Ambiguous, Resolve(Claim(), second));
        Refused(RoleResolveRefusal.Ambiguous, Resolve(second, Claim()));
    }

    [Theory]
    [InlineData(RoleEvidenceSource.Unknown)]
    [InlineData(RoleEvidenceSource.Session)]
    [InlineData((RoleEvidenceSource)99)]
    public void A_session_claim_or_unknown_origin_never_appoints_a_holder(RoleEvidenceSource source) =>
        Refused(RoleResolveRefusal.UntrustedEvidence, Resolve(Claim() with { Source = source }));

    [Fact]
    public void A_confirmed_ended_holder_is_not_a_live_target() =>
        Refused(RoleResolveRefusal.HolderEnded, Resolve(Claim() with { HolderEnded = true }));

    [Fact]
    public void Unknown_liveness_is_not_assumed_to_be_live() =>
        Refused(RoleResolveRefusal.HolderStale, Resolve(Claim() with { HolderEnded = null }));

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void Evidence_at_or_past_its_expiry_refuses(int expirySeconds) =>
        Refused(RoleResolveRefusal.HolderStale,
            Resolve(Claim() with { ObservedAt = Now.AddSeconds(-2), ExpiresAt = Now.AddSeconds(expirySeconds) }));

    [Theory]
    [InlineData(60)]
    [InlineData(61)]
    public void The_binding_must_be_reobserved_within_sixty_seconds(int ageSeconds) =>
        Refused(RoleResolveRefusal.HolderStale,
            Resolve(Claim() with { ObservedAt = Now.AddSeconds(-ageSeconds), ExpiresAt = Now.AddHours(1) }));

    [Fact]
    public void Freshness_is_evaluated_against_the_injected_clock_without_renewing_the_observation()
    {
        var clock = new FakeClock(Now);
        var evidence = new FakeEvidence([Claim() with { ObservedAt = Now, ExpiresAt = Now.AddMinutes(2) }]);
        clock.Now = Now.AddSeconds(59);
        Assert.IsType<RoleResolveResult.Holder>(RoleResolver.Resolve(Role, evidence, clock));
        clock.Now = Now.AddSeconds(60);
        Refused(RoleResolveRefusal.HolderStale, RoleResolver.Resolve(Role, evidence, clock));
        Assert.Equal(Now, evidence.Entries[0].ObservedAt);
    }

    [Fact]
    public void A_clock_before_the_observation_cannot_qualify_the_holder() =>
        Refused(RoleResolveRefusal.HolderStale, Resolve(Claim() with { ObservedAt = Now.AddSeconds(1) }));

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void An_empty_or_reversed_observation_interval_is_invalid(int durationSeconds) =>
        Refused(RoleResolveRefusal.InvalidEvidence, Resolve(Claim() with
        {
            ExpiresAt = Claim().ObservedAt.AddSeconds(durationSeconds)
        }));

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData("0F8FAD5B-D9CB-469F-A165-70867728950E")]
    [InlineData("0f8fad5b-d9cb-369f-a165-70867728950e")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Directly_constructed_invalid_session_ids_do_not_bypass_the_existing_parser(string? value) =>
        Refused(RoleResolveRefusal.InvalidEvidence,
            Resolve(Claim() with { HolderSessionId = new SessionId(value!) }));

    [Fact]
    public void Copying_the_role_guid_into_the_session_field_is_refused() =>
        Refused(RoleResolveRefusal.InvalidEvidence,
            Resolve(Claim() with { HolderSessionId = new SessionId(Role.Value) }));

    [Theory]
    [InlineData(null)]
    [InlineData("SG Lead")]
    [InlineData("6F1C2A4E-3B5D-4C7E-9F80-1A2B3C4D5E6F")]
    public void Invalid_requested_role_ids_are_unknown_not_session_addresses(string? value) =>
        Refused(RoleResolveRefusal.UnknownRole, RoleResolver.Resolve(
            new RoleId(value!), new FakeEvidence([Claim()]), new FakeClock(Now)));

    sealed class FakeEvidence(LocalRoleEvidence[] entries) : ILocalRoleEvidence
    {
        public IReadOnlyList<LocalRoleEvidence> Entries { get; } = Array.AsReadOnly(entries);
        public IReadOnlyList<LocalRoleEvidence> Read() => Entries;
    }

    sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
