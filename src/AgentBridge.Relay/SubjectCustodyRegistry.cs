using System.Text.RegularExpressions;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// Subject custody (#6865; roster-contract.md "Role seats and subject custody", C. rows): which seat of a role class owns a
// typed subject, such as a PR or a lane. One current assignment per class-qualified subject, under a revision that only
// advances: assignments are compare-and-swap on the revision the caller read, so two claimants can never both win and a
// stale revision is refused. Expiry without a confirmed release reads unknown, never unowned; a release keeps its former
// seat and proves no current assignment. Records are never deleted, so an old assignment cannot be resurrected. Phase 1
// (Eng ruling A, Dec 12 2026): no grants, permission or succession (#6381). In memory and unwired: dark until its consumers.
public sealed partial class SubjectCustodyRegistry(TimeProvider time, Func<string, string, (string RoleClass, bool Open)?> seat)
{
    // Custody renews with its holder; at most 60 seconds, as seat bindings.
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // `{kind:pr/issue,provider,repository,number}` or `{kind:lane,namespace,key}`: an exact typed key, never a title.
    public sealed record Subject(string Kind, string? Provider, string? Repository, int? Number, string? Namespace, string? Key)
    {
        public static Subject? Work(string kind, string provider, string repository, int number) =>
            kind is "pr" or "issue" && provider is "github" or "ado" or "other" && Id(repository) && number > 0
                ? new(kind, provider, repository, number, null, null) : null;

        public static Subject? Lane(string @namespace, string key) => Id(@namespace) && Id(key) ? new("lane", null, null, null, @namespace, key) : null;
    }

    public enum CustodyState { Assigned, Released }

    public sealed record Custody(string RoleClass, Subject Subject, string RoleId, CustodyState State, long Revision, DateTimeOffset ExpiresAt);

    // What a resolver may conclude: the owning seat, a proven no-match (released or never assigned), or unknown (expired).
    public enum Outcome { Assigned, NoMatch, Unknown }

    readonly Dictionary<(string Account, string RoleClass, Subject Subject), Custody> records = new();
    readonly object gate = new();
    DateTimeOffset highWater = DateTimeOffset.MinValue;

    DateTimeOffset Now()
    {
        var now = time.GetUtcNow();
        if (now > highWater) { highWater = now; }
        return highWater;
    }

    // Null when done, else why not: bad-request, seat (not an open seat of this class in this account), stale (the caller's
    // revision is not the record's), held (another seat's assignment is still current).
    public string? Assign(string account, string roleClass, Subject subject, string roleId, long revision)
    {
        if (Invalid(account, roleClass) || Uuid(roleId) is not { } id || revision < 0) { return "bad-request"; }
        lock (gate)
        {
            if (seat(account, id) is not { Open: true } s || s.RoleClass != roleClass) { return "seat"; }
            var now = Now();
            var key = (account, roleClass, subject);
            records.TryGetValue(key, out var current);
            if (current is { State: CustodyState.Assigned } c && c.RoleId != id && now < c.ExpiresAt) { return "held"; }
            if (revision != (current?.Revision ?? 0)) { return "stale"; }
            if (revision == long.MaxValue) { return "stale"; }
            records[key] = new(roleClass, subject, id, CustodyState.Assigned, revision + 1, now + Lease);
            return null;
        }
    }

    // The assigned seat at the current revision extends its lease; an expired assignment is never revived.
    public string? Renew(string account, string roleClass, Subject subject, string roleId, long revision)
    {
        if (Invalid(account, roleClass) || Uuid(roleId) is not { } id) { return "bad-request"; }
        lock (gate)
        {
            var now = Now();
            if (!records.TryGetValue((account, roleClass, subject), out var c) || c.State != CustodyState.Assigned || c.RoleId != id
                || c.Revision != revision || now >= c.ExpiresAt) { return "stale"; }
            records[(account, roleClass, subject)] = c with { ExpiresAt = now + Lease };
            return null;
        }
    }

    // A committed release: no current assignment from this revision on. The record keeps its former seat.
    public string? Release(string account, string roleClass, Subject subject, string roleId, long revision)
    {
        if (Invalid(account, roleClass) || Uuid(roleId) is not { } id) { return "bad-request"; }
        lock (gate)
        {
            if (!records.TryGetValue((account, roleClass, subject), out var c) || c.State != CustodyState.Assigned || c.RoleId != id
                || c.Revision != revision || revision == long.MaxValue) { return "stale"; }
            records[(account, roleClass, subject)] = c with { State = CustodyState.Released, Revision = revision + 1 };
            return null;
        }
    }

    public Custody? Read(string account, string roleClass, Subject subject)
    {
        if (Invalid(account, roleClass)) { return null; }
        lock (gate) { return records.GetValueOrDefault((account, roleClass, subject)); }
    }

    // The resolver's answer for a class-qualified subject at the registry's own time.
    public (Outcome Outcome, Custody? Record) Resolve(string account, string roleClass, Subject subject)
    {
        if (Invalid(account, roleClass)) { return (Outcome.Unknown, null); }
        lock (gate)
        {
            var now = Now();
            if (!records.TryGetValue((account, roleClass, subject), out var c)) { return (Outcome.NoMatch, null); }
            return c.State == CustodyState.Released ? (Outcome.NoMatch, c) : now < c.ExpiresAt ? (Outcome.Assigned, c) : (Outcome.Unknown, c);
        }
    }

    // One account's records, optionally one class, in a stable order; never another account's.
    public IReadOnlyList<Custody> List(string account, string? roleClass = null)
    {
        if (string.IsNullOrEmpty(account)) { return []; }
        lock (gate)
        {
            return [.. records.Where(p => p.Key.Account == account && (roleClass is null || p.Key.RoleClass == roleClass)).Select(p => p.Value)
                .OrderBy(c => c.RoleClass, StringComparer.Ordinal).ThenBy(c => c.Subject.ToString(), StringComparer.Ordinal)];
        }
    }

    static bool Invalid(string? account, string roleClass) => string.IsNullOrEmpty(account) || !LaunchProtocol.IsRole(roleClass);

    static string? Uuid(string? text)
    {
        if (text is null) { return null; }
        try { return RoleId.Parse(text, "roleId").Value; }
        catch (RosterFormatException) { return null; }
    }

    // A bounded opaque id: repository (`owner/name`), lane namespace or key.
    static bool Id(string? text) => text is not null && IdPattern().IsMatch(text);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,127}\z")]
    private static partial Regex IdPattern();
}
