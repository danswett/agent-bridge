using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

// Headless launch (inbox-contract §6, docs/design/session-adoption.md section 4): a launch names its mode, and only an explicit new Copilot
// session may be headless. Its first prompt goes in through the inbox, never typed.
public sealed class HeadlessLaunchRequestTests
{
    static LaunchRequest Headless() => new() { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "repos", Headless = true, Prompt = "go" };

    [Fact]
    public void A_headless_launch_of_a_new_copilot_session_is_taken_and_survives_the_wire()
    {
        Assert.Null(LaunchProtocol.Check(Headless()));
        var back = JsonSerializer.SerializeToElement(Headless(), ProtocolJson.Options).Deserialize<LaunchRequest>(ProtocolJson.Options)!;
        Assert.True(back.Headless);
        Assert.Null(LaunchProtocol.Check(Headless() with { Headless = false, Agent = "claude" }));
    }

    // Ruling A: a headless resume of an ended headless session is taken on the wire; the host checks that the session is one.
    [Fact]
    public void A_headless_resume_is_taken_on_the_wire() =>
        Assert.Null(LaunchProtocol.Check(Headless() with { Workspace = null, Resume = "11111111-1111-4111-8111-111111111111" }));

    public static TheoryData<LaunchRequest> NotHeadlessable => new()
    {
        Headless() with { Agent = null },
        Headless() with { Agent = "claude" },
        Headless() with { Agent = "agency" },
        Headless() with { Transfer = new LaunchTransfer { From = "host", Session = "s" } },
        Headless() with { OneShot = true },
    };

    [Theory, MemberData(nameof(NotHeadlessable))]
    public void Only_an_explicit_new_copilot_session_without_one_shot_is_headless(LaunchRequest request) =>
        Assert.Contains("headless", LaunchProtocol.Check(request));

    // #8288 row 11: a headless launch takes attachments only for a kind whose keeper sends them with its first prompt (Copilot's); any other
    // kind is refused by name, never has them dropped.
    [Fact]
    public void A_headless_launch_takes_attachments_only_for_a_kind_whose_keeper_sends_them()
    {
        AttachmentRef[] files = [new() { Id = Guid.NewGuid().ToString() }];
        Assert.Null(LaunchProtocol.Check(Headless() with { Attachments = files }));
        Assert.Null(LaunchProtocol.Check(Headless() with { Prompt = null, Attachments = files }));
        Assert.Equal("headless claude can't take attachments yet", LaunchProtocol.Check(Headless() with { Agent = "claude", Attachments = files }));
        Assert.Equal("headless codex can't take attachments yet", LaunchProtocol.Check(Headless() with { Agent = "codex", Attachments = files }));
    }
}
