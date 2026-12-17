namespace AgentBridge.Host.Fleet;

// One vocabulary for exact-ID lookup outcomes, shared by fleet.find and send (#6405). One "unknown, stale or offline"
// refusal used to cover an ended session, a host that could not be seen and a relay outage alike, so a caller could
// not tell whether to give up, wait for a machine or retry. Each refusal now names the evidence it lacks:
// - notFound (a result): absent under complete trusted coverage of every machine in scope (basis "coverage"), or a
//   current trusted row records the ID ended (basis "terminal"). It does not always mean "known ended". A coverage
//   answer may exclude machines offline for over 24 hours, listed as `lapsed`, when every other machine covers.
// - coverageUnknown: no row for the ID proves it ended, and a machine in scope is offline (and not lapsed),
//   unrecorded or untrusted, or no machine in scope is left to cover.
// - targetUnreachable: a row for the ID exists, but it is stale, not ended or cached from an offline machine.
// - lookupUnavailable / registryIncomplete: the registry could not be read, or its publication lag outlasted the retries.
internal static class FleetLookupOutcome
{
    public const string CoverageUnknown = "coverageUnknown";
    public const string TargetUnreachable = "targetUnreachable";
    public const string LookupUnavailable = "lookupUnavailable";
    public const string RegistryIncomplete = "registryIncomplete";
    const string Refused = "refused: ";

    // The refusal codes a sender reports as its own code; any other refusal wording stays notSent.
    public static string? Code(string detail) => detail.StartsWith(Refused, StringComparison.Ordinal)
        && detail[Refused.Length..] is CoverageUnknown or TargetUnreachable or LookupUnavailable or RegistryIncomplete
            ? detail[Refused.Length..] : null;

    // A machine whose current publication can prove an ID absent from it.
    public static bool Covers(FleetMachine machine) => machine.Online && machine.HasRegistryRecord && !machine.Truncated
        && (machine.Verified || machine.MessagingTrust == LiteFleetRoster.Trust);

    // Offline for longer than this, a machine no longer blocks a coverage notFound; the answer names it as lapsed.
    // A briefly offline host (no lastSeen, or seen within the window) still keeps an unknown ID at coverageUnknown.
    public static readonly TimeSpan LapseAfter = TimeSpan.FromHours(24);

    public static bool Lapsed(FleetMachine machine, DateTimeOffset now) =>
        !machine.Online && machine.LastSeen is { } seen && now - seen > LapseAfter;
}
