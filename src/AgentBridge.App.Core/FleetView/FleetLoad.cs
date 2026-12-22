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
        // The connection subscribed on (ConnectionNumber), 0 for none; updates heard on it, so an older answer never replaces one.
        long on;
        long heard;
        bool disposed;

        public FleetLoadWatch(HostConnection host)
        {
            this.host = host;
            host.Changed += Sync;
            host.LoadUpdated += Updated;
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
            _ = SubscribeAsync(number);
        }

        async Task SubscribeAsync(long number)
        {
            var before = heard;
            MachineLoad? read = null;
            try { read = Received.Read<MachineLoad>(await host.CallAsync(Subscribe)); }
            catch (Exception e) when (e is HostErrorException or IOException or TimeoutException or JsonException or InvalidOperationException or OperationCanceledException) { }
            host.Ui.Post(() => { if (!disposed && on == number && heard == before) { Set(read); } });
        }

        void Updated(MachineLoad load)
        {
            if (disposed || on == 0 || on != host.ConnectionNumber) { return; }
            heard++;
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
            if (on != 0 && host.State == LinkState.Connected) { _ = UnsubscribeAsync(); }
        }

        async Task UnsubscribeAsync()
        {
            try { await host.CallAsync(Unsubscribe); }
            catch (Exception e) when (e is HostErrorException or IOException or TimeoutException or InvalidOperationException or OperationCanceledException) { }
        }
    }
}
