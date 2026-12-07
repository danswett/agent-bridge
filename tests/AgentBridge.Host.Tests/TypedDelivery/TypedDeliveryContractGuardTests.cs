using System.Reflection;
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
        var type = typeof(TypedDeliveryContractTests);
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.GetCustomAttributes<FactAttribute>().Any()).ToList();
        Assert.NotEmpty(methods);
        foreach (var method in methods)
        {
            Assert.All(method.GetCustomAttributes<FactAttribute>(), a => Assert.True(string.IsNullOrEmpty(a.Skip), $"{method.Name} is skipped"));
            Assert.All(method.GetCustomAttributes<DataAttribute>(), a => Assert.True(string.IsNullOrEmpty(a.Skip), $"{method.Name} has skipped data"));
        }
        // A Category trait would take it out of ring 0's filter; on the class it would take out every test.
        var traits = type.GetCustomAttributesData().Concat(methods.SelectMany(m => m.GetCustomAttributesData()))
            .Where(a => a.AttributeType == typeof(TraitAttribute))
            .Select(a => (string?)a.ConstructorArguments[0].Value);
        Assert.DoesNotContain("Category", traits, StringComparer.OrdinalIgnoreCase);

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var sources = Directory.EnumerateFiles(Path.Combine(root.FullName, ".github"), "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root.FullName, "quality"), "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".yml" or ".yaml" or ".ps1" or ".psm1" or ".json" or ".md");
        var exclusion = new Regex(@"!~|!=|quarantin|skip", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var file in sources)
            foreach (var line in File.ReadLines(file).Where(l => l.Contains("TypedDelivery", StringComparison.OrdinalIgnoreCase)))
                Assert.False(exclusion.IsMatch(line), $"{Path.GetRelativePath(root.FullName, file)} excludes the typed-delivery contract: {line.Trim()}");

        var retry = File.ReadAllText(Path.Combine(root.FullName, "quality", "product-test-retry.ps1"));
        Assert.Matches(@"\$neverRetried = @\('TypedDeliveryContractTests', 'TypedDeliveryContractGuardTests'\)", retry);
    }
}
