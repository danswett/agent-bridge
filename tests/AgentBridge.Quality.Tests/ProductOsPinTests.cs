namespace AgentBridge.Quality.Tests;

// Pins parse, never execute, their target. The routing adapter stays on pwsh until slice 2 (#6144).
public class ProductOsPinTests
{
    [Fact]
    public void The_real_native_source_passes_the_native_guard() => Assert.Empty(NativePin(NativePlan()));

    [Fact]
    public void The_default_authority_depends_on_native_source_not_the_legacy_script()
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "quality"));
            Directory.CreateDirectory(Path.Combine(folder, "tools", "AgentBridge.Quality"));
            File.Copy(Path.Combine(Root(), "quality", "product-os-pin.ps1"), Path.Combine(folder, "quality", "product-os-pin.ps1"));
            var native = Path.Combine(folder, "tools", "AgentBridge.Quality", "PlanCommand.cs");
            var legacy = Path.Combine(folder, "quality", "plan.ps1");
            File.WriteAllText(native, NativePlan());
            File.WriteAllText(legacy, "not a valid legacy plan");
            Assert.Empty(RunnerRouting.ProductOsProblems(folder));
            File.WriteAllText(legacy, Plan());
            File.WriteAllText(native, NativePlan().Replace("\"windows-11-arm\"", "\"ab-ci\"", StringComparison.Ordinal));
            Assert.NotEmpty(RunnerRouting.ProductOsProblems(folder));
        }
        finally { Fixture.Delete(folder); }
    }

    [Fact]
    public void Native_output_and_summary_writes_cannot_be_reordered()
    {
        const string outputs = """Write(lines, options.GetValueOrDefault("--github-output")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_OUTPUT"), output);""";
        const string summary = """Write(md, options.GetValueOrDefault("--summary")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), output);""";
        var plan = NativePlan();
        Assert.Contains(outputs, plan, StringComparison.Ordinal);
        Assert.Contains(summary, plan, StringComparison.Ordinal);
        Assert.NotEmpty(NativePin(plan.Replace(outputs, "SWAP_WRITES", StringComparison.Ordinal)
            .Replace(summary, outputs, StringComparison.Ordinal).Replace("SWAP_WRITES", summary, StringComparison.Ordinal)));
    }

    [Fact]
    public void Native_source_trivia_does_not_change_the_pin() => Assert.Empty(NativePin(NativePlan().Replace("var os =", "/* mapping */ var os =", StringComparison.Ordinal)));

    [Theory]
    [InlineData("\"windows-11-arm\"", "\"ab-ci\"")]
    [InlineData("\"windows-11-arm\"]", "\"windows-11-arm\", \"ubuntu-latest\"]")]
    [InlineData("\"win-arm64\"]", "\"linux-x64\"]")]
    [InlineData("Array.IndexOf(Platforms, platform)", "0")]
    [InlineData("!Has(excluded, p)", "true")]
    [InlineData("whole || Has(productPlatforms, p)", "Has(productPlatforms, p)")]
    [InlineData("!fast || p == \"linux-x64\"", "true")]
    [InlineData("if (os.Length == 0 && product.Length > 0)", "if (os.Length == 0 && product.Length < 0)")]
    [InlineData("outputs[\"product-os\"] = Serialize(os);", "outputs[\"product-os\"] = \"[\\\"ab-ci\\\"]\";")]
    [InlineData("var lines = OutputLines(outputs);", "var lines = outputs.Select(p => $\"{p.Key}={p.Value}\").ToArray();")]
    [InlineData("if (lines.Any(l => l.IndexOfAny(['\\r', '\\n']) >= 0))", "if (false)")]
    [InlineData("JsonSerializer.Serialize(value, Json)", "\"[]\"")]
    [InlineData("new UTF8Encoding(false)", "new UTF8Encoding(true)")]
    [InlineData("var lines = OutputLines(outputs);", "string[] lines; try { lines = OutputLines(outputs); } catch { lines = []; }")]
    [InlineData("var md = new List<string>", "outputs[\"product-os\"] = \"[]\"; var md = new List<string>")]
    [InlineData("var md = new List<string>", "outputs[\"Product-OS\"] = \"[]\"; var md = new List<string>")]
    [InlineData("var md = new List<string>", "outputs[\"product-\" + \"os\"] = \"[]\"; var md = new List<string>")]
    [InlineData("var md = new List<string>", "foreach (var job in jobs) outputs[job] = \"true\"; var md = new List<string>")]
    [InlineData("var md = new List<string>", "os[0] = \"ab-ci\"; var md = new List<string>")]
    [InlineData("var md = new List<string>", "Array.Fill(os, \"ab-ci\"); var md = new List<string>")]
    [InlineData("var md = new List<string>", "var alias = outputs; var md = new List<string>")]
    [InlineData("var md = new List<string> { \"## What runs and why\", \"\" };", "var md = new List<string> { \"## What runs and why\", \"\" }; md.Add(new Action<object?, object?, object?>[] { (a, b, c) => { } }[0] is var Write ? \"\" : \"\");")]
    [InlineData("var md = new List<string> { \"## What runs and why\", \"\" };", "var md = new List<string> { \"## What runs and why\", \"\" }; md.Add(Has(jobs, \"\", out var Write) ? \"\" : \"\");")]
    [InlineData("var md = new List<string>", "Action<string, string> Text = File.AppendAllText; Text(options[\"--github-output\"][0], \"product-os=[]\"); var md = new List<string>")]
    [InlineData("var md = new List<string>", "jobs.Select(File.OpenWrite).Count(); var md = new List<string>")]
    [InlineData("var md = new List<string>", "File.AppendAllText(options[\"--github-output\"][0], \"product-os=[]\"); var md = new List<string>")]
    [InlineData("var md = new List<string>", "output.WriteLine(\"::set-output name=product-os::[]\"); var md = new List<string>")]
    [InlineData("var md = new List<string>", "var t = typeof(PlanCommand).GetMethod(\"Write\"); var md = new List<string>")]
    [InlineData("var md = new List<string>", "void Bypass() { outputs[\"product-os\"] = \"[]\"; } Bypass(); var md = new List<string>")]
    [InlineData("var md = new List<string>", "var md = new System.IO.StreamWriter(\"out\")")]
    [InlineData("namespace AgentBridge.Quality;", "namespace AgentBridge.Quality; using File = System.IO.File;")]
    [InlineData("static class PlanCommand", "static partial class PlanCommand")]
    [InlineData("static class PlanCommand", "#if false\nstatic class Hidden {}\n#endif\nstatic class PlanCommand")]
    [InlineData("return lines;", "return [\"product-os=[]\"];")]
    [InlineData("Write(lines, options", "Write([\"product-os=[]\"], options")]
    [InlineData("var lines = OutputLines(outputs);", "/* var lines = OutputLines(outputs); */ var lines = new[] { \"product-os=[]\" };")]
    [InlineData("static string Runner(", "static string OtherRunner(")]
    [InlineData("static string Runner(", "static string Extra() => \"[]\"; static string Runner(")]
    [InlineData("using System.Text;", "using System.IO;")]
    [InlineData("namespace AgentBridge.Quality;", "namespace Other;")]
    [InlineData("const string Usage", "static readonly string Usage")]
    [InlineData("internal static int Run(", "internal static int OtherRun(")]
    [InlineData("var md = new List<string>", "var j = \"\"; var md = new List<string>")]
    [InlineData("var md = new List<string>", "if (false) return 0; var md = new List<string>")]
    [InlineData("var md = new List<string> { \"## What runs and why\", \"\" };", "var md = new List<string> { \"## What runs and why\", \"\" }; md.Add(os[0]);")]
    [InlineData("var md = new List<string> { \"## What runs and why\", \"\" };", "var md = new List<string> { \"## What runs and why\", \"\" }; job();")]
    [InlineData("var md = new List<string> { \"## What runs and why\", \"\" };", "var md = new List<string> { \"## What runs and why\", \"\" }; md.Add(new string('x', 1));")]
    public void A_native_map_output_write_or_guard_bypass_is_caught(string from, string to)
    {
        var plan = NativePlan().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(from, plan, StringComparison.Ordinal);
        Assert.NotEmpty(NativePin(plan.Replace(from, to, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("this is not C# source")]
    [InlineData("namespace AgentBridge.Quality; static class PlanCommand {}")]
    [InlineData("namespace AgentBridge.Quality; static class PlanCommand { internal static int Run() => 0; }")]
    public void Missing_or_unsupported_native_source_fails_closed(string source)
    {
        var folder = Fixture.ScratchFolder();
        try { Assert.NotEmpty(RunnerRouting.ProductOsProblems(Root(), Path.Combine(folder, "missing.cs"))); }
        finally { Fixture.Delete(folder); }
        Assert.NotEmpty(NativePin(source));
    }

    static string NativePlan() => File.ReadAllText(Path.Combine(Root(), "tools", "AgentBridge.Quality", "PlanCommand.cs"));

    static List<string> NativePin(string plan)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "PlanCommand.cs");
            File.WriteAllText(path, plan);
            return ProductOsPin.Problems(File.ReadAllText(path));
        }
        finally { Fixture.Delete(folder); }
    }

    static string Root() => ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static string Plan() => File.ReadAllText(Path.Combine(Root(), "quality", "plan.ps1"));

}
