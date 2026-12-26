using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

// #2738: what the conversation could not draw is written down in counts and ids only, once per failure.
public class RenderDiagnosticsTests
{
    const string Hash = "9f2c4e7a1b3d5f60718293a4b5c6d7e8f9012a3b4c5d6e7f8091a2b3c4d5e6f7";
    const string Secret = "PrivateWordThatMustNotBeLogged";

    // The shape of the reply the owner's session would not draw: long prose, a wide table of hashes, a fence.
    static string LargeReply()
    {
        var prose = string.Join(" ", Enumerable.Repeat($"{Secret} explains the lane state in a long sentence.", 350));
        var rows = string.Join("\n", Enumerable.Range(1, 5).Select(i => $"| lane-{i} | {Hash} | open |"));
        return $"{prose}\n\n| lane | head | state |\n|---|---|---|\n{rows}\n\n```\n{Hash}\n```\n";
    }

    [Fact]
    public void A_failure_is_written_as_counts_and_ids_never_the_text()
    {
        var reply = LargeReply();
        var line = new RenderDiagnostics().Failure("session-1", "update", ["earlier reply", reply], 7, new InvalidOperationException(Secret) { HResult = unchecked((int)0x80004005) });

        Assert.NotNull(line);
        Assert.StartsWith("render-failure session=session-1 stage=update replies=2 ", line);
        Assert.Contains($"chars={"earlier reply".Length + reply.Length} ", line);
        Assert.Contains("tables=1 fences=1 ", line);
        Assert.Contains($"longest-line={reply.Split('\n').Max(l => l.Length)} ", line);
        Assert.Contains("blocks=7 exception=System.InvalidOperationException hresult=0x80004005", line);
        Assert.DoesNotContain(Secret, line);
        Assert.DoesNotContain(Hash, line);
        Assert.DoesNotContain("lane", line);
    }

    [Fact]
    public void The_same_failure_is_written_once()
    {
        var diagnostics = new RenderDiagnostics();
        var e = new ArgumentException("x") { HResult = 5 };

        Assert.NotNull(diagnostics.Failure("s", "parse", ["a"], 0, e));
        Assert.Null(diagnostics.Failure("s", "parse", ["a much longer reply now"], 3, new ArgumentException("y") { HResult = 5 }));
        Assert.NotNull(diagnostics.Failure("s", "parse", ["a"], 0, new ArgumentException("z") { HResult = 6 }));
        Assert.NotNull(diagnostics.Failure("s", "update", ["a"], 0, e));
        Assert.NotNull(diagnostics.Failure("other", "parse", ["a"], 0, e));
    }

    [Fact]
    public void A_newest_reply_that_read_to_no_blocks_is_written_once_until_it_draws()
    {
        var diagnostics = new RenderDiagnostics();

        var line = diagnostics.NewestMissing("s", ["first", $"{Secret} newest"], newestBlocks: 0, read: 2, drawn: 2);
        Assert.Equal($"render-missing-newest session=s replies=2 newest-chars={$"{Secret} newest".Length} newest-blocks=0 read=2 drawn=2", line);
        Assert.Null(diagnostics.NewestMissing("s", ["first", $"{Secret} newest, longer as it streams"], 0, 2, 2));

        Assert.Null(diagnostics.NewestMissing("s", ["first", "drawn now"], 1, 3, 3));
        Assert.NotNull(diagnostics.NewestMissing("s", ["first", "drawn now", "lost again"], 0, 3, 3));
    }

    [Fact]
    public void Blocks_read_but_not_all_in_the_list_is_a_miss()
    {
        var line = new RenderDiagnostics().NewestMissing("s", ["reply"], newestBlocks: 4, read: 4, drawn: 1);

        Assert.Equal("render-missing-newest session=s replies=1 newest-chars=5 newest-blocks=4 read=4 drawn=1", line);
    }

    [Fact]
    public void A_drawn_large_reply_or_a_blank_one_is_not_a_miss()
    {
        var diagnostics = new RenderDiagnostics();
        var blocks = MarkdownModel.Parse(LargeReply());

        Assert.NotEmpty(blocks);
        Assert.Null(diagnostics.NewestMissing("s", [LargeReply()], blocks.Count, blocks.Count, blocks.Count));
        Assert.Null(diagnostics.NewestMissing("s", ["  \n"], 0, 0, 0));
        Assert.Null(diagnostics.NewestMissing("s", [], 0, 0, 0));
    }
}
