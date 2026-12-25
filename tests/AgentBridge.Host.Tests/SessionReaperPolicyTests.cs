using AgentBridge.Host;
using AgentBridge.Host.Reaping;
using Xunit;

public sealed class SessionReaperPolicyTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-18T05:00:00Z");
    const string First = "0000000a-0000-4000-8000-00000000000a", Second = "0000000b-0000-4000-8000-00000000000b";
    internal static ReaperSession Builder(string id = First) => new(id, $"SG Builder {id}", "fixture-vm")
    {
        Role = ReaperRole.Builder, State = "idle", At = Now, IdleSince = Now.AddMinutes(-60),
        RunningTools = 0, AskingQuestion = false, Held = false, Private = false, Keep = false,
        OpenOwnedPr = false, WorkComplete = true,
        Git = new(true, true, true, false, new('a', 40), new('b', 40), 0, 0),
    };
    internal static ReaperSnapshot Snapshot(params ReaperSession[] rows) => new("fixture-vm", Now, true, true, false, rows);
    static IReadOnlyList<ReaperDecision> Plan(params ReaperSession[] rows) => Plan(Snapshot(rows));
    static IReadOnlyList<ReaperDecision> Plan(ReaperSnapshot snapshot) => SessionReaperPolicy.Plan(snapshot, Now, [], [], []);

    [Fact]
    public void Same_name_remote_ancestry_needs_no_tracking_upstream()
    {
        Assert.True(Assert.Single(Plan(Builder())).Eligible);
        Assert.False(Assert.Single(Plan(Builder() with { Git = Builder().Git! with { Contained = false } })).Eligible);
    }

    // #6783: a refusal names the real cause; an error is not reported as a question, and it still keeps the session.
    [Theory]
    [InlineData("errored", null, null, "errored state")]
    [InlineData("idle", null, "error", "agent attention (error)")]
    [InlineData("idle", null, "notresponding", "agent attention (notresponding)")]
    [InlineData("idle", true, "error", "question or unknown question state")]
    [InlineData("idle", null, null, "question or unknown question state")]
    public void An_error_is_refused_as_an_error_not_a_question(string state, bool? asking, string? attention, string reason)
    {
        var decision = Assert.Single(Plan(Builder() with { State = state, AskingQuestion = asking, Attention = attention }));
        Assert.Equal((false, reason), (decision.Eligible, decision.Reason));
    }

    [Theory]
    [InlineData("SG Team Lead")]
    [InlineData("SG Builder KEEP held private")]
    [InlineData("SG Builder 618")]
    [InlineData("SG Reviewer")]
    [InlineData("")]
    public void A_name_never_protects_a_session_or_changes_its_role(string name) =>
        Assert.True(Assert.Single(Plan(Builder() with { Name = name })).Eligible);

    [Theory]
    [InlineData(null)]
    [InlineData((ReaperRole)7)]
    public void A_name_never_grants_a_role_that_is_not_recorded(ReaperRole? role) =>
        Assert.False(Assert.Single(Plan(Builder() with { Name = "SG Builder", Role = role })).Eligible);

    [Fact]
    public void Two_sessions_with_one_name_are_two_sessions() =>
        Assert.All(Plan(Builder() with { Name = "same" }, Builder(Second) with { Name = "same" }), row => Assert.True(row.Eligible));

    [Theory]
    [InlineData("SG Builder 7")]
    [InlineData("0000000a")]
    [InlineData("agent_bridge_0000000a00004000")]
    [InlineData("0000000a00004000800000000000000a")]
    [InlineData(First + " ")]
    public void An_id_that_is_not_a_whole_session_id_is_unknown(string id) =>
        Assert.False(Assert.Single(Plan(Builder(id))).Eligible);

    [Theory]
    [InlineData("target")]
    [InlineData("protected")]
    [InlineData("stops")]
    public void Empty_session_ids_do_not_authorize_reaping(string field)
    {
        var empty = Guid.Empty.ToString("D");
        var snapshot = Snapshot(Builder(field == "target" ? empty : First));
        var decision = Assert.Single(SessionReaperPolicy.Plan(snapshot, Now,
            field == "protected" ? [empty] : [], [], field == "stops" ? [empty] : []));

        Assert.False(decision.Eligible);
        Assert.Equal(field switch
        {
            "protected" => "protected session ids unreadable",
            "stops" => "recorded stop intents unreadable",
            _ => "unknown identity",
        }, decision.Reason);
    }

    [Fact]
    public void One_id_in_two_letter_cases_is_one_session_protected_or_already_stopped()
    {
        var upper = First.ToUpperInvariant();
        Assert.All(Plan(Builder(), Builder(upper) with { Name = "other" }), row => Assert.False(row.Eligible));
        Assert.False(Assert.Single(SessionReaperPolicy.Plan(Snapshot(Builder()), Now, [upper], [], [])).Eligible);
        Assert.False(Assert.Single(SessionReaperPolicy.Plan(Snapshot(Builder()), Now, [], [], [upper])).Eligible);
        Assert.True(Assert.Single(SessionReaperPolicy.Plan(Snapshot(Builder()), Now, [Second], [], [Second])).Eligible);
    }

    [Theory]
    [InlineData("ids absent")]
    [InlineData("ids hold a name")]
    [InlineData("ids hold a node id")]
    [InlineData("ids hold a null")]
    [InlineData("names absent")]
    [InlineData("names listed")]
    [InlineData("stops absent")]
    [InlineData("stops hold a name")]
    public void An_absent_or_unreadable_list_keeps_every_session(string bad)
    {
        string[]? ids = bad switch
        {
            "ids absent" => null, "ids hold a name" => ["SG Builder 7"], "ids hold a node id" => ["agent_bridge_0000000b00004000"],
            "ids hold a null" => [null!], _ => [],
        };
        string[]? names = bad switch { "names absent" => null, "names listed" => ["SG Builder 7"], _ => [] };
        string[]? stops = bad switch { "stops absent" => null, "stops hold a name" => ["SG Builder 7"], _ => [] };
        Assert.False(Assert.Single(SessionReaperPolicy.Plan(Snapshot(Builder()), Now, ids, names, stops)).Eligible);
    }

    [Fact]
    public void Absent_sessions_plan_nothing() => Assert.Empty(Plan(Snapshot() with { Sessions = null! }));

    [Theory]
    [InlineData("tools")]
    [InlineData("question")]
    [InlineData("hold")]
    [InlineData("private")]
    [InlineData("keep")]
    [InlineData("pr")]
    [InlineData("complete")]
    [InlineData("dirty")]
    [InlineData("stash")]
    [InlineData("operation")]
    [InlineData("recent")]
    [InlineData("future")]
    public void Unsafe_or_unknown_facts_are_not_grants(string field)
    {
        var row = Builder();
        row = field switch
        {
            "tools" => row with { RunningTools = null }, "question" => row with { AskingQuestion = true },
            "hold" => row with { Held = null }, "private" => row with { Private = null }, "keep" => row with { Keep = null },
            "pr" => row with { OpenOwnedPr = null }, "complete" => row with { WorkComplete = null },
            "dirty" => row with { Git = row.Git! with { Clean = false } },
            "stash" => row with { Git = row.Git! with { StashCount = 1 } },
            "operation" => row with { Git = row.Git! with { MidOperation = true } },
            "recent" => row with { IdleSince = Now.AddMinutes(-29) },
            _ => row with { At = Now.AddSeconds(1) },
        };
        Assert.False(Assert.Single(Plan(row)).Eligible);
    }

    [Fact]
    public void Unknown_host_stale_discovery_duplicates_and_explicit_protection_stay()
    {
        var snapshot = Snapshot(Builder());
        foreach (var bad in new[] { snapshot with { IsVm = null }, snapshot with { OwnerLaptop = true },
            snapshot with { Complete = false }, snapshot with { At = Now.AddSeconds(-91) } })
            Assert.False(Assert.Single(Plan(bad)).Eligible);
        Assert.All(Plan(Builder(), Builder()), row => Assert.False(row.Eligible));
        Assert.False(Assert.Single(SessionReaperPolicy.Plan(snapshot, Now, [First], [], [])).Eligible);
    }

    [Fact]
    public void Each_machine_keeps_one_local_reviewer_and_requires_an_explicit_verdict()
    {
        var a = Builder() with { Name = "SG Reviewer a", Role = ReaperRole.Reviewer,
            Verdict = ReaperVerdict.Clean, VerdictAt = Now };
        var b = a with { Id = Second, Name = "SG Reviewer b" };
        Assert.Single(Plan(a, b), row => row.Eligible);
        Assert.False(Assert.Single(Plan(a)).Eligible);
        Assert.DoesNotContain(Plan(a, b with { Machine = "elsewhere" }), row => row.Eligible);
        foreach (var bad in new[] { b with { Verdict = null }, b with { Verdict = ReaperVerdict.NotClean, VerdictAt = Now.AddMinutes(-59) } })
            Assert.DoesNotContain(Plan(a, bad), row => row.Eligible);
        Assert.Single(Plan(a, b with { Verdict = ReaperVerdict.NotClean, VerdictAt = Now.AddMinutes(-60) }), row => row.Eligible);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"reaper":{"live":"true"}}""")]
    [InlineData("""{"reaper":{"live":true,"live":false}}""")]
    [InlineData("""{"reaper":{"live":false},"reaper":{"live":true}}""")]
    [InlineData("""{"reaper":{"protectedIds":[null]}}""")]
    public void Absent_or_broken_reaper_config_never_enables_live(string text) =>
        Assert.False(HostSettings.Parse(text, "fixture").Settings.Reaper.Live);

    [Fact]
    public void Typed_private_host_config_is_preserved()
    {
        var (settings, problem) = HostSettings.Parse("""{"reaper":{"live":true,"machineId":"fixture-vm","isVm":true,"ownerLaptop":false,"protectedIds":["held"]}}""", "fixture");
        Assert.Null(problem);
        Assert.True(settings.Reaper.Live);
        Assert.Equal("held", Assert.Single(settings.Reaper.ProtectedIds));
    }

    [Fact]
    public void Next_due_is_the_earliest_later_idle_or_verdict_threshold_and_none_once_all_have_passed()
    {
        var builder = Builder() with { IdleSince = Now.AddMinutes(-25) };
        var reviewer = Builder(Second) with { Role = ReaperRole.Reviewer, IdleSince = Now.AddMinutes(-70),
            Verdict = ReaperVerdict.NotClean, VerdictAt = Now.AddMinutes(-58) };
        Assert.Equal(Now.AddMinutes(2), SessionReaperPolicy.NextDue(Snapshot(builder, reviewer), Now));
        Assert.Equal(Now.AddMinutes(5), SessionReaperPolicy.NextDue(Snapshot(builder), Now));
        Assert.Equal(Now.AddMinutes(1), SessionReaperPolicy.NextDue(Snapshot(Builder() with { IdleSince = Now.AddMinutes(1) }), Now));
        Assert.Null(SessionReaperPolicy.NextDue(Snapshot(Builder()), Now));
        Assert.Null(SessionReaperPolicy.NextDue(Snapshot(Builder() with { IdleSince = Now.AddMinutes(-10).ToOffset(TimeSpan.FromHours(1)) }), Now));
    }
}
