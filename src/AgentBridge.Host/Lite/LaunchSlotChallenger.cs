using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host.Lite;

// S3 row 3b (docs/design/native-launcher-remote-slot.md sections 2-5): the TARGET side of fleet.launch.revalidate. At a remote
// launch's start slot, just before the process starts (ISessionLauncher.RequireSlotProof), it challenges the bound source host once,
// signed with this host's device key, and accepts only that source's signed answer to this exact challenge inside its window. `live`
// lets the target's own final checks run; every other answer is its fixed code, and anything unverifiable is `unavailable`.
// One request, no retry: a lost reply starts nothing.
public sealed class LaunchSlotChallenger(IFleetLaunchLink link, ILiteMode mode, Func<(IEnvelopeSigner Sign, byte[] Point)?> signer,
    TimeProvider? clock = null)
{
    public const string Unavailable = "unavailable";
    readonly TimeProvider time = clock ?? TimeProvider.System;

    internal static LaunchSlotBinding Binding(FleetLaunchContext fleet, string target)
    {
        var s = fleet.Subject;
        return new(s.Account, s.SourceHost, target, fleet.Input.Request,
            FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(fleet.Input, ProtocolJson.Options)), fleet.Input.Grant,
            new(s.Account, s.SourceHost, s.Session, s.Credential, s.ProcessInstance.Pid, s.ProcessInstance.StartedAt));
    }

    // finalCheck: the target's own dispatch checks (grant, policy, settings), run after a `live` answer and before the window closes.
    // The answer's window is handed back as StillFresh, which the launcher asks once more just before the process starts.
    internal async Task<SlotProof> ProveAsync(FleetLaunchContext fleet, Func<string?> finalCheck, CancellationToken ct)
    {
        SlotProof Refuse(string code) => new(code);
        if (!mode.On) { return Refuse("kill-switch"); }
        var account = link.Account;
        var binding = Binding(fleet, link.Self);
        if (string.IsNullOrEmpty(account) || binding.Account != account || binding.SourceHost == binding.TargetHost) { return Refuse(Unavailable); }
        if (signer() is not { } sign || !mode.On) { return Refuse(mode.On ? Unavailable : "kill-switch"); }
        var now = time.GetUtcNow();
        var issued = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        var began = time.GetTimestamp();
        LaunchSlotChallenge challenge;
        JsonElement request;
        try
        {
            challenge = new(binding, fleet.Ungranted ? 0 : fleet.Grant?.Generation ?? 0, Guid.NewGuid(), LaunchSlotRevalidation.NewNonce(),
                issued, issued + LaunchSlotRevalidation.MaxWindow);
            var sealedChallenge = LaunchSlotRevalidation.SealChallenge(challenge, sign.Sign);
            request = JsonSerializer.SerializeToElement(new { challenge = new { body = sealedChallenge.Body, signature = sealedChallenge.Signature },
                signPoint = Codec.Base64Url(sign.Point) });
        }
        catch (ArgumentException) { return Refuse(Unavailable); }
        JsonElement reply;
        try
        {
            using var expiry = new CancellationTokenSource(LaunchSlotRevalidation.MaxWindow, time);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
            reply = await link.RequestAsync(binding.SourceHost, account, LaunchSlotRevalidation.PeerOperation, request, both.Token);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return Refuse(Unavailable); }
        // Elapsed time as well as the clock: a wall clock set back cannot stretch the window. Kept short (the kill gate and the clock): the launcher asks it
        // under its own lock just before the process starts.
        string? Fresh() => !mode.On ? "kill-switch"
            : time.GetElapsedTime(began) < LaunchSlotRevalidation.MaxWindow && time.GetUtcNow() < challenge.ExpiresAt ? null : Unavailable;
        if (Fresh() is { } stale) { return Refuse(stale); }
        if (!Read(reply, out var signed, out var point)) { return Refuse(Unavailable); }
        LaunchSlotAnswer answer;
        try { answer = LaunchSlotRevalidation.VerifyAnswer(signed, point, challenge, time.GetUtcNow()); }
        catch (Exception e) when (e is EnvelopeException or ArgumentException or FormatException) { return Refuse(Unavailable); }
        if (!mode.On) { return Refuse("kill-switch"); }
        if (answer.Result != "live") { return Refuse(answer.Result); }
        if (finalCheck() is { } refused) { return Refuse(refused); }
        return Fresh() is { } late ? Refuse(late) : new(null, Fresh);
    }

    static bool Read(JsonElement data, out LaunchSlotSigned signed, out byte[] point)
    {
        (signed, point) = (null!, []);
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("answer", out var a) || a.ValueKind != JsonValueKind.Object
            || !a.TryGetProperty("body", out var b) || b.ValueKind != JsonValueKind.String || !a.TryGetProperty("signature", out var g)
            || g.ValueKind != JsonValueKind.String || !data.TryGetProperty("signPoint", out var p) || p.ValueKind != JsonValueKind.String
            || !Codec.TryBase64Url(p.GetString()!, out point)) { return false; }
        signed = new(b.GetString()!, g.GetString()!);
        return true;
    }
}
