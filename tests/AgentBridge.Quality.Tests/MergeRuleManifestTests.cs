using System.Text.Json;
using static AgentBridge.Quality.MergeRuleCommand;

namespace AgentBridge.Quality.Tests;

public partial class MergeRuleManifestTests
{
    const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Generation = A + "aaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly ManifestSource Source = new("owner/repo", "main", A, Generation, A, Generation, 123, 1, "sweep");

    static JsonElement Checkpoint(long? id = 100, string state = "pending", string poster = "merge-app",
        string generation = Generation, string context = "merge-rule-generation") =>
        JsonSerializer.SerializeToElement(new { id, state, description = generation, creator = new { login = poster }, context });

    static PublicationManifest Plan(ManifestSource? source = null, JsonElement? checkpoint = null,
        (int Number, string Head)[]? members = null, int? count = null, string? cut = null)
    {
        members ??= [(42, A), (43, B), (44, A)];
        return PublicationManifest.Create(source ?? Source, checkpoint ?? Checkpoint(), "merge-app",
            members, count ?? members.Length, cut);
    }

    [Fact]
    public void Equivalent_complete_membership_has_one_identity_and_immutable_deduplicated_targets()
    {
        var members = new[] { (44, A.ToUpperInvariant()), (43, B), (42, A) };
        var plan = Plan(members: members);
        var reordered = Plan();
        Assert.Equal(reordered.Identity, plan.Identity);
        Assert.Equal(reordered.Json, plan.Json);
        Assert.Equal(reordered.Identity, Plan(Source with
        {
            EvaluatorCommit = A.ToUpperInvariant(),
            ConfigDigest = Generation.ToUpperInvariant(),
            MainCommit = A.ToUpperInvariant(),
            Generation = Generation.ToUpperInvariant(),
        }, Checkpoint(poster: "merge-app[bot]")).Identity);
        Assert.Equal(new[] { A, B }, plan.Heads);
        Assert.Equal(64, plan.MembershipDigest.Length);
        members[0] = (44, B);
        Assert.Equal(reordered.Json, plan.Json);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)plan.Heads)[0] = B);
        using var json = JsonDocument.Parse(plan.Json);
        Assert.Equal(100, json.RootElement.GetProperty("Checkpoint").GetProperty("Id").GetInt64());
        Assert.Equal(plan.MembershipDigest, json.RootElement.GetProperty("MembershipDigest").GetString());
    }

    [Fact]
    public void Every_plan_provenance_component_separates_results_even_when_a_pending_checkpoint_is_reused()
    {
        var original = Plan();
        ManifestSource[] changed =
        [
            Source with { Repository = "other/repo" }, Source with { Base = "release" },
            Source with { EvaluatorCommit = B }, Source with { ConfigDigest = new string('b', 64) },
            Source with { MainCommit = B }, Source with { Generation = new string('b', 64) },
            Source with { RunId = 124 }, Source with { Attempt = 2 }, Source with { Mode = "sha" },
        ];
        foreach (var source in changed)
        {
            var plan = Plan(source, Checkpoint(generation: source.Generation));
            Assert.NotEqual(original.Identity, plan.Identity);
            Assert.Equal(original.MembershipDigest, plan.MembershipDigest);
        }
        Assert.NotEqual(original.Identity, Plan(checkpoint: Checkpoint(id: 101)).Identity);
        Assert.NotEqual(original.Identity, Plan(checkpoint: Checkpoint(state: "success")).Identity);
    }

    [Fact]
    public void Membership_identity_covers_PR_numbers_and_shared_head_members_not_only_distinct_SHAs()
    {
        var original = Plan();
        foreach (var members in new (int, string)[][]
        {
            [(42, A), (43, B)], [(42, A), (43, B), (45, A)], [(42, B), (43, B), (44, A)],
        })
        {
            var plan = Plan(members: members);
            Assert.Equal(original.Heads, plan.Heads);
            Assert.NotEqual(original.MembershipDigest, plan.MembershipDigest);
            Assert.NotEqual(original.Identity, plan.Identity);
        }
        Assert.Empty(Plan(members: []).Heads);
    }

    [Theory]
    [InlineData(null, "pending", "merge-app", Generation, "merge-rule-generation")]
    [InlineData(0L, "pending", "merge-app", Generation, "merge-rule-generation")]
    [InlineData(100L, "failure", "merge-app", Generation, "merge-rule-generation")]
    [InlineData(100L, "pending", "untrusted", Generation, "merge-rule-generation")]
    [InlineData(100L, "pending", "merge-app", "stale", "merge-rule-generation")]
    [InlineData(100L, "pending", "merge-app", Generation, "merge-rule-sweep")]
    public void An_unobserved_unauthorized_or_mismatched_checkpoint_cannot_form_a_manifest(
        long? id, string state, string poster, string generation, string context) =>
        Assert.Throws<InvalidOperationException>(() => Plan(checkpoint: Checkpoint(id, state, poster, generation, context)));

    [Fact]
    public void Missing_pages_wrong_counts_and_ambiguous_or_malformed_membership_fail_closed()
    {
        Assert.Throws<InvalidOperationException>(() => Plan(cut: "list truncated"));
        Assert.Throws<InvalidOperationException>(() => Plan(count: 4));
        Assert.Throws<InvalidOperationException>(() => Plan(count: 2));
        Assert.Throws<InvalidOperationException>(() => Plan(members: [(42, A), (42, A)]));
        Assert.Throws<InvalidOperationException>(() => Plan(members: [(42, A), (42, B)]));
        Assert.Throws<InvalidOperationException>(() => Plan(members: [(0, A)]));
        Assert.Throws<InvalidOperationException>(() => Plan(members: [(42, "short")]));
        Assert.Throws<InvalidOperationException>(() => Plan(checkpoint: JsonSerializer.SerializeToElement(new { })));
        Assert.Throws<InvalidOperationException>(() => Plan(checkpoint: JsonSerializer.SerializeToElement(new
        {
            context = "merge-rule-generation",
            state = "pending",
            description = Generation,
            creator = new { login = "merge-app" },
        })));
    }

    [Fact]
    public void Invalid_source_identity_is_not_accepted_as_transport_evidence()
    {
        ManifestSource[] invalid =
        [
            Source with { Repository = "" }, Source with { Base = "" }, Source with { EvaluatorCommit = "short" },
            Source with { ConfigDigest = "short" }, Source with { MainCommit = "short" },
            Source with { Generation = "short" }, Source with { RunId = 0 }, Source with { Attempt = 0 },
            Source with { Mode = "unknown" },
        ];
        foreach (var source in invalid)
            Assert.Throws<InvalidOperationException>(() => Plan(source));
    }
}
