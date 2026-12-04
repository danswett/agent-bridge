using System.Text.Json;
using AgentBridge.Quality;

public sealed class SliceFormCheckCommandTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("slice-form-").FullName;
    static readonly string[] Fields = ["outcome", "size (400 lines or fewer)", "acceptance criteria",
        "failing-first test", "files or area", "hold group", "sensitive yes or no", "model", "end-when"];
    static readonly string[] Headings = ["One outcome", "Size estimate (whole lines)", "Acceptance criteria",
        "Failing-first test named", "Files expected to change", "Parallel group", "Sensitive?", "Model", "End when"];
    static readonly string[] Values = ["Keep URLs: https://example.test/a:b", "free text, not normalized",
        "Acceptance: preserves colons", "Named_test_fails_first", "tools: quality", "independent", "No", "caller model", "green"];

    static string Body(int omitted = -1, string? sensitivity = null, int style = 0, string? replacement = null) =>
        string.Join("\r\n", Headings.Select((heading, i) => i == omitted && replacement is null ? "" :
            style switch
            {
                1 => $"**{heading.ToUpperInvariant()}:** {(i == omitted ? replacement : null) ?? (i == 6 ? sensitivity : null) ?? Values[i]}",
                2 => $"{heading}: {(i == omitted ? replacement : null) ?? (i == 6 ? sensitivity : null) ?? Values[i]}",
                _ => $"### {heading}\r\n{(i == omitted ? replacement : null) ?? (i == 6 ? sensitivity : null) ?? Values[i]}"
            }));

    (int Exit, string Output) Run(string body, params string[] options)
    {
        var path = Path.Combine(directory, "body,with-comma.md");
        File.WriteAllText(path, body);
        var output = new StringWriter();
        return (Program.Run(["slice-form-check", "--body", path, .. options], output), output.ToString());
    }

    static string[] Missing(string output)
    {
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("missingFields").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    [Theory]
    [InlineData(0, "1")]
    [InlineData(1, "400")]
    [InlineData(2, "200")]
    public void Complete_forms_accept_heading_and_inline_aliases_without_normalizing_free_text(int style, string size)
    {
        var result = Run(Body(style: style), "--size-lines", size);
        Assert.Equal(0, result.Exit);
        Assert.Empty(Missing(result.Output));
        Assert.Contains("caller-supplied", result.Output, StringComparison.Ordinal);
        Assert.Contains("not cross-checked", result.Output, StringComparison.Ordinal);
        Assert.Contains("non-authoritative", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Size estimate (whole lines): 100 (estimated):")]
    [InlineData("**Size estimate (whole lines):** 100 (estimated):")]
    public void Parenthesized_size_values_ending_in_colons_remain_inline_content(string sizeLine)
    {
        var result = Run(Body(1) + "\n" + sizeLine, "--size-lines", "100");
        Assert.Equal(0, result.Exit);
        Assert.Empty(Missing(result.Output));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Each_omission_returns_the_canonical_missing_field(int omitted)
    {
        var result = Run(Body(omitted), "--size-lines", "100");
        Assert.Equal(1, result.Exit);
        Assert.Equal([Fields[omitted]], Missing(result.Output));
    }

    [Fact]
    public void Empty_body_reports_all_nine_fields_in_source_order()
    {
        var result = Run("", "--size-lines", "100");
        Assert.Equal(1, result.Exit);
        Assert.Equal(Fields, Missing(result.Output));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("_No response_")]
    [InlineData("NO RESPONSE")]
    [InlineData("```csharp\r\n```\r\n_No response_")]
    public void Empty_values_placeholders_and_fence_markers_do_not_supply_a_field(string text)
    {
        var result = Run(Body(0, replacement: text), "--size-lines", "100");
        Assert.Equal(1, result.Exit);
        Assert.Equal(["outcome"], Missing(result.Output));
    }

    [Theory]
    [InlineData("perhaps", 1)]
    [InlineData("yesterday", 1)]
    [InlineData("nope", 1)]
    [InlineData("YES: scoped", 0)]
    [InlineData("true (sensitive)", 0)]
    [InlineData("FALSE", 0)]
    public void Sensitivity_requires_a_source_compatible_yes_no_true_false_prefix(string value, int exit)
    {
        var result = Run(Body(sensitivity: value), "--size-lines", "100");
        Assert.Equal(exit, result.Exit);
        Assert.Equal(exit == 0 ? [] : new[] { Fields[6] }, Missing(result.Output));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("401")]
    [InlineData("-1")]
    public void Out_of_bounds_normalized_estimates_mark_size_missing(string size)
    {
        var result = Run(Body(), "--size-lines", size);
        Assert.Equal(1, result.Exit);
        Assert.Equal([Fields[1]], Missing(result.Output));
    }

    [Fact]
    public void Recognized_aliases_and_colon_content_survive_unknown_heading_resets()
    {
        var aliases = new[] { "Outcome", "Size", "Acceptance", "Failing first test", "Area",
            "Hold group", "Sensitive", "Model", "End-when" };
        var body = string.Join("\n", aliases.Select((h, i) => $"## {h.ToUpperInvariant()}\n{Values[i]}"));
        Assert.Equal(0, Run(body, "--size-lines", "1").Exit);
        Assert.Equal(["outcome"], Missing(Run(Body(0, replacement: "## Unrelated\nnot an outcome"),
            "--size-lines", "1").Output));
        Assert.Equal(0, Run(Body(0, replacement: "```\nReason: https://example.test/a:b\n```"),
            "--size-lines", "1").Exit);
    }

    [Theory]
    [InlineData(0, "Outcome")]
    [InlineData(1, "Size (400 lines or fewer)")]
    [InlineData(2, "Acceptance")]
    [InlineData(3, "Failing first test named")]
    [InlineData(4, "Files")]
    [InlineData(4, "Files expected")]
    [InlineData(4, "Area")]
    [InlineData(5, "Hold group")]
    [InlineData(6, "Sensitive")]
    [InlineData(8, "End-when")]
    public void Alternate_inline_bold_aliases_supply_the_same_fields(int field, string alias)
    {
        var result = Run(Body(field) + $"\n**{alias.ToUpperInvariant()}:** {Values[field]}", "--size-lines", "1");
        Assert.Equal(0, result.Exit);
        Assert.Empty(Missing(result.Output));
    }

    [Fact]
    public void A_normalized_estimate_does_not_replace_a_placeholder_body_size_field()
    {
        Assert.Equal([Fields[1]], Missing(Run(Body(1, replacement: "_No response_"),
            "--size-lines", "400").Output));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--size-lines|secret-not-integer")]
    [InlineData("--size-lines|2147483648")]
    [InlineData("--size-lines|1.5")]
    [InlineData("--size-lines|1|--size-lines|2")]
    [InlineData("--size-lines|1|--secret-unknown")]
    [InlineData("--size-lines")]
    public void Invalid_arguments_fail_visibly_without_echoing_supplied_values(string options)
    {
        var result = Run(Body(), options.Length == 0 ? [] : options.Split('|'));
        Assert.Equal(2, result.Exit);
        Assert.Contains("slice-form-check:", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("missingFields", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--size-lines|1")]
    [InlineData("--body|secret-missing-file|--size-lines|1")]
    [InlineData("--body||--size-lines|1")]
    [InlineData("--body|a|--body|b|--size-lines|1")]
    public void Missing_unreadable_or_duplicate_body_inputs_are_errors(string options)
    {
        var output = new StringWriter();
        Assert.Equal(2, Program.Run(["slice-form-check", .. options.Split('|')], output));
        Assert.Contains("slice-form-check:", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_directory_cannot_be_read_as_a_body_file()
    {
        var output = new StringWriter();
        Assert.Equal(2, Program.Run(["slice-form-check", "--body", directory, "--size-lines", "1"], output));
        Assert.Contains("cannot read", output.ToString(), StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
