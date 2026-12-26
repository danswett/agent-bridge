using System.Text.Json;
using AgentBridge.Inbox.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// The keeper.attention pipe op (#7646 PR 2): a headless session's keeper says its prompts keep failing (acp-prompt-failed), a prompt has shown no
// progress (acp-prompt-stalled), a turn has shown no runtime activity (acp-turn-silent, #8493), a Claude turn waits on requests that could not be shown
// (claude-request-unshown, #8493), or null once that clears (KeeperServe).
// The host takes it only from the keeper that named the session, identified by the pipe as for keeper.session, and shows it as the session's
// Error attention (KeeperAttentions), so the app, a push and the fleet list see it.
public sealed class KeeperAttentionOp(Func<HeadlessLaunch?> launch, KeeperAttentions attentions, Func<IProtocolChannel, KeeperProcess?>? client = null)
{
    public const string Op = "keeper.attention";

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? KeeperRegisterOp.PipeClient;

    public object Handle(IProtocolChannel channel, JsonElement data)
    {
        if (launch() is not { } headless) { return Refused("unavailable", "headless launch is not available on this host"); }
        // No code (the pipe drops a null member) clears it.
        string? code = null;
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name is not ("request" or "code"))
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || data.TryGetProperty("code", out var c) && (c.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) || (code = c.GetString()) is { } named && !KeeperAttentions.Known(named)))
        {
            return Refused("bad-argument", "keeper.attention takes a request and a code: acp-prompt-failed, acp-prompt-stalled, acp-turn-silent, claude-request-unshown, or none to clear it");
        }
        if (client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        if (headless.SessionOf(request, keeper.Identity) is not { } session) { return Refused("not-named", "this keeper has named no session for that request"); }
        if (!headless.Owns(session)) { return Refused("session-released", "the session is no longer inbox-owned"); }
        attentions.Set(session, channel, code);
        return new { result = "recorded" };
    }

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

// The Error attention each headless session's keeper last raised, in memory only and for as long as the connection that raised it is open:
// a keeper gone takes its attention with it, and one reconnecting after a host restart raises it again (KeeperLink). Its words are the
// host's; nothing the agent said is carried. Changed is told the session after each change, outside the gate.
public sealed class KeeperAttentions(TimeProvider? time = null)
{
    public const string PromptFailed = "acp-prompt-failed";
    public const string PromptStalled = "acp-prompt-stalled";
    public const string TurnSilent = "acp-turn-silent";
    public const string RequestUnshown = "claude-request-unshown";

    readonly Dictionary<string, (IProtocolChannel Channel, Attention Attention)> held = new(StringComparer.Ordinal);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Lock gate = new();

    public Action<string>? Changed { get; set; }

    internal static bool Known(string code) => code is PromptFailed or PromptStalled or TurnSilent or RequestUnshown;

    public Attention? Get(string session) { lock (gate) { return held.TryGetValue(session, out var h) ? h.Attention : null; } }

    internal void Set(string session, IProtocolChannel channel, string? code)
    {
        bool changed, watch;
        lock (gate)
        {
            var had = held.TryGetValue(session, out var h) ? h : default;
            if (code is null)
            {
                changed = held.Remove(session);
                watch = false;
            }
            else
            {
                // The same code again (a reconnect raising it anew) keeps when it began.
                var attention = had.Attention is { } kept && kept.Code == "keeper:" + code ? kept : Compose(code);
                changed = !ReferenceEquals(had.Attention, attention);
                watch = !ReferenceEquals(had.Channel, channel);
                held[session] = (channel, attention);
            }
        }
        if (watch)
        {
            _ = channel.Closed.ContinueWith(_ => Gone(session, channel), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        if (changed) { Changed?.Invoke(session); }
    }

    void Gone(string session, IProtocolChannel channel)
    {
        bool removed;
        lock (gate) { removed = held.TryGetValue(session, out var h) && ReferenceEquals(h.Channel, channel) && held.Remove(session); }
        if (removed) { Changed?.Invoke(session); }
    }

    Attention Compose(string code) => new()
    {
        Kind = AttentionKind.Error,
        Code = "keeper:" + code,
        Since = clock.GetUtcNow(),
        Agent = code == RequestUnshown ? AgentKind.Claude : AgentKind.Copilot,
        Message = code == PromptFailed ? "Prompts to this session keep failing. They will be tried again."
            : code == TurnSilent ? "This session's turn has shown no activity for a while."
            : code == RequestUnshown ? "This session is waiting on a request that can't be shown here; cancel the turn to go on."
            : "A prompt to this session has shown no progress.",
    };
}
