using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ProductShardGateCommandTests
{
    const string Complete = "Every planned product shard completed; only the exact existing Arm64 failure waiver is permitted.";
    const string InvalidRow = "Stale, duplicate, foreign or failed product shard evidence.";

    [Theory]
    [InlineData("complete", 0, Complete)]
    [InlineData("linux-only", 0, Complete)]
    [InlineData("missing-os", 1, "Missing or extra product shard evidence.")]
    [InlineData("missing-shard", 1, "Missing or extra product shard evidence.")]
    [InlineData("extra", 1, "Missing or extra product shard evidence.")]
    [InlineData("duplicate", 1, InvalidRow)]
    [InlineData("failed", 1, InvalidRow)]
    [InlineData("cancelled", 1, InvalidRow)]
    [InlineData("foreign-run", 1, InvalidRow)]
    [InlineData("foreign-sha", 1, InvalidRow)]
    [InlineData("future-attempt", 1, InvalidRow)]
    [InlineData("arm-failure", 0, Complete)]
    [InlineData("arm-cancelled", 1, InvalidRow)]
    [InlineData("unselected", 0, "No product work was selected.")]
    [InlineData("selected-skip", 1, "Missing or extra product shard evidence.")]
    [InlineData("whole-ring", 0, Complete)]
    [InlineData("aggregate-failure", 1, "Product result disagrees with shard evidence.")]
    [InlineData("aggregate-cancelled", 1, "Product result disagrees with shard evidence.")]
    [InlineData("arm-result-success", 1, "Product result disagrees with shard evidence.")]
    [InlineData("malformed", 1, InvalidRow)]
    [InlineData("missing-field", 1, InvalidRow)]
    [InlineData("attempt-zero", 1, InvalidRow)]
    [InlineData("attempt-overflow", 1, InvalidRow)]
    [InlineData("current-attempt", 0, Complete)]
    public void Every_planned_leg_and_only_the_exact_arm_failure_waiver_must_be_proven(string scenario, int exit, string text)
    {
        var env = EnvironmentValues();
        if (scenario == "linux-only") env["PRODUCT_OS"] = "[\"ubuntu-latest\"]";
        if (scenario is "arm-failure" or "aggregate-failure" or "arm-result-success") env["PRODUCT_RESULT"] = "failure";
        if (scenario == "arm-result-success") env["PRODUCT_RESULT"] = "success";
        if (scenario is "unselected" or "selected-skip") env["PRODUCT_RESULT"] = "skipped";
        if (scenario is "unselected" or "whole-ring") env["PRODUCT_SELECTED"] = "false";
        if (scenario == "whole-ring") env["WHOLE_RING"] = "true";
        if (scenario == "aggregate-cancelled") env["PRODUCT_RESULT"] = "cancelled";
        var folder = Fixture.ScratchFolder();
        try
        {
            var index = 0;
            foreach (var os in JsonSerializer.Deserialize<string[]>(env["PRODUCT_OS"]!)!)
                foreach (var shard in Enumerable.Range(1, os == "windows-11-arm" ? 1 : 4))
                {
                    if (scenario is "unselected" or "selected-skip" || scenario == "missing-os" && os == "windows-latest" ||
                        scenario == "missing-shard" && os == "windows-latest" && shard == 4) continue;
                    var row = new Dictionary<string, object?>
                    {
                        ["os"] = os,
                        ["shard"] = shard,
                        ["status"] = "success",
                        ["sha"] = env["GITHUB_SHA"],
                        ["run"] = "123",
                        ["attempt"] = 1
                    };
                    if (index == 0)
                    {
                        switch (scenario)
                        {
                            case "duplicate": row["shard"] = 2; break;
                            case "failed": row["status"] = "failure"; break;
                            case "cancelled": row["status"] = "cancelled"; break;
                            case "foreign-run": row["run"] = "122"; break;
                            case "foreign-sha": row["sha"] = new string('b', 40); break;
                            case "future-attempt": row["attempt"] = 3; break;
                            case "attempt-zero": row["attempt"] = 0; break;
                            case "attempt-overflow": row["attempt"] = "9223372036854775808"; break;
                            case "missing-field": row.Remove("sha"); break;
                        }
                    }
                    if (scenario == "current-attempt") row["attempt"] = "2";
                    if (os == "windows-11-arm" && scenario is "arm-failure" or "arm-result-success" or "arm-cancelled")
                        row["status"] = scenario == "arm-cancelled" ? "cancelled" : "failure";
                    var slot = Directory.CreateDirectory(Path.Combine(folder, (index++).ToString())).FullName;
                    File.WriteAllText(Path.Combine(slot, "result.json"), scenario == "malformed" ? "{" : JsonSerializer.Serialize(row));
                }
            if (scenario == "extra") File.WriteAllText(Path.Combine(folder, "result.json"), "{}");
            Check(folder, env, exit, text);
        }
        finally { Fixture.Delete(folder); }
    }

    [Theory]
    [InlineData("GITHUB_SHA", "", "Missing CI identity.")]
    [InlineData("GITHUB_SHA", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "Missing CI identity.")]
    [InlineData("GITHUB_RUN_ID", "0", "Missing CI identity.")]
    [InlineData("GITHUB_RUN_ATTEMPT", "01", "Missing CI identity.")]
    [InlineData("PLAN_RESULT", "failure", "The product selection is unavailable.")]
    [InlineData("PRODUCT_SELECTED", "True", "The product selection is unavailable.")]
    [InlineData("WHOLE_RING", "", "The product selection is unavailable.")]
    [InlineData("PRODUCT_OS", "[]", "Missing or duplicate product OS plan.")]
    [InlineData("PRODUCT_OS", "[\"ubuntu-latest\",\"ubuntu-latest\"]", "Missing or duplicate product OS plan.")]
    [InlineData("PRODUCT_OS", "[\"Ubuntu-latest\"]", "Unknown product OS.")]
    [InlineData("PRODUCT_OS", "[\"foreign\"]", "Unknown product OS.")]
    public void Missing_identity_or_selection_cannot_turn_into_a_skipped_success(string key, string value, string message)
    {
        var env = EnvironmentValues();
        env[key] = value;
        Check(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), env, 1, message);
    }

    [Theory]
    [InlineData(false, "skipped", 0, "No product work was selected.")]
    [InlineData(false, "success", 1, "Unselected product work ran.")]
    [InlineData(true, "skipped", 1, "Unselected product work ran.")]
    public void Unselected_work_requires_both_no_evidence_and_the_skipped_result(bool evidence, string result, int exit, string message)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var env = EnvironmentValues();
            env["PRODUCT_SELECTED"] = "false"; env["PRODUCT_RESULT"] = result;
            if (evidence) File.WriteAllText(Path.Combine(folder, "result.json"), "{}");
            Check(folder, env, exit, message);
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void Dispatch_and_help_do_not_need_a_repository_or_ci_environment()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["product-shard-gate", "--help"], output));
        Assert.Contains("product-shard-gate --results DIR", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, Program.Run(["product-shard-gate", "--results", "a", "--results", "b"], output));
    }

    static Dictionary<string, string?> EnvironmentValues() => new()
    {
        ["PLAN_RESULT"] = "success",
        ["PRODUCT_SELECTED"] = "true",
        ["WHOLE_RING"] = "false",
        ["PRODUCT_OS"] = "[\"ubuntu-latest\",\"windows-latest\",\"windows-11-arm\"]",
        ["PRODUCT_RESULT"] = "success",
        ["GITHUB_SHA"] = new string('a', 40),
        ["GITHUB_RUN_ID"] = "123",
        ["GITHUB_RUN_ATTEMPT"] = "2"
    };

    static void Check(string folder, Dictionary<string, string?> env, int exit, string text)
    {
        using var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(exit, ProductShardGateCommand.Run(["--results", folder], output, key => env.GetValueOrDefault(key)));
        Assert.Equal(text + "\n", output.ToString());
    }
}
