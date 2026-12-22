using System.ComponentModel;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.FleetView
{
    // One machine's place in an Update all machines run (v1-update.md, #6365), by its card's id: the run keeps it past a reconnect
    // that replaces the machine's update row. Its words are the summary's.
    sealed class UpdateAllTurn(string key)
    {
        public string Key { get; } = key;
        public string Phase { get; set; } = UpdateAll.Waiting;
        public string? Request { get; set; }
        public bool Seen { get; set; }
    }

    public static class UpdateAll
    {
        public const string Waiting = "waiting to go", UnderWay = "under way", Updated = "updated", NotUpdated = "not updated",
            NotSent = "not sent", NoAnswer = "no answer";
        public const string WaitingLine = "Waiting its turn in Update all machines";
        public static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(30);
        static readonly string[] Order = [Updated, UnderWay, NotUpdated, NotSent, NoAnswer, Waiting];

        // "Update all machines: 2 updated, 1 not sent." Counts of 0 are left out.
        internal static string? Summary(IEnumerable<string> phases)
        {
            var counts = phases.GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
            var parts = Order.Where(counts.ContainsKey).Select(p => $"{counts[p]} {p}").ToList();
            return parts.Count == 0 ? null : $"Update all machines: {string.Join(", ", parts)}.";
        }

        // How a press ended here: no request sent, or the person cancelled a confirmation, is not sent; an answer lost is no answer.
        internal static string Ended(MachineUpdateViewModel u) => u.NowRequest is null ? NotSent : u.NowResult?.Outcome switch
        {
            UpdateAck.Accepted => UnderWay,
            UpdateAck.Refused => NotUpdated,
            UpdateAck.Confirm => NotSent,
            _ => u.Note == UpdateNowWords.NotSent ? NotSent : NoAnswer,
        };

        // A row that can take Update now, or whose check is still under way (its turn waits for it), joins a run (#7774).
        internal static bool Eligible(MachineUpdateViewModel u) => u.CanUpdateNow || u.Checking;

        // After the press returns: its request (if the row's change did not already give it), and how it ended, unless the machine's
        // result already ended the turn while the reply was on its way (#7774).
        internal static void Settle(UpdateAllTurn turn, MachineUpdateViewModel u)
        {
            turn.Request ??= u.NowRequest;
            if (turn.Phase == UnderWay) { turn.Phase = Ended(u); }
        }

        // A press under way or unanswered ends once the machine's result names its request; one replaced by a newer Update now, once
        // the machine was seen carrying it out, is not updated.
        internal static void Follow(UpdateAllTurn turn, UpdateState? s)
        {
            if (turn.Phase is not (UnderWay or NoAnswer) || turn.Request is not { } request || s is null) { return; }
            turn.Seen |= s.Request == request;
            if (s.Last?.Request == request) { turn.Phase = s.Last.Outcome is UpdateOutcome.Updated or UpdateOutcome.Current ? Updated : NotUpdated; }
            else if (turn.Seen && s is { RequestNow: true, Request: { } other } && other != request) { turn.Phase = NotUpdated; }
        }
    }
}

namespace AgentBridge.App.Core
{
    using AgentBridge.App.Core.FleetView;

    public sealed partial class MainViewModel
    {
        List<UpdateAllTurn> updateAllTurns = [];
        bool updatingAll;

        // Two or more cards whose roster says an update is pending, on machines that take Update now, or a run under way: one
        // primary Update all machines under the grid in place of each card's.
        public bool UpdateAllShown { get; private set; }
        public bool UpdatingAll => updatingAll;
        public string UpdateAllText => updatingAll ? "Updating all machines\u2026" : "Update all machines";
        public string? UpdateAllSummary { get; private set; }

        static bool Pending(FleetCardViewModel c) => c.UpdatePending && c.Actions?.Update is { } u && UpdateAll.Eligible(u);

        MachineUpdateViewModel? TurnRow(UpdateAllTurn turn) => FleetCards.FirstOrDefault(c => c.Id == turn.Key)?.Actions?.Update;

        // Each in turn, as the person's own press (so past the update window); a busy machine's confirmation comes in its turn, and
        // Cancel there skips it. A check under way there finishes first, waited for at most TurnWait; one still under way is not sent.
        // A sign-in change (a new account generation) ends the run: the rest are not sent. Checks on the run's machines are held meanwhile.
        public async Task UpdateAllAsync(Func<MachineUpdateNowPrompt, Task<bool>> confirm)
        {
            if (updatingAll) { return; }
            var turns = FleetCards.Where(Pending).Select(c => new UpdateAllTurn(c.Id)).ToList();
            if (turns.Count == 0) { return; }
            var account = fleet?.Account;
            (updatingAll, updateAllTurns) = (true, turns);
            DrawUpdateAll();
            try
            {
                foreach (var turn in turns)
                {
                    if (TurnRow(turn) is { } first) { await TurnAsync(first); }
                    if (fleet?.Account != account)
                    {
                        foreach (var rest in turns.Where(t => t.Phase == UpdateAll.Waiting)) { rest.Phase = UpdateAll.NotSent; }
                        break;
                    }
                    if (TurnRow(turn) is not { Checking: false } u) { turn.Phase = UpdateAll.NotSent; DrawUpdateAll(); continue; }
                    turn.Phase = UpdateAll.UnderWay;
                    DrawUpdateAll();
                    PropertyChangedEventHandler sent = (_, _) => { if (turn.Request is null && u.NowRequest is { } r) { turn.Request = r; DrawUpdateAll(); } };
                    u.PropertyChanged += sent;
                    try { await InstallMachineUpdateNowAsync(u, confirm); }
                    finally { u.PropertyChanged -= sent; }
                    UpdateAll.Settle(turn, u);
                    DrawUpdateAll();
                }
            }
            finally { updatingAll = false; DrawUpdateAll(); }
        }

        async Task TurnAsync(MachineUpdateViewModel u)
        {
            if (!u.Checking) { return; }
            var done = new TaskCompletionSource();
            PropertyChangedEventHandler changed = (_, _) => { if (!u.Checking) { done.TrySetResult(); } };
            u.PropertyChanged += changed;
            try { await done.Task.WaitAsync(UpdateAll.TurnWait, Time); }
            catch (TimeoutException) { }
            finally { u.PropertyChanged -= changed; }
        }

        // From SyncFleetCards (every roster read and every change to a machine's updates) and the run: who shows Update now, each
        // card's place in the run, and the summary line.
        void DrawUpdateAll()
        {
            var held = updatingAll ? updateAllTurns.Select(TurnRow).OfType<MachineUpdateViewModel>().ToHashSet() : [];
            foreach (var u in MachineUpdates) { u.Held = held.Contains(u); }
            foreach (var turn in updateAllTurns) { UpdateAll.Follow(turn, TurnRow(turn)?.Shown); }
            var shown = updatingAll || FleetCards.Count(Pending) >= 2;
            foreach (var card in FleetCards)
            {
                var turn = updateAllTurns.FirstOrDefault(t => t.Key == card.Id);
                card.Together = shown;
                card.TurnLine = turn is null ? null : turn.Phase == UpdateAll.Waiting ? UpdateAll.WaitingLine : $"In Update all machines: {turn.Phase}";
            }
            var summary = UpdateAll.Summary(updateAllTurns.Select(t => t.Phase));
            if (UpdateAllShown != shown) { UpdateAllShown = shown; Raise(nameof(UpdateAllShown)); }
            if (UpdateAllSummary != summary) { UpdateAllSummary = summary; Raise(nameof(UpdateAllSummary)); }
            Raise(nameof(UpdatingAll));
            Raise(nameof(UpdateAllText));
            Raise(nameof(CanCheckAll));
        }
    }
}
