using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

// Headless launch (inbox-contract §6, docs/design/session-adoption.md section 4): a launch names its mode, and only an explicit new Copilot
// or Codex session may be headless. Its first prompt goes in through the inbox, never typed.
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

    public static TheoryData<LaunchRequest> NotHeadlessable => new()
    {
        Headless() with { Agent = null },
        Headless() with { Agent = "claude" },
        Headless() with { Agent = "agency" },
        Headless() with { Workspace = null, Resume = "11111111-1111-4111-8111-111111111111" },
        Headless() with { Transfer = new LaunchTransfer { From = "host", Session = "s" } },
        Headless() with { OneShot = true },
        Headless() with { Attachments = [new AttachmentRef { Id = Guid.NewGuid().ToString() }] },
        Headless() with { Agent = "codex", Workspace = null, Resume = "11111111-1111-4111-8111-111111111111" },
        Headless() with { Agent = "codex", OneShot = true },
    };

    [Theory, MemberData(nameof(NotHeadlessable))]
    public void Only_an_explicit_new_copilot_or_codex_session_without_attachments_or_one_shot_is_headless(LaunchRequest request) =>
        Assert.Contains("headless", LaunchProtocol.Check(request));

    // X4: Codex may be headless too, and a headless Codex launch may ask for Plan mode. Whether a machine offers either is the host's.
    [Fact]
    public void A_headless_codex_launch_is_taken_with_or_without_plan_mode_and_plan_survives_the_wire()
    {
        var codex = Headless() with { Agent = "codex" };
        Assert.Null(LaunchProtocol.Check(codex));
        Assert.Null(LaunchProtocol.Check(codex with { Plan = true }));
        Assert.Null(LaunchProtocol.Check(codex with { Plan = false }));

        var wire = JsonSerializer.SerializeToElement(codex with { Plan = true }, ProtocolJson.Options);
        Assert.True(wire.GetProperty("plan").GetBoolean());
        Assert.True(wire.Deserialize<LaunchRequest>(ProtocolJson.Options)!.Plan);
        // Not asked for, it is not on the wire at all: an older host sees the request it always saw.
        Assert.False(JsonSerializer.SerializeToElement(codex, ProtocolJson.Options).TryGetProperty("plan", out _));
    }

    public static TheoryData<LaunchRequest> NotPlannable => new()
    {
        Headless() with { Plan = true },                                   // copilot
        Headless() with { Agent = "codex", Headless = null, Plan = true }, // a console Codex session
        Headless() with { Agent = "codex", Headless = false, Plan = true },
        Headless() with { Agent = "claude", Headless = null, Plan = true },
        Headless() with { Agent = null, Headless = null, Plan = true },
    };

    [Theory, MemberData(nameof(NotPlannable))]
    public void Plan_mode_is_only_for_a_headless_codex_session(LaunchRequest request) =>
        Assert.Equal("plan is only for a headless codex session", LaunchProtocol.Check(request));

    // Review of #8067: `plan: false` with an agent that is not Codex is accepted, and that is meant. In this check an explicit
    // false is the field left out (as for headless and oneShot): it asks for nothing, so there is nothing to refuse.
    [Fact]
    public void An_explicit_false_for_plan_is_the_field_left_out_whatever_the_agent()
    {
        foreach (var request in new[] { Headless(), Headless() with { Agent = "codex", Headless = null }, Headless() with { Agent = "claude", Headless = null },
            Headless() with { Agent = null, Headless = false } })
        {
            Assert.Null(LaunchProtocol.Check(request));
            Assert.Null(LaunchProtocol.Check(request with { Plan = false }));
        }
    }

    [Fact]
    public void An_agent_says_whether_it_offers_headless_and_plan_and_says_nothing_when_it_does_not()
    {
        var codex = new LaunchAgent { Id = "codex", Label = "Codex", Kind = AgentKind.Codex, Headless = true, Plan = true };
        var wire = JsonSerializer.SerializeToElement(codex, ProtocolJson.Options);
        Assert.Equal((true, true), (wire.GetProperty("headless").GetBoolean(), wire.GetProperty("plan").GetBoolean()));
        var back = wire.Deserialize<LaunchAgent>(ProtocolJson.Options)!;
        Assert.Equal((true, true), (back.Headless, back.Plan));

        var plain = JsonSerializer.SerializeToElement(new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }, ProtocolJson.Options);
        Assert.False(plain.TryGetProperty("headless", out _) || plain.TryGetProperty("plan", out _));
    }
}