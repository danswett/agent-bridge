using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Host;

public sealed record PriorityCapability(Guid Id, string Principal, GrantIssuer Issuer, GrantAudience Audience,
    DateTimeOffset NotBefore, DateTimeOffset ExpiresAt, int Hourly = 3);
public sealed record DeliveryPriorityRequest(
    [property: JsonPropertyName("priority")] string Priority = "normal",
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("topic")] string? Topic = null)
{
    internal static DeliveryPriorityRequest Read(JsonElement data)
    {
        var priority = data.TryGetProperty("priority", out var p) ? p.ValueKind == JsonValueKind.String ? p.GetString() : null : "normal";
        var reason = data.TryGetProperty("reason", out var r) && r.ValueKind != JsonValueKind.Null
            ? r.ValueKind == JsonValueKind.String ? r.GetString() : throw new ArgumentException("bad priority reason") : null;
        var topic = data.TryGetProperty("topic", out var t) && t.ValueKind != JsonValueKind.Null
            ? t.ValueKind == JsonValueKind.String ? t.GetString() : throw new ArgumentException("bad topic") : null;
        Validate(priority, reason, topic);
        return new(priority!, reason, topic);
    }

    // #6158: a topic (unsigned, like priority) only lets the same sender's newer offer replace its own unsent one.
    internal static void Validate(string? priority, string? reason, string? topic = null)
    {
        if (priority is not ("normal" or "urgent") ||
            (priority == "urgent" ? string.IsNullOrWhiteSpace(reason) || reason.Length > 256 || reason.Any(char.IsControl) : reason is not null))
        { throw new ArgumentException("refused: badPriority: urgent needs a nonblank reason of at most 256 characters without controls"); }
        if (topic is not null && !System.Text.RegularExpressions.Regex.IsMatch(topic, @"\A[A-Za-z0-9._:-]{1,64}\z"))
        { throw new ArgumentException("refused: badTopic: topic is 1-64 letters, digits, '.', '_', ':' or '-'"); }
    }
}
internal sealed record PriorityDecision(bool Accepted, string Priority, string? Reason = null);

public sealed partial class DeliveryJournal
{
    internal Func<string?>? ReceivingAccount { get; set; }
    readonly List<DeliveryJournalRecord> priorityRecords = [];
    bool priorityQuarantined;
    readonly IPriorityAnchor? anchor;
    string priorityTail = "";
    internal bool RetiredPrioritySettled(DeliveryJournal delivery) => !Uncertain && !priorityQuarantined && !mailboxDamaged && !scratchDamaged && latest.Count == 0 &&
        priorityRecords.Where(r => r.Reason == "requested").All(r =>
            LastDecision(r.Header.Id)?.Reason is "lane-full" or "missing-reason" or "invalid-priority" ||
            priorityRecords.Any(p => p.Reason == "inbox" && p.Header.Id == r.Header.Id) ||
            delivery.PriorityDependencySettled(r));

    bool PriorityDependencySettled(DeliveryJournalRecord request)
    {
        lock (gate)
        {
            if (Uncertain || !Guid.TryParse(request.Header.Id, out var id)) { return false; }
            if (Find(id) is { TerminalHmac: not null } terminal &&
                terminal.Session == request.Session && terminal.Header.From == request.Header.From) { return true; }
            return !mailboxDamaged && !held.Contains(request.Header.Id) && mailbox.TryGetValue(request.Header.Id, out var entry) &&
                entry.State is "read" or "dropped" && entry.Accepted.Session == request.Session &&
                entry.Accepted.Header.From == request.Header.From;
        }
    }
    // The admission callback runs after the authority and quota decision is computed. A nested priority call
    // (the lock is reentrant) could spend that quota or revoke the capability and leave the outer grant stale.
    bool admitting;

    void NoReentry()
    {
        if (admitting) { throw new InvalidOperationException("Priority journal is not reentrant during admission."); }
    }

    // Only trusted ingress may supply the authenticated person and captured receiver binding.
    internal void IssuePriority(PriorityCapability capability, DeliverySender person, GrantAudience receiver,
        Func<bool> current, DateTimeOffset now)
    {
        lock (gate)
        {
            NoReentry();
            if (!person.Owner || !current() || !ValidPriority(capability) || capability.Issuer.Account != person.Id ||
                priorityQuarantined ||
                capability.Audience != receiver || capability.Issuer.IssuedAt > now ||
                now >= capability.ExpiresAt ||
                priorityRecords.Any(r => r.Capability?.Id == capability.Id))
            { throw new InvalidOperationException("Priority issue requires current person authority, a fresh bounded capability and a non-quarantined journal."); }
            PriorityRecord(capability.Id, "", person, "issued", now, capability);
        }
    }

    internal void RevokePriority(Guid capability, DeliverySender person, GrantAudience receiver,
        Func<bool> current, DateTimeOffset now)
    {
        lock (gate)
        {
            NoReentry();
            var cap = priorityRecords.FirstOrDefault(r => r.Reason == "issued" && r.Capability?.Id == capability)?.Capability;
            if (!person.Owner || !current() || cap is null || cap.Issuer.Account != person.Id || cap.Audience != receiver)
            { throw new InvalidOperationException("Priority revoke requires the authenticated issuing person and exact receiver."); }
            PriorityRecord(capability, "", person, "revoked", now, cap);
        }
    }

    internal PriorityDecision DecidePriority(Guid request, string target, DeliverySender sender, string body,
        DeliveryPriorityRequest requested, GrantAudience? receiver, DateTimeOffset now, Func<string, bool> admit)
    {
        lock (gate)
        {
            NoReentry();
            var previous = LastDecision(request.ToString("D"));
            var binding = Binding(target, sender, receiver, body);
            if (previous is not null && (previous.Reason is not ("lane-full" or "missing-reason" or "invalid-priority") ||
                previous.Session != target || previous.Header.From.Split(" (")[0] != new DeliverySender(sender.Id, Owner: sender.Owner).From ||
                priorityRecords.LastOrDefault(r => r.Reason == "requested" && r.Header.Id == previous.Header.Id)?.PriorityBinding != binding))
            { return new(false, "normal", "priority request already considered; no renewed authority"); }
            PriorityRecord(request, target, sender, "requested", now,
                reason: requested.Reason is { Length: <= 256 } ? requested.Reason : null,
                priority: requested.Priority is "normal" or "fyi" or "urgent" ? requested.Priority : "normal", binding: binding);
            if (requested.Priority is not ("normal" or "fyi" or "urgent"))
            { PriorityRecord(request, target, sender, "invalid-priority", now); return new(false, "normal", "invalid-priority"); }
            if (requested.Priority != "urgent") { return Admit(requested.Priority); }
            if (string.IsNullOrWhiteSpace(requested.Reason) || requested.Reason.Length > 256)
            { PriorityRecord(request, target, sender, "missing-reason", now); return new(false, "normal", "missing-reason"); }
            if (sender.Owner) { return Admit("urgent"); }
            // The smallest active limit governs, so a second, larger capability never widens the quota.
            var cap = priorityRecords.Where(r => r.Reason == "issued").Select(r => r.Capability!).ToArray()
                .Where(c => c.Principal == sender.Id && c.Audience == receiver && c.Issuer.Account == ReceivingAccount?.Invoke() && ActivePriority(c, now))
                .OrderBy(c => c.Hourly).FirstOrDefault();
            var spent = priorityRecords.Where(r => r.Reason == "granted" && r.Capability?.Principal == sender.Id &&
                r.Capability.Audience == receiver && now - r.RecordedAt < TimeSpan.FromHours(1))
                .Select(r => r.Header.Id).Distinct().Count();
            var refusal = cap is null ? "no-capability" : spent >= Math.Min(3, cap.Hourly) ? "quota" : null;
            return Admit(refusal is null ? "urgent" : "normal", cap, refusal);

            PriorityDecision Admit(string effective, PriorityCapability? capability = null, string? refused = null)
            {
                bool admitted;
                admitting = true;
                try { admitted = admit(effective); } finally { admitting = false; }
                if (!admitted)
                { PriorityRecord(request, target, sender, "lane-full", now); return new(false, "normal", "lane-full"); }
                if (refused is not null)
                {
                    PriorityRecord(request, target, sender, refused, now);
                    PriorityRecord(request, target, sender, "demoted", now, reason: refused);
                }
                else if (effective == "urgent")
                {
                    PriorityRecord(request, target, sender, "granted", now, capability, priority: "urgent");
                    if (capability is not null) { PriorityRecord(request, target, sender, "consumed", now, capability, priority: "urgent"); }
                }
                return new(true, effective, refused);
            }
        }
    }

    // An inbox retry (r-l) is answered from the decision already made for this request, never a second one: the inbox knows a retry only
    // by everything its sender set, so a different class would be an identity conflict, and a second decision would refuse it. Null: none
    // made yet (or one DecidePriority may make again). The same request from another sender, target or body is refused as Decide refuses it.
    internal PriorityDecision? PriorityDecided(Guid request, string target, DeliverySender sender, string body, GrantAudience? receiver)
    {
        lock (gate)
        {
            NoReentry();
            var id = request.ToString("D");
            if (priorityRecords.LastOrDefault(r => r.Reason == "requested" && r.Header.Id == id) is not { } asked) { return null; }
            if (asked.Session != target || asked.PriorityBinding != Binding(target, sender, receiver, body))
            { return new(false, "normal", "priority request already considered; no renewed authority"); }
            return LastDecision(id) switch
            {
                { Reason: "granted" or "consumed" or "checked" } => new(true, "urgent"),
                { Reason: "demoted" } last => new(true, "normal", last.PriorityReason),
                _ => null,
            };
        }
    }

    // #8104 review: inbox mail never reaches the delivery journal or the lane mailbox, so its decision marks the request handed to the inbox,
    // once, and a retired run holding it is settled. A restart's run decides any retry afresh, as it would without the mark.
    internal void RecordInboxCustody(Guid request, string target, DeliverySender sender, DateTimeOffset now)
    {
        lock (gate)
        {
            NoReentry();
            var id = request.ToString("D");
            if (!priorityRecords.Any(r => r.Reason == "requested" && r.Header.Id == id) || priorityRecords.Any(r => r.Reason == "inbox" && r.Header.Id == id)) { return; }
            PriorityRecord(request, target, sender, "inbox", now);
        }
    }

    // The request's last decision record; the inbox custody mark is not one.
    DeliveryJournalRecord? LastDecision(string id) => priorityRecords.LastOrDefault(r => r.Header.Id == id && r.Reason != "inbox");

    // A runtime demotion (revoked, expired, displaced) must outlive the latest delivery record so Query keeps its reason.
    internal void RecordDemotion(Guid request, string target, DeliverySender sender, string reason, DateTimeOffset now)
    {
        lock (gate) { PriorityRecord(request, target, sender, "demoted", now, reason: reason); }
    }

    internal bool PriorityCurrent(Guid request, string target, DeliverySender sender, GrantAudience? receiver,
        DateTimeOffset now)
    {
        lock (gate)
        {
            NoReentry();
            var cap = priorityRecords.LastOrDefault(r => r.Reason == "consumed" && r.Header.Id == request.ToString("D") &&
                r.Session == target && r.Capability?.Principal == sender.Id)?.Capability;
            if (cap is null || sender.Owner || cap.Audience != receiver || cap.Issuer.Account != ReceivingAccount?.Invoke() || !ActivePriority(cap, now)) { return false; }
            if (Uncertain || now < priorityRecords[^1].RecordedAt) { return false; }
            // Every successful check is observed time: persist it so a rolled-back clock is refused, even after replay.
            // At most one append per second per receiver bounds the fsync rate; a rollback inside that second is accepted.
            var lastCheck = priorityRecords.LastOrDefault(r => r.Reason == "checked" && r.Capability?.Audience == cap.Audience)?.RecordedAt;
            if (now > priorityRecords[^1].RecordedAt && (lastCheck is null || now - lastCheck >= TimeSpan.FromSeconds(1)))
            { PriorityRecord(request, target, sender, "checked", now, cap); }
            return true;
        }
    }

    bool ActivePriority(PriorityCapability cap, DateTimeOffset now)
    {
        if (priorityQuarantined) { return false; }
        if (priorityRecords.Any(r => r.Capability?.Id == cap.Id && r.Reason is "revoked" or "expired")) { return false; }
        if (now >= cap.ExpiresAt)
        {
            PriorityRecord(cap.Id, "", new(cap.Principal), "expired", now, cap);
            return false;
        }
        return now >= cap.NotBefore;
    }

    internal string? PriorityOutcome(Guid request)
    {
        lock (gate)
        {
            var record = LastDecision(request.ToString("D"));
            return record?.Reason == "demoted" ? record.PriorityReason :
                record?.Reason is "no-capability" or "quota" or "missing-reason" or "invalid-priority" or "lane-full" ? record.Reason : null;
        }
    }

    static bool ValidPriority(PriorityCapability c) => c.Id != Guid.Empty && c.Principal is { Length: > 0 and <= 256 } &&
        c.Principal != "unknown" && c.Issuer is { Account.Length: > 0, Device.Length: 32, PersonProof.Length: > 0, Digest.Length: 64 } &&
        c.Audience is { Device.Length: 32, Profile.Length: > 0 } && c.Hourly is > 0 and <= 3 &&
        c.Issuer.IssuedAt != default && c.NotBefore >= c.Issuer.IssuedAt &&
        c.ExpiresAt > c.NotBefore && c.ExpiresAt - c.Issuer.IssuedAt <= TimeSpan.FromHours(24);

    void ReplayPriority(DeliveryJournalRecord record, DeliveryJournalRecord[] facts)
    {
        if (!Matches(record, "") || record.RecordedAt == default ||
            record.PriorityPrevious != priorityTail || !PriorityAction(record.Reason) ||
            record.Capability is { } cap && !ValidPriority(cap) ||
            priorityRecords.LastOrDefault() is { } previous && record.RecordedAt < previous.RecordedAt)
        {
            if (RefusePriorityChain(record, facts)) { UnconfirmedReplay(record); return; }
            throw new InvalidDataException("Priority journal evidence is invalid; no capability is usable.");
        }
        priorityRecords.Add(record);
        priorityTail = record.Hmac;
    }

    static bool PriorityAction(string? action) => action is "issued" or "revoked" or "expired" or "requested" or
        "granted" or "consumed" or "checked" or "no-capability" or "quota" or "demoted" or "missing-reason" or "invalid-priority" or "lane-full" or "inbox";

    // Keyed so the journal never stores a guessable digest of a payload.
    string Binding(string target, DeliverySender sender, GrantAudience? receiver, string body) =>
        Convert.ToBase64String(hmac.ComputeHash(StrictUtf8.GetBytes(JsonSerializer.Serialize(new string?[]
            { "priority-binding", target, sender.Id, sender.Owner ? "owner" : "agent", receiver?.Device, receiver?.Profile,
                DeliveryEnvelope.NormalizeBody(body) }))));

    bool RefusePriorityChain(DeliveryJournalRecord record, DeliveryJournalRecord[] facts)
    {
        if (facts.Length == 0) { return false; }
        var ordinary = record.State != "priority" && record.Capability is null && record.PriorityReason is null &&
            record.PriorityPrevious is null && record.PriorityBinding is null && record.Header.N == 0 && Matches(record, "");
        var linked = record.State == "priority" || record.Capability is not null || record.PriorityReason is not null ||
            record.PriorityPrevious is not null || record.PriorityBinding is not null || facts.Any(r => r.PriorityPrevious == record.Hmac || ordinary &&
                r.Capability is { } c && (r.Header.Id == record.Header.Id || c.Id.ToString("D") == record.Header.Id));
        if (!linked && ordinary) { return false; }
        priorityQuarantined = true;
        // Keep the hash cursor for later authenticated links, never the refused authority fact.
        if (record.State == "priority" || facts.Any(r => r.PriorityPrevious == record.Hmac)) { priorityTail = record.Hmac; }
        log("priority journal globally quarantined; no authority or quota renewal");
        return true;
    }

    void UnconfirmedReplay(DeliveryJournalRecord record)
    {
        Evidence(record);
        var id = (record.Session, record.Header.Id);
        SetLatest(record);
        replayed.Add(id);
        unverified.Add(id);
    }

    void PriorityRecord(Guid request, string target, DeliverySender sender, string action, DateTimeOffset now,
        PriorityCapability? capability = null, string? reason = null, string priority = "normal", string? binding = null)
    {
        if (Uncertain || priorityRecords.LastOrDefault() is { } previous && now < previous.RecordedAt)
        { throw new InvalidOperationException("Priority journal uncertain or clock moved backwards; no authority granted."); }
        var header = DeliveryEnvelope.Prepare(new(sender.From, request.ToString("D"), null, now, priority, 0), "").Header;
        var record = new DeliveryJournalRecord(target, header, "priority", now, "", Reason: action)
            { Capability = capability, PriorityReason = reason, PriorityPrevious = priorityTail, PriorityBinding = binding };
        record = record with { Hmac = Convert.ToBase64String(Mac(record, "")) };
        try { append(JsonSerializer.SerializeToUtf8Bytes(record, ProtocolJson.Options)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { Uncertain = true; log($"priority journal write failed ({e.GetType().Name}); no authority granted"); throw; }
        priorityRecords.Add(record);
        priorityTail = record.Hmac;
        SealAnchor();
    }
}
