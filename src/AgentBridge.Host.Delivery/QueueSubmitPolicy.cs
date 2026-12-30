using System.Collections.Frozen;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

internal enum DeliveryTerminalKind { Unknown, WindowsTerminal, Conhost, Kitty, NonKitty }
internal enum TurnStop { Unknown, Escape, EscapeEscape }
internal sealed record AdapterInput(SubmitKey? Enqueue, SubmitKey Steer, TurnStop Stop);

internal static class QueueSubmitPolicy
{
    // Documented mappings, not qualification. Stop is descriptive and is never injected.
    public static readonly FrozenDictionary<AgentKind, AdapterInput> Inputs = new Dictionary<AgentKind, AdapterInput>
    {
        [AgentKind.Copilot] = new(SubmitKey.Queue, SubmitKey.Enter, TurnStop.EscapeEscape),
        [AgentKind.Codex] = new(SubmitKey.Tab, SubmitKey.Enter, TurnStop.Unknown),
        [AgentKind.Claude] = new(null, SubmitKey.Enter, TurnStop.Escape),
    }.ToFrozenDictionary();

    // UNVERIFIED pending owner-approved disposable Azure qualification per adapter/terminal.
    public static readonly FrozenDictionary<(AgentKind Agent, DeliveryTerminalKind Terminal), QueueCapability> Capabilities =
        Inputs.Keys.SelectMany(agent => Enum.GetValues<DeliveryTerminalKind>().Select(kind => (agent, kind)))
            .ToFrozenDictionary(key => key, key => key.agent == AgentKind.Claude ? QueueCapability.Unsupported : QueueCapability.Unknown);

    // agentMessaging.copilotBusyQueue (#6154), set by the host around each delivery; off unless the owner turns it on.
    static readonly AsyncLocal<bool> busyQueue = new();

    public static IDisposable UseBusyQueue(bool on)
    {
        var prior = busyQueue.Value; busyQueue.Value = on;
        return new Restore(() => busyQueue.Value = prior);
    }

    // #6805, owner Dec 11: the person's normal message to a working Copilot is enqueued at once, whatever copilotBusyQueue says.
    public static bool CanEnqueue(AgentKind agent, DeliveryTerminalKind kind, bool owner = false) =>
        Inputs.GetValueOrDefault(agent)?.Enqueue is not null &&
        (Capabilities.GetValueOrDefault((agent, kind), QueueCapability.Unknown) == QueueCapability.Verified || (agent == AgentKind.Copilot && (busyQueue.Value || owner)));

    // The one key choice for agent messages and doorbell rings: an urgent send to a busy session that can queue steers (Enter) at
    // most once a minute per session, and queues (Ctrl+Q for Copilot) after that. The owner's urgent send keeps its steer.
    public static SubmitKey? Choose(SteerBudget steers, string session, AgentKind agent, DeliveryTerminalKind kind, bool? idle, bool? empty, bool urgent = false, bool owner = false)
    {
        var key = Select(agent, kind, idle, empty, urgent, owner);
        if (!urgent || idle != false || key is null || !CanEnqueue(agent, kind)) { return key; }
        return steers.TrySpend(session) ? key : Inputs[agent].Enqueue;
    }

    sealed class Restore(Action undo) : IDisposable { public void Dispose() => undo(); }

    public static SubmitKey? Select(AgentKind agent, DeliveryTerminalKind kind, bool? idle, bool? empty, bool urgent = false, bool owner = false)
    {
        if (!Inputs.TryGetValue(agent, out var input) || empty != true || idle is null) { return null; }
        if (urgent) { return input.Steer; }
        if (idle == true) { return SubmitKey.Enter; }
        return CanEnqueue(agent, kind, owner) ? input.Enqueue : null;
    }
}

// Urgent steers per session: one in any 60 seconds, timed on the monotonic clock; expired spends are pruned.
internal sealed class SteerBudget(TimeProvider time)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    readonly Dictionary<string, long> last = new(StringComparer.Ordinal);
    readonly Lock gate = new();

    public bool TrySpend(string session)
    {
        lock (gate)
        {
            foreach (var (key, at) in last) { if (time.GetElapsedTime(at) >= Window) { last.Remove(key); } }
            if (last.ContainsKey(session)) { return false; }
            last[session] = time.GetTimestamp();
            return true;
        }
    }

    // A steer that sent no Enter is given back; only the latest spend can be live inside the window.
    public void Refund(string session) { lock (gate) { last.Remove(session); } }
    internal int Count { get { lock (gate) { return last.Count; } } }
}
