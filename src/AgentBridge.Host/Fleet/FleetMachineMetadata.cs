using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using ProcessLoadReport = AgentBridge.Host.Core.Load.ProcessLoadReport;

namespace AgentBridge.Host.Fleet;

// #4974 R6a: this host's record-level machineMetadata (fleet-registry-extension.md, machine groups): the person-set role with the
// host version, the sampled load and the discovery's counts. Built and read only; nothing publishes or advertises it until #8996 N3
// wires the producer. Anything not known is that group's unknown observation with a null value, never an empty or guessed one.
// Connectivity is left out: the relay's own presence stays authoritative for liveness.
public static class FleetMachineMetadata
{
    static readonly string[] Roles = ["general", "agents", "coordinators", "ci-only", "control-plane"];
    const long MiB = 1024 * 1024;

    // Only ASCII words reach the writer (each value is checked first), so writing them unescaped is exact.
    static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // fleet.machineRole exactly as a person set it, or null (unknown) when unset or not one of the roles.
    public static string? Role(string? configured) => configured is not null && Roles.Contains(configured, StringComparer.Ordinal) ? configured : null;

    // One discovery's sessions by state; errored needs a person, so it counts as waiting. Complete is false when that discovery was held.
    public static MachineSessionCounts Count(IEnumerable<SessionStatus> discovery, bool complete)
    {
        int working = 0, waiting = 0, idle = 0, ending = 0;
        foreach (var status in discovery)
        {
            switch (status)
            {
                case SessionStatus.Working: working++; break;
                case SessionStatus.Waiting or SessionStatus.Errored: waiting++; break;
                case SessionStatus.Idle: idle++; break;
                case SessionStatus.Ending: ending++; break;
            }
        }
        return new(working, waiting, idle, ending, complete);
    }

    // `revision` is the caller's producer revision for these groups, never a heartbeat count. Null when the relay would refuse the result
    // (over the 512-byte machine budget): the whole value is dropped, never trimmed.
    public static JsonElement? Build(long revision, DateTimeOffset now, string? role, string? hostVersion, ProcessLoadReport? load, TimeSpan staleAfter,
        MachineSessionCounts? counts)
    {
        var identity = Role(role) is { } r && hostVersion is { Length: >= 1 and <= 64 } v && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '-')
            ? (r, v) : default((string, string)?);
        var sampled = Sample(load, now, staleAfter);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, Compact))
        {
            w.WriteStartObject();
            w.WriteStartArray("o");
            Observation(w, revision, now, "person-claim", identity is not null);
            Observation(w, revision, sampled?.At ?? now, "host-observed", sampled is not null);
            Observation(w, revision, now, "host-observed", counts is not null);
            w.WriteEndArray();
            Group(w, "identity", 0, identity, (w, i) => { w.WriteString("role", i.Item1); w.WriteString("hostVersion", i.Item2); });
            Group(w, "load", 1, sampled, (w, s) =>
            {
                w.WriteNumber("cpuPercent", s.Cpu); w.WriteNumber("cores", s.Cores);
                w.WriteNumber("availableMemoryMiB", s.Available); w.WriteNumber("totalMemoryMiB", s.Total);
            });
            Group(w, "counts", 2, counts, (w, c) =>
            {
                w.WriteNumber("working", c.Working); w.WriteNumber("waiting", c.Waiting); w.WriteNumber("idle", c.Idle);
                w.WriteNumber("ending", c.Ending); w.WriteBoolean("complete", c.Complete);
            });
            w.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(buffer.ToArray());
        try { return RosterMachineMetadata.Read(doc.RootElement); }
        catch (InvalidDataException) { return null; }
    }

    readonly record struct Sampled(DateTimeOffset At, int Cpu, int Cores, long Available, long Total);

    // Known only when fresh and whole. CPU rounds up and memory down, so headroom is never overstated.
    static Sampled? Sample(ProcessLoadReport? load, DateTimeOffset now, TimeSpan staleAfter)
    {
        if (load is not { Machine: var m } || load.SampledAt > now || now - load.SampledAt > staleAfter) { return null; }
        if (m.CpuPercent is not (>= 0 and <= 100) || m.Processors is < 1 or > 65535
            || m.AvailableMemoryBytes is not (>= 0 and var available) || m.TotalMemoryBytes is not (>= 0 and var total) || available > total)
        { return null; }
        return new(load.SampledAt, (int)Math.Ceiling(m.CpuPercent.Value), m.Processors, available / MiB, total / MiB);
    }

    static void Observation(Utf8JsonWriter w, long revision, DateTimeOffset at, string source, bool known)
    {
        w.WriteStartArray();
        w.WriteNumberValue(revision);
        w.WriteStringValue(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        w.WriteStringValue(source);
        w.WriteStringValue("untrusted");
        w.WriteStringValue(known ? "known" : "unknown");
        w.WriteEndArray();
    }

    static void Group<T>(Utf8JsonWriter w, string name, int index, T? value, Action<Utf8JsonWriter, T> payload) where T : struct
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(index);
        if (value is { } v) { w.WriteStartObject(); payload(w, v); w.WriteEndObject(); }
        else { w.WriteNullValue(); }
        w.WriteEndArray();
    }
}

// #4974 R6a: one discovery's sessions by state (FleetMachineMetadata.Count).
public readonly record struct MachineSessionCounts(int Working, int Waiting, int Idle, int Ending, bool Complete);
