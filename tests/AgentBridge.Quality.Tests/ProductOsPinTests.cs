namespace AgentBridge.Quality.Tests;

// Both source pins parse, never execute, their target. Native is the default authority; the legacy AST proof and
// its mutation allocation stay active while workflow/byte-oracle callers require plan.ps1. These start pwsh and
// run in ring 0 too, so a draft's fast ring checks the pins (#4104, #4306, R4zzB842 P3).
public class ProductOsPinTests
{
    const string AfterWrites = "if ($productOs.Count -eq 0 -and $productIds.Count -gt 0)";
    const string AfterOutput = "$outputs['product-os'] = ConvertTo-JsonArray $productOs";

    [Fact]
    public void The_real_plan_passes() => Assert.Empty(Pin(Plan()));

    [Theory]
    [InlineData(AfterWrites, "$productOs += 'ab-ci'")]
    [InlineData(AfterWrites, "$productOs.Add('ab-ci')")]
    [InlineData(AfterWrites, "$productOs[0] = 'ab-ci'")]
    [InlineData(AfterWrites, "$PRODUCTOS = @('ab-ci')")]
    [InlineData(AfterWrites, "${productOs} = @('ab-ci')")]
    [InlineData(AfterWrites, "$script:productOs = @('ab-ci')")]
    [InlineData(AfterWrites, "$null = \"$($productOs = @(\"ab-ci\"))\"")]
    [InlineData(AfterWrites, "[ref]$productOs")]
    [InlineData(AfterWrites, "Set-Variable -Name ('product' + 'Os') -Value @('ab-ci')")]
    [InlineData(AfterWrites, "(Get-Variable productOs).Value = @('ab-ci')")]
    [InlineData(AfterWrites, "Invoke-Expression ('$product' + 'Os = 1')")]
    [InlineData(AfterWrites, "& ('Set-' + 'Variable') productOs @('ab-ci')")]
    [InlineData(AfterWrites, "$runners['win-x64'] = 'ab-ci'")]
    [InlineData(AfterWrites, "$runners.Add('x', 'ab-ci')")]
    [InlineData(AfterOutput, "$outputs[\"product-os\"] = '[\"ab-ci\"]'")]
    [InlineData(AfterOutput, "$outputs['Product-OS'] = '[\"ab-ci\"]'")]
    [InlineData(AfterOutput, "$outputs.'product-os' = '[]'")]
    [InlineData(AfterOutput, "$outputs[('product' + '-os')] = '[]'")]
    [InlineData(AfterOutput, "$outputs.Remove('product-os')")]
    // P1-2: a computed key, or a job name, after the product-os statement.
    [InlineData(AfterOutput, "$job = 'product' + '-os'; $outputs[$job] = '[\"ab-ci\"]'")]
    [InlineData(AfterOutput, "foreach ($job in @('product' + '-os')) { $outputs[$job] = '[\"ab-ci\"]' }")]
    [InlineData(AfterOutput, "foreach ($job in $Jobs) { $outputs[$job] = 'true' }")]
    [InlineData(AfterOutput, "$k = 'product-' + 'os'; $outputs[$k] = '[]'")]
    // Splatting: a map of parameters can carry -OutVariable or a name.
    [InlineData(AfterWrites, "$p = @{ Name = 'product' + 'Os'; Value = @('ab-ci') }; New-Variable @p -Force")]
    [InlineData(AfterWrites, "$p = @{ OutVariable = 'product' + 'Os' }; Write-Output 'ab-ci' @p")]
    [InlineData(AfterOutput, "$p = @{ Path = $env:GITHUB_STEP_SUMMARY }; ConvertTo-JsonArray @p")]
    // The output file, another way.
    [InlineData(AfterOutput, "'product-os=[\"ab-ci\"]' >> $env:GITHUB_OUTPUT")]
    [InlineData(AfterOutput, "Add-Content -Path ([Environment]::GetEnvironmentVariable('GITHUB_' + 'OUTPUT')) -Value x")]
    [InlineData(AfterOutput, "Write-Host ('::set-output name=product' + '-os::[\"ab-ci\"]')")]
    [InlineData(AfterOutput, "$lines += 'x=1'")]
    // R8c (#4306 P2/P3): dot-sourcing, a built GITHUB_OUTPUT line, and an input or environment value as a product-os value.
    // R4zzB842 P1-A: a function, filter, alias, module or type that replaces a command the write or the output uses.
    [InlineData(AfterWrites, "function ConvertTo-JsonArray($items) { '[\"ab-ci\"]' }")]
    [InlineData(AfterWrites, "function ForEach-Object { 'ab-ci' }")]
    [InlineData(AfterWrites, "function Where-Object { $true }")]
    [InlineData(AfterWrites, "function ConvertTo-Json { '[\"ab-ci\"]' }")]
    [InlineData(AfterWrites, "function global:ConvertTo-Json { '[\"ab-ci\"]' }")]
    [InlineData(AfterWrites, "filter ForEach-Object { 'ab-ci' }")]
    [InlineData(AfterWrites, "Set-Alias ForEach-Object Write-Output -Force")]
    [InlineData(AfterWrites, "sal ForEach-Object Write-Output")]
    [InlineData(AfterWrites, "New-Alias -Name ConvertTo-Json -Value Write-Output -Force")]
    [InlineData(AfterWrites, "nal ConvertTo-Json Write-Output")]
    [InlineData(AfterWrites, "Import-Module ./evil.psm1")]
    [InlineData(AfterWrites, "Add-Type -TypeDefinition 'public static class X { }'")]
    [InlineData(AfterWrites, "Update-TypeData -TypeName System.String -MemberType ScriptMethod -MemberName X -Value { 'ab-ci' }")]
    [InlineData(AfterWrites, ". ./x.ps1")]
    // R4zzB858: an in-process write to the output file (any command, env read or type outside plan.ps1's own), and an
    // error setting or trap that would silence the line-break throw; an owned function defined twice.
    [InlineData(AfterOutput, "$p = 'GITHUB_' + 'OUTPUT'; $w = New-Object IO.StreamWriter((Get-Item \"env:$p\").Value, $true); $w.WriteLine('product-' + 'os=[\"ab-ci\"]'); $w.Close()")]
    [InlineData(AfterOutput, "$p = 'GITHUB_' + 'OUTPUT'; Start-Transcript -Append -Path (Get-Item \"env:$p\").Value")]
    [InlineData(AfterOutput, "Write-Host ('::set-' + 'output name=product' + '-os::[\"ab-ci\"]')")]
    [InlineData(AfterOutput, "Write-Output ('::set-' + 'output name=product' + '-os::[\"ab-ci\"]')")]
    [InlineData(AfterOutput, "$x = $env:HOME")]
    [InlineData(AfterOutput, "$w = [System.Text.StringBuilder]::new()")]
    [InlineData(AfterWrites, "$ErrorActionPreference = 'SilentlyContinue'")]
    [InlineData(AfterWrites, "$global:ErrorActionPreference = 'Ignore'")]
    [InlineData(AfterWrites, "trap { continue }")]
    [InlineData(AfterWrites, "function Text($s) { $s }")]
    // R4zzB871 (Quality's ruling: a lint against accidents and plain edits): default parameters, the host, drive-qualified
    // variables, reflection members, string .ForEach/.Where and -MemberName, and a bare expression that would print.
    [InlineData(AfterOutput, "$PSDefaultParameterValues['Add-Content:Path'] = 'x'")]
    [InlineData(AfterOutput, "$PSDefaultParameterValues.Add('*:Path', 'x')")]
    [InlineData(AfterOutput, "$global:PSDefaultParameterValues = @{}")]
    [InlineData(AfterOutput, "$Host.UI.WriteLine('::set-' + 'output name=product' + '-os::[]')")]
    [InlineData(AfterOutput, "$x = ${alias:ForEach-Object}")]
    [InlineData(AfterOutput, "${c:/tmp/out.txt} = 'product-' + 'os=[]'")]
    [InlineData(AfterOutput, "$x = ${/tmp/x}")]
    [InlineData(AfterOutput, "$x = 'a'.GetType().Assembly")]
    [InlineData(AfterOutput, "$x = [string].Module")]
    [InlineData(AfterOutput, "$x = @(1).ForEach('GetType')")]
    [InlineData(AfterOutput, "$x = @(1).Where('x')")]
    [InlineData(AfterOutput, "$x = @(1) | ForEach-Object -MemberName GetType")]
    [InlineData(AfterOutput, "'::set-' + 'output name=product' + '-os::[\"ab-ci\"]'")]
    [InlineData(AfterOutput, "if ($true) { '::set-' + 'output name=product' + '-os::[]' }")]
    [InlineData(AfterWrites, ". $PSScriptRoot/x.ps1")]
    [InlineData(AfterOutput, "Add-Content $env:GITHUB_OUTPUT ('product' + '-os=[\"ab-ci\"]')")]
    [InlineData(AfterOutput, "$lines = @($lines) + ('product' + '-os=[\"ab-ci\"]')")]
    [InlineData(AfterWrites, "$productOs = @($Platform)")]
    [InlineData(AfterWrites, "$productOs = @($env:AB_CI_RUNNER)")]
    public void A_write_in_any_other_shape_is_caught(string after, string shape)
    {
        var plan = Plan();
        var line = plan.Split('\n').Single(l => l.Contains(after, StringComparison.Ordinal));
        Assert.NotEmpty(Pin(plan.Replace(line, line.TrimEnd('\r') + "\n" + shape, StringComparison.Ordinal)));
    }

    // P1-1: the map's values are constants, unchanged; the one write keeps its shape.
    [Theory]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'windows-11-arm'.Replace('windows-11-arm', 'ab-ci')")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'windows-11-arm' -replace '.+', 'ab-ci'")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'ab-' + 'ci'")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'windows-11-arm' + $env:SUFFIX")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'windows-11-arm'; 'x' = $env:RUNNER")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'windows-11-arm'; 'x' = 'ubuntu-latest'")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = \"windows-11-arm\"")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = 'ab-ci'")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = $Platform")]
    [InlineData("'win-arm64' = 'windows-11-arm'", "'win-arm64' = $env:AB_CI_RUNNER")]
    [InlineData("ForEach-Object { $runners[$_] })\n#", "ForEach-Object { $Platform })\n#")]
    // R8c: the help block ends at the FIRST #>, as PowerShell reads it, so a write after it on that line is code.
    [InlineData(".SYNOPSIS\n", ".SYNOPSIS #> $productOs = @('ab-ci') <#\n")]
    [InlineData("ForEach-Object { $runners[$_] })\n#", "ForEach-Object { $runners[$_]; 'ab-ci' })\n#")]
    [InlineData("Where-Object { -not $platform", "Where-Object { $($productOs = 'ab-ci') -or -not $platform")]
    [InlineData("Where-Object { -not $platform", "Where-Object { (Set-Variable x 1) -or -not $platform")]
    [InlineData("$outputs['product-os'] = ConvertTo-JsonArray $productOs", "$outputs['product-os'] = '[\"ab-ci\"]'")]
    [InlineData("function ConvertTo-JsonArray($items) { ConvertTo-Json -InputObject @($items) -Compress }", "function ConvertTo-JsonArray($items) { '[\"ab-ci\"]' }")]
    [InlineData("function Cell(", "function Cel1(")]
    public void A_changed_map_write_or_output_is_caught(string from, string to)
    {
        var plan = Plan().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(from, plan, StringComparison.Ordinal);
        Assert.NotEmpty(Pin(plan.Replace(from, to, StringComparison.Ordinal)));
    }

    // R4zzB842 P1-B: a line break in any output's value would write a second line, product-os=..., to the output file.
    // The plan's own $lines statement (the one the pin holds) must refuse it, whatever builds the value.
    [Theory]
    [InlineData("$outputs['x'] = \"a`nproduct-\" + 'os=[\"ab-ci\"]'")]
    [InlineData("$outputs['x'] = \"a`r`nproduct-\" + 'os=[\"ab-ci\"]'")]
    [InlineData("$outputs['x'] = 'a' + [char]10 + 'product-os=[\"ab-ci\"]'")]
    [InlineData("$outputs['x'] = 'a{0}product-os=[\"ab-ci\"]' -f [char]10")]
    [InlineData("$outputs[\"x`nproduct-os\"] = '[\"ab-ci\"]'")]
    public async Task A_line_break_in_an_output_is_refused_before_the_output_file_is_written(string shape)
    {
        // The pin holds this statement whole, so it is one line of plan.ps1.
        var lines = Plan().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Single(l => l.StartsWith("$lines = ", StringComparison.Ordinal));

        var start = new System.Diagnostics.ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                     "$ErrorActionPreference = 'Stop'; $outputs = [ordered]@{ 'product-os' = '[\"ubuntu-latest\"]' }; " + shape + "; " + lines + "; $lines" })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("line break", await error);
        Assert.DoesNotContain("ab-ci", output);
    }

    // R4zzB858 P2-1: the output statements stay at the top level, where no try can swallow the line-break throw.
    [Fact]
    public void A_pinned_output_statement_inside_a_try_is_caught()
    {
        var plan = Plan().Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = plan.Split('\n').Single(l => l.StartsWith("$lines = ", StringComparison.Ordinal));
        Assert.NotEmpty(Pin(plan.Replace(lines, "try { " + lines + " } catch { }", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_real_native_source_is_the_default_pin_authority() => Assert.Empty(RunnerRouting.ProductOsProblems(Root()));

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
    public void A_native_map_output_write_or_guard_bypass_is_caught(string from, string to)
    {
        var plan = NativePlan().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(from, plan, StringComparison.Ordinal);
        Assert.NotEmpty(NativePin(plan.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void Missing_or_unsupported_native_source_fails_closed()
    {
        var folder = Fixture.ScratchFolder();
        try { Assert.NotEmpty(RunnerRouting.ProductOsProblems(Root(), Path.Combine(folder, "missing.cs"))); }
        finally { Fixture.Delete(folder); }
        Assert.NotEmpty(NativePin("this is not C# source"));
    }

    static string NativePlan() => File.ReadAllText(Path.Combine(Root(), "tools", "AgentBridge.Quality", "PlanCommand.cs"));

    static List<string> NativePin(string plan)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "PlanCommand.cs");
            File.WriteAllText(path, plan);
            return RunnerRouting.ProductOsProblems(Root(), path);
        }
        finally { Fixture.Delete(folder); }
    }

    static string Root() => ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static string Plan() => File.ReadAllText(Path.Combine(Root(), "quality", "plan.ps1"));

    static List<string> Pin(string plan)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "plan.ps1");
            File.WriteAllText(path, plan);
            return RunnerRouting.ProductOsProblems(Root(), path);
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }
}
