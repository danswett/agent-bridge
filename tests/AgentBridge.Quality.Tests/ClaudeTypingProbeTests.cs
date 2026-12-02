using System.Globalization;
using System.Text;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ClaudeTypingProbeTests
{
    static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    [Fact]
    public void Burst_chunks_screen_reads_and_clearing_keep_the_injector_protocol()
    {
        var calls = new List<(string Script, bool Screen)>();
        var pauses = new List<int>();
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        ClaudeTypingProbe.Execute([15], 10, 40, output, (script, screen) =>
        {
            calls.Add((script, screen));
            return screen ? ["size 80 25", "row " + B64("  [0001]-[0002]-["), "row " + B64(new string('\u2500', 10))] : [];
        }, pauses.Add);
        var text = "[0001]-[0002]-[";
        Assert.Equal("agent-bridge-keys 2\nsend " + B64(text) + " 0 0 0\n", calls[0].Script);
        Assert.Equal("agent-bridge-keys 2\nsend " + B64(text[..10]) + " 0 0 40\nsend " + B64(text[10..]) + " 0 0 40\n", calls[6].Script);
        Assert.Equal([800, 800], pauses);
        Assert.Equal(16, calls.Count);
        Assert.Equal(2, calls.Count(c => c.Screen && c.Script == ""));
        var clear = "agent-bridge-keys 2\n" + string.Concat(Enumerable.Repeat("send " + B64(new string('\u0015', 4)) + " 0 0 80\n", 40));
        Assert.All(calls.Where(c => c.Script != "" && c != calls[0] && c != calls[6]), c => Assert.Equal(clear, c.Script));
        Assert.Equal("-- 15 characters, last marker [0003]\n"
            + "one burst      placeholder=False first=   1 last=   2 markers=2\n"
            + "chunks 10/40   placeholder=False first=   1 last=   2 markers=2\n",
            output.ToString().Replace("\r\n", "\n"));
    }

    [Fact]
    public void Screen_uses_last_rule_joins_wrapped_markers_and_detects_paste_placeholder()
    {
        var result = ClaudeTypingProbe.Summarize("sample",
            ["  [9999]", new string('\u2500', 10), "not input", "  [000", "  7]-", "  [Pasted text #1]", "> ", new string('\u2500', 10)]);
        Assert.Equal("sample         placeholder=True  first=   7 last=   7 markers=1", result);
    }

    [Fact]
    public void Screen_without_rule_or_markers_is_empty_and_only_last_thirty_rows_count()
    {
        Assert.Equal("none           placeholder=False first=     last=     markers=0",
            ClaudeTypingProbe.Summarize("none", ["  [0001]"]));
        var rows = new[] { "  [0001]" }.Concat(Enumerable.Repeat("  [0002]", 30)).Append(new string('\u2500', 10)).ToArray();
        Assert.EndsWith("first=   2 last=   2 markers=30", ClaudeTypingProbe.Summarize("tail", rows));
    }

    [Fact]
    public void Injector_or_screen_failure_still_clears_the_box_without_sleeping_or_submitting()
    {
        var calls = new List<string>();
        Assert.Throws<IOException>(() => ClaudeTypingProbe.Execute([1], 100, 40, TextWriter.Null,
            (script, _) =>
            {
                calls.Add(script);
                if (calls.Count == 1) throw new IOException("synthetic injector failure");
                return [];
            }, _ => Assert.Fail("failed injection must not sleep")));
        Assert.Equal(5, calls.Count);
        Assert.All(calls, script => Assert.DoesNotContain("enter", script, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("--target-pid", "0", "--injector", "unused")]
    [InlineData("--target-pid", "1", "--injector", "unused", "--chunk", "0")]
    [InlineData("--target-pid", "1", "--injector", "unused", "--pause-ms", "-1")]
    [InlineData("--target-pid", "1", "--injector", "unused", "--sizes", "")]
    [InlineData("--target-pid", "1", "--injector", "unused", "--sizes", "1,-1")]
    [InlineData("--target-pid", "1")]
    public void Invalid_arguments_are_rejected_before_starting_any_process(params string[] args) =>
        Assert.Throws<ArgumentException>(() => Program.Run(["claude-typing-probe", .. args], TextWriter.Null));

    [Fact]
    public void Help_is_available_without_loading_catalog_or_starting_injector()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["claude-typing-probe", "--help"], output));
        Assert.Contains("--target-pid", output.ToString());
    }
}
