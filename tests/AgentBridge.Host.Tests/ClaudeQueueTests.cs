using System.Text.Json;
using AgentBridge.Host.Delivery.AgentReplies;
using Xunit;

namespace AgentBridge.Host.Tests;

// Whether Claude has taken a relay prompt (docs/message-delivery.md "Busy sends to Claude", #3856). A relay prompt is found by the request id
// its framed sender line carries; no message text is kept. The shapes are the ones the repo's Claude prompt parser documents (2.1.312).
public sealed class ClaudeQueueTests : IDisposable
{
    readonly string path = Path.Combine(Path.GetTempPath(), "claude-queue-" + Guid.NewGuid().ToString("N") + ".jsonl");
    public void Dispose() { if (File.Exists(path)) { File.Delete(path); } }

    const string Req = "11111111-1111-1111-1111-111111111111";
    static string Frame(string request) => $"[Slipgates · from an agent on SENDER · session sess-9 · request {request} · not typed by your user] please look at x";
    static string Line(object o) => JsonSerializer.Serialize(o);
    void Append(params string[] lines) => File.AppendAllText(path, string.Concat(lines.Select(l => l + "\n")));

    static string QueuedTaken(string request) => Line(new { type = "user", promptSource = "queued", message = new { role = "user", content = Frame(request) } });
    static string Enqueue(string request) => Line(new { type = "queue-operation", operation = "enqueue", content = Frame(request) });
    static string IdlePrompt(string request) => Line(new { type = "user", message = new { role = "user", content = Frame(request) } });
    // #6061: 2.1.317 writes a prompt taken from the queue while it works as a queued_command attachment and no user entry (ClaudeParser.QueuedPrompt).
    static string TakenMidTurn(string request, string mode = "prompt", string origin = "human", bool sidechain = false) => Line(new
    {
        type = "attachment", isSidechain = sidechain,
        attachment = new { type = "queued_command", commandMode = mode, origin = new { kind = origin }, prompt = Frame(request) },
    });

    [Fact]
    public void A_prompt_taken_mid_turn_as_a_queued_command_attachment_is_taken_and_frees_the_slot()
    {
        Append(TakenMidTurn(Req));
        Assert.True(ClaudeQueue.Taken(path, 0, Req));
        File.Delete(path);
        Append(EnqueueAt(Req, "2026-11-23T10:05:00.000Z"), TakenMidTurn(Req));
        Assert.False(ClaudeQueue.Unconsumed(path, Since));
    }

    [Theory]
    [InlineData("task-notification", "human", false)]
    [InlineData("prompt", "task-notification", false)]
    [InlineData("prompt", "human", true)]
    public void A_notice_attachment_or_a_delegates_is_not_a_prompt_taken_and_holds_the_slot(string mode, string origin, bool sidechain)
    {
        Append(TakenMidTurn(Req, mode, origin, sidechain));
        Assert.False(ClaudeQueue.Taken(path, 0, Req));
        File.Delete(path);
        Append(EnqueueAt(Req, "2026-11-23T10:05:00.000Z"), TakenMidTurn(Req, mode, origin, sidechain));
        Assert.True(ClaudeQueue.Unconsumed(path, Since));
    }

    [Fact]
    public void A_queued_user_entry_or_a_plain_user_entry_with_the_request_id_is_a_prompt_taken()
    {
        Append(QueuedTaken(Req));
        Assert.True(ClaudeQueue.Taken(path, 0, Req));
        File.Delete(path);
        Append(IdlePrompt(Req));
        Assert.True(ClaudeQueue.Taken(path, 0, Req));
        File.Delete(path);
        Append(Line(new { type = "user", message = new { role = "user", content = new object[] { new { type = "text", text = Frame(Req) } } } }));
        Assert.True(ClaudeQueue.Taken(path, 0, Req));
    }

    [Fact]
    public void An_enqueue_row_another_requests_prompt_a_tool_result_a_sidechain_and_a_meta_entry_are_not_a_prompt_taken()
    {
        Append(Enqueue(Req),
            QueuedTaken("22222222-2222-2222-2222-222222222222"),
            Line(new { type = "user", message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "t1", content = Frame(Req) } } } }),
            Line(new { type = "user", isSidechain = true, promptSource = "queued", message = new { role = "user", content = Frame(Req) } }),
            Line(new { type = "user", isMeta = true, message = new { role = "user", content = Frame(Req) } }),
            Line(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "text", text = Frame(Req) }, new { type = "tool_use", input = new { type = "user" } } } } }),
            Line(new { type = "user", message = new { role = "user", content = "please inspect request " + Req + " now" } }));
        Assert.False(ClaudeQueue.Taken(path, 0, Req));
    }

    [Fact]
    public void Only_entries_after_the_offset_count_and_the_mark_is_the_length_so_far()
    {
        Append(QueuedTaken(Req));
        var mark = ClaudeQueue.Mark(path);
        Assert.Equal(new FileInfo(path).Length, mark);
        Assert.False(ClaudeQueue.Taken(path, mark, Req));      // taken before the send began: not this send's
        Append(QueuedTaken(Req));
        Assert.True(ClaudeQueue.Taken(path, mark, Req));
    }

    [Fact]
    public void A_missing_or_unreadable_transcript_is_never_a_prompt_taken_and_marks_zero()
    {
        Assert.Equal(0, ClaudeQueue.Mark(path));
        Assert.False(ClaudeQueue.Taken(path, 0, Req));
        Append("not json at all", "{\"type\":\"user\"");
        Assert.False(ClaudeQueue.Taken(path, 0, Req));
    }

    // #6258: the lane's watch on a relay prompt Claude queued: its own enqueue row and another request's take are not its take.
    [Fact]
    public void The_take_probe_of_a_queued_relay_prompt_is_true_only_once_its_own_request_is_taken()
    {
        Append(QueuedTaken(Req));
        var at = ClaudeQueue.Mark(path);
        Append(Enqueue(Req));
        var probe = ClaudeQueue.TakeProbe(path, at, Frame(Req));
        Assert.NotNull(probe);
        Assert.Null(probe!());      // the earlier take is before the enqueue; the enqueue row is not a take
        Append(QueuedTaken("22222222-2222-2222-2222-222222222222"));
        Assert.Null(probe());
        Append(QueuedTaken(Req));
        Assert.True(probe());
        File.Delete(path);
        Assert.True(probe());       // a take once seen stays seen
        Assert.Null(ClaudeQueue.TakeProbe(path, 0, "please look at x"));   // no relay frame: no request id to watch for
    }

    // #9778: a backlog summary in the header must not hide the request from the take probe.
    [Fact]
    public void The_take_probe_matches_a_relay_prompt_whose_header_carries_a_backlog_summary()
    {
        var framed = $"[Slipgates · from an agent on SENDER · session sess-9 · request {Req} · send time not given · q=0 Quality 0, Review 1 replaced · not typed by your user] please look at x";
        var at = ClaudeQueue.Mark(path);
        Append(Line(new { type = "queue-operation", operation = "enqueue", content = framed }));
        var probe = ClaudeQueue.TakeProbe(path, at, framed);
        Assert.NotNull(probe);
        Assert.Null(probe!());
        Append(Line(new { type = "user", promptSource = "queued", message = new { role = "user", content = framed } }));
        Assert.True(probe());
    }

    // D2b-2c: the slot a host restart forgot. A relay prompt enqueued since the Claude process started and not taken since still holds it.
    static string EnqueueAt(string request, string at) => Line(new { type = "queue-operation", operation = "enqueue", timestamp = at, content = Frame(request) });
    static readonly DateTimeOffset Since = DateTimeOffset.Parse("2026-11-23T10:00:00Z");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_relay_enqueue_is_unconsumed_until_later_consumption_even_if_the_same_request_was_taken_earlier(bool takenEarlier)
    {
        if (takenEarlier) { Append(QueuedTaken(Req)); }
        Append(EnqueueAt(Req, "2026-11-23T10:05:00.000Z"));
        Assert.True(ClaudeQueue.Unconsumed(path, Since));
        Append(QueuedTaken(Req));
        Assert.False(ClaudeQueue.Unconsumed(path, Since));
    }

    [Fact]
    public void Rows_older_than_the_process_a_persons_own_enqueue_and_a_missing_transcript_are_not_unconsumed_but_a_row_with_no_time_is()
    {
        Append(EnqueueAt(Req, "2026-11-23T09:00:00.000Z"));
        Append(Line(new { type = "queue-operation", operation = "enqueue", timestamp = "2026-11-23T10:30:00.000Z", content = "please also add tests" }));
        Assert.False(ClaudeQueue.Unconsumed(path, Since));
        Assert.False(ClaudeQueue.Unconsumed(path + ".none", Since));
        Append(Line(new { type = "queue-operation", operation = "enqueue", content = Frame("33333333-3333-3333-3333-333333333333") }));
        Assert.True(ClaudeQueue.Unconsumed(path, Since));   // no timestamp: held, the safe side
    }

    [Fact]
    public void A_prompt_typed_while_idle_taken_for_another_request_or_quoted_by_a_non_user_entry_does_not_clear_an_unconsumed_one()
    {
        Append(EnqueueAt(Req, "2026-11-23T10:05:00.000Z"), IdlePrompt("22222222-2222-2222-2222-222222222222"), QueuedTaken("44444444-4444-4444-4444-444444444444"), Line(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "text", text = Frame(Req) }, new { type = "tool_use", input = new { type = "user" } } } } }));
        Assert.True(ClaudeQueue.Unconsumed(path, Since));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void An_incomplete_unreadable_or_malformed_existing_transcript_cannot_prove_the_queue_empty(int kind)
    {
        File.WriteAllText(path, kind == 1 ? "" : kind == 2 ? Enqueue(Req).TrimEnd('}') + "\n" : kind == 3 ? Enqueue(Req)[..Enqueue(Req).IndexOf(" request ", StringComparison.Ordinal)] + "\n" : Enqueue(Req));
        using (var locked = kind == 1 ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
        {
            Assert.True(ClaudeQueue.Unconsumed(path, Since));
        }
        File.AppendAllText(path, "\n" + QueuedTaken(Req) + "\n");
        Assert.Equal(kind >= 2, ClaudeQueue.Unconsumed(path, Since));   // a malformed queue row's request is unknown, even one cut before it: still held
    }

}
