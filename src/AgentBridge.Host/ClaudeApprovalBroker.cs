using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Host;

// #1003, the authenticated channel's host side (docs/design/claude-approval-channel.md). A Claude permission prompt is held here IN MEMORY by the
// host; there is no file an agent could write or replay. Only a person's answer that came by the relay-authenticated sessions.answer path ("person:"
// and the device's 32-hex id, nothing after it) resolves it; the local pipe's "person:local", any agent and anything malformed is refused and the
// prompt keeps waiting. An answer is used once; it carries the DIGEST of the command the person was shown and is refused for any other (#958); a live
// prompt is never replaced by a second registration; there is no verdict after the deadline (checked here, not left to the timer); and a command that
// would be shown cut (over PreviewMax) is never answerable. The text passed in is the exact text SHOWN, after any escaping: the broker does no escaping.
// Resolve trusts its CALLER for the principal (the sessions.answer path must pass only the authenticated one) and uses the wall clock (TimeProvider) for the deadline.
// Constructed only when permissions.claudeApproval is on (#1003 C1): each prompt it holds is listed (Held) under an id new for that registration, and a
// person's answer to that id resolves it (Listed, then Resolve with the id), so an answer to a prompt since replaced, even by the same text, is Unknown.
internal sealed partial class ClaudeApprovalBroker
{
    public const int PreviewMax = 300;
    // What may be held at once (each for up to the wait): a flood of distinct prompts is refused, not held.
    public const int MaxPerSession = 4;
    public const int MaxTotal = 256;
    public enum Result { Accepted, Principal, Unknown, Shown, Truncated, Verdict }

    sealed class Pending
    {
        public required TaskCompletionSource<string?> Verdict { get; init; }
        public required bool Answerable { get; init; }
        public required string Shown { get; init; }
        public required DateTimeOffset Deadline { get; init; }
        public required Core.HeldApproval Listing { get; init; }
        public ITimer? Timer { get; set; }
    }

    [GeneratedRegex(@"^person:[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RelayPerson();

    // The digest an answer must carry: lower-case SHA-256 hex of the exact text the person was shown.
    // Text that is not well-formed UTF-16 (a lone surrogate) is refused, never silently changed to U+FFFD, so two different texts cannot share a digest.
    static readonly UTF8Encoding Strict = new(false, true);
    public static string Digest(string shown)
    {
        try { return Convert.ToHexString(SHA256.HashData(Strict.GetBytes(shown))).ToLowerInvariant(); }
        catch (EncoderFallbackException) { throw new ArgumentException("the text is not well-formed", nameof(shown)); }
    }

    readonly TimeProvider time;
    readonly TimeSpan wait;
    readonly object gate = new();
    readonly Dictionary<(string Session, string Request), Pending> pending = [];

    // Called, outside the lock, whenever what is held changes, so the session is listed again.
    public Action<string>? Changed { get; set; }

    public ClaudeApprovalBroker(TimeProvider? time = null, TimeSpan? wait = null)
    {
        this.time = time ?? TimeProvider.System;
        this.wait = wait ?? TimeSpan.FromSeconds(100);
        if (this.wait <= TimeSpan.Zero || this.wait == Timeout.InfiniteTimeSpan) { throw new ArgumentOutOfRangeException(nameof(wait), "the wait must be a finite, positive time"); }
    }

    // The verdict ("allow" or "deny"), or null with no answer by the deadline or when the prompt was withdrawn. Null itself (not a task) when a prompt for
    // this session and request is already waiting (never replaced, so the command the person is looking at cannot be swapped under them) or too many are held.
    // A command over PreviewMax is never hashed (it can never be answered). Throws ArgumentException for text that is not well-formed.
    // marks: where the escapes in command are (ShownText.RevealMarked), listed with it so Approve of an escaped one needs the signed confirmation (#803).
    public Task<string?>? Register(string session, string request, string command, IReadOnlyList<(int Start, int Length)>? marks = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        var key = (session, request);
        var now = time.GetUtcNow();
        var entry = new Pending
        {
            Verdict = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously),
            Answerable = command.Length <= PreviewMax, Shown = command.Length <= PreviewMax ? Digest(command) : "", Deadline = now + wait,
            Listing = new(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), command, marks ?? [], now),
        };
        lock (gate)
        {
            if (pending.TryGetValue(key, out var live) && time.GetUtcNow() < live.Deadline) { return null; }
            if (pending.Remove(key, out var expired)) { End(expired, null); }
            if (pending.Count >= MaxTotal || pending.Keys.Count(k => k.Session == session) >= MaxPerSession) { return null; }
            entry.Timer = time.CreateTimer(_ =>
                {
                    lock (gate) { if (pending.TryGetValue(key, out var held) && held == entry) { pending.Remove(key); } }
                    End(entry, null);
                    Changed?.Invoke(session);
                },
                null, wait, Timeout.InfiniteTimeSpan);
            pending[key] = entry;
        }
        Changed?.Invoke(session);
        return entry.Verdict.Task;
    }

    // The earliest answerable prompt held for the session, as listed; null when none.
    public Core.HeldApproval? Held(string session)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            return pending.Where(p => string.Equals(p.Key.Session, session, StringComparison.OrdinalIgnoreCase) && p.Value.Answerable && now < p.Value.Deadline)
                .Select(p => p.Value.Listing).OrderBy(l => l.At).FirstOrDefault();
        }
    }

    // The prompt listed under id: its session, request and the digest of what was shown; null when none is held under it.
    public (string Session, string Request, string Digest, Core.HeldApproval Listing)? Listed(string id)
    {
        lock (gate)
        {
            foreach (var (key, entry) in pending)
            {
                if (entry.Answerable && string.Equals(entry.Listing.Id, id, StringComparison.Ordinal)) { return (key.Session, key.Request, entry.Shown, entry.Listing); }
            }
            return null;
        }
    }

    // `shown` is the digest of the command the person was shown; an answer for any other is refused and does not settle the prompt.
    // id, when given, is the listing the person answered: an answer to any other registration of the same request is Unknown.
    public Result Resolve(string principal, string session, string request, string shown, string verdict, string? id = null)
    {
        if (!RelayPerson().IsMatch(principal)) { return Result.Principal; }
        Result result;
        lock (gate)
        {
            if (!pending.TryGetValue((session, request), out var entry) || (id is not null && !string.Equals(id, entry.Listing.Id, StringComparison.Ordinal))) { return Result.Unknown; }
            if (time.GetUtcNow() >= entry.Deadline) { pending.Remove((session, request)); End(entry, null); result = Result.Unknown; }
            else if (!entry.Answerable) { return Result.Truncated; }
            else if (!string.Equals(shown, entry.Shown, StringComparison.Ordinal)) { return Result.Shown; }
            else if (verdict is not ("allow" or "deny")) { return Result.Verdict; }
            else
            {
                pending.Remove((session, request));
                End(entry, verdict);
                result = Result.Accepted;
            }
        }
        Changed?.Invoke(session);
        return result;
    }

    public void Withdraw(string session)
    {
        lock (gate)
        {
            foreach (var key in pending.Keys.Where(k => k.Session == session).ToList())
            {
                pending.Remove(key, out var entry);
                End(entry!, null);
            }
        }
        Changed?.Invoke(session);
    }

    static void End(Pending entry, string? verdict)
    {
        entry.Timer?.Dispose();
        entry.Verdict.TrySetResult(verdict);
    }
}
