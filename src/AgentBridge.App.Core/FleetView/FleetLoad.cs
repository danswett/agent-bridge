using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.FleetView
{
    // One machine's load on its end-to-end channel while its Fleet card is on screen (ui.md §6.6.1 rule 3; the roster carries no
    // figure). load.subscribe answers the record and the host pushes load.update at most once a second; nothing here asks on a timer.
    // Subscribed again on each new connection, unsubscribed when the card goes. Read and raised on the UI thread.
    public sealed class FleetLoadWatch : IDisposable
    {
        public const string Subscribe = "load.subscribe", Unsubscribe = "load.unsubscribe", UpdateEvent = "load.update";

        readonly HostConnection host;
        // The connection subscribed on (ConnectionNumber), 0 for none.
        long on;
        // Where what is held stands among that connection's events: the seq of the update taken, or the last one before the answer
        // taken (-1 when none had come: RequestOrderedAsync). An answer or update older on the wire is not taken, whichever the UI
        // thread runs first (#7768). Below any of them until something is taken.
        long at = long.MinValue;
        // Each subscribe asked, so only the latest one's answer is taken (one asked before a gap is not).
        long asked;
        bool disposed;

        public FleetLoadWatch(HostConnection host)
        {
            this.host = host;
            host.Changed += Sync;
            host.LoadUpdated += Updated;
            host.Gapped += Gap;
            Sync();
        }

        public HostConnection Host => host;
        public MachineLoad? Load { get; private set; }
        public event Action? Changed;

        void Sync()
        {
            if (disposed) { return; }
            if (host.State != LinkState.Connected || !host.Can(Capabilities.Load))
            {
                on = 0;
                Set(null);
                return;
            }
            var number = host.ConnectionNumber;
            if (on == number) { return; }
            on = number;
            at = long.MinValue;
            _ = SubscribeAsync(number);
        }

        // Events were dropped on this connection, a load.update perhaps among them: what is held may be old, so it goes and the
        // record is asked for again.
        void Gap()
        {
            if (disposed || on == 0 || on != host.ConnectionNumber) { return; }
            Set(null);
            _ = SubscribeAsync(on);
        }

        async Task SubscribeAsync(long number)
        {
            var mine = ++asked;
            var from = at;
            MachineLoad? read = null;
            long? before = null;
            try
            {
                var (result, eventsBefore) = await host.CallOrderedAsync(Subscribe);
                read = Received.Read<MachineLoad>(result);
                before = eventsBefore;
            }
            catch (Exception e) when (e is HostErrorException or IOException or TimeoutException or JsonException or InvalidOperationException or OperationCanceledException) { }
            host.Ui.Post(() =>
            {
                if (disposed || on != number || asked != mine) { return; }
                // No answer: what is held goes, unless an update came since, which is newer than anything held when this was asked.
                if (before is not { } b) { if (at == from) { Set(null); } return; }
                if (b < at) { return; }
                at = b;
                Set(read);
            });
        }

        void Updated(MachineLoad load, long seq)
        {
            if (disposed || on == 0 || on != host.ConnectionNumber || seq <= at) { return; }
            at = seq;
            Set(load);
        }

        void Set(MachineLoad? load)
        {
            if (Load == load) { return; }
            Load = load;
            Changed?.Invoke();
        }

        public void Dispose()
        {
            if (disposed) { return; }
            disposed = true;
            host.Changed -= Sync;
            host.LoadUpdated -= Updated;
            host.Gapped -= Gap;
            if (on != 0 && host.State == LinkState.Connected) { _ = UnsubscribeAsync(); }
        }

        async Task UnsubscribeAsync()
        {
            try { await host.CallAsync(Unsubscribe); }
            catch (Exception e) when (e is HostErrorException or IOException or TimeoutException or InvalidOperationException or OperationCanceledException) { }
        }
    }
}

namespace AgentBridge.App.Core
{
    using AgentBridge.App.Core.FleetView;

    public sealed partial class MainViewModel
    {
        readonly Dictionary<string, FleetLoadWatch> fleetLoads = new(StringComparer.Ordinal);

        // While the Fleet page is shown, each online card's machine's load (this machine's through the relay loopback: its pipe gives
        // no figures, #2982); none once the page goes. A card with no way to its machine now is tried again at the next roster read.
        void SyncFleetLoads()
        {
            var want = new Dictionary<string, HostConnection>(StringComparer.Ordinal);
            if (fleetShown)
            {
                foreach (var card in FleetCards.Where(c => c.Online))
                {
                    var host = card.Id == LocalMachineId ? fleet?.Loopback()?.Host : machines.FirstOrDefault(m => m.Key == card.Id)?.Host;
                    if (host is not null) { want[card.Id] = host; }
                }
            }
            foreach (var (id, watch) in fleetLoads.ToList())
            {
                if (want.TryGetValue(id, out var host) && host == watch.Host) { continue; }
                watch.Dispose();
                fleetLoads.Remove(id);
            }
            foreach (var (id, host) in want)
            {
                if (fleetLoads.ContainsKey(id)) { continue; }
                var watch = new FleetLoadWatch(host);
                watch.Changed += () => DrawFleetHealth(id);
                fleetLoads[id] = watch;
            }
            foreach (var card in FleetCards) { DrawFleetHealth(card.Id); }
        }

        void DrawFleetHealth(string id)
        {
            if (FleetCards.FirstOrDefault(c => c.Id == id) is not { } card) { return; }
            card.Health = card.Online && fleetLoads.TryGetValue(id, out var watch) ? FleetHealth.Lines(watch.Load, Time.GetUtcNow()) : FleetHealthLines.None;
        }
    }
}
