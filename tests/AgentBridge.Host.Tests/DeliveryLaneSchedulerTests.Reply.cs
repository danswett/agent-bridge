using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("leading", "")]
    [InlineData("separator", "")]
    [InlineData("collapsed", "")]
    [InlineData("", "text")]
    [InlineData("", "shell")]
    [InlineData("", "authority")]
    [InlineData("", "question")]
    [InlineData("", "race")]
    [InlineData("", "worker-screen")]
    [InlineData("", "worker-error")]
    [InlineData("", "worker-interrupted")]
    [InlineData("", "aged")]
    [InlineData("", "oversize")]
    [InlineData("", "narrow")]
    [InlineData("", "narrow-race")]
    [InlineData("", "working")]
    [InlineData("", "working-race")]
    [InlineData("", "top")]
    [InlineData("", "urgent-working")]
    [InlineData("", "urgent-working-race")]
    public async Task A_100_column_batch_requires_the_whole_composer_and_raw_recorded_frames(string recordedChange, string beforeEnter)
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, recordedChange, beforeEnter);
        console.AfterPaste = () =>
        {
            if (beforeEnter == "aged") fixture.Time.Advance(TimeSpan.FromSeconds(4));
            if (beforeEnter.StartsWith("narrow", StringComparison.Ordinal)) console.Width = 60;
        };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
            ConfirmTimeout = TimeSpan.Zero,
        });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        ReplyResult? reply = null;
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get,
            (_, _, _) => throw new InvalidOperationException(), _ => { }, fixture.Time)
        { Dispatch = async (request, ct) => reply = await replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true };
        var sender = new DeliverySender("agent", Owner: beforeEnter.StartsWith("narrow", StringComparison.Ordinal)
            || beforeEnter.StartsWith("urgent", StringComparison.Ordinal));
        var ids = sender.Owner ? new[] { Guid.NewGuid() } : new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var request in ids)
            Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(request, id, sender,
                beforeEnter == "oversize" ? new string('x', 4096) : "body", () => console.Current).State);
        var result = await scheduler.DeliverNextAsync(id);
        if (beforeEnter == "oversize")
        {
            // #5875: the head is refused once with a code and nothing typed; widening never revives it.
            Assert.Equal(LaneResult.Waiting, result);
            Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"), (scheduler.Query(ids[0], id, sender).State, scheduler.Query(ids[0], id, sender).Code));
            Assert.Equal(DeliveryOfferState.Pending, scheduler.Query(ids[1], id, sender).State);
            Assert.Empty(console.Text);
            Assert.Equal(0, console.Submits);
            console.Width = 1000;
            await screens.RefreshAsync(id);
            Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
            Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(ids[1], id, sender).State);
            Assert.Equal(DeliveryOfferState.Refused, scheduler.Query(ids[0], id, sender).State);
            return;
        }
        var safe = beforeEnter is "" or "aged" or "top" or "urgent-working" or "urgent-working-race";
        var success = recordedChange.Length == 0 && safe;
        Assert.Equal(success ? LaneResult.HandedOff : LaneResult.Unconfirmed, result);
        Assert.All(ids, request => Assert.Equal(success ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed,
            scheduler.Query(request, id, sender).State));
        Assert.True(console.Text.Length > 100);
        Assert.Equal(safe ? 1 : 0, console.Submits);
        if (!safe)
        {
            var reason = Assert.IsType<ReplyResult>(reply).Reason!;
            Assert.DoesNotContain("nothing was typed", reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("before anything was typed", reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("try again", reason, StringComparison.OrdinalIgnoreCase);
            if (beforeEnter == "worker-interrupted")
            {
                Assert.Contains("submission is uncertain", reason);
                Assert.DoesNotContain("stopped Enter", reason);
            }
        }
        if (ids.Length > 1) { Assert.Contains("  [ab:", console.Text); }
        if (success)
        {
            Assert.Equal(ids.Select(i => i.ToString()), DeliveryEnvelope.Parse(id, console.Text, journal.VerifyHandoff)
                .Where(e => e.Header is not null).Select(e => e.Header!.Id));
            Assert.False(scheduler.HasPending(id));
        }
    }

    // Live, Dec 15: the checks before the typing turn took 4-6 s, past the lane's 3 s screen snapshot, so every retry of an
    // owner's reply read as stale ("the retry is no longer current") until a person typed in the window.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_snapshot_aged_before_the_typing_turn_is_read_again_rather_than_read_as_stale(bool refresh)
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, "", "");
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
            ConfirmTimeout = TimeSpan.Zero,
        });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        ReplyResult? reply = null;
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get,
            (_, _, _) => throw new InvalidOperationException(), _ => { }, fixture.Time)
        {
            Dispatch = async (request, ct) =>
            {
                fixture.Time.Advance(LaneScreens.MaxAge + TimeSpan.FromSeconds(1));
                return reply = await replier.ReplyAsync(request, cancellationToken: ct);
            },
            RefreshScreen = refresh ? session => screens.RefreshAsync(session) : null,
            BatchDispatch = true,
        };
        var request = Guid.NewGuid();
        var owner = new DeliverySender("owner", Owner: true);
        Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(request, id, owner, "body", () => console.Current).State);

        var result = await scheduler.DeliverNextAsync(id);

        if (!refresh)
        {
            Assert.Equal(LaneResult.Waiting, result);
            Assert.Equal(AnswerOutcome.Stale, Assert.IsType<ReplyResult>(reply).Outcome);
            Assert.Empty(console.Text);
            Assert.Equal(DeliveryOfferState.Pending, scheduler.Query(request, id, owner).State);
            return;
        }
        Assert.Equal(LaneResult.HandedOff, result);
        Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(request, id, owner).State);
        Assert.Equal(1, console.Submits);
    }

    sealed class BatchConsole(string events, string recordedChange, string beforeEnter) : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard
    {
        public bool InterruptPaste, InterruptSubmit, SubmitUnknown, FingerprintWrong, SwallowEnter, WordWrap, InterruptClear;
        public bool Plain;
        public string Text = "";
        public int Width = 100;
        // A window this many rows tall: like Copilot, the box keeps only its last line-cap rows and the rest scrolls out above.
        public int? Height;
        public bool Current = true;
        public int Submits;
        public SubmitKey LastSubmit;
        public string? Footer, Cleared;
        public Action? AfterPaste;
        public Action? BeforeInject, AfterInject, Attached;
        bool pasted;
        bool working;
        string[] Rows()
        {
            var shown = beforeEnter == "text" && pasted ? Text + "x" : Text;
            var columns = Width - 4;
            var lines = shown.Split('\n').SelectMany(part => WordWrap ? Wrap(part, columns) : part.Length == 0 ? new[] { "" } : Enumerable.Range(0, (part.Length + columns - 1) / columns)
                .Select(i => part.Substring(i * columns, Math.Min(columns, part.Length - i * columns)))).ToArray();
            if (Height is int tall && Math.Min(Math.Max(3, (tall - 4) / 2), tall - 3) is var cap && lines.Length > cap) { lines = lines[^cap..]; }
            var height = Height ?? 30;
            string[] rows = [.. Enumerable.Repeat("", beforeEnter == "top" || Height is not null ? 0 : 8), Plain ? new string('\u2500', Width) : "\u257B" + new string('\u2584', Width - 1),
                .. lines.Select((s, i) => (Plain ? i == 0 ? "\u276F " : "  " : "\u2503 ") + s),
                Plain ? new string('\u2500', Width) : "\u2579" + new string('\u2580', Width - 1),
                Footer ?? (working ? " Working \u00B7 esc interrupt" : beforeEnter == "shell" && pasted ? " Shell \u00B7 @ files" : Text.Length == 0
                    ? " Interactive \u00B7 / commands \u00B7 ? help" : " Interactive \u00B7 @ files \u00B7 # issues")];
            return rows.Length <= height ? [.. rows, .. Enumerable.Repeat("", height - rows.Length)] : rows[^height..];
        }
        // Copilot's soft wrap: after the last space that fits with a cell kept for the cursor; the space itself is not drawn.
        // A word longer than the row is cut at the edge.
        static IEnumerable<string> Wrap(string part, int columns)
        {
            while (part.Length + 1 > columns)
            {
                var at = part.LastIndexOf(' ', columns - 1);
                if (at <= 0) { yield return part[..columns]; part = part[columns..]; continue; }
                yield return part[..at]; part = part[(at + 1)..];
            }
            yield return part;
        }
        public Task<ConsoleScreen> ReadScreenAsync(int pid, CancellationToken ct = default) =>
            Task.FromResult(new ConsoleScreen(Rows(), null));
        public Task<InjectionResult> InjectAsync(int pid, KeyPlan plan, CancellationToken ct = default)
        {
            BeforeInject?.Invoke();
            var evidence = new AgentBridge.Host.Delivery.Windows.WorkerInjector.ReplyWriteEvidence(plan);
            if (pasted && beforeEnter == "race") Text += "x";
            if (pasted && beforeEnter is "narrow-race" or "working-race" or "urgent-working-race") working = true;
            if (pasted && beforeEnter.StartsWith("worker", StringComparison.Ordinal))
                return Task.FromResult(new InjectionResult(beforeEnter == "worker-interrupted" ? InjectionStatus.Interrupted : InjectionStatus.NothingTyped, beforeEnter == "worker-screen"
                    ? AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChanged : "worker unavailable; try again"));
            if (plan.Proceed?.Invoke() is { } why) return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, why));
            // While the worker starts and attaches; then its Final, asked before the (one) send of a handoff plan (#5993).
            Attached?.Invoke();
            if (plan.Final?.Invoke() is { } stop) return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, $"stopped before typing: {stop}"));
            foreach (var (send, index) in plan.Sends.Select((send, index) => (send, index)))
            {
                var rows = Rows();
                if ((send.Expect ?? []).Any(r => r.Row >= rows.Length || rows[r.Row].TrimEnd(' ') != r.Text.TrimEnd(' '))
                    || (send.Checks ?? []).Any(c => !c.Passes(rows)))
                    return Task.FromResult(new InjectionResult(pasted ? InjectionStatus.Interrupted : InjectionStatus.NothingTyped, "screen-changed-partway"));
                // Ctrl+E or Ctrl+End, then Ctrl+U: to the end, then delete back to the line's start. A clear cut short may have sent part.
                if (send.Text is "\u0005\u0015" or "\u001b[1;5F\u0015")
                {
                    if (InterruptClear) { InterruptClear = false; return Task.FromResult(new InjectionResult(InjectionStatus.Interrupted, "interrupted clear")); }
                    Text = ""; Cleared = send.Text; continue;
                }
                Text += send.Text;
                if (InterruptPaste && send.Text.Length > 0)
                {   InterruptPaste = false; Text = send.Text[..12]; return Task.FromResult(new InjectionResult(InjectionStatus.Interrupted, "interrupted type")
                    { TextWritten = 12, TextFingerprint = FingerprintWrong ? new string('0', 64) : InjectionResult.Fingerprint(Text), SubmitWritten = SubmitUnknown ? null : false }); }
                if (send.Text.Length > 0)
                {
                    evidence.Read("writing 0"); evidence.Read("wrote 0");
                    pasted = true;
                    AfterPaste?.Invoke();
                    if (beforeEnter is "narrow" or "working" or "urgent-working") working = true;
                    if (beforeEnter == "authority") Current = false;
                    if (beforeEnter == "question") Fixture.Append(events, Copilot.Event("permission.requested",
                        new { requestId = "r", permissionRequest = new { kind = "shell" } }, 4));
                }
                if (send.Submit != SubmitKey.None)
                {
                    if (InterruptSubmit)
                    {   InterruptSubmit = false; evidence.Read("writing 0 enter"); if (!SubmitUnknown) evidence.Read("fail partial 0");
                        return Task.FromResult(evidence.Apply(new(InjectionStatus.Interrupted, "submit interrupted"))); }
                    evidence.Read($"writing {index} {send.Submit.ToString().ToLowerInvariant()}");
                    evidence.Read($"wrote {index}");
                    Submits++;
                    LastSubmit = send.Submit;
                    // The Enter went but Copilot kept the text and recorded nothing (SRE incident, Dec 6 14:23).
                    if (SwallowEnter) { SwallowEnter = false; continue; }
                    var recorded = recordedChange == "leading" ? " " + Text : recordedChange == "separator"
                        ? Text.Replace(" [ab:", "  [ab:", StringComparison.Ordinal) : recordedChange == "collapsed"
                            ? Text.Replace("  [ab:", " [ab:", StringComparison.Ordinal) : Text;
                    Fixture.Append(events, Copilot.User(recorded, 5));
                }
            }
            AfterInject?.Invoke();
            return Task.FromResult(evidence.Apply(new(InjectionStatus.Typed, "")));
        }
        public string? Active() => null;
        public string? Refuse(int pid) => null;
    }
}
