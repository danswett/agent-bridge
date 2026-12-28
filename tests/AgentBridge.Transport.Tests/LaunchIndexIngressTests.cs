using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// The launch-request index messages, L1b (Eng grant Dec 13): the caller's host opens, the target host updates its own machine's row
// naming the caller device and principal, and a host reads its own scope. Any wrong caller, principal or request answers as no row.
public sealed class LaunchIndexIngressTests
{
    const string Account = "account-a", Caller = "00112233445566778899aabbccddeeff", Target = "0123456789abcdef0123456789abcdef", Third = "fedcba9876543210fedcba9876543210";
    const string Request = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Session = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", Activation = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    const string Agent = "agent:builder-1";
    readonly RoleSeatTestTable table = new();
    readonly TableRoleSeatStore store;
    readonly HashSet<string> removed = [];
    readonly LaunchIndexIngress ingress;

    public LaunchIndexIngressTests()
    {
        store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        ingress = new(store, [.. Enumerable.Range(40, 32).Select(i => (byte)i)], (account, device, _) => Task.FromResult(account == Account && !removed.Contains(device)));
    }

    Task<JsonElement> Send(string device, string t, object body, string kind = "host") =>
        ingress.HandleAsync(Account, device, kind, false, JsonSerializer.SerializeToElement(new Dictionary<string, object?>(
            JsonSerializer.SerializeToElement(body).EnumerateObject().Select(p => KeyValuePair.Create(p.Name, (object?)p.Value))) { ["t"] = t, ["id"] = 7 }));

    static string? Error(JsonElement r) => r.GetProperty("error").GetString();

    Task<JsonElement> Open(string principal = Agent) => Send(Caller, "launch-index-open", new { machine = Target, requestId = Request, principal });

    Task<JsonElement> Put(string from = Target, string machine = Target, string caller = Caller, string principal = Agent, long revision = 1) =>
        Send(from, "launch-index-put", new { machine, callerDevice = caller, principal, requestId = Request, revision, outcome = "started", sessionId = Session,
            activationId = Activation, permissions = "ask", registered = true });

    Task<JsonElement> Get(string device = Caller, string principal = Agent) => Send(device, "launch-index-get", new { machine = Target, requestId = Request, principal });

    [Fact]
    public async Task The_caller_opens_the_target_updates_and_only_the_callers_scope_reads_it()
    {
        Assert.Equal("no-row", Error(await Put()));
        Assert.Null(Error(await Open()));
        Assert.Equal("starting", (await Get()).GetProperty("request").GetProperty("outcome").GetString());

        // A wrong caller or principal is a different scope: refused exactly as no row; another machine's row is never written.
        Assert.Equal("no-row", Error(await Put(principal: "agent:other")));
        Assert.Equal("no-row", Error(await Put(caller: Third)));
        Assert.Equal("not-allowed", Error(await Put(from: Third)));
        Assert.Equal("not-allowed", Error(await Put(machine: Third)));
        Assert.Null(Error(await Put()));
        // A restarted target learns the current revision from a stale put (its key already proved the scope).
        var stale = await Put();
        Assert.Equal(("stale", 2L), (Error(stale), stale.GetProperty("revision").GetInt64()));

        var found = await Get();
        Assert.Equal(("found", "started", true, true), (found.GetProperty("answer").GetString(), found.GetProperty("request").GetProperty("outcome").GetString(),
            found.GetProperty("request").GetProperty("registered").GetBoolean(), found.GetProperty("view").GetProperty("complete").GetBoolean()));
        Assert.Contains(found.GetProperty("request").GetProperty("observations").EnumerateArray(), o => o.GetProperty("path").GetString() == "Q.activationId"
            && o.GetProperty("quality").GetString() == "known");
        Assert.DoesNotContain(Caller, found.GetRawText());

        // Another principal or device reading answers exactly as a request nobody opened.
        var none = (await Send(Caller, "launch-index-get", new { machine = Target, requestId = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", principal = Agent })).GetRawText();
        Assert.Equal(none, (await Get(principal: "agent:other")).GetRawText());
        Assert.Equal(none, (await Get(device: Third)).GetRawText());
    }

    [Fact]
    public async Task Local_person_malformed_and_revoked_requests_are_refused_and_kill_fences_every_write()
    {
        Assert.Equal("bad-request", Error(await Send(Caller, "launch-index-open", new { machine = Caller, requestId = Request, principal = Agent })));
        Assert.Equal("not-allowed", Error(await Send(Caller, "launch-index-open", new { machine = Target, requestId = Request }, kind: "phone")));
        Assert.Equal("bad-request", Error(await Send(Caller, "launch-index-open", new { machine = Target, requestId = Request, principal = "two words" })));
        Assert.Equal("bad-request", Error(await Send(Caller, "launch-index-open", new { machine = Target, requestId = Request, extra = 1 })));
        Assert.Equal("bad-request", Error(await Send(Caller, "launch-index-get", new { machine = Target, requestId = Request, sourceRequestId = Request })));

        Assert.Null(Error(await Open()));
        // A wrongly typed optional member is refused, never read as absent, and nothing commits.
        foreach (var bad in new object[] { new { sessionId = 42 }, new { activationId = new { } }, new { permissions = true }, new { sourceRequestId = new[] { Request } } })
        {
            var body = JsonSerializer.SerializeToElement(new { machine = Target, callerDevice = Caller, principal = Agent, requestId = Request, revision = 1, outcome = "started" })
                .EnumerateObject().Concat(JsonSerializer.SerializeToElement(bad).EnumerateObject()).ToDictionary(p => p.Name, p => (object)p.Value);
            Assert.Equal("bad-request", Error(await Send(Target, "launch-index-put", body)));
        }
        Assert.Equal("bad-request", Error(await Send(Caller, "launch-index-get", new { machine = Target, requestId = Request, principal = Agent, sourceRequestId = 5 })));
        Assert.Equal("bad-request", Error(await Send(Target, "launch-index-put", new { machine = Target, callerDevice = Caller, principal = Agent, requestId = Request, revision = 1,
            outcome = "failed", changedAt = 5 })));
        Assert.Equal(1, (await Get()).GetProperty("view").GetProperty("revision").GetInt64());
        removed.Add(Target);
        Assert.Equal("not-allowed", Error(await Put()));
        removed.Clear();
        Assert.Null((await store.KillAsync(Account, Third, 1)).Error);
        Assert.Equal("killed", Error(await Put()));
        Assert.Equal("killed", Error(await Send(Caller, "launch-index-open", new { machine = Target, requestId = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", principal = Agent })));
        Assert.Equal("starting", (await Get()).GetProperty("request").GetProperty("outcome").GetString());
    }

    // An open is idempotent and never reopens or overwrites a row, expired included: the expired result reads unknown, not none.
    [Fact]
    public async Task An_open_after_expiry_is_refused_and_the_expired_row_reads_as_unknown()
    {
        Assert.Null(Error(await Open()));
        Assert.Null(Error(await Open()));
        table.Now += TableRoleSeatStore.LaunchHorizon;
        Assert.Equal("exists", Error(await Open()));
        var expired = await Get();
        Assert.Equal(("expired", false), (expired.GetProperty("answer").GetString(), expired.GetProperty("view").GetProperty("complete").GetBoolean()));
    }

    // #9925: a put delayed past its journal's outcome time carries that changedAt through ingress, and expiry follows it, not receipt.
    [Fact]
    public async Task A_delayed_put_keeps_its_journal_changedAt_and_expires_from_it()
    {
        Assert.Null(Error(await Open()));
        var outcome = table.Now + TimeSpan.FromMinutes(1);
        table.Now += TimeSpan.FromMinutes(10);
        var put = await Send(Target, "launch-index-put", new { machine = Target, callerDevice = Caller, principal = Agent, requestId = Request, revision = 1,
            outcome = "unconfirmed", changedAt = outcome });
        Assert.Null(Error(put));
        var row = (await Get()).GetProperty("request");
        Assert.Equal((outcome, outcome + TableRoleSeatStore.LaunchHorizon), (row.GetProperty("changedAt").GetDateTimeOffset(), row.GetProperty("expiresAt").GetDateTimeOffset()));
        table.Now = outcome + TableRoleSeatStore.LaunchHorizon;
        Assert.Equal("expired", (await Get()).GetProperty("answer").GetString());
    }
}
