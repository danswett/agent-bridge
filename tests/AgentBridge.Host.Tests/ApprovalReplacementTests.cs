using System.Text.Json;
using AgentBridge.Hooks;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentAnswerFlowTests
{
    [Theory]
    [InlineData("planned")]
    [InlineData("old-permission")]
    [InlineData("ordinary")]
    [InlineData("expired")]
    [InlineData("rewound")]
    [InlineData("terminal")]
    [InlineData("unheard")]
    [InlineData("attempted")]
    public async Task Replacement_preserves_only_a_continuously_observed_unanswered_approval(string departure)
    {
        HookIntake Intake(TimeProvider? time = null) => new(new HookIntakeOptions
        {
            RuntimeRoot = f.Runtime, ClaudeHome = f.ClaudeHome,
            AgentHaBridgeActive = () => null, UseFileSystemWatcher = false, SpaceProbe = _ => null,
        }, f.Processes, time ?? f.Time);
        var first = Intake();
        first.Pass();
        f.Time.Advance(TimeSpan.FromSeconds(1));
        f.CodexApprovalMarker(CodexId, "node-1", "Needs approval: git push", f.Time.GetUtcNow());
        await source.RefreshAsync();
        var original = source.Get(CodexId)!;
        var marker = File.ReadAllBytes(SpoolContract.ApprovalMarkerPath(f.Runtime, CodexId));
        if (departure == "attempted")
        {
            Assert.Equal(AnswerOutcome.Unconfirmed, (await Answerer().AnswerAsync(Request(CodexId, original.Question!.Id, new { decision = "approve" }))).Outcome);
        }
        if (departure != "ordinary") { first.PrepareForReplacement(); }
        await first.DisposeAsync();
        if (departure == "expired") { f.Time.Advance(SpoolContract.HeartbeatMaxAge); }
        if (departure is "terminal" or "old-permission")
        {
            var at = departure == "terminal" ? f.Time.GetUtcNow() : f.Time.GetUtcNow().AddSeconds(-1);
            var ev = new { session_id = CodexId, hook_event_name = departure == "terminal" ? "PreToolUse" : "PermissionRequest" };
            SpoolContract.Write(f.Runtime, "codex", "hook", JsonSerializer.SerializeToUtf8Bytes(ev), [400], at, 42);
        }
        if (departure == "unheard") { SpoolContract.Record(f.Runtime, "codex", "hook", "reply", "fixture", f.Time.GetUtcNow(), 0); }
        await using var replacement = Intake(departure == "rewound" ? new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Fixture.T0) : null);
        replacement.Pass();
        await using var recovered = f.Source();
        await recovered.RefreshAsync();
        var survives = departure is "planned" or "attempted" or "old-permission";
        Assert.Equal(survives, File.Exists(SpoolContract.ApprovalMarkerPath(f.Runtime, CodexId)));
        if (survives)
        {
            Assert.Equal(marker, File.ReadAllBytes(SpoolContract.ApprovalMarkerPath(f.Runtime, CodexId)));
            Assert.Equal(original.Id, recovered.Get(CodexId)!.Id);
            Assert.Equal(original.Question!.Id, recovered.Get(CodexId)!.Question!.Id);
            Assert.NotEqual(true, recovered.Get(CodexId)!.Question!.AnswerAtMachine);
            var answer = Answerer(codexUnsettled: HookIntake.AnswerGate(f.Runtime, null, () => replacement), from: recovered);
            var outcome = await answer.AnswerAsync(Request(CodexId, original.Question.Id, new { decision = "approve" }));
            Assert.Equal(AnswerOutcome.Unconfirmed, outcome.Outcome);
            Assert.Single(injector.Plans);
        }
    }
}
