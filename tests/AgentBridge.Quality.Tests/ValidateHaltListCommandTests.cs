using System.Globalization;
using System.Text;

namespace AgentBridge.Quality.Tests;

public sealed class ValidateHaltListCommandTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "halt policy " + Guid.NewGuid().ToString("N"));
    string Input => Path.Combine(folder, "halts.json");
    const string Valid = """{"v":1,"halted":[]}""";

    public ValidateHaltListCommandTests() => Directory.CreateDirectory(folder);

    (int Code, string Text) Run(byte[] bytes)
    {
        File.WriteAllBytes(Input, bytes);
        using var output = new StringWriter();
        var code = Program.Run(["validate-halt-list", "--path", Input], output);
        Assert.Equal(bytes, File.ReadAllBytes(Input));
        return (code, output.ToString());
    }

    (int Code, string Text) Run(string json) => Run(Encoding.UTF8.GetBytes(json));

    [Theory]
    [InlineData("null", "halt policy must be an object")]
    [InlineData("[]", "halt policy must be an object")]
    [InlineData("1", "halt policy must be an object")]
    [InlineData("{}", "halt policy must contain exactly v and halted")]
    [InlineData("""{"v":1}""", "halt policy must contain exactly v and halted")]
    [InlineData("""{"v":1,"halted":[],"extra":0}""", "halt policy must contain exactly v and halted")]
    [InlineData("""{"V":1,"halted":[]}""", "halt policy must contain exactly v and halted")]
    [InlineData("""{"v":1,"Halted":[]}""", "halt policy must contain exactly v and halted")]
    [InlineData("""{"v":1,"v":1}""", "halt policy must contain exactly v and halted")]
    [InlineData("""{"v":1,"halted":[],"halted":[]}""", "halt policy must contain exactly v and halted")]
    [InlineData("""{"v":1,"v":2,"halted":[]}""", "halt policy must contain exactly v and halted")]
    public void Root_and_exact_case_sensitive_property_set_preserve_refusals(string json, string reason) =>
        Assert.Equal((1, reason + Environment.NewLine), Run(json));

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("1.0")]
    [InlineData("1e0")]
    [InlineData("2147483648")]
    [InlineData("true")]
    [InlineData("\"1\"")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Schema_is_exactly_the_int32_integer_one(string version) =>
        Assert.Equal((1, "halt policy v must be the integer 1" + Environment.NewLine),
            Run("{\"v\":" + version + ",\"halted\":[]}"));

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("\"0.1.1\"")]
    [InlineData("1")]
    [InlineData("false")]
    public void Halted_must_be_an_array(string halted) =>
        Assert.Equal((1, "halt policy halted must be a bounded array" + Environment.NewLine),
            Run("{\"v\":1,\"halted\":" + halted + "}"));

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("false")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Every_entry_must_be_a_string(string entry) =>
        Assert.Equal((1, "halted versions must be strings" + Environment.NewLine),
            Run("{\"v\":1,\"halted\":[" + entry + "]}"));

    [Theory]
    [InlineData("")]
    [InlineData("0.1.00")]
    [InlineData("0.1.01")]
    [InlineData("0.1.-1")]
    [InlineData("0.1.+1")]
    [InlineData("0.2.1")]
    [InlineData("v0.1.1")]
    [InlineData(" 0.1.1")]
    [InlineData("0.1.1 ")]
    [InlineData("0.1.1\n")]
    [InlineData("0.1.1.0")]
    [InlineData("0.1.\u0661")]
    [InlineData("0.1.10000000000000000000")]
    public void Versions_require_the_whole_canonical_ascii_string(string version) =>
        Assert.Equal((1, "invalid halted version" + Environment.NewLine),
            Run(System.Text.Json.JsonSerializer.Serialize(new { v = 1, halted = new[] { version } })));

    [Fact]
    public void Nineteen_digit_runs_over_int64_maximum_keep_the_range_refusal() =>
        Assert.Equal((1, "halted version run exceeds the client range" + Environment.NewLine),
            Run("""{"v":1,"halted":["0.1.9223372036854775808"]}"""));

    [Theory]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    public void Zero_maximum_duplicates_unsorted_and_escaped_values_remain_valid(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal((0, ""), Run("""{"halted":["0.1.9223372036854775807","0.1.0","0.1.42","0.1.42","0.1.\u0031"],"\u0076":1}"""));
            Assert.Equal((0, ""), Run(Valid));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData(1024, 0)]
    [InlineData(1025, 1)]
    public void Array_bound_is_inclusive(int count, int expected)
    {
        var result = Run("{\"v\":1,\"halted\":[" + string.Join(',', Enumerable.Repeat("\"0.1.0\"", count)) + "]}");
        Assert.Equal(expected, result.Code);
        Assert.Equal(expected == 0 ? "" : "halt policy halted must be a bounded array" + Environment.NewLine, result.Text);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(65536, 0)]
    [InlineData(65537, 1)]
    public void Byte_bounds_are_inclusive_and_precede_json_parsing(int size, int expected)
    {
        var result = Run(size == 0 ? "" : Valid.PadRight(size));
        Assert.Equal(expected, result.Code);
        Assert.Equal(expected == 0 ? "" : "halt policy must be 1 through 65536 bytes" + Environment.NewLine, result.Text);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("{")]
    [InlineData("""{"v":1,"halted":[],}""")]
    [InlineData("""{"v":1,/* comment */"halted":[]}""")]
    [InlineData("""{"v":1,"halted":[[[[]]]]}""")]
    [InlineData("""{"v":1,"halted":["0.1.\ud800"]}""")]
    [InlineData("""{"\ud800":1,"halted":[]}""")]
    public void Malformed_or_over_depth_json_refuses_explicitly(string json)
    {
        var result = Run(json);
        Assert.Equal(1, result.Code);
        Assert.NotEmpty(result.Text);
        Assert.DoesNotContain("halted versions must be strings", result.Text);
    }

    [Fact]
    public void Depth_four_reaches_entry_validation_but_utf8_bom_is_not_stripped()
    {
        Assert.Equal((1, "halted versions must be strings" + Environment.NewLine),
            Run("""{"v":1,"halted":[[[]]]}"""));
        var result = Run([0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes(Valid)]);
        Assert.Equal(1, result.Code);
        Assert.NotEmpty(result.Text);
    }

    [Fact]
    public void Invalid_utf8_in_a_version_refuses_without_decoding_replacement()
    {
        var result = Run([.. Encoding.UTF8.GetBytes("""{"v":1,"halted":["0.1."""),
            0xff, .. Encoding.UTF8.GetBytes("\"]}")]);
        Assert.Equal(1, result.Code);
        Assert.NotEmpty(result.Text);
    }

    [Fact]
    public void Current_repository_policy_passes_without_any_writes()
    {
        var path = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "ops", "halts.json");
        var bytes = File.ReadAllBytes(path);
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["validate-halt-list", "--path", path], output));
        Assert.Equal("", output.ToString());
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData()]
    [InlineData("--path")]
    [InlineData("--path", "")]
    [InlineData("--path", "--unknown")]
    [InlineData("--unknown", "x")]
    [InlineData("--path", "x", "--path", "y")]
    public void Invalid_options_fail_before_reading(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["validate-halt-list", .. args], output));
        Assert.Contains("expected --path FILE", output.ToString());
    }

    [Fact]
    public void Missing_file_refuses_instead_of_succeeding()
    {
        using var output = new StringWriter();
        Assert.Equal(1, Program.Run(["validate-halt-list", "--path", Input], output));
        Assert.NotEmpty(output.ToString());
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);
}
