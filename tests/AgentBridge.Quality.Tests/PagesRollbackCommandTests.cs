using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class PagesRollbackCommandTests
{
    const string Sha = "ABCDEF0123456789abcdef0123456789abcdef01";
    const string Earlier = "2026-12-01T10:00:00Z";
    const string Later = "2026-12-01T11:00:00Z";

    static string Run(string title = "Pages rollback", string at = Earlier, string sha = Sha,
        string trigger = "workflow_dispatch", string branch = "main", string status = "completed", string conclusion = "success") =>
        JsonSerializer.Serialize(new { display_title = title, created_at = at, head_sha = sha, @event = trigger, head_branch = branch, status, conclusion });

    static string History(string count, params string[] runs) =>
        """{"total_count":""" + count + ""","workflow_runs":[""" + string.Join(",", runs) + "]}";

    static void Check(string json, bool held, string fence, string reason, bool loud, params string[] extra)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var file = Path.Combine(folder, "history, with spaces.json");
            File.WriteAllText(file, json);
            var output = new StringWriter();
            Assert.Equal(loud ? 2 : 0, Program.Run(["pages-rollback", "--history", file, .. extra], output));
            using var result = JsonDocument.Parse(output.ToString());
            Assert.Equal(held, result.RootElement.GetProperty("held").GetBoolean());
            Assert.Equal(fence, result.RootElement.GetProperty("fence").GetString());
            Assert.Equal(reason, result.RootElement.GetProperty("reason").GetString());
            Assert.Equal(loud, result.RootElement.GetProperty("loud").GetBoolean());
            Assert.DoesNotContain("private-input", output.ToString());
        }
        finally { Fixture.Delete(folder); }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2147483648")]
    [InlineData("9223372036854775807")]
    public void Complete_empty_history_opens_but_a_larger_count_holds(string count) =>
        Check(History(count), count != "0", "", count == "0" ? "no-rollback" : "rollback-history-truncated", count != "0");

    [Theory]
    [InlineData("null")]
    [InlineData("\"0\"")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("0.5")]
    [InlineData("0.0")]
    [InlineData("-1")]
    [InlineData("9223372036854775808")]
    [InlineData("1e0")]
    public void Counts_must_be_nonnegative_signed_integral_json_even_with_a_resume(string count) =>
        Check(History(count, Run("Pages resume")), true, "", "rollback-history-unavailable", true);

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{private-input")]
    [InlineData("{\"workflow_runs\":[]}")]
    [InlineData("{\"total_count\":0}")]
    [InlineData("{\"total_count\":0,\"workflow_runs\":null}")]
    [InlineData("{\"total_count\":0,\"workflow_runs\":{}}")]
    [InlineData("{\"total_count\":0,\"workflow_runs\":[],\"unreadable\":true}")]
    [InlineData("{\"total_count\":0,\"workflow_runs\":[],\"unreadable\":\"false\"}")]
    [InlineData("{\"total_count\":1,\"workflow_runs\":[null]}")]
    [InlineData("{\"total_count\":1,\"workflow_runs\":[{}]}")]
    [InlineData("{\"total_count\":null,\"total_count\":0,\"workflow_runs\":[]}")]
    public void Unavailable_or_malformed_history_is_an_explicit_loud_hold(string json) =>
        Check(json, true, "", "rollback-history-unavailable", true);

    [Theory]
    [InlineData(Sha, Sha)]
    [InlineData("not-a-sha", "")]
    [InlineData("", "")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef01\n", "")]
    public void A_rollback_holds_with_only_a_valid_fence_even_when_history_is_truncated(string sha, string expected) =>
        Check(History("100", Run(sha: sha, status: "in_progress", conclusion: "failure")), true, expected, "rollback-active", false);

    [Fact]
    public void The_newest_created_time_wins_regardless_of_input_order()
    {
        Check(History("100", Run(), Run("Pages resume", Later)), false, "", "rollback-resumed", false);
        Check(History("2", Run(at: Later), Run("Pages resume")), true, Sha, "rollback-active", false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Equal_timestamps_favor_rollback_in_both_input_orders(bool reverse)
    {
        var rollback = Run();
        var resume = Run("Pages resume", "2026-12-01T11:00:00+01:00");
        Check(History("2", reverse ? rollback : resume, reverse ? resume : rollback), true, Sha, "rollback-active", false);
    }

    [Theory]
    [InlineData("Pages resume", "push", "main", "completed", "success")]
    [InlineData("Pages resume", "workflow_dispatch", "Main", "completed", "success")]
    [InlineData("Pages resume", "workflow_dispatch", "main", "in_progress", "success")]
    [InlineData("Pages resume", "workflow_dispatch", "main", "completed", "failure")]
    [InlineData("Pages Resume", "workflow_dispatch", "main", "completed", "success")]
    [InlineData("Pages rollback", "Workflow_dispatch", "main", "completed", "success")]
    [InlineData("Other workflow", "workflow_dispatch", "main", "completed", "success")]
    public void Unrelated_or_unsuccessful_runs_neither_resume_nor_establish_a_boundary(
        string title, string trigger, string branch, string status, string conclusion)
    {
        var unrelated = Run(title, Later, trigger: trigger, branch: branch, status: status, conclusion: conclusion);
        Check(History("2", Run(), unrelated), true, Sha, "rollback-active", false);
        Check(History("1", unrelated), false, "", "no-rollback", false);
        Check(History("2", unrelated), true, "", "rollback-history-truncated", true);
    }

    [Fact]
    public void Malformed_created_time_refuses_even_behind_a_conclusive_resume() =>
        Check(History("2", Run("Pages resume", Later), Run("unrelated", "private-input")), true, "", "rollback-history-unavailable", true);

    [Theory]
    [InlineData()]
    [InlineData("--history")]
    [InlineData("--history", "")]
    [InlineData("--history", "private-input-missing.json")]
    public void Parser_and_io_errors_hold_without_echoing_arguments(params string[] args)
    {
        var output = new StringWriter();
        Assert.Equal(2, Program.Run(["pages-rollback", .. args], output));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.True(result.RootElement.GetProperty("held").GetBoolean());
        Assert.True(result.RootElement.GetProperty("loud").GetBoolean());
        Assert.DoesNotContain("private-input", output.ToString());
    }

    [Theory]
    [InlineData("--history", "private-input")]
    [InlineData("--repo", "private-input")]
    [InlineData("--help")]
    public void Extra_arguments_are_refused_even_when_the_first_history_file_is_valid(params string[] extra) =>
        Check(History("0"), true, "", "rollback-history-unavailable", true, extra);

    [Fact]
    public void Standalone_help_routes_without_the_catalog()
    {
        var output = new StringWriter();
        Assert.Equal(0, Program.Run(["pages-rollback", "--help"], output));
        Assert.Contains("--history", output.ToString());
    }
}
