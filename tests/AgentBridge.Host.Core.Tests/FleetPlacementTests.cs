using AgentBridge.Host.Core.Load;
using Xunit;

public class FleetPlacementTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);
    static readonly FleetLoadLimits Limits = new(75, 9830, 2, 30, true);

    static FleetPlacementCandidate Candidate(string id = "opaque-id") => new(id,
        new(1, "display-only", Now, 20, null, 4, null, 2, null, 1, null),
        new(id, Now, true, true, false, true, true));

    static FleetPlacementRecommendation Pick(params FleetPlacementCandidate[] candidates) =>
        FleetPlacement.Recommend(candidates, true, Limits, Now);

    [Fact]
    public void Identity_is_exact_and_never_resolved_from_the_display_machine()
    {
        var a = Candidate("id-A");
        var b = Candidate("id-a");
        Assert.Equal("id-A", Pick(b, a).DeviceId);
        Assert.Equal("id-A", Pick(a with { Load = a.Load! with { Machine = "id-a" } }, b).DeviceId);
        var mismatch = a with { Eligibility = a.Eligibility! with { DeviceId = "id-a" } };
        Assert.Null(Pick(mismatch, b).DeviceId);
        Assert.Null(Pick(a, a, b).DeviceId);
        Assert.Null(Pick(a with { Eligibility = null }, b).DeviceId);
        Assert.Null(Pick(a with { DeviceId = "" }, b).DeviceId);
        Assert.Null(Pick(null!, b).DeviceId);
    }

    [Fact]
    public void Partial_rosters_and_incomplete_identity_evidence_refuse_with_a_reason()
    {
        var a = Candidate();
        var partial = FleetPlacement.Recommend([a], false, Limits, Now);
        Assert.Null(partial.DeviceId);
        Assert.NotEmpty(partial.Reason);
        Assert.Null(Pick(a with { Eligibility = a.Eligibility! with { Complete = false } }, Candidate("other")).DeviceId);
        Assert.Null(Pick().DeviceId);
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    public void Offline_held_or_unproved_eligibility_never_wins(
        bool online, bool held, bool settings, bool workspace)
    {
        var a = Candidate();
        a = a with
        {
            Eligibility = a.Eligibility! with
            {
                Online = online,
                Held = held,
                SettingsEligible = settings,
                WorkspaceEligible = workspace
            }
        };
        Assert.Null(Pick(a).DeviceId);
        Assert.Equal("other", Pick(a, Candidate("other")).DeviceId);
    }

    public static IEnumerable<object?[]> InvalidRankings()
    {
        foreach (double? cpu in new double?[] { null, -1, 101, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            yield return [cpu, 4, 2, 1d];
        foreach (int? cores in new int?[] { null, 0, -1 })
            yield return [20d, cores, 2, 1d];
        foreach (int? sessions in new int?[] { null, -1 })
            yield return [20d, 4, sessions, 1d];
        foreach (double? queue in new double?[] { null, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            yield return [20d, 4, 2, queue];
    }

    [Theory]
    [MemberData(nameof(InvalidRankings))]
    public void Unknown_or_invalid_ranking_data_excludes_only_that_candidate(
        double? cpu, int? cores, int? sessions, double? queue)
    {
        var a = Candidate();
        a = a with
        {
            Load = a.Load! with
            {
                CpuPercent = cpu,
                Cores = cores,
                Sessions = sessions,
                RunQueueAvg = queue
            }
        };
        Assert.Null(Pick(a).DeviceId);
        Assert.Equal("other", Pick(a, Candidate("other")).DeviceId);
        Assert.Null(FleetPlacement.Recommend([a], true, Limits with { NullFails = false }, Now).DeviceId);
    }

    [Fact]
    public void Missing_or_unsupported_load_never_passes_even_when_null_fails_is_off()
    {
        var a = Candidate();
        Assert.Null(FleetPlacement.Recommend([a with { Load = null }], true,
            Limits with { NullFails = false }, Now).DeviceId);
        Assert.Equal("other", Pick(a with { Load = null }, Candidate("other")).DeviceId);
        Assert.Null(Pick(a with { Load = a.Load! with { Version = 2 } }).DeviceId);
    }

    [Theory]
    [InlineData("CpuPercent")]
    [InlineData("Cores")]
    [InlineData("Sessions")]
    public void Absent_required_load_fields_are_unknown_not_zero(string field)
    {
        var a = Candidate();
        var json = System.Text.Json.JsonSerializer.SerializeToNode(a.Load)!.AsObject();
        json.Remove(field);
        var load = System.Text.Json.JsonSerializer.Deserialize<FleetLoadRecord>(json.ToJsonString());
        Assert.Null(Pick(a with { Load = load }).DeviceId);
        Assert.Equal("other", Pick(a with { Load = load }, Candidate("other")).DeviceId);
    }

    [Theory]
    [InlineData(-300000000L, true)]
    [InlineData(-300000001L, false)]
    [InlineData(0L, true)]
    [InlineData(1L, false)]
    public void Load_and_eligibility_share_the_exact_freshness_window_with_no_future_tolerance(
        long offsetTicks, bool accepted)
    {
        var a = Candidate();
        var stamp = Now.AddTicks(offsetTicks);
        var load = Pick(a with { Load = a.Load! with { ObservedAt = stamp } });
        var eligibility = Pick(a with { Eligibility = a.Eligibility! with { ObservedAt = stamp } });
        Assert.Equal(accepted, load.DeviceId is not null);
        Assert.Equal(accepted, eligibility.DeviceId is not null);
    }

    [Fact]
    public void Only_the_positive_caller_supplied_max_age_is_reused_from_generic_limits()
    {
        var a = Candidate();
        a = a with
        {
            Load = a.Load! with
            {
                ObservedAt = Now.AddSeconds(-31),
                CpuPercent = 100,
                AvailableMemoryMiB = 0,
                RunQueueAvg = 4
            }
        };
        Assert.Null(Pick(a).DeviceId);
        var limits = Limits with
        {
            MaxAgeSeconds = 31,
            MaxCpuPercent = 1,
            MinAvailableMemoryMiB = long.MaxValue,
            MaxRunQueuePerCore = 0
        };
        Assert.Equal(a.DeviceId, FleetPlacement.Recommend([a], true, limits, Now).DeviceId);
        Assert.Null(FleetPlacement.Recommend([Candidate()], true, limits with { MaxAgeSeconds = 0 }, Now).DeviceId);
        Assert.Null(FleetPlacement.Recommend([Candidate()], true, limits with { MaxAgeSeconds = -1 }, Now).DeviceId);
    }

    [Theory]
    [InlineData(4d, true)]
    [InlineData(4.000001, false)]
    [InlineData(0d, true)]
    public void Full_means_queue_average_strictly_greater_than_one_per_logical_core(double queue, bool accepted)
    {
        var a = Candidate();
        Assert.Equal(accepted, Pick(a with { Load = a.Load! with { RunQueueAvg = queue } }).DeviceId is not null);
    }

    [Fact]
    public void Ranking_is_queue_per_core_then_cpu_then_sessions_then_ordinal_id_regardless_of_input_order()
    {
        var a = Candidate("z");
        var b = Candidate("a");
        var queueWinner = a with { Load = a.Load! with { Cores = 8, CpuPercent = 100, Sessions = 99 } };
        Assert.Equal("z", Pick(b, queueWinner).DeviceId);
        var cpuWinner = a with { Load = a.Load! with { CpuPercent = 0, Sessions = 99 } };
        Assert.Equal("z", Pick(b, cpuWinner).DeviceId);
        var sessionWinner = a with { Load = a.Load! with { Sessions = 0 } };
        Assert.Equal("z", Pick(b, sessionWinner).DeviceId);
        Assert.Equal("a", Pick(a, b).DeviceId);
        Assert.Equal("a", Pick(b, a).DeviceId);
        var equalRatio = a with { Load = a.Load! with { Cores = 8, RunQueueAvg = 2 } };
        Assert.Equal("a", Pick(equalRatio, b).DeviceId);
    }
}
