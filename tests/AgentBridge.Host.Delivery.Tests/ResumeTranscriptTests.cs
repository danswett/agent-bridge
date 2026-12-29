using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using Xunit;

public sealed class ResumeTranscriptTests : IDisposable
{
    const string Id = "12345678-1234-4234-8234-123456789abc";
    readonly string root = Directory.CreateTempSubdirectory("ab-resume-json-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    string Write(string relative, params string[] lines)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
        return path;
    }

    [Theory]
    [InlineData("copilot", " ")]
    [InlineData("claude", " ")]
    [InlineData("codex", " ")]
    [InlineData("codex-item", " ")]
    [InlineData("copilot", "\t")]
    [InlineData("claude", "\t")]
    [InlineData("codex", "\t")]
    [InlineData("codex-item", "\t")]
    public void JSON_whitespace_preserves_the_resumable_session_title_and_folder(string format, string space)
    {
        var folder = Path.Combine(root, "repo");
        var cwd = JsonSerializer.Serialize(folder);
        string Spaced(string json) => json.Replace("\":", $"\"{space}:{space}");
        var agent = format == "codex-item" ? "codex" : format;
        switch (format)
        {
            case "copilot":
                Write(Path.Combine("copilot", "session-state", Id, "workspace.yaml"), $"cwd: '{folder}'");
                Write(Path.Combine("copilot", "session-state", Id, "events.jsonl"),
                    Spaced("""{"type":"user.message","data":{"content":"Resume the work"}}"""));
                break;
            case "claude":
                Write(Path.Combine("claude", "projects", "repo", Id + ".jsonl"),
                    Spaced($$$"""{"type":"user","cwd":{{{cwd}}},"message":{"content":"Original prompt"}}"""),
                    Spaced("""{"type":"ai-title","aiTitle":"Earlier title"}"""),
                    Spaced("""{"type":"custom-title","customTitle":"Resume the work"}"""));
                break;
            default:
                Write(Path.Combine("codex", "sessions", "rollout-" + Id + ".jsonl"),
                    Spaced($$$"""{"type":"session_meta","payload":{"id":"{{{Id}}}","cwd":{{{cwd}}}}}"""),
                    Spaced(format == "codex-item"
                        ? """{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"Resume the work"}]}}}"""
                        : """{"type":"event_msg","payload":{"type":"user_message","message":"Resume the work"}}"""));
                break;
        }
        var store = new ResumableStore(Path.Combine(root, "copilot"), Path.Combine(root, "claude"), Path.Combine(root, "codex"));

        var listed = Assert.Single(store.Read([agent]));
        var found = Assert.IsType<ResumeEntry>(store.Find(Id, [agent]));

        Assert.Equal((Id, agent, "Resume the work", folder), (listed.Id, listed.Launcher, listed.Summary, listed.Folder));
        Assert.Equal(listed, found);
    }

    // #4795: the resume list titles a Claude session as the host does: a sidechain's or a blank name is not the session's, and control
    // and bidirectional characters are not shown.
    [Fact]
    public void A_Claude_resume_title_skips_sidechain_and_blank_names_and_drops_control_and_bidi_characters()
    {
        Write(Path.Combine("claude", "projects", "repo", Id + ".jsonl"),
            """{"type":"user","message":{"content":"Original prompt"}}""",
            """{"type":"custom-title","customTitle":"My\u001b[1m \u202Ename\nhere"}""",
            """{"type":"custom-title","customTitle":"Subagent's name","isSidechain":true}""",
            """{"type":"custom-title","customTitle":"\u200b\u0001"}""");
        var store = new ResumableStore(Path.Combine(root, "copilot"), Path.Combine(root, "claude"), Path.Combine(root, "codex"));

        Assert.Equal("My [1m name here", Assert.Single(store.Read(["claude"])).Summary);
    }

    [Fact]
    public void A_nested_user_message_tag_does_not_make_another_Copilot_event_the_first_prompt()
    {
        var events = Write("events.jsonl",
            """{"type":"assistant.message","nested":{"type":"user.message"},"data":{"content":"Not the prompt"}}""",
            """{"type":"user.message","data":{"content":"Actual prompt"}}""");

        Assert.Equal("Actual prompt", ResumableStore.FirstPrompt(events, 64 * 1024));
    }
}
