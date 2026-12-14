using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Fleet;

// S5c-2 (review-records.md S5, Engineering's ruling A, dark behind review.notices): an owner notice from the relay reaches the PR's
// bound owner session here as a system notice in its mailbox, never typed. The notice carries the record's identity only; the owner
// reads the summary through review-read's owner view (`review read`). Filing re-resolves the session by id at that moment (the
// host's system-notice seam, MESSAGING #7375), once per record: its key is the record's identity, so a repeat of the same notice
// (a replay, a rebind's new generation) files nothing again. The relay is told delivered (filed now or already), ended (no such
// session any more), or nothing at all while filing is unavailable, so the relay pushes it again later.
public sealed partial class ReviewNoticeDelivery(Func<string, string, string, ReviewNoticeDelivery.Filing>? file,
    Func<Func<long, object>, CancellationToken, Task<JsonElement?>> send, Action<string>? log = null)
{
    // The seam's outcome, mapped from LiteDeliver.SystemNotices.Notify: filed, known (same key, same body), ended, or unavailable + code.
    public sealed record Filing(string Outcome, string? Code = null);

    // Whether this host can file notices at all: it asks the relay for them only then, so none are pushed to wait unfiled.
    public bool CanFile => file is not null;

    internal sealed record Notice(string Id, string Repository, int Pr, string Head, string Family, string Verdict, string Session);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex RepositoryName();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z")]
    private static partial Regex Head();

    [GeneratedRegex(@"\A[A-Za-z0-9._~:-]{1,200}\z")]
    private static partial Regex NoticeId();

    static readonly string[] Fields = ["t", "notice", "repository", "pr", "head", "family", "verdict", "session"];

    // Exactly the relay's identity-only push; anything else is dropped unanswered (the relay's frame is untrusted input here).
    internal static Notice? Read(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object || frame.EnumerateObject().Any(p => !Fields.Contains(p.Name))
            || frame.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) { return null; }
        string? Text(string name) => frame.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Text("t") != "review-notice" || Text("notice") is not { } id || !NoticeId().IsMatch(id)
            || Text("repository") is not { } repository || !RepositoryName().IsMatch(repository)
            || !frame.TryGetProperty("pr", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var pr) || pr < 1
            || Text("head") is not { } head || !Head().IsMatch(head) || Text("family") is not ("gpt" or "claude") || Text("verdict") is not "NOT CLEAN"
            || Text("session") is not { Length: > 0 and <= 128 } session || session.IndexOfAny(['/', '\\']) >= 0 || session.Any(char.IsControl))
        { return null; }
        return new(id, repository, pr, head, Text("family")!, "NOT CLEAN", session);
    }

    // One key per record: a second family's notice at the same head is its own notice, never the first one's key with another body.
    internal static string Key(Notice n) => $"review-notice|{n.Repository.ToLowerInvariant()}#{n.Pr}|{n.Head}|{n.Family}";

    // Plain words only (the seam escapes ab: headings; no leading / or !): what was found and how to read it.
    internal static string Text(Notice n) =>
        $"Review {n.Verdict}: {n.Repository} pull request {n.Pr} at {n.Head[..12]}, read by the {n.Family} family. "
        + $"Read the findings: agent-bridge-host review read --repo {n.Repository} --pr {n.Pr} --head {n.Head}";

    public async Task HandleAsync(JsonElement frame, CancellationToken ct = default)
    {
        if (Read(frame) is not { } notice) { log?.Invoke("review notice: dropped (not a well-formed owner notice)"); return; }
        if (file is null) { log?.Invoke("review notice: not filed (no system-notice route on this host yet)"); return; }
        Filing filing;
        try { filing = file(notice.Session, Key(notice), Text(notice)); }
        catch (Exception failure) { log?.Invoke($"review notice: not filed ({failure.GetType().Name})"); return; }
        var outcome = filing.Outcome switch { "filed" or "known" => "delivered", "ended" => "ended", _ => null };
        if (outcome is null)
        {
            log?.Invoke($"review notice: not filed ({Word(filing.Code)}); the relay sends it again");
            return;
        }
        var reply = await send(id => new { t = "review-notice-ack", id, notice = notice.Id, outcome }, ct);
        var error = reply is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        log?.Invoke(reply is null ? $"review notice: {outcome}, not acknowledged (no relay answer)"
            : error is null ? $"review notice: {outcome}" : $"review notice: {outcome}, acknowledgement refused ({Word(error)})");
    }

    // A code for the log: a short lowercase word from a fixed alphabet, or "unknown"; never free text.
    static string Word(string? code) => code is { Length: > 0 and <= 40 } c && c.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-') ? c : "unknown";
}
