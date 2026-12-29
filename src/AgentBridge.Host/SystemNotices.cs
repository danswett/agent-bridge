using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Design Q1 (docs/design/doorbell-mailbox-delivery.md): the one host entry point that files a system-class notice for one
// session. The notice's UUID is the lane journal's keyed derivation of its session and key, so a caller may retry until it learns
// Filed or Known, and it is filed once. Ended: the session has no process here, so nothing will read it. Unavailable: not filed
// now (its code says why; the full set is in the design doc); it may be retried.
internal sealed class SystemNotices(LaneComposition lane, ISessionSource source, Func<string?> account, TimeProvider time)
{
    internal static readonly DeliverySender Host = new("host");
    static readonly Regex SessionId = new(@"\A[A-Za-z0-9-]{1,64}\z", RegexOptions.CultureInvariant);

    internal SystemNotice Notify(string session, string key, string text, SessionProcess? observed = null)
    {
        if (session is null || !SessionId.IsMatch(session) || string.IsNullOrEmpty(key) || Normalized(key) is null || text is null || Normalized(text) is not { } body)
        { return SystemNotice.Unavailable("invalidNotice"); }
        if (source.ProcessOf(session) is not { } process)
        { return source.Held is not null ? SystemNotice.Unavailable(LiteCodes.SessionResolutionIncomplete) : new(SystemNoticeOutcome.Ended); }
        // A process whose start cannot be read may still be running: never Ended on that.
        if (process is not { Id: > 0, StartedAt: not null }) { return SystemNotice.Unavailable("incarnationUnknown"); }
        // A notice about one process is never filed for a later one of the same session.
        if (observed is not null && process != observed) { return SystemNotice.Unavailable("incarnationChanged"); }
        if (account() is not { Length: > 0 } signedIn) { return SystemNotice.Unavailable("signedOut"); }
        var item = new DeliveryQueueItem(Guid.Empty, session, session, Host, body, signedIn, process, time.GetUtcNow());
        try { return lane.Notify(item, key); }
        // A write that failed partway may have filed it; a retry of the same notice answers Known if so.
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException)
        { return SystemNotice.Unavailable("uncertain"); }
    }

    // Text or a key with an unpaired surrogate cannot be normalized (String.Normalize throws ArgumentException): an invalid notice, not a throw.
    static string? Normalized(string text)
    {
        try { return DeliveryEnvelope.NormalizeBody(text); }
        catch (ArgumentException) { return null; }
    }
}
