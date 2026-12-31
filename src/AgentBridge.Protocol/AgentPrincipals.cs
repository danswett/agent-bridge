namespace AgentBridge.Protocol;

// agent.hello (design/agent-principals.md §3.4): how an agent session on this machine opens its
// pipe connection as itself. Local pipe only: no relay channel serves it, and it never leaves the
// machine.
public static class AgentProtocol
{
    public const string Hello = "agent.hello";

    // agent.hello without a token (#7427): the host attributes the caller by its process ancestry to the one Copilot session it runs in.
    // Advertised in plain hello to agent callers by a host that does; an older host never sees a tokenless hello.
    public const string AncestryHelloCapability = "agent.hello.ancestry";

    // Adopting a session someone started by hand (§3.5). Adopt and Revoke are for the person at
    // the machine; Credential is the adopted session asking for what it was adopted for. All pipe
    // only.
    public const string AdoptCapability = "agent.adopt";
    public const string Adopt = "agent.adopt";
    public const string Revoke = "agent.revoke";
    public const string Credential = "agent.credential";
    public const string Renew = "agent.renew";

    // How long an adoption waits for its session to ask, before it lapses unused.
    public const int AdoptionMinutes = 10;

    // A person may adopt up to read+reply+launch (#10155: the Chief launches and ends sessions); depth stays 0 (§3.3).
    public static readonly IReadOnlyList<string> AdoptableScopes = [ScopeRead, ScopeReadReply, ScopeReadReplyLaunch];

    // The credential's prefix, so secret scanners and log redaction can recognise it (§3.3).
    public const string TokenPrefix = "abat1_";

    // The prefix and 32 random bytes in unpadded base64url.
    public const int TokenLength = 6 + 43;

    // What a credential may do, narrowest first (§3.3). AP1's first slice only issues the
    // credential and proves who holds it; the ops each scope opens come with the next slices.
    public const string ScopeNone = "none";
    public const string ScopeRead = "read";
    public const string ScopeReadReply = "read+reply";
    public const string ScopeReadReplyLaunch = "read+reply+launch";

    public static readonly IReadOnlyList<string> Scopes = [ScopeNone, ScopeRead, ScopeReadReply, ScopeReadReplyLaunch];

    // `agent:<machine>/<session>`: an identifier for logs and audit. What a person reads is built
    // from verified fields, never from this string (§3.1).
    public static string Principal(string machine, string session) => $"agent:{machine}/{session}";
}

// Token null: attribution by ancestry, only to a host that advertises AncestryHelloCapability.
public sealed record AgentHelloRequest
{
    public string? Token { get; init; }
}

public sealed record AgentHelloResult(string Principal, string Scope, DateTimeOffset? ExpiresAt = null);

// A tokenless hello from inside a Copilot CLI whose session the host has not discovered yet: nothing is granted; ask again after RetryAfterMs.
public sealed record AgentHelloPending(int RetryAfterMs)
{
    public bool Pending => true;
}

// agent.renew carries no data: it extends the credential this connection said hello with. Never a token.
public sealed record AgentRenewResult(string Principal, string Scope, DateTimeOffset ExpiresAt, bool Renewed);

// agent.adopt: the person's choice, for one session the host found. Scope defaults to read.
public sealed record AgentAdoptRequest
{
    public required string Session { get; init; }
    public string? Scope { get; init; }
}

public sealed record AgentAdoptResult(string Session, string Scope, DateTimeOffset ExpiresAt);

public sealed record AgentRevokeRequest
{
    public required string Session { get; init; }
}

public sealed record AgentRevokeResult(string Session, bool Revoked);

// agent.credential's answer: the token, shown once, to the caller alone.
public sealed record AgentCredentialResult(string Token, string Principal, string Scope, DateTimeOffset ExpiresAt);
