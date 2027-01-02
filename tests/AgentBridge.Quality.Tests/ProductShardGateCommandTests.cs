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
    [InlineData("row-null", 1, InvalidRow)]
    [InlineData("row-array", 1, InvalidRow)]
    [InlineData("wrong-coordinate", 1, InvalidRow)]
    [InlineData("wrong-shard-shape", 1, InvalidRow)]
    [InlineData("wrong-run-shape", 1, InvalidRow)]
    [InlineData("arm-extra-shard", 1, InvalidRow)]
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
                foreach (var shard in Enumerable.Range(1, os == "windows-11-arm" ? 1 : os == "windows-latest" ? 9 : 4))
                {
                    if (scenario is "unselected" or "selected-skip" || scenario == "missing-os" && os == "windows-latest" ||
                        scenario == "missing-shard" && os == "windows-latest" && shard == 9) continue;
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
                            case "wrong-coordinate": row["os"] = "foreign"; break;
                            case "wrong-shard-shape": row["shard"] = new[] { 1 }; break;
                            case "wrong-run-shape": row["run"] = new { value = "123" }; break;
                        }
                    }
                    if (scenario == "current-attempt") row["attempt"] = "2";
                    if (os == "windows-11-arm" && scenario is "arm-failure" or "arm-result-success" or "arm-cancelled")
                        row["status"] = scenario == "arm-cancelled" ? "cancelled" : "failure";
                    if (os == "windows-11-arm" && scenario == "arm-extra-shard") row["shard"] = 2;
                    var slot = Directory.CreateDirectory(Path.Combine(folder, (index++).ToString())).FullName;
                    File.WriteAllText(Path.Combine(slot, "result.json"), scenario switch
                    {
                        "malformed" => "{", "row-null" => "null", "row-array" => "[]", _ => JsonSerializer.Serialize(row)
                    });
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
    [InlineData("PRODUCT_OS", "{}", "Unknown product OS.")]
    [InlineData("PRODUCT_OS", "null", "Missing or duplicate product OS plan.")]
    [InlineData("PRODUCT_OS", "{", InvalidRow)]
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

    [Fact]
    public void Offline_dispatch_has_help_and_rejects_missing_duplicate_or_unknown_arguments()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["product-shard-gate-offline", "--help"], output));
        Assert.Contains("product-shard-gate-offline --context FILE --results DIR", output.ToString(), StringComparison.Ordinal);
        foreach (string[] args in new string[][] {
            [], ["--results", "a"], ["--context", "a"], ["--context", "a", "--context", "b"],
            ["--context", "a", "--results"], ["--context", "a", "--results", "--help"],
            ["--context", "a", "--repo", "b"], ["--context", " ", "--results", "b"],
            ["--context", "a", "--results", "b", "--results", "c"] })
            Assert.Equal(2, Program.Run(["product-shard-gate-offline", .. args], output));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("missing")]
    [InlineData("number")]
    [InlineData("boolean")]
    [InlineData("null-field")]
    [InlineData("array")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("case")]
    [InlineData("surrogate")]
    public void Offline_context_refuses_unsupported_shapes_without_echoing_input(string scenario)
    {
        var env = EnvironmentValues();
        env["PRODUCT_SELECTED"] = "false"; env["PRODUCT_RESULT"] = "skipped";
        var json = JsonSerializer.Serialize(env);
        json = scenario switch
        {
            "missing" => JsonSerializer.Serialize(env.Where(p => p.Key != "GITHUB_SHA").ToDictionary()),
            "number" => json.Replace("\"GITHUB_RUN_ID\":\"123\"", "\"GITHUB_RUN_ID\":123", StringComparison.Ordinal),
            "boolean" => json.Replace("\"PRODUCT_SELECTED\":\"false\"", "\"PRODUCT_SELECTED\":true", StringComparison.Ordinal),
            "null-field" => json.Replace("\"PRODUCT_RESULT\":\"skipped\"", "\"PRODUCT_RESULT\":null", StringComparison.Ordinal),
            "array" => json.Replace("\"WHOLE_RING\":\"false\"", "\"WHOLE_RING\":[]", StringComparison.Ordinal),
            "unknown" => json[..^1] + ",\"private-value\":\"do-not-echo\"}",
            "duplicate" => json[..^1] + ",\"GITHUB_RUN_ID\":\"do-not-echo\"}",
            "case" => json.Replace("GITHUB_SHA", "github_sha", StringComparison.Ordinal),
            "surrogate" => json.Replace("\"PLAN_RESULT\":\"success\"", "\"PLAN_RESULT\":\"\\ud800\"", StringComparison.Ordinal),
            _ => scenario
        };
        CheckOffline(json, "unused", 1, "Invalid product shard context.");
    }

    [Theory]
    [InlineData("[\"\\ud800\"]")]
    [InlineData("[\"\\udc00\"]")]
    [InlineData("\"\\ud800\"")]
    public void Offline_context_refuses_malformed_unicode_in_the_nested_plan(string plan)
    {
        var env = EnvironmentValues();
        env["PRODUCT_OS"] = plan;
        CheckOffline(JsonSerializer.Serialize(env), Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            1, "Invalid product shard evidence.");
    }

    [Theory]
    [InlineData("os")]
    [InlineData("shard")]
    [InlineData("status")]
    [InlineData("sha")]
    [InlineData("run")]
    [InlineData("attempt")]
    public void Offline_context_refuses_malformed_unicode_in_shard_fields_without_echoing_input(string field)
    {
        var env = EnvironmentValues();
        env["PRODUCT_OS"] = "[\"ubuntu-latest\"]";
        var folder = Fixture.ScratchFolder();
        try
        {
            foreach (var shard in Enumerable.Range(1, 4))
            {
                var row = new Dictionary<string, string?>
                {
                    ["os"] = "ubuntu-latest", ["shard"] = shard.ToString(), ["status"] = "success",
                    ["sha"] = env["GITHUB_SHA"], ["run"] = env["GITHUB_RUN_ID"], ["attempt"] = "1"
                };
                if (shard == 1) row[field] = "do-not-echo";
                var slot = Directory.CreateDirectory(Path.Combine(folder, shard.ToString())).FullName;
                File.WriteAllText(Path.Combine(slot, "result.json"), JsonSerializer.Serialize(row)
                    .Replace("do-not-echo", "do-not-echo\\ud800", StringComparison.Ordinal));
            }
            CheckOffline(JsonSerializer.Serialize(env), folder, 1, "Invalid product shard evidence.");
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void Offline_context_accepts_skipped_work_without_reading_or_inheriting_ci_environment()
    {
        var env = EnvironmentValues();
        env["PRODUCT_SELECTED"] = "false"; env["PRODUCT_RESULT"] = "skipped";
        CheckOffline(JsonSerializer.Serialize(env), Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            0, "No product work was selected.");
    }

    [Fact]
    public void Offline_context_io_failures_are_explicit_and_safe()
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            foreach (var path in new[] { folder, Path.Combine(folder, "missing-context.json") })
            {
                using var output = new StringWriter();
                Assert.Equal(1, Program.Run(["product-shard-gate-offline", "--context", path, "--results", folder], output));
                Assert.Equal("Cannot read product shard context." + Environment.NewLine, output.ToString());
            }
        }
        finally { Fixture.Delete(folder); }
    }

    static void CheckOffline(string json, string results, int exit, string text)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var context = Path.Combine(folder, "context.json");
            File.WriteAllText(context, json);
            using var output = new StringWriter { NewLine = "\n" };
            Assert.Equal(exit, Program.Run(["product-shard-gate-offline", "--results", results, "--context", context], output));
            Assert.Equal(text + "\n", output.ToString());
        }
        finally { Fixture.Delete(folder); }
    }

    // A release whose plan left every x64 shard to R0's evidence plans no leg: product is skipped and no result exists. Nothing
    // else may have an empty plan, and evidenced work that ran anyway, or a plan with a leg, is judged as before.
    [Theory]
    [InlineData("true", "[]", "skipped", false, 0, "No product leg was planned: R0 ran every x64 shard green at this commit.")]
    [InlineData("true", "[]", "success", false, 1, "Product work ran that the plan left to R0's evidence.")]
    [InlineData("true", "[]", "skipped", true, 1, "Product work ran that the plan left to R0's evidence.")]
    [InlineData("false", "[]", "skipped", false, 1, "Missing or duplicate product OS plan.")]
    [InlineData(null, "[]", "skipped", false, 1, "Missing or duplicate product OS plan.")]
    [InlineData("true", "[\"windows-11-arm\"]", "skipped", false, 1, "Missing or extra product shard evidence.")]
    public void A_release_that_left_its_x64_shards_to_R0_may_plan_no_product_leg(string? evidenced, string plan, string result, bool ran, int exit, string text)
    {
        var env = EnvironmentValues();
        env["WHOLE_RING"] = "true"; env["PRODUCT_OS"] = plan; env["PRODUCT_RESULT"] = result; env["PRODUCT_EVIDENCED"] = evidenced;
        var folder = Fixture.ScratchFolder();
        try
        {
            if (ran) File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "0")).FullName, "result.json"), "{}");
            // The CI command alone: the offline twin takes its eight fields and knows no release.
            using var output = new StringWriter { NewLine = "\n" };
            Assert.Equal(exit, ProductShardGateCommand.Run(["--results", folder], output, key => env.GetValueOrDefault(key)));
            Assert.Equal(text + "\n", output.ToString());
        }
        finally { Fixture.Delete(folder); }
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
        CheckOffline(JsonSerializer.Serialize(env), folder, exit, text);
    }
}
