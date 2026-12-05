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

    public static bool CanEnqueue(AgentKind agent, DeliveryTerminalKind kind) =>
        Inputs.GetValueOrDefault(agent)?.Enqueue is not null &&
        Capabilities.GetValueOrDefault((agent, kind), QueueCapability.Unknown) == QueueCapability.Verified;

    public static SubmitKey? Select(AgentKind agent, DeliveryTerminalKind kind, bool? idle, bool? empty, bool urgent = false)
    {
        if (!Inputs.TryGetValue(agent, out var input) || empty != true || idle is null) { return null; }
        if (urgent) { return input.Steer; }
        if (idle == true) { return SubmitKey.Enter; }
        return CanEnqueue(agent, kind) ? input.Enqueue : null;
    }
}
