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
        Assert.Empty(logs);
        var bytes = Bytes(file);
        Assert.DoesNotContain(answer, Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("Scheduled answer", Encoding.UTF8.GetString(bytes));
        journal.Dispose();
        using var restarted = new AssistantMessageJournal(file, logs.Add);
        Read(transcript, f.Options(), restarted, logs);
        Assert.Equal(receipts, restarted.Read("session"));
        Assert.Equal(bytes, Bytes(file));
        Assert.Empty(logs);
    }

    [Fact]
    public void Identical_messages_are_distinct_and_an_incomplete_last_line_waits_for_its_newline()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        Fixture.Append(path, Copilot.TurnStart(1), Copilot.Assistant("Same", 2));
        using var journal = new AssistantMessageJournal(Path.Combine(f.Root, "receipts.jsonl"), _ => { });
        var sink = new AssistantReceiptSink("session", journal, new CopilotParser(new(), f.Time), _ => { });
        var tail = new TranscriptTail(path, f.Options());
        sink.Finish(tail.Read(sink));
        File.AppendAllText(path, Copilot.Assistant("Same", 3));
        sink.Finish(tail.Read(sink));
        Assert.Single(journal.Read("session"));
        File.AppendAllText(path, "\n");
        sink.Finish(tail.Read(sink));
        Assert.Equal(2, journal.Read("session").Count);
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

    [Fact]
    public void A_sequence_gap_or_corrupt_record_is_not_accepted_as_restarted_evidence()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "receipts.jsonl");
        var logs = new List<string>();
        using (var journal = new AssistantMessageJournal(path, logs.Add))
        {
            journal.Record("session", 0, 10, "First", Fixture.T0);
            journal.Record("session", 1, 20, "Second", Fixture.T0);
        }
        var lines = File.ReadAllLines(path);
        File.WriteAllText(path, lines[1] + "\n");
        Assert.Throws<InvalidDataException>(() => new AssistantMessageJournal(path, logs.Add));
        Assert.Contains("assistant receipt journal: invalid-record", logs);
        File.WriteAllText(path, "{\"private\":\"broken\"\n");
        Assert.Throws<JsonException>(() => new AssistantMessageJournal(path, logs.Add));
        Assert.Contains("assistant receipt journal: load-failed", logs);
    }

    [Fact]
    public void Skipped_transcript_bytes_are_a_loud_gap_not_a_complete_replay()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var logs = new List<string>();
        Fixture.Append(path, Copilot.TurnStart(1), Copilot.Assistant(new string('x', 2000), 2),
            Copilot.TurnStart(3), Copilot.Assistant("Latest", 4));
        using var journal = new AssistantMessageJournal(Path.Combine(f.Root, "receipts.jsonl"), logs.Add);
        Read(path, f.Options(tailBytes: 300, maxSkim: 0), journal, logs);
        Assert.Contains("assistant receipt journal: transcript-gap", logs);
        Assert.Empty(journal.Read("session"));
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

    [Fact]
    public void A_missing_turn_boundary_or_timestamp_and_a_torn_journal_are_not_proof()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "events.jsonl");
        var file = Path.Combine(f.Root, "receipts.jsonl");
        var logs = new List<string>();
        Fixture.Append(path, Copilot.Assistant("Unowned answer", 1), Copilot.TurnStart(2),
            "{\"type\":\"assistant.message\",\"data\":{\"content\":\"Undated answer\"}}");
        using (var journal = new AssistantMessageJournal(file, logs.Add))
        {
            Read(path, f.Options(), journal, logs);
            Assert.Empty(journal.Read("session"));
        }
        Assert.Contains("assistant receipt journal: transcript-gap", logs);
        File.WriteAllText(file, JsonSerializer.Serialize(new AssistantMessageReceipt("session", 1, 0, 0, Hash("Prior"), Fixture.T0)) + "\n{}");
        using var recovered = new AssistantMessageJournal(file, logs.Add);
        Assert.Equal(Hash("Prior"), recovered.Read("session").Single().TextHash);
        Assert.Contains("assistant receipt journal: torn-tail-recovered", logs);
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
