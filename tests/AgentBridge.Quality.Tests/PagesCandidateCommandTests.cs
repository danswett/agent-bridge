using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class PagesCandidateCommandTests
{
    static readonly string Head = new('a', 40), Older = new('b', 40);
    static readonly string[] Fast = ["plan", .. Enumerable.Range(1, 4).Select(n => $"product (ubuntu-latest, {n}/4)")];
    static readonly string[] Pwa = ["pwa-ui (chromium 1/1)", "pwa-ui (webkit 1/1)", "pwa-e2e"];
    static readonly string[] Names = [.. Fast, .. Pwa];
    sealed record Job(string name, string head_sha, string status = "completed", string? conclusion = "success");
    static Job[] Jobs(string sha, params string[] names) => names.Select(n => new Job(n, sha)).ToArray();
    static object Run(int number, string sha, Job[]? jobs = null, string trigger = "push", string branch = "main") =>
        new { run_number = number, head_sha = sha, @event = trigger, head_branch = branch, jobs = jobs ?? Jobs(sha, Names) };

    static JsonElement Select(object[] runs, Dictionary<string, object?>? full = null, object? manifest = null)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var input = Path.Combine(folder, "candidate snapshot.json");
            var families = Path.Combine(folder, "families.json");
            File.WriteAllText(input, JsonSerializer.Serialize(new { runs, full = full ?? [] }));
            File.WriteAllText(families, JsonSerializer.Serialize(manifest ?? Names));
            var output = new StringWriter();
            Assert.Equal(0, Program.Run(["pages-candidate", "--input", input, "--manifest", families], output));
            using var result = JsonDocument.Parse(output.ToString());
            return result.RootElement.Clone();
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void Newest_eligible_run_wins_but_old_evidence_for_the_same_sha_never_returns()
    {
        Assert.Equal(Head, Select([Run(1, Older), Run(2, Head)]).GetProperty("sha").GetString());
        Assert.Equal(Older, Select([Run(2, Head), Run(3, Older)]).GetProperty("sha").GetString());
        var red = Jobs(Head, Names); red[1] = red[1] with { conclusion = "failure" };
        Assert.Equal(Older, Select([Run(1, Older), Run(2, Head, red)]).GetProperty("sha").GetString());
        Assert.Equal("", Select([Run(1, Head), Run(2, Head, red)]).GetProperty("sha").GetString());
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("cancelled")]
    [InlineData("skipped")]
    [InlineData("running")]
    [InlineData("wrong-sha")]
    [InlineData("missing")]
    public void Every_required_leg_must_pass_for_this_commit_without_a_full_lookup(string fault)
    {
        foreach (var index in Enumerable.Range(0, Names.Length))
        {
            var jobs = Jobs(Head, Names);
            jobs[index] = fault switch
            {
                "running" => jobs[index] with { status = "in_progress", conclusion = null },
                "wrong-sha" => jobs[index] with { head_sha = Older },
                _ => jobs[index] with { conclusion = fault }
            };
            if (fault == "missing") jobs = [.. jobs.Where((_, i) => i != index)];
            var result = Select([Run(2, Head, jobs)], new() { [Head] = null });
            Assert.Equal("", result.GetProperty("sha").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("lookup").ValueKind);
        }
    }

    [Theory]
    [InlineData("product (ubuntu-latest)")]
    [InlineData("product (ubuntu-latest, 1/4)")]
    [InlineData("product (ubuntu-latest, 5/5)")]
    [InlineData("pwa-ui (webkit 2/2)")]
    public void Mixed_duplicate_or_unexpected_shards_never_deploy(string extra)
    {
        var result = Select([Run(2, Head, Jobs(Head, [.. Names, extra]))], new() { [Head] = null });
        Assert.Equal("", result.GetProperty("sha").GetString());
    }

    [Fact]
    public void Historical_and_alternative_families_require_one_exact_multiset()
    {
        string[] historical = ["plan", "product (ubuntu-latest)", .. Pwa];
        Assert.Equal(Head, Select([Run(2, Head, Jobs(Head, historical))]).GetProperty("sha").GetString());
        var alternative = Names.Append("pwa-ui (webkit 2/2)").ToArray();
        foreach (var names in new[] { Names, alternative })
            Assert.Equal(Head, Select([Run(2, Head, Jobs(Head, names))], manifest: new[] { Names, alternative }).GetProperty("sha").GetString());
        Assert.Equal("", Select([Run(2, Head)], new() { [Head] = null }, new[] { Names, Names }).GetProperty("sha").GetString());
    }

    [Fact]
    public void Full_lookup_is_lazy_ordered_and_does_not_repeat_an_absent_full_run()
    {
        var runs = new[] { Run(3, Older, Jobs(Older, Fast)), Run(2, Head, Jobs(Head, Fast)) };
        Assert.Equal(Older, Select(runs).GetProperty("lookup").GetString());
        var full = new Dictionary<string, object?> { [Older] = null };
        Assert.Equal(Head, Select(runs, full).GetProperty("lookup").GetString());
        full[Head] = new { jobs = Jobs(Head, Pwa), conclusion = "failure" };
        var result = Select(runs, full);
        Assert.Equal(Head, result.GetProperty("sha").GetString());
        Assert.Equal(Names.Length, result.GetProperty("jobs").GetArrayLength());
        Assert.Equal("named-jobs-success", result.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, Select([Run(4, Head)]).GetProperty("lookup").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Split_lanes_accept_only_one_sha_complete_nonduplicated_jobs(bool e2eInFast)
    {
        string[] fast = [.. Fast, .. (e2eInFast ? ["pwa-e2e"] : Pwa[..2])];
        var moved = e2eInFast ? Pwa[..2] : ["pwa-e2e"];
        var runs = new[] { Run(2, Head, Jobs(Head, fast)) };
        Assert.Equal(Head, Select(runs, new() { [Head] = new { jobs = Jobs(Head, moved) } }).GetProperty("sha").GetString());
        // A FULL run tests the commit its title names (release-full-run) and its jobs carry main's tip when it started: one sha, any sha.
        Assert.Equal(Head, Select(runs, new() { [Head] = new { jobs = Jobs(Older, moved) } }).GetProperty("sha").GetString());
        var mixed = Jobs(Older, moved); mixed[0] = mixed[0] with { head_sha = Head };
        foreach (var bad in new[] { mixed, Jobs("", moved), Jobs(Head, moved[..^1]), Jobs(Head, [.. moved, "plan"]) }.Where(b => b != mixed || moved.Length > 1))
            Assert.Equal("", Select(runs, new() { [Head] = new { jobs = bad } }).GetProperty("sha").GetString());
    }

    [Theory]
    [InlineData("pull_request", "main", false)]
    [InlineData("push", "topic", false)]
    [InlineData("PUSH", "MAIN", true)]
    public void Only_main_pushes_count_with_the_original_case_matching(string trigger, string branch, bool accepted)
    {
        var jobs = Jobs(Head.ToUpperInvariant(), [.. Names.Select(n => n.ToUpperInvariant()), "app-installer"]);
        jobs[^1] = jobs[^1] with { conclusion = "failure" };
        Assert.Equal(accepted ? Head : "", Select([Run(2, Head, jobs, trigger, branch)]).GetProperty("sha").GetString());
        Assert.Equal("", Select([Run(3, "not-a-sha")]).GetProperty("sha").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{private-input")]
    [InlineData("{\"runs\":null}")]
    [InlineData("{\"runs\":[],\"runs\":[]}")]
    public void Malformed_snapshots_are_explicit_refusals_without_echoing_input(string json)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var input = Path.Combine(folder, "private-input.json");
            File.WriteAllText(input, json);
            var output = new StringWriter();
            Assert.Equal(2, Program.Run(["pages-candidate", "--input", input, "--manifest", input], output));
            Assert.StartsWith("pages-candidate: invalid", output.ToString());
            Assert.DoesNotContain("private-input", output.ToString());
        }
        finally { Fixture.Delete(folder); }
    }

    [Theory]
    [InlineData()]
    [InlineData("--input")]
    [InlineData("--input", "private-input")]
    [InlineData("--unknown", "private-input")]
    [InlineData("--input", "private-input", "--input", "again")]
    public void Missing_unknown_or_duplicate_arguments_are_refused(params string[] args)
    {
        var output = new StringWriter();
        Assert.Equal(2, Program.Run(["pages-candidate", .. args], output));
        Assert.DoesNotContain("private-input", output.ToString());
    }
}
