using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

public sealed class PublicResultIdentityPolicyTests
{
    // Independent literal expectations from stage-test-results.ps1:20,26-38,92-94
    // at f84fe77b772b15efa43f737b7140e614cbfff3d9; no runtime identity fixtures.
    [Theory]
    [InlineData(null, false, false, false)]
    [InlineData("", false, false, false)]
    [InlineData("Case", true, true, false)]
    [InlineData("_", true, true, false)]
    [InlineData("_Case9", true, true, false)]
    [InlineData("9Case", false, false, false)]
    [InlineData("Case`1", true, true, false)]
    [InlineData("Case`12", true, true, false)]
    [InlineData("Case`", false, false, false)]
    [InlineData("Case`1Suffix", false, false, false)]
    [InlineData("Case`\u0661", false, false, false)]
    [InlineData("Outer`1+Inner`2", true, false, false)]
    [InlineData("Pack.Outer+Inner", true, false, false)]
    [InlineData("Pack..Inner", false, false, false)]
    [InlineData("+Case", false, false, false)]
    [InlineData("Case.", false, false, false)]
    [InlineData("Case<T>", false, false, false)]
    [InlineData("Case[Type]", false, false, false)]
    [InlineData("Case`1[Type]", false, false, false)]
    [InlineData("\u03a9Case", true, true, false)]
    [InlineData("\u4e2d\u6587", true, true, false)]
    [InlineData("A\u0301\u0661", true, true, false)]
    [InlineData("\u0301Case", false, false, false)]
    [InlineData("\u0661Case", false, false, false)]
    [InlineData("Case\u2160", false, false, false)]
    [InlineData("Case.dll", true, false, true)]
    [InlineData("Case.DLL", true, false, false)]
    [InlineData("Case.Dll", true, false, false)]
    [InlineData("MiXeD.Tests.dll", true, false, true)]
    [InlineData("9Case.dll", false, false, true)]
    [InlineData("-Case.dll", false, false, true)]
    [InlineData("Case-name.dll", false, false, true)]
    [InlineData("A\u0301.dll", true, false, false)]
    [InlineData("\u4e2d\u0661.dll", true, false, true)]
    [InlineData(".dll", false, false, false)]
    [InlineData("..dll", false, false, true)]
    [InlineData("Case.exe", true, false, false)]
    [InlineData("Case()", false, false, false)]
    [InlineData("Case(value: 1)", false, false, false)]
    [InlineData("Case name", false, false, false)]
    [InlineData(" Case", false, false, false)]
    [InlineData("Case ", false, false, false)]
    [InlineData("Case\n", false, false, false)]
    [InlineData("Case\r\n", false, false, false)]
    [InlineData("Case/Name.dll", false, false, false)]
    [InlineData(@"Case\Name.dll", false, false, false)]
    [InlineData("Case:Name", false, false, false)]
    [InlineData("Case,Name", false, false, false)]
    [InlineData("Case\0", false, false, false)]
    public void Legacy_role_grammar_truth_table_is_preserved(string? value, bool className, bool method, bool assembly)
    {
        Assert.Equal(className, PublicResultIdentityPolicy.IsClassName(value, default));
        Assert.Equal(method, PublicResultIdentityPolicy.IsMethodName(value, default));
        Assert.Equal(assembly, PublicResultIdentityPolicy.IsAssemblyName(value, default));
    }

    [Fact]
    public void Length_limit_applies_to_every_role()
    {
        AssertRoles(new string('A', 600), default, true);
        AssertRoles(new string('A', 601), default, false);
        Assert.True(PublicResultIdentityPolicy.IsAssemblyName(new string('A', 596) + ".dll", default));
        Assert.False(PublicResultIdentityPolicy.IsAssemblyName(new string('A', 597) + ".dll", default));
    }

    [Theory]
    [InlineData("Ambernode")]
    [InlineData("Cobaltnode")]
    [InlineData("Jaderunner")]
    [InlineData("Saffronuser")]
    [InlineData("Indigouser")]
    [InlineData("Silveruser")]
    public void Every_supplied_identity_source_is_checked_in_every_role(string token)
    {
        var identity = new PublicResultIdentityContext("Ambernode", "Cobaltnode", "Jaderunner",
            "Saffronuser", "Indigouser", "Silveruser");
        var value = "By_" + token.ToUpper(CultureInfo.CurrentCulture);
        AssertRoles(value, default, true);
        AssertRoles(value, identity, false);
        Assert.False(PublicResultIdentityPolicy.IsAssemblyName(value + ".dll", identity));
    }

    [Theory]
    [InlineData("Cinder", false)]
    [InlineData("cinDeR", false)]
    [InlineData("By_Cinder", false)]
    [InlineData("Cinder_Case", false)]
    [InlineData("By_Cinder_Case", false)]
    [InlineData("XCinder", true)]
    [InlineData("CinderX", true)]
    [InlineData("9Cinder", true)]
    [InlineData("Cinder9", true)]
    [InlineData("\u03a9Cinder", true)]
    [InlineData("Cinder\u03a9", true)]
    [InlineData("\u0661Cinder", true)]
    [InlineData("Cinder\u0661", true)]
    [InlineData("A\u0301Cinder", false)]
    [InlineData("Cinder\u0301", false)]
    public void Private_words_use_letter_and_decimal_digit_boundaries(string value, bool allowed)
    {
        var identity = new PublicResultIdentityContext("Cinder", null, null, null, null, null);
        // A leading identifier character makes digit-boundary rows grammatical in both roles.
        AssertRoles("A_" + value, identity, allowed);
        Assert.Equal(allowed, PublicResultIdentityPolicy.IsAssemblyName(value + ".dll", identity));
        Assert.False(PublicResultIdentityPolicy.IsClassName("Pack.Cinder+Inner", identity));
        Assert.False(PublicResultIdentityPolicy.IsAssemblyName("Pack-Cinder.dll", identity));
    }

    [Theory]
    [InlineData("runner")]
    [InlineData("RUNNER")]
    [InlineData("runneradmin")]
    [InlineData("RunnerAdmin")]
    [InlineData("root")]
    [InlineData("ROOT")]
    [InlineData("system")]
    [InlineData("SYSTEM")]
    public void Ordinary_accounts_do_not_exempt_unrelated_private_names(string account)
    {
        var identity = new PublicResultIdentityContext(account, "Cinder", account, account, account, account);
        AssertRoles("By_" + account, identity, true);
        Assert.True(PublicResultIdentityPolicy.IsAssemblyName(account + ".dll", identity));
        AssertRoles("By_Cinder", identity, false);
        Assert.False(PublicResultIdentityPolicy.IsAssemblyName("Cinder.dll", identity));
    }

    [Fact]
    public void Identity_sources_are_literal_tokens()
    {
        var identity = new PublicResultIdentityContext("Cinder.Box", "Jade+Box", "[", "*", null, null);
        Assert.False(PublicResultIdentityPolicy.IsClassName("Pack.Cinder.Box", identity));
        Assert.False(PublicResultIdentityPolicy.IsClassName("Pack.Jade+Box", identity));
        Assert.True(PublicResultIdentityPolicy.IsClassName("Pack.CinderXBox", identity));
        Assert.True(PublicResultIdentityPolicy.IsClassName("Pack.JadeBox", identity));
        Assert.False(PublicResultIdentityPolicy.IsAssemblyName("Cinder.Box.dll", identity));
        Assert.True(PublicResultIdentityPolicy.IsAssemblyName("CinderXBox.dll", identity));
    }

    [Fact]
    public void Missing_sources_do_not_capture_identity()
    {
        AssertRoles("By_Cinder", default, true);
        AssertRoles("By_Cinder", new("", null, "", null, "", null), true);
        AssertRoles("runner_extra", new("runner_extra", null, null, null, null, null), false);
        AssertRoles("By_Cinder", new(" Cinder ", null, null, null, null, null), true);
    }

    // Literal allowed results from the legacy escaped private-token regex with current-culture -match.
    [Theory]
    [InlineData("class", "en-US", "indigo", "By_\u0130ND\u0130GO", false)]
    [InlineData("method", "en-US", "indigo", "By_\u0130ND\u0130GO", false)]
    [InlineData("assembly", "en-US", "indigo", "By_\u0130ND\u0130GO", false)]
    [InlineData("class", "en-US", "\u0130brahim", "By_Ibrahim", false)]
    [InlineData("method", "en-US", "\u0130brahim", "By_Ibrahim", false)]
    [InlineData("assembly", "en-US", "\u0130brahim", "By_Ibrahim", false)]
    [InlineData("class", "en-US", "\u0130brahim", "By_ibrahim", false)]
    [InlineData("method", "en-US", "\u0130brahim", "By_ibrahim", false)]
    [InlineData("assembly", "en-US", "\u0130brahim", "By_ibrahim", false)]
    [InlineData("class", "en-US", "indigo", "By_INDIGO", false)]
    [InlineData("method", "en-US", "indigo", "By_INDIGO", false)]
    [InlineData("assembly", "en-US", "indigo", "By_INDIGO", false)]
    [InlineData("class", "tr-TR", "indigo", "By_\u0130ND\u0130GO", false)]
    [InlineData("method", "tr-TR", "indigo", "By_\u0130ND\u0130GO", false)]
    [InlineData("assembly", "tr-TR", "indigo", "By_\u0130ND\u0130GO", false)]
    [InlineData("class", "tr-TR", "\u0130brahim", "By_Ibrahim", true)]
    [InlineData("method", "tr-TR", "\u0130brahim", "By_Ibrahim", true)]
    [InlineData("assembly", "tr-TR", "\u0130brahim", "By_Ibrahim", true)]
    [InlineData("class", "tr-TR", "\u0130brahim", "By_ibrahim", false)]
    [InlineData("method", "tr-TR", "\u0130brahim", "By_ibrahim", false)]
    [InlineData("assembly", "tr-TR", "\u0130brahim", "By_ibrahim", false)]
    [InlineData("class", "tr-TR", "indigo", "By_INDIGO", true)]
    [InlineData("method", "tr-TR", "indigo", "By_INDIGO", true)]
    [InlineData("assembly", "tr-TR", "indigo", "By_INDIGO", true)]
    public void Private_identity_matching_preserves_legacy_current_culture_truth_table(
        string role, string culture, string source, string value, bool allowed)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var legacyPrivate = new Regex($@"(?<![\p{{L}}\p{{Nd}}]){Regex.Escape(source)}(?![\p{{L}}\p{{Nd}}])",
                RegexOptions.IgnoreCase);
            var name = role == "assembly" ? value + ".dll" : value;
            Assert.Equal(allowed, !legacyPrivate.IsMatch(name));
            var identity = new PublicResultIdentityContext(source, null, null, null, null, null);
            AssertRoles(value, default, true);
            Assert.True(PublicResultIdentityPolicy.IsAssemblyName(value + ".dll", default));
            var actual = role switch
            {
                "class" => PublicResultIdentityPolicy.IsClassName(name, identity),
                "method" => PublicResultIdentityPolicy.IsMethodName(name, identity),
                "assembly" => PublicResultIdentityPolicy.IsAssemblyName(name, identity),
                _ => throw new ArgumentOutOfRangeException(nameof(role))
            };
            Assert.Equal(allowed, actual);
            AssertRoles("By_Runner", new("RUNNER", null, null, null, null, null), true);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void Ordinary_private_witnesses_follow_the_current_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (var token in new[] { "Ambernode", "Cobaltnode", "Jaderunner", "Saffronuser", "Indigouser", "Silveruser" })
                Every_supplied_identity_source_is_checked_in_every_role(token);
            Private_words_use_letter_and_decimal_digit_boundaries("cinDeR", false);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    public static TheoryData<string, bool, string, string> NumberedMachineCases()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,
            "tests", "AgentBridge.Quality.Tests", "Fixtures", "public-result-identities.json")));
        var fixture = document.RootElement;
        var cases = fixture.GetProperty("cases");
        Assert.Equal(14, cases.GetArrayLength());
        var nestedClass = FixtureString(fixture.GetProperty("nestedClass"));
        var assembly = FixtureString(fixture.GetProperty("assembly"));
        var data = new TheoryData<string, bool, string, string>();
        foreach (var row in cases.EnumerateArray())
            data.Add(FixtureString(row.GetProperty("value")), row.GetProperty("allowed").GetBoolean(), nestedClass, assembly);
        return data;
    }

    static string FixtureString(JsonElement element)
    {
        var value = Assert.IsType<string>(element.GetString());
        Assert.NotEmpty(value);
        return value;
    }

    [Theory]
    [MemberData(nameof(NumberedMachineCases))]
    public void Numbered_virtual_machine_words_are_refused(string value, bool allowed, string nestedClass, string assembly)
    {
        AssertRoles("A_" + value, default, allowed);
        // Combining marks are invalid assembly grammar regardless of identity.
        if (!value.Contains('\u0301'))
            Assert.Equal(allowed, PublicResultIdentityPolicy.IsAssemblyName(value + ".dll", default));
        Assert.False(PublicResultIdentityPolicy.IsClassName(nestedClass, default));
        Assert.False(PublicResultIdentityPolicy.IsAssemblyName(assembly, default));
    }

    static void AssertRoles(string value, PublicResultIdentityContext identity, bool allowed)
    {
        Assert.Equal(allowed, PublicResultIdentityPolicy.IsClassName(value, identity));
        Assert.Equal(allowed, PublicResultIdentityPolicy.IsMethodName(value, identity));
    }
}
