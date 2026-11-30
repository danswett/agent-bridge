using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #4791: what the delivery path tells the roster's marker store.
public sealed partial class AgentLiteDeliveryTests
{
    static (Fixture, DeliveryRefusals) Marking(AgentKind agent = AgentKind.Claude, string[]? rows = null)
    {
        var f = new Fixture { Agent = agent, Rows = rows ?? (agent == AgentKind.Claude ? ClaudeBox : EmptyBox) };
        f.Launch(LaunchProtocol.Ask);
        f.Refusals = new(f.Clock);
        return (f, f.Refusals);
    }

    [Fact]
    public async Task A_box_refusal_marks_the_target_until_a_send_is_delivered_and_a_busy_one_changes_nothing()
    {
        var (f, marks) = Marking(rows: [ClaudeBox[0], "> /clear", .. ClaudeBox.Skip(2)]);
        await Send(f);
        var first = marks.Get(Target)!;
        Assert.Equal(DeliveryRefusedCodes.Occupied, first.Code);
        f.Clock.Advance(TimeSpan.FromMinutes(3));

        f.Rows = ["Do you want to proceed?", " > 1. Yes"];
        await Send(f);
        Assert.Equal(first with { Code = DeliveryRefusedCodes.NoBox }, marks.Get(Target));

        f.Status = SessionStatus.Working;
        Assert.Equal(LiteCodes.Busy, (await Send(f)).Code);
        Assert.Equal(DeliveryRefusedCodes.NoBox, marks.Get(Target)!.Code);

        f.Status = SessionStatus.Idle; f.Rows = ClaudeBox;
        Assert.True((await Send(f)).Typed);
        Assert.Null(marks.Get(Target));
    }

    [Theory]
    [InlineData("draft", DeliveryRefusedCodes.Occupied)]
    [InlineData("footer", DeliveryRefusedCodes.NotReady)]
    [InlineData("nothing", DeliveryRefusedCodes.NoBox)]
    [InlineData("unreadable", DeliveryRefusedCodes.Screen)]
    [InlineData("notAtBottom", DeliveryRefusedCodes.NoBox)]
    public async Task A_Copilot_pre_check_refusal_is_marked_with_why(string screen, string code)
    {
        var (f, marks) = Marking(AgentKind.Copilot);
        f.Rows = screen switch
        {
            "draft" => [.. EmptyBox.Take(3), "┃ half a thought", .. EmptyBox.Skip(4)],
            "footer" => [.. EmptyBox.Take(5), " ← open sidebar · Interactive"],
            "notAtBottom" => [.. EmptyBox, "  printed under it"],
            _ => ["● Done."],
        };
        if (screen == "unreadable") { f.OnReadScreen = () => throw new IOException("fixture"); }

        Assert.Equal(LiteCodes.ComposerNotEmpty, (await Send(f)).Code);

        Assert.Equal(code, marks.Get(Target)!.Code);
    }

    [Theory]
    [InlineData(ReplyRefusal.Asking, DeliveryRefusedCodes.NoBox)]
    [InlineData(ReplyRefusal.Other, DeliveryRefusedCodes.Screen)]
    [InlineData(ReplyRefusal.Other, DeliveryRefusedCodes.Unknown)]
    // The wire refusal alone names no cause: staging, kill, scope and the rest must not mark.
    [InlineData(ReplyRefusal.Occupied, null)]
    [InlineData(ReplyRefusal.ComposerUnverified, null)]
    [InlineData(ReplyRefusal.Busy, null)]
    public async Task A_refusal_by_the_replier_marks_only_the_cause_it_names(ReplyRefusal refusal, string? problem)
    {
        var (f, marks) = Marking();
        f.Outcome = AnswerOutcome.Refused; f.Refusal = refusal; f.Problem = problem;

        await Send(f);

        Assert.Equal(problem, marks.Get(Target)?.Code);
    }

    [Theory]
    [InlineData("busyAfterTheRead")]
    [InlineData("busyFromTheReplier")]
    public async Task A_good_box_read_clears_an_old_marker_even_when_the_send_ends_busy(string how)
    {
        var (f, marks) = Marking();
        marks.Refused(Target, DeliveryRefusedCodes.Occupied, f.ProcessId);
        if (how == "busyAfterTheRead") { f.OnReadScreen = () => f.Status = SessionStatus.Working; }
        else { f.Outcome = AnswerOutcome.Busy; }

        Assert.Equal(LiteCodes.Busy, (await Send(f)).Code);

        Assert.Null(marks.Get(Target));
    }

    [Fact]
    public async Task A_held_queue_slot_marks_the_target_and_a_late_taken_prompt_clears_it()
    {
        var (f, marks) = Marking();
        f.BusyQueue = true; f.Status = SessionStatus.Working; f.Stage = ReplyStage.Queued;
        f.Store.SlotDelivered = marks.Clear;
        await Send(f);
        Assert.Null(marks.Get(Target));

        Assert.Equal(LiteCodes.QueueHeld, (await f.Build().DeliverAsync(Envelope("hi", "33333333-3333-3333-3333-333333333333"), "hi", default)).Code);
        Assert.Equal(DeliveryRefusedCodes.Held, marks.Get(Target)!.Code);

        f.Store.Settle(Req, BusyQueueStore.Delivered, null, held: false, principal: "agent:SENDER/sess-9");
        Assert.Null(marks.Get(Target));
    }
}
