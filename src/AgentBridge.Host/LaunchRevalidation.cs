using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Transport;
using Subject = AgentBridge.Host.FleetGrantLaunch.StatedSubject;

namespace AgentBridge.Host;

// v1 of the slot revalidation exchange (#5551 S3, docs/design/native-launcher.md 4.1). Grant is all zeros and generation 0 for a
// Phase 1 grantless launch. The answer echoes every binding field of the challenge plus one outcome code.
internal sealed record LaunchRevalidationChallenge(int V, Guid RequestId, string Binding, string Target, Guid Grant, long Generation,
    Subject Subject, string Nonce, DateTimeOffset ExpiresAt);
internal sealed record LaunchRevalidationAnswer(int V, Guid RequestId, string Binding, string Target, Guid Grant, long Generation,
    Subject Subject, string Nonce, string Outcome);

// agent.launch.revalidate: the target of a queued remote launch asks the bound SOURCE host, at the start slot, whether the original
// credential and caller are still live and permitted now. Served only on the trusted same-account host channel (the agent.lite.kill
// rule); the answer is believed because it comes back on that channel, which the source's device key authenticates. Nothing here is
// signed separately, the credential is never sent, and a successor credential is never substituted.
public sealed class LaunchRevalidation(AgentCredentials credentials, Func<string?> account, string device, ILiteMode mode, TimeProvider? clock = null)
{
    public const string Op = "agent.launch.revalidate";
    internal const string Ok = "ok", CallerEnded = "caller-ended", Policy = "policy", Unavailable = "unavailable";
    internal static readonly TimeSpan Life = TimeSpan.FromSeconds(30);
    // Accepted lifetime: the target's 30 s plus clock skew. Longer is refused as stale-by-design.
    static readonly TimeSpan MaxLife = TimeSpan.FromSeconds(60);
    const int MaxNonces = 4096;
    static readonly string[] Outcomes = [Ok, CallerEnded, Policy, Unavailable];
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { NumberHandling = JsonNumberHandling.Strict, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };
    readonly TimeProvider time = clock ?? TimeProvider.System;
    // Single use: nonces answered and not yet expired. A source restart forgets them; the target accepts each answer only once anyway.
    readonly Dictionary<string, DateTimeOffset> seen = new(StringComparer.Ordinal);

    internal static LaunchRevalidationChallenge Challenge(Guid request, string binding, string target, Guid grant, long generation,
        GrantSubject subject, DateTimeOffset now) =>
        new(1, request, binding, target, grant, generation, Subject.Of(subject), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), now + Life);

    // Through SessionService after the host-role check. An untrusted or malformed request is an error, never an answer.
    internal JsonElement Answer(LiteChannel from, JsonElement data)
    {
        if (from.Untrusted is { } why) { throw new InvalidOperationException($"{Op} is served only to a present host of this account ({why})"); }
        LaunchRevalidationChallenge? c;
        try { c = data.ValueKind == JsonValueKind.Object ? data.Deserialize<LaunchRevalidationChallenge>(Json) : null; }
        catch (JsonException) { c = null; }
        if (c is not { V: 1 } || !WellFormed(c)) { throw new ArgumentException($"{Op} needs a v1 challenge"); }
        return JsonSerializer.SerializeToElement(new LaunchRevalidationAnswer(1, c.RequestId, c.Binding, c.Target, c.Grant, c.Generation,
            c.Subject, c.Nonce, Judge(from, c)), Json);
    }

    string Judge(LiteChannel from, LaunchRevalidationChallenge c)
    {
        var now = time.GetUtcNow();
        var s = c.Subject;
        if (account() is not { Length: > 0 } mine || s.Account != mine || from.Account != mine || s.SourceHost != device
            || c.Target != from.PeerId || c.ExpiresAt <= now || c.ExpiresAt > now + MaxLife || !Fresh(c.Nonce, c.ExpiresAt, now)
            || credentials.Problem is not null) { return Unavailable; }
        // Only the named credential: a different session or process incarnation under that id is a wrong subject.
        var held = credentials.Held(s.Credential);
        if (held is not null && (held.Kind != "session" || held.Session != s.Session || held.RootPid != s.Pid || held.RootStartUtc.UtcTicks != s.StartedTicks))
        { return Unavailable; }
        // Ended only when known gone: a process that cannot be read is not proof of an end (AgentCredentials.ProcessGone).
        if (!credentials.RootAlive(s.Pid, new DateTimeOffset(s.StartedTicks, TimeSpan.Zero)))
        { return credentials.RootGone(s.Pid, new DateTimeOffset(s.StartedTicks, TimeSpan.Zero)) ? CallerEnded : Unavailable; }
        // Revoked, expired or replaced by a successor; or this host's remote launch switch is now off.
        if (held is null || !mode.On) { return Policy; }
        try { FleetGrantLaunch.Subject(credentials, mine, device, held, c.Grant == Guid.Empty); }
        catch (FleetLaunchDenied) { return Policy; }
        return Ok;
    }

    bool Fresh(string nonce, DateTimeOffset until, DateTimeOffset now)
    {
        lock (seen)
        {
            foreach (var old in seen.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) { seen.Remove(old); }
            return seen.Count < MaxNonces && seen.TryAdd(nonce, until);
        }
    }

    static bool WellFormed(LaunchRevalidationChallenge c) => c.RequestId != Guid.Empty && c.Binding is { Length: 64 } && c.Binding.All(Uri.IsHexDigit)
        && Wire.IsDeviceId(c.Target) && c.Generation >= 0 && c.Nonce is { Length: 32 } && c.Nonce.All(Uri.IsHexDigit)
        && c.Subject is { Account: not null, SourceHost: not null, Session: not null, Credential: not null, Pid: > 0, StartedTicks: > 0 }
        && c.Subject.StartedTicks <= DateTimeOffset.MaxValue.UtcTicks;

    // The target's side (wired at the slot in S3b-2): ask the subject's own source host and accept only an answer bound to this challenge,
    // received before it expires. Anything else, including no answer, is `unavailable`.
    internal static async Task<string> AskAsync(IFleetLaunchLink link, LaunchRevalidationChallenge c, TimeProvider time, CancellationToken ct)
    {
        var left = c.ExpiresAt - time.GetUtcNow();
        if (left <= TimeSpan.Zero || link.Self != c.Target || link.Account != c.Subject.Account || c.Subject.SourceHost == c.Target) { return Unavailable; }
        try
        {
            using var expiry = new CancellationTokenSource(left, time);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
            var reply = await link.RequestAsync(c.Subject.SourceHost, c.Subject.Account, Op, JsonSerializer.SerializeToElement(c, Json), both.Token);
            return Check(c, reply, time.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Unavailable; }
    }

    internal static string Check(LaunchRevalidationChallenge c, JsonElement reply, DateTimeOffset now)
    {
        LaunchRevalidationAnswer? a;
        try { a = reply.ValueKind == JsonValueKind.Object ? reply.Deserialize<LaunchRevalidationAnswer>(Json) : null; }
        catch (JsonException) { return Unavailable; }
        return now < c.ExpiresAt && a is { V: 1 } && a.RequestId == c.RequestId && a.Binding == c.Binding && a.Target == c.Target && a.Grant == c.Grant
            && a.Generation == c.Generation && a.Subject == c.Subject && a.Nonce == c.Nonce && Outcomes.Contains(a.Outcome) ? a.Outcome : Unavailable;
    }
}
