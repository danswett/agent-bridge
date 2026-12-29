using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #6061 item 1 typed-delivery contract: a relay prompt Claude takes mid-turn is written as a queued_command attachment of the person's
// prompt and no user entry; it frees the held slot for the next send. A notice attachment with the same words does not.
public sealed partial class AgentLiteDeliveryTests
{
    static string QueuedCommandRow(string framed, string mode = "prompt") => System.Text.Json.JsonSerializer.Serialize(new
        { type = "attachment", attachment = new { type = "queued_command", commandMode = mode, origin = new { kind = "human" }, prompt = framed } });

    [Theory, InlineData("prompt", true), InlineData("task-notification", false)]
    public async Task A_relay_prompt_taken_mid_turn_as_a_queued_command_attachment_frees_the_held_slot(string mode, bool frees)
    {
        var path = Path.Combine(Path.GetTempPath(), "lite-attached-" + Guid.NewGuid().ToString("N") + ".jsonl"); File.WriteAllText(path, "");
        try
        {
            var f = BusyClaude(ReplyStage.Queued); f.Transcript = path; var lite = f.Build();
            Assert.Equal(LiteKind.Queued, (await SendNew(lite)).Outcome);
            File.AppendAllText(path, QueuedCommandRow(Assert.Single(f.Typed).Text!, mode) + "\n");
            var next = await SendNew(lite);
            Assert.Equal(frees ? new LiteDelivery(false, null) { Outcome = LiteKind.Queued } : new LiteDelivery(false, "queueHeld"), next);
            Assert.Equal(frees ? 2 : 1, f.Typed.Count);
        }
        finally { File.Delete(path); }
    }
}
