using System.Collections.ObjectModel;
using System.Text.Json;
using AgentBridge.App.Core.FleetView;
using AgentBridge.Local;

namespace AgentBridge.App.Core.FleetView
{
    // A Fleet page card (ui.md §6.6.1) as the page binds it: its words from the roster (FleetCard), the person's disclosure state, and the
    // machine's actions (launch, updates, diagnose, forget) from its existing row, matched by machine id. Actions call host commands; no word
    // on the card comes from them (owner rule, Dec 15).
    public sealed class FleetCardViewModel : Observable
    {
        FleetCard card;
        bool runningOpen, canRunOpen, showAll, together;
        string? turnLine;
        FleetHealthLines health = FleetHealthLines.None;
        MachineRowViewModel? actions;
        readonly ObservableCollection<FleetSessionRow> rows = [];

        public FleetCardViewModel(FleetCard card, bool narrow)
        {
            this.card = card;
            runningOpen = canRunOpen = !narrow;
            Reconcile();
        }

        public FleetCard Card
        {
            get => card;
            internal set { if (card != value) { card = value; Reconcile(); RaiseAll(); } }
        }

        public string Id => card.Id;
        public string Name => card.Name;
        public string State => card.State;
        public string? Line2 => card.Line2;
        public bool Online => card.Online;
        // Health is the roster's load band word (F3, #7652); with no measured band, its not-reported form, never a guess. Offline: when it was last seen (§6.6.1 rule 12).
        public string HealthText => card.Online ? card.HealthWord ?? "Not measured yet" : card.OfflineLine ?? "Offline";
        public string HealthIcon => MachineTile.Health(!card.Online, null).Icon;
        // The figures and the measurement in words under it, from the load channel while the page is shown (FleetLoadWatch).
        public FleetHealthLines Health
        {
            get => health;
            internal set { if (health != value) { health = value; Raise(nameof(HealthFigures)); Raise(nameof(HealthNote)); Raise(nameof(FiguresShown)); Raise(nameof(FiguresGreyed)); } }
        }
        public string? HealthFigures => health.Figures;
        public string? HealthNote => health.Note;
        public string HealthReserve => FleetHealth.Reserve();
        public bool FiguresShown => health.Figures is not null && !health.Greyed;
        public bool FiguresGreyed => health.Figures is not null && health.Greyed;
        public bool HasRunning => card.Running is not null;
        public string RunningLine => card.Running?.Line ?? "";
        public string? Updates => card.Updates;
        public bool UpdateOffered => card.UpdateOffered;
        public string? LaunchWhy => card.LaunchWhy;
        // Update all machines is shown in place of this card's Update now; and this machine's place in a run, kept once it ended.
        public bool Together { get => together; internal set { if (Set(ref together, value)) { Raise(nameof(UpdateNowAlone)); } } }
        public bool UpdateNowAlone => card.UpdateOffered && !together;
        public string? TurnLine { get => turnLine; internal set => Set(ref turnLine, value); }

        // A disclosure, closed by default under 760 px (rule 10); its state is kept while the page is shown, never saved.
        public bool RunningOpen
        {
            get => runningOpen;
            set { if (Set(ref runningOpen, value)) { Reconcile(); Raise(nameof(ShowAllText)); Raise(nameof(RunningName)); Raise(nameof(PreviewSlots)); Resized(); } }
        }

        // Changes only when the person opens, closes or shows all: the preview keeps its footprint across a refresh (rule 14).
        public int PreviewEpoch { get; private set; }

        void Resized()
        {
            PreviewEpoch++;
            Raise(nameof(PreviewEpoch));
        }

        // One collection for the card's life, its rows matched by node across a refresh: the page keeps each row it drew (and the focus
        // on its button); only a row whose words changed is replaced, in place (rule 14).
        public IReadOnlyList<FleetSessionRow> RunningRows => rows;

        // The open preview's place: its five rows and Show all, held whatever the count, so a refresh never grows it (rule 14). After
        // Show all the list is the person's to grow.
        public int PreviewSlots => runningOpen && !showAll && card.Running is not null ? FleetRunning.Preview + 1 : 0;

        void Reconcile()
        {
            IReadOnlyList<FleetSessionRow> want = runningOpen && card.Running is { } r ? (showAll ? r.Rows : r.First) : [];
            for (var i = 0; i < want.Count; i++)
            {
                var at = -1;
                for (var j = i; j < rows.Count; j++) { if (rows[j].Node == want[i].Node) { at = j; break; } }
                if (at < 0) { rows.Insert(i, want[i]); continue; }
                if (at != i) { rows.Move(at, i); }
                if (rows[i] != want[i]) { rows[i] = want[i]; }
            }
            while (rows.Count > want.Count) { rows.RemoveAt(rows.Count - 1); }
        }

        public string? ShowAllText => runningOpen && !showAll ? card.Running?.ShowAll : null;
        public string RunningName => $"Running, {RunningLine}, {(runningOpen ? "expanded" : "collapsed")}";

        public void ShowAll()
        {
            if (showAll) { return; }
            showAll = true;
            Reconcile();
            Raise(nameof(ShowAllText));
            Raise(nameof(PreviewSlots));
            Resized();
        }

        public MachineRowViewModel? Actions { get => actions; internal set => Set(ref actions, value); }

        // Can run (rule 4): hidden when not reported; a disclosure like Running, closed by default under 760 px.
        public bool HasCanRun => card.CanRun is not null;
        public string CanRunLine => card.CanRun?.Line ?? "";

        public bool CanRunOpen
        {
            get => canRunOpen;
            set { if (Set(ref canRunOpen, value)) { Raise(nameof(CanRunAgents)); Raise(nameof(CanRunName)); } }
        }

        public IReadOnlyList<FleetCanRunAgent> CanRunAgents => canRunOpen && card.CanRun is { } c ? c.Agents : [];
        public string CanRunName => $"Can run, {CanRunLine}, {(canRunOpen ? "expanded" : "collapsed")}";
    }

    // The page's equal-width grid by the page's width (ui.md §6.6.1 rules 10 and 11): one column under 760 px, at most 640 px wide,
    // two from 760, three from 1100 and four from 1500.
    public static class FleetLayout
    {
        public const double NarrowUnder = 760, SingleMax = 640;

        public static bool Narrow(double width) => width < NarrowUnder;

        public static int Columns(double width) => width < NarrowUnder ? 1 : width < 1100 ? 2 : width < 1500 ? 3 : 4;
    }
}

namespace AgentBridge.App.Core
{
    public sealed partial class MainViewModel
    {
        public ObservableCollection<FleetCardViewModel> FleetCards { get; } = [];
        public string FleetPageSummary { get; private set; } = "";

        // The last roster read whole, and whether the latest read was. A failed read keeps the last roster read whole, every figure
        // unconfirmed; before any roster has been read, the page stays empty.
        FleetRoster? fleetRoster;
        IReadOnlyDictionary<string, FleetCanRun>? fleetCanRun;
        bool rosterCurrent;
        Task? rosterReading;
        // The account (Fleet.Account) fleetRoster was asked for: its names are that account's only.
        int? rosterAccount;
        readonly Lock rosterLock = new();
        bool fleetShown;

        // Set by the window while the Fleet page is on screen: the roster is read now, then every RosterEvery.
        public bool FleetShown
        {
            get => fleetShown;
            set { if (Set(ref fleetShown, value)) { if (value) { rosterAt = null; _ = ReadRosterAsync(); Due(); } else { SyncFleetLoads(); } } }
        }

        // Narrower than 760 px: a new card's Running starts closed (ui.md §6.6.1 rule 10).
        public bool FleetNarrow { get; set; }
        internal const int MaxRosterPages = 64;

        // The page's only source (owner rule, Dec 15): fleet.list from this machine's host, every page of one snapshot.
        // Asked for while a read runs, it is that read: it ends when the roster has come, not at once with none.
        public Task ReadRosterAsync(CancellationToken ct = default)
        {
            lock (rosterLock)
            {
                if (rosterReading is not { IsCompleted: false }) { rosterReading = ReadRosterOnceAsync(ct); }
                return rosterReading;
            }
        }

        async Task ReadRosterOnceAsync(CancellationToken ct)
        {
            FleetRoster? read = null;
            var account = Fleet?.Account;
            try
            {
                var pages = new List<JsonElement>();
                object data = new { include = "content", page = new { } };
                for (var i = 0; i < MaxRosterPages; i++)
                {
                    var reply = (await host.CallAsync("fleet.list", data, ct: ct)).Clone();
                    pages.Add(reply);
                    if (!reply.TryGetProperty("page", out var p) || !p.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String) { break; }
                    data = new { page = new { cursor = next.GetString() } };
                }
                read = FleetRoster.Read([.. pages]);
                // Can run is read only with a roster: a failed read keeps the last answer, as what a host can run rarely changes.
                fleetCanRun = await ReadCanRunAsync(ct) ?? fleetCanRun;
            }
            catch (Exception e) when (e is HostErrorException or IOException or TimeoutException or InvalidOperationException or JsonException or OperationCanceledException) { }
            if (read is not null) { fleetRoster = read; rosterAccount = account; }
            rosterCurrent = read is not null;
            SyncFleetCards();
            RosterRead?.Invoke();
        }

        // After each roster read, on whatever thread read it.
        internal event Action? RosterRead;

        // The fleet names live sessions hold, as the roster last read says (#7713): no read of its own, so none before the Fleet page has
        // been shown, and none from a roster asked for before an account switch. A stale copy is no session. Matched as the host matches them
        // (FleetNameIndex: ordinal).
        internal IReadOnlySet<string> LiveFleetNames() =>
            (rosterAccount == Fleet?.Account ? fleetRoster : null)?.Sessions.Where(s => !s.Stale && !string.IsNullOrWhiteSpace(s.Name)).Select(s => s.Name!.Trim()).ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);

        // fleet.list canRun, every page (#7654). Null when it fails: a host from before it refuses the request.
        async Task<IReadOnlyDictionary<string, FleetCanRun>?> ReadCanRunAsync(CancellationToken ct)
        {
            try
            {
                var pages = new List<JsonElement>();
                object data = new { canRun = true };
                for (var i = 0; i < MaxRosterPages; i++)
                {
                    var reply = (await host.CallAsync("fleet.list", data, ct: ct)).Clone();
                    pages.Add(reply);
                    if (!reply.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String) { break; }
                    data = new { canRun = true, cursor = next.GetString() };
                }
                return FleetViewModel.CanRun(pages);
            }
            catch (Exception e) when (e is HostErrorException or IOException or TimeoutException or InvalidOperationException or JsonException) { return null; }
        }

        // A Needs you row opened from its card: the session as the lane opens it (rule 5, §6.1), keyboard focus with it.
        public void OpenFleetSession(FleetCardViewModel card, FleetSessionRow row)
        {
            if (!row.CanOpen) { return; }
            Open(card.Id == LocalMachineId ? Machine.LocalKey : card.Id, row.SessionId, focus: true);
        }

        // The cards in the page's order; a card keeps its disclosure state, and takes its machine's actions from its row. A roster asked
        // for before an account switch shows no cards, as LiveFleetNames takes no names from it.
        void SyncFleetCards()
        {
            var source = fleetRoster is null || rosterAccount != Fleet?.Account ? FleetRoster.Empty : rosterCurrent ? fleetRoster
                : new FleetRoster([.. fleetRoster.Machines.Select(m => m.Online ? m with { Complete = false, HostVersion = null, SessionsByState = null, UpdateState = null, Load = null } : m)], []);
            var page = FleetViewModel.Build(source, Time.GetUtcNow(), LocalMachineId, fleetCanRun);
            var want = page.Cards.Select(card =>
            {
                var vm = FleetCards.FirstOrDefault(c => c.Id == card.Id) ?? new FleetCardViewModel(card, FleetNarrow);
                vm.Card = card;
                vm.Actions = MachineRows.FirstOrDefault(r => r.Key == (card.Id == LocalMachineId ? Machine.LocalKey : card.Id) || r.Key == $"offline:{card.Id}");
                return vm;
            }).ToList();
            foreach (var gone in FleetCards.Except(want).ToList()) { FleetCards.Remove(gone); }
            for (var i = 0; i < want.Count; i++)
            {
                var at = FleetCards.IndexOf(want[i]);
                if (at < 0) { FleetCards.Insert(i, want[i]); }
                else if (at != i) { FleetCards.Move(at, i); }
            }
            if (FleetPageSummary != page.Summary) { FleetPageSummary = page.Summary; Raise(nameof(FleetPageSummary)); }
            DrawUpdateAll();
            SyncFleetLoads();
        }
    }
}
