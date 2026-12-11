using System.Text.Json;
using static AgentBridge.Quality.MergeRuleCommand;

namespace AgentBridge.Quality.Tests;

public partial class MergeRuleManifestTests
{
    const string C = "cccccccccccccccccccccccccccccccccccccccc";
    static readonly (int, string)[] Members = [(42, A), (43, B), (44, A)];

    static PublicationResult Result(PublicationManifest plan, string sha, string outcome, params int[] members) =>
        new(plan.Identity, Source.RunId, Source.Attempt, Generation, sha, members, outcome);

    static PublicationResult[] Both(PublicationManifest plan) => [Result(plan, A, "posted", 42, 44), Result(plan, B, "unchanged", 43)];

    static CompletionJoin Close(PublicationManifest plan, PublicationResult[] results, JsonElement? checkpoint = null,
        (int, string)[]? members = null, string generation = Generation, int? count = null, string? cut = null)
    {
        members ??= Members;
        return plan.Join(results, generation, checkpoint ?? Checkpoint(), "merge-app", members, count ?? members.Length, cut);
    }

    [Fact]
    public void One_acknowledged_result_per_planned_head_under_the_same_checkpoint_completes_the_drain()
    {
        var plan = Plan();
        var join = Close(plan, Both(plan));
        Assert.True(join.Complete);
        Assert.Empty(join.Republish);
        Assert.Empty(join.Reasons);
        Assert.True(Close(plan, [Result(plan, A.ToUpperInvariant(), "posted", 44, 42), Result(plan, B, "posted", 43)]).Complete);
    }

    [Fact]
    public void A_cancelled_POST_on_a_still_current_head_keeps_the_barrier_closed_and_owes_exactly_one_fresh_POST()
    {
        var plan = Plan();
        var cancelled = Result(plan, A, "cancelled", 42, 44);
        var join = Close(plan, [cancelled, Result(plan, B, "posted", 43)]);
        Assert.False(join.Complete);
        Assert.Equal([A], join.Republish);
        // A retry or late acknowledgement under the same plan is ambiguous, never a second publication.
        foreach (var later in new[] { "posted", "unchanged", "cancelled" })
        {
            var duplicate = Close(plan, [cancelled, Result(plan, A, later, 42, 44), Result(plan, B, "posted", 43)]);
            Assert.False(duplicate.Complete);
            Assert.Equal([A], duplicate.Republish);
        }
    }

    [Fact]
    public void A_cancelled_old_head_POST_is_never_redirected_to_the_moved_PRs_new_head()
    {
        var plan = Plan();
        var join = Close(plan, [Result(plan, A, "cancelled", 42, 44), Result(plan, B, "posted", 43)],
            members: [(42, C), (43, B), (44, C)]);
        Assert.False(join.Complete);
        Assert.Empty(join.Republish);
        Assert.Contains("open membership changed", join.Reasons);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("failed")]
    [InlineData("main-changed")]
    [InlineData("moved")]
    [InlineData("unpublished")]
    [InlineData("identity")]
    [InlineData("run")]
    [InlineData("attempt")]
    [InlineData("generation")]
    [InlineData("members")]
    [InlineData("unplanned")]
    public void Missing_failed_foreign_or_mismatched_results_never_complete_the_drain(string fault)
    {
        var plan = Plan();
        var a = Result(plan, A, "posted", 42, 44);
        var b = Result(plan, B, "posted", 43);
        PublicationResult[] results = fault switch
        {
            "missing" => [a],
            "identity" => [a, b with { Manifest = new string('0', 64) }],
            "run" => [a, b with { RunId = 124 }],
            "attempt" => [a, b with { Attempt = 2 }],
            "generation" => [a, b with { Generation = new string('b', 64) }],
            "members" => [a, Result(plan, B, "posted", 43, 45)],
            "unplanned" => [a, b, Result(plan, C, "posted", 45)],
            _ => [a, Result(plan, B, fault, 43)],
        };
        var join = Close(plan, results);
        Assert.False(join.Complete);
        Assert.NotEmpty(join.Reasons);
        Assert.Equal(fault == "unplanned" ? [] : [B], join.Republish);
    }

    [Fact]
    public void A_delayed_finalizer_cannot_complete_over_a_newer_checkpoint_generation_or_membership()
    {
        var plan = Plan();
        var results = Both(plan);
        foreach (var (join, reason) in new[]
        {
            // The same generation hash re-posted after an A-to-B-to-A main change is another plan's checkpoint.
            (Close(plan, results, Checkpoint(id: 101)), "generation checkpoint changed"),
            (Close(plan, results, Checkpoint(state: "success")), "generation checkpoint changed"),
            (Close(plan, results, Checkpoint(poster: "untrusted")), "checkpoint poster is unauthorized"),
            (Close(plan, results, Checkpoint(generation: new string('b', 64))), "checkpoint does not match the generation"),
            (Close(plan, results, generation: new string('b', 64)), "main evidence generation changed"),
            (Close(plan, results, members: [(42, A), (43, B), (44, A), (45, C)]), "open membership changed"),
            (Close(plan, results, count: 4), "open membership is incomplete"),
            (Close(plan, results, cut: "list truncated"), "open membership is incomplete"),
        })
        {
            Assert.False(join.Complete);
            Assert.Contains(join.Reasons, r => r.Contains(reason, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Only_a_finished_or_unchanged_publication_becomes_an_acknowledging_result()
    {
        var plan = Plan();
        var verdict = new MergeVerdict("success", "ok", [], []);
        var pr = new PullRequestFacts(44, "OPEN", false, "main", A, [], [], true, [], [], null, null);
        HeadPublication Publication(string action, bool drained = true, bool mainChanged = false, int problems = 0,
            bool cancelled = false, bool moved = false) =>
            new(moved ? [] : [(pr, verdict), (pr with { Number = 42 }, verdict)], verdict, drained, mainChanged, problems, action, cancelled);

        var posted = plan.Result(A.ToUpperInvariant(), Publication("posted"));
        Assert.Equal((plan.Identity, 123L, 1, Generation, A, "posted"),
            (posted.Manifest, posted.RunId, posted.Attempt, posted.Generation, posted.Sha, posted.Outcome));
        Assert.Equal([42, 44], posted.Members);
        Assert.Equal("unchanged", plan.Result(A, Publication("unchanged, not posted again")).Outcome);
        foreach (var (publication, outcome) in new[]
        {
            (Publication("NOT acknowledged: publication cancelled: x", drained: false, problems: 1, cancelled: true), "cancelled"),
            (Publication("main changed", drained: false, mainChanged: true), "main-changed"),
            (Publication("head moved", drained: false, moved: true), "moved"),
            (Publication("NOT posted: refused", drained: false, problems: 1), "failed"),
            (Publication("posted", drained: false), "failed"),
            (Publication("posted", problems: 1), "failed"),
            (Publication("NOT posted: generation checkpoint not invalidated"), "unpublished"),
            (Publication("kept the earlier verdict: main's CI is unreadable for now"), "unpublished"),
            (Publication("dry run, not posted"), "unpublished"),
        })
            Assert.Equal(outcome, plan.Result(A, publication).Outcome);
    }
}
