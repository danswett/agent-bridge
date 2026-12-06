using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Core.Transcripts;
using AgentBridge.Protocol;
using Xunit;

public class AssistantMessageJournalTests
{
    [Fact]
    public void Owner_scheduled_and_notification_messages_survive_restart_in_order_without_text()
    {
        using var f = new Fixture();
        var transcript = Path.Combine(f.Root, "events.jsonl");
        var file = Path.Combine(f.Root, "receipts.jsonl");
        var logs = new List<string>();
        var answer = new string('x', 800);
        Fixture.Append(transcript, Copilot.User("Question", 1), Copilot.TurnStart(2),
            Copilot.Assistant(answer, 3).Replace("assistant.message", "assistant\\u002emessage"), Copilot.Assistant("More answer", 4), Copilot.TurnEnd(5),
            Copilot.Event("user.message", new { content = "Schedule", source = "schedule-1" }, 6),
            Copilot.TurnStart(7), Copilot.Assistant("Scheduled answer", 8), Copilot.TurnEnd(9),
            Copilot.Event("user.message", new { content = "Notification", source = "system" }, 13),
            Copilot.TurnStart(14), Copilot.Assistant("Notification answer", 15), Copilot.TurnEnd(16));
        using var journal = new AssistantMessageJournal(file, logs.Add);
        Read(transcript, f.Options(tailBytes: 300), journal, logs);
        var receipts = journal.Read("session");
        Assert.Equal([0, 0, 1, 2], receipts.Select(r => r.TurnIndex));
        Assert.Equal([1L, 2L, 3L, 4L], receipts.Select(r => r.Sequence));
        Assert.Equal(Hash(answer), receipts[0].TextHash);
        Assert.Equal(Fixture.T0.AddSeconds(3), receipts[0].At);
        var bytes = Bytes(file);
        Assert.All([answer, "Scheduled answer"], text => Assert.DoesNotContain(text, Encoding.UTF8.GetString(bytes)));
        journal.Dispose();
        File.AppendAllText(file, "{}");
        using var restarted = new AssistantMessageJournal(file, logs.Add);
        Read(transcript, f.Options(), restarted, logs);
        Assert.Equal(receipts, restarted.Read("session"));
        Assert.Equal(bytes, Bytes(file));
        Assert.Equal(["assistant receipt journal: torn-tail-recovered"], logs);
    }

    [Fact]
    public void Identical_messages_are_distinct_and_an_incomplete_last_line_waits_for_its_newline()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var nested = new string('[', 80) + "0" + new string(']', 80);
        Fixture.Append(path, Copilot.TurnStart(1),
            Copilot.Assistant("Same", 2).Replace("\"content\":", "\"arguments\":" + nested + ",\"content\":"));
        using var journal = new AssistantMessageJournal(Path.Combine(f.Root, "receipts.jsonl"), _ => { });
        var sink = new AssistantReceiptSink("session", journal, new CopilotParser(new(), f.Time), _ => { });
        var tail = new TranscriptTail(path, f.Options());
        sink.Finish(tail.Read(sink));
        File.AppendAllText(path, Copilot.Assistant("Same", 3));
        sink.Finish(tail.Read(sink));
        Assert.Single(journal.Read("session"));
        File.AppendAllText(path, "\n");
        sink.Finish(tail.Read(sink));
        Assert.Equal([0, 0], journal.Read("session").Select(r => r.TurnIndex));
        Assert.Equal(2, journal.Read("session").Select(r => r.Offset).Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_or_changed_journaled_message_is_reported_without_erasing_the_receipt(bool changed)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var file = Path.Combine(f.Root, "receipts.jsonl");
        var logs = new List<string>();
        Fixture.Append(path, Copilot.TurnStart(1), Copilot.Assistant("Original private answer", 2));
        using var journal = new AssistantMessageJournal(file, logs.Add);
        Read(path, f.Options(), journal, logs);
        var first = journal.Read("session").Single();
        Assert.Throws<InvalidDataException>(() => journal.Record("session", first.TurnIndex + 1, first.Offset, "Original private answer", first.At));
        Assert.Throws<InvalidDataException>(() => journal.Record("session", first.TurnIndex, first.Offset, "Original private answer", first.At.AddSeconds(1)));
        logs.Clear();
        var bytes = Bytes(file);
        File.WriteAllText(path, Copilot.TurnStart(1) + "\n" +
            (changed ? Copilot.Assistant("Changed private answer!", 2) + "\n" : ""));
        Read(path, f.Options(), journal, logs);
        Assert.Contains(logs, l => l.Contains(changed ? "hash-mismatch" : "missing-message"));
        Assert.DoesNotContain(logs, l => l.Contains("private answer"));
        Assert.Equal(bytes, Bytes(file));
        Assert.Equal(Hash("Original private answer"), journal.Read("session").Single().TextHash);
    }

    [Fact]
    public void A_failed_append_never_counts_as_a_durable_receipt()
    {
        var logs = new List<string>();
        var journal = new AssistantMessageJournal([], _ => throw new IOException("Private failure"), logs.Add);
        Assert.Throws<IOException>(() => journal.Record("session", 0, 10, "Private text", Fixture.T0));
        Assert.Empty(journal.Read("session"));
        Assert.Equal(["assistant receipt journal: write-failed"], logs);
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("json")]
    [InlineData("utf8")]
    [InlineData("Session")]
    [InlineData("Sequence")]
    [InlineData("TurnIndex")]
    [InlineData("Offset")]
    [InlineData("TextHash")]
    [InlineData("At")]
    public void A_sequence_gap_or_corrupt_record_is_not_accepted_as_restarted_evidence(string corruption)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "receipts.jsonl");
        var logs = new List<string>();
        var record = JsonSerializer.SerializeToNode(new AssistantMessageReceipt("session", corruption == "sequence" ? 2 : 1, 0, 0, Hash("First"), Fixture.T0))!.AsObject();
        record.Remove(corruption);
        var text = corruption == "json" ? "{\"private\":\"broken\"" : record.ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        if (corruption == "utf8") { bytes[text.IndexOf("session", StringComparison.Ordinal)] = 0xff; }
        File.WriteAllBytes(path, bytes);
        var expected = corruption == "sequence" ? typeof(InvalidDataException) : corruption == "utf8" ? typeof(DecoderFallbackException) : typeof(JsonException);
        Assert.Throws(expected, () => new AssistantMessageJournal(path, logs.Add));
        Assert.Throws(expected, () => new SessionSource(
            new() { CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome,
                AssistantMessageJournalFile = path, Log = logs.Add },
            f.Processes, f.Time));
        Assert.Contains("assistant receipt journal: load-failed", logs);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{\"type\":\"assistant.turn_start}", false)]
    [InlineData("{\"type\":\"assistant.turn_start}", true)]
    [InlineData("{\"type\":\"assistant.turn_start\",\"agentId\":\"\\uD800\"}", false)]
    [InlineData("{\"type\":\"assistant.turn_start\",\"agentId\":\"\\uD800\"}", true)]
    [InlineData("{\"type\":\"assistant\\uD800\"}", false)]
    [InlineData("{\"type\":\"assistant\\uD800\"}", true)]
    public void Skipped_bytes_or_an_unreadable_boundary_never_assign_later_receipts_an_invented_index(string? boundary, bool skim)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var logs = new List<string>();
        Fixture.Append(path, Copilot.TurnStart(1), boundary ?? Copilot.Assistant(new string('x', 2000), 2),
            Copilot.TurnStart(3), Copilot.Assistant("Later", 4));
        using var journal = new AssistantMessageJournal(Path.Combine(f.Root, "receipts.jsonl"), logs.Add);
        Read(path, f.Options(tailBytes: boundary is null ? 300 : skim ? 1 : 4096, maxSkim: boundary is null ? 0 : 512L * 1024 * 1024), journal, logs);
        Assert.Empty(journal.Read("session"));
        Assert.Contains("assistant receipt journal: transcript-gap", logs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_source_owns_the_writer_and_keeps_reading_after_a_receipt_or_unicode_failure(bool unicode)
    {
        using var f = new Fixture();
        const string id = "88888888-8888-4888-8888-888888888888";
        var file = Path.Combine(f.Root, "receipts.jsonl");
        var events = f.CopilotSession(id, 100);
        var logs = new List<string>();
        Fixture.Append(events, Copilot.User("Question", 1), Copilot.TurnStart(2),
            Copilot.Assistant("Main answer", 3), Copilot.TurnStart(4, "child"),
            Copilot.Assistant("Child answer", 5, agentId: "child"));
        f.Processes.Run(AgentKind.Copilot, 100);
        var options = new SessionSourceOptions
        {
            CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome,
            UseFileSystemWatcher = false, AssistantMessageJournalFile = file,
            Log = logs.Add,
        };
        await using (var source = new SessionSource(options, f.Processes, f.Time))
        {
            await source.RefreshAsync();
            Assert.Throws<IOException>(() => new AssistantMessageJournal(file, _ => { }));
            if (unicode) { File.AppendAllText(events, "{\"type\":\"assistant.message\",\"timestamp\":\"2026-10-28T04:00:06Z\",\"data\":{\"content\":\"\\uD800\"}}\n"); }
            else { File.WriteAllText(events, string.Join("\n", File.ReadAllLines(events).Take(3)).Replace("Main answer", "Bad answer!") + "\n"); }
            Fixture.Append(events, Copilot.Assistant("Later answer", 7));
            await source.RefreshAsync();
            Assert.Equal("Later answer", source.Get(id)!.Activity!.Response);
            Assert.Contains(logs, l => l.Contains(unicode ? "transcript-gap" : "hash-mismatch"));
        }
        using var journal = new AssistantMessageJournal(file, _ => { });
        Assert.Equal(Hash("Main answer"), journal.Read(id).First().TextHash);
        Assert.DoesNotContain(journal.Read(id), r => r.TextHash == Hash("Child answer"));
    }

    [Theory, InlineData("unowned"), InlineData("undated"), InlineData("unhashable")]
    public void A_missing_turn_boundary_timestamp_or_text_is_a_gap_that_keeps_the_known_turn_index(string unproven)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var logs = new List<string>();
        var line = unproven switch { "unowned" => Copilot.Assistant("Unowned answer", 1), "undated" => "{\"type\":\"assistant.message\",\"data\":{\"content\":\"Undated answer\"}}", _ => Copilot.Event("assistant.message", new { content = 42 }, 3) };
        string[] lines = unproven == "unowned" ? [line, Copilot.TurnStart(2)] : [Copilot.TurnStart(2), line];
        Fixture.Append(path, [.. lines, Copilot.Assistant("Later", 4)]);
        using var journal = new AssistantMessageJournal(Path.Combine(f.Root, "receipts.jsonl"), logs.Add);
        Read(path, f.Options(), journal, logs);
        Assert.Equal([(0, Hash("Later"))], journal.Read("session").Select(r => (r.TurnIndex, r.TextHash)));
        Assert.Contains("assistant receipt journal: transcript-gap", logs);
    }

    [Theory, InlineData("reordered", "Reordered,Later", false), InlineData("duplicate", "Later", false), InlineData("nested", "Later", true), InlineData("deep", "", true)]
    [InlineData("unreadOddName", "Later", false), InlineData("oddContentName", "Later", true), InlineData("shadowedData", "Shadowed,Later", false)]
    [InlineData("turnStartOddName", "Later", false), InlineData("longOddName", "", true), InlineData("rawByteName", "Later", false)]
    public void The_streamed_envelope_reads_receipts_like_the_whole_event(string shape, string texts, bool gap)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var logs = new List<string>();
        const string at = "\"timestamp\":\"2026-10-28T04:00:02Z\"";
        Fixture.Append(path, Copilot.TurnStart(1), shape switch
        {
            "reordered" => "{\"data\":{\"x\":[{\"content\":\"No\"}],\"con\\u0074ent\":\"Reordered\"}," + at + ",\"ty\\u0070e\":\"assistant.message\"}",
            "duplicate" => "{\"type\":\"assistant.message\"," + at + ",\"data\":{\"content\":\"Duplicate\"},\"type\":\"user.message\"}",
            "nested" => "{\"type\":\"assistant.message\"," + at + ",\"x\":{\"data\":{\"content\":\"Nested\"}}}",
            "unreadOddName" => "{\"ty\\uD800\":0,\"agentId\":\"child\"}",
            "turnStartOddName" => "{\"type\":\"assistant.turn_start\",\"a\\uD800\":0}",
            "longOddName" => "{\"type\":\"assistant.message\",\"t\\uD800\\u0041\\u0041\\u0041\\u0041\":0}",
            "rawByteName" => "{\"type\":\"assistant.turn_start\",\"t\\u0041~\":0}",
            "oddContentName" => "{\"type\":\"assistant.message\"," + at + ",\"data\":{\"conten\\uD800\":\"Bad\"}}",
            "shadowedData" => "{\"type\":\"assistant.message\"," + at + ",\"data\":{\"conten\\uD800\":\"Bad\"},\"data\":{\"content\":\"Shadowed\"}}",
            _ => "{\"type\":\"user.message\",\"x\":" + new string('[', 256) + new string(']', 256) + "}",
        }, Copilot.Assistant("Later", 4));
        File.WriteAllBytes(path, [.. File.ReadAllBytes(path).Select(b => b == '~' ? (byte)0xFF : b)]);
        using var journal = new AssistantMessageJournal(Path.Combine(f.Root, "receipts.jsonl"), logs.Add);
        Read(path, f.Options(), journal, logs);
        Assert.Equal(texts.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Hash), journal.Read("session").Select(r => r.TextHash));
        Assert.Equal(gap, logs.Contains("assistant receipt journal: transcript-gap"));
    }

    static byte[] Bytes(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return Encoding.UTF8.GetBytes(reader.ReadToEnd());
    }

    static void Read(string path, SessionSourceOptions options, AssistantMessageJournal journal, List<string> logs)
    {
        var sink = new AssistantReceiptSink("session", journal, new CopilotParser(new(), TimeProvider.System), logs.Add);
        sink.Finish(new TranscriptTail(path, options).Read(sink));
    }

    static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
