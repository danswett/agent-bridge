using System.Reflection;
using AgentBridge.Quality;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Sdk;

/// <summary>
/// The typed-delivery contract is required: never skipped, tagged out of a ring, quarantined, filtered out or retried
/// (owner Q1, Dec 6, https://github.com/danswett/agent-bridge/issues/4791).
/// </summary>
public sealed class TypedDeliveryContractGuardTests
{
    [Fact]
    public void TypedDeliveryContractIsNeverSkipped()
    {
        Assert.NotEmpty(ContractMethods());
        Assert.Empty(Skipped(typeof(TypedDeliveryContractGuardTests).Assembly.GetTypes().Where(t => !t.IsAbstract)));

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        // A runtime skip passes in the log like a test that ran.
        Assert.Empty(RuntimeSkips(Path.Combine(root.FullName, "tests", "AgentBridge.Host.Tests")));
        // quality/README.md states this policy in prose that names the guard and Skip; prose never filters a test run.
        var sources = Directory.EnumerateFiles(Path.Combine(root.FullName, ".github"), "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root.FullName, "quality"), "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".yml" or ".yaml" or ".ps1" or ".psm1" or ".json").ToList();
        Assert.Contains(sources, f => f.Replace('\\', '/').EndsWith(".github/workflows/ci.yml", StringComparison.Ordinal));
        Assert.DoesNotContain(sources, f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        foreach (var file in sources)
            Assert.Empty(Exclusions(File.ReadAllText(file)).Select(e => $"{Path.GetRelativePath(root.FullName, file)}: {e}"));
    }

    // Only a platform gate may skip, and only off Windows: the ring's Windows legs run every gated case (#9008).
    static readonly string[] PlatformGates = ["WindowsFactAttribute", "WindowsTheoryAttribute"];

    // Every case the ring's FullyQualifiedName~TypedDelivery filter selects is never skipped or tagged out of it (#9008).
    static IEnumerable<string> Skipped(IEnumerable<Type> types)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (var type in types)
            foreach (var method in type.GetMethods(all).Where(m => m.GetCustomAttributes<FactAttribute>().Any()))
            {
                if (!TypedDeliveryRing.Selects($"{type.FullName}.{method.Name}")) continue;
                var name = $"{type.Name}.{method.Name}";
                if (method.GetCustomAttributes<FactAttribute>().Any(a => !string.IsNullOrEmpty(a.Skip) && (OperatingSystem.IsWindows() || !PlatformGates.Contains(a.GetType().Name))))
                    yield return $"{name} is skipped";
                if (method.GetCustomAttributes<DataAttribute>().Any(a => !string.IsNullOrEmpty(a.Skip)))
                    yield return $"{name} has skipped data";
                // A Category trait would take it out of ring 0's filter; on a class it would take out every test.
                var owners = new List<MemberInfo> { method };
                for (var t = type; t is not null; t = t.DeclaringType) owners.Add(t);
                if (method.DeclaringType is { } declaring) owners.Add(declaring);
                if (owners.SelectMany(o => o.GetCustomAttributesData()).Any(a => a.AttributeType == typeof(TraitAttribute) &&
                    string.Equals((string?)a.ConstructorArguments[0].Value, "Category", StringComparison.OrdinalIgnoreCase)))
                    yield return $"{name} has a Category trait";
            }
    }

    const string TestHeader = @"\[\s*(?:Xunit\.)?\w*(?:Fact|Theory)(?:Attribute)?\b[^\]]*\](?:\s*\[[^\]]*\])*\s*(?:(?:public|internal|private|static|async)\s+)*[\w<>?]+\s+(?<m>\w+)\s*\(";

    // A ring case may sit in any file, a partial of the contract (#9007) or of a root class (#9008); its own body is read,
    // its name taken from the namespace and every class declared above it, so a nested class fails closed.
    static IEnumerable<string> RuntimeSkips(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(Path.GetRelativePath(folder, f), @"^(?:bin|obj)[\\/]")))
        {
            var text = File.ReadAllText(file);
            var space = Regex.Match(text, @"(?m)^namespace\s+(?<n>[\w.]+)") is { Success: true } n ? n.Groups["n"].Value : "";
            var classes = Regex.Matches(text, @"\bclass\s+(?<c>\w+)");
            var tests = Regex.Matches(text, TestHeader);
            for (var i = 0; i < tests.Count; i++)
            {
                var owners = string.Join(".", classes.Where(c => c.Index < tests[i].Index).Select(c => c.Groups["c"].Value));
                if (!TypedDeliveryRing.Selects($"{space}.{owners}.{tests[i].Groups["m"].Value}")) continue;
                if (Regex.IsMatch(Body(text, tests[i].Index, tests[i].Index + tests[i].Length - 1), @"Assert\.Skip|SkipException|Skip\.(?:If|Unless)|\bSkip(?:When|Unless)\b"))
                    yield return $"{Path.GetFileName(file)}: {tests[i].Groups["m"].Value}";
            }
        }
    }

    // From the attributes to the block's closing brace, or an expression body's semicolon.
    static string Body(string text, int start, int parameters)
    {
        var depth = 0;
        for (var i = parameters; i < text.Length; i++)
        {
            if (text[i] is '(' or '{') depth++;
            else if (text[i] is ')' or '}') { if (--depth == 0 && text[i] == '}') return text[start..(i + 1)]; }
            else if (text[i] == ';' && depth == 0) return text[start..(i + 1)];
        }
        return text[start..];
    }

    [Fact]
    public void A_runtime_skip_in_a_partial_file_of_the_contract_is_caught()
    {
        var folder = Directory.CreateTempSubdirectory("typed-contract-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "TypedDeliveryContractTests.cs"), "public sealed partial class TypedDeliveryContractTests { }");
            File.WriteAllText(Path.Combine(folder, "TypedDeliveryContractTests.Probe.cs"),
                "public sealed partial class TypedDeliveryContractTests\n{\n    [Fact]\n    public void Contract_probe() => Assert" + ".Skip(\"later\");\n}\n");
            Assert.Equal(["TypedDeliveryContractTests.Probe.cs: Contract_probe"], RuntimeSkips(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_runtime_skip_in_a_ring_case_of_a_root_class_is_caught_and_a_root_case_is_not()
    {
        var folder = Directory.CreateTempSubdirectory("typed-ring-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "DeliveryLaneSchedulerTests.cs"), "public sealed partial class DeliveryLaneSchedulerTests\n{\n" +
                "    [Fact]\n    public void TypedDelivery_probe() => Assert" + ".Skip(\"later\");\n\n    [Fact]\n    public void Root_case() => Assert" + ".Skip(\"later\");\n}\n");
            Directory.CreateDirectory(Path.Combine(folder, "TypedDelivery"));
            File.WriteAllText(Path.Combine(folder, "TypedDelivery", "TypedDeliveryOwnerTests.cs"), "public sealed class TypedDeliveryOwnerTests\n{\n" +
                "    [Theory, InlineData(1)]\n    public void Holds(int n) { if (n > 0) throw new Skip" + "Exception(\"later\"); }\n}\n");
            Assert.Equal(["DeliveryLaneSchedulerTests.cs: TypedDelivery_probe", "TypedDeliveryOwnerTests.cs: Holds"], RuntimeSkips(folder).Order());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_skipped_ring_case_in_a_root_class_is_caught_and_only_a_platform_gate_skips_and_only_off_windows()
    {
        Assert.Equal(["SkippedRootProbe.TypedDelivery_case is skipped"], Skipped([typeof(SkippedRootProbe)]));
        Assert.Equal(OperatingSystem.IsWindows() ? ["TypedDeliveryGateProbe.Gated_case is skipped"] : [], Skipped([typeof(TypedDeliveryGateProbe)]));
    }

    static List<MethodInfo> ContractMethods() =>
        typeof(TypedDeliveryContractTests).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.GetCustomAttributes<FactAttribute>().Any()).ToList();

    [Theory]
    [InlineData("$test = 'TypedDeliveryContractTests.A_typed_delivery_ends_recorded_untyped_or_visibly_parked_within_one_safe_point'\n$exclude = \"FullyQualifiedName!=$test\"")]
    [InlineData("$m = 'Red_on_main'\n$exclude = \"FullyQualifiedName!~$m\"")]
    [InlineData("run: dotnet test --filter \"FullyQualifiedName!~Typed\"")]
    [InlineData("run: dotnet test --filter \"Name!=$($names[0])\"")]
    [InlineData("$exclude = \"FullyQualifiedName!=\"")]
    [InlineData("$exclude = \"FullyQualifiedName!=${{ env.CASE }}\"")]
    [InlineData("env:\n  CASE: TypedDeliveryContractTests\nrun: echo skipping $env:CASE")]
    [InlineData("$test = 'DiscoveryTests.Windows_names_the_process'\nif ($env:OS -eq 'Windows_NT') { $test = 'TypedDeliveryContractTests' }\n$exclude = \"FullyQualifiedName!~$test\"")]
    [InlineData("dotnet test --filter \"displayname!~Red_on_main\"")]
    [InlineData("dotnet test --filter \"Contract!=RedOnMain\"")]
    public void A_typed_delivery_exclusion_built_across_lines_or_from_a_partial_name_is_caught(string text) =>
        Assert.NotEmpty(Exclusions(text));

    [Theory]
    [InlineData("$test = 'DiscoveryTests.Windows_names_the_process'\n$exclude = \"FullyQualifiedName!=$test\"")]
    [InlineData("dotnet test --filter \"FullyQualifiedName!~Class.\"")]
    [InlineData("if: github.event_name != 'push' && matrix.name != 'windows'")]
    [InlineData("--filter \"Category!=Integration&TestCategory!=Live\"")]
    public void An_unrelated_negated_filter_is_not_a_typed_delivery_exclusion(string text) => Assert.Empty(Exclusions(text));

    static readonly Regex Excluding = new(@"!~|!=|quarantin|skip", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A same-line scan missed a filter built from a variable (ci.yml's Restart Manager idiom) or a partial name, so every
    // negated test filter must resolve to a literal that names no part of the contract, or it fails closed.
    static IEnumerable<string> Exclusions(string text)
    {
        var lines = text.Split('\n');
        foreach (var line in lines.Where(l => l.Contains("TypedDelivery", StringComparison.OrdinalIgnoreCase) && Excluding.IsMatch(l)))
            yield return line.Trim();
        var tainted = Regex.Matches(text, @"(?im)^[ \t-]*(?:\$(?:env:|script:|global:)?(?<v>\w+)\s*=|(?<v>[A-Za-z_]\w*)\s*:)[^\r\n]*TypedDelivery")
            .Select(m => m.Groups["v"].Value).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in tainted)
            foreach (var line in lines.Where(l => Excluding.IsMatch(l) && Regex.IsMatch(l,
                @"(?i)(?:\$(?:env:|script:|global:)?\{?|env\.|%)" + Regex.Escape(name) + @"\b")))
                yield return line.Trim();
        var methods = ContractMethods();
        var identities = methods.Select(m => $"{nameof(TypedDeliveryContractTests)}.{m.Name}").ToList();
        foreach (Match filter in Regex.Matches(text, @"(?i)(?<![.\w$-])(?:FullyQualifiedName|Name|ClassName|DisplayName)\s*!\s*[=~]\s*(?<v>[^\s&|""'`),;]*)"))
            foreach (var value in Resolve(filter.Groups["v"].Value, text))
                if (value is null || value.Contains("TypedDelivery", StringComparison.OrdinalIgnoreCase) ||
                    identities.Any(i => i.Contains(value, StringComparison.OrdinalIgnoreCase)))
                    yield return filter.Value;
        // The contract's own traits (Contract=RedOnMain) are filter keys too; negating one drops the contract.
        var keys = typeof(TypedDeliveryContractTests).GetCustomAttributesData().Concat(methods.SelectMany(m => m.GetCustomAttributesData()))
            .Where(a => a.AttributeType == typeof(TraitAttribute)).Select(a => (string)a.ConstructorArguments[0].Value!).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
            foreach (Match filter in Regex.Matches(text, @"(?i)(?<![.\w$-])" + Regex.Escape(key) + @"\s*!\s*[=~]"))
                yield return filter.Value;
    }

    // null is an unresolvable value: an empty, computed or interpolated filter cannot be shown to spare the contract.
    static IEnumerable<string?> Resolve(string value, string text)
    {
        var name = Regex.Match(value, @"^\$(?:env:|script:|global:)?(?<n>\w+)$");
        if (!name.Success) return [value.Length == 0 || value.IndexOfAny(['$', '{', '%']) >= 0 ? null : value];
        var variable = @"\$(?:env:|script:|global:)?" + Regex.Escape(name.Groups["n"].Value);
        var literals = Regex.Matches(text, @"(?im)^[ \t]*" + variable + @"\s*=\s*(?<v>[^\r\n]*?)\s*$")
            .Select(m => Regex.Match(m.Groups["v"].Value, @"^(['""])(?<l>[^'""$\r\n]+)\1$"))
            .Select(m => m.Success ? m.Groups["l"].Value : null).ToList();
        // Any other write (inline in a conditional, +=, ??=) leaves the value unproven.
        var writes = Regex.Matches(text, @"(?i)" + variable + @"\b\s*[-+*/?]{0,2}=(?!=)").Count;
        return literals.Count == 0 || writes != literals.Count ? [null] : literals;
    }
}

// Probes for the guard: abstract, so xunit never runs them.
public abstract class SkippedRootProbe
{
    sealed class ProbeSkipAttribute : FactAttribute { public ProbeSkipAttribute() { Skip = "probe"; } }

    [ProbeSkip]
    public void TypedDelivery_case() { }

    [ProbeSkip]
    public void Root_case() { }
}

public abstract class TypedDeliveryGateProbe
{
    sealed class WindowsFactAttribute : FactAttribute { public WindowsFactAttribute() { Skip = "probe gate"; } }

    [WindowsFact]
    public void Gated_case() { }
}
