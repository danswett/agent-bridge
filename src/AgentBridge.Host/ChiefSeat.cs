using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #10503 S2 (owner ruling A): the host-local Chief seat. While it names the role agents.chiefRole names, its session is the one Chief,
// over any person-launched one, as the launch-recorded incarnation (Pid, Started) it was given: a resume is a new incarnation, and not the
// Chief until it is seated again, unless this host itself re-bound its launch record to it (Follow; S59, owner Dec 31, 2026 22:05 PT).
// Only a person's signed Make Chief press seats it; only its holder's launch of a successor moves it (handoff).
// It fails closed, like FleetAssignments: an unreadable or malformed seat seats nobody and is never overwritten, so a person clears it.
internal static class ChiefSeat
{
    internal const string FileName = "chief-seat.json";
    internal const int Version = 1;
    static readonly Lock gate = new();
    internal sealed record Holder(int Version, string Role, string Session, DateTimeOffset Since, string From, int Pid, DateTimeOffset Started);

    // Readable is false when the file exists but is not a whole, valid seat; Seat is null then, and when there is no file. Only a missing
    // file is no seat (r5080630945): a path that cannot be read as one (a directory, an access error) seats no one, as a malformed seat.
    internal static (Holder? Seat, bool Readable) Read(string folder)
    {
        lock (gate)
        {
            try
            {
                var seat = JsonSerializer.Deserialize<Holder>(File.ReadAllText(Path.Combine(folder, FileName)), JsonSerializerOptions.Web);
                return seat is not null && Valid(seat) ? (seat, true) : (null, false);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, true); }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { return (null, false); }
        }
    }

    // Flushed to a temporary file and moved over the old one (DurableText, r5080630996); refused for a seat it cannot name, over a seat it
    // cannot read, or when still, asked about the seat standing now under the seat's own lock, says no (r5080630915: a handoff's last
    // Chief check and its write are one step, so a person's seat or clear waits for it). open: a test's recording stream.
    internal static bool Write(string folder, Holder seat, Func<Holder?, bool>? still = null, Func<string, FileStream>? open = null)
    {
        lock (gate)
        {
            if (!Valid(seat) || Read(folder) is not (var current, true) || still?.Invoke(current) == false) { return false; }
            var path = Path.Combine(folder, FileName);
            var temp = path + ".tmp";
            try { DurableText.Replace(temp, path, JsonSerializer.Serialize(seat, JsonSerializerOptions.Web), open); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        }
    }

    // S59: when this host's launch record of the seated session follows it to a new process (its own headless resume, or its keeper
    // reconnecting), the seat follows too, so the Chief keeps its seat; a seat naming any other incarnation is left as it is.
    internal static void Track(ISessionLauncher launcher, string folder)
    {
        launcher.SessionRebound += (session, was, now) => Follow(folder, session, was, now);
        Reconcile(launcher, folder);
    }

    // A seat a failed write or a stop left on the process a launch record was followed from (SuccessorOf) is moved on at the next start.
    internal static bool Reconcile(ISessionLauncher launcher, string folder)
    {
        try
        {
            return Read(folder) is ({ } seat, true) && new SessionProcess(seat.Pid, seat.Started) is var was
                && launcher.SuccessorOf(seat.Session, was) is { } now && Follow(folder, seat.Session, was, now);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool Follow(string folder, string session, SessionProcess was, SessionProcess now) =>
        Read(folder) is ({ } seat, true) && string.Equals(seat.Session, session, StringComparison.OrdinalIgnoreCase) && was.Is(seat.Pid, seat.Started.UtcTicks)
            && now is { Id: > 0, StartedAt: { } at } && Write(folder, seat with { Pid = now.Id, Started = at }, still: current => current == seat);

    // The person's clear: removes any seat, an unreadable one too. False when there was none.
    internal static bool Clear(string folder)
    {
        lock (gate)
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path) && !Directory.Exists(path)) { return false; }
            File.Delete(path);
            return true;
        }
    }

    static bool Valid(Holder s) => s.Version == Version && s.Role is { Length: > 0 and <= 64 } role
        && role.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && FleetSessionId.IsCanonical(s.Session) && s.From is { Length: > 0 and <= 200 } && s.Pid > 0 && s.Started != default;
}
