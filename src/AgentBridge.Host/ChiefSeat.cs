using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #10503 S2 (owner ruling A): the host-local Chief seat, the one session besides a person-launched Chief that is the Chief for the role
// agents.chiefRole names. Only a person's signed Make Chief press seats it; only its holder's launch of a successor moves it (handoff).
// It fails closed, like FleetAssignments: an unreadable or malformed seat seats nobody and is never overwritten, so a person clears it.
internal static class ChiefSeat
{
    internal const string FileName = "chief-seat.json";
    internal const int Version = 1;
    static readonly Lock gate = new();
    internal sealed record Holder(int Version, string Role, string Session, DateTimeOffset Since, string From);

    // Readable is false when the file exists but is not a whole, valid seat; Seat is null then, and when there is no file.
    internal static (Holder? Seat, bool Readable) Read(string folder)
    {
        lock (gate)
        {
            try
            {
                var path = Path.Combine(folder, FileName);
                if (!File.Exists(path)) { return (null, true); }
                var seat = JsonSerializer.Deserialize<Holder>(File.ReadAllText(path), JsonSerializerOptions.Web);
                return seat is not null && Valid(seat) ? (seat, true) : (null, false);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { return (null, false); }
        }
    }

    // Written whole to a temporary file and moved over the old one; refused for a seat it cannot name or over a seat it cannot read.
    internal static bool Write(string folder, Holder seat)
    {
        lock (gate)
        {
            if (!Valid(seat) || !Read(folder).Readable) { return false; }
            try
            {
                var path = Path.Combine(folder, FileName);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(seat, JsonSerializerOptions.Web));
                File.Move(path + ".tmp", path, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    // The person's clear: removes any seat, an unreadable one too. False when there was none.
    internal static bool Clear(string folder)
    {
        lock (gate)
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) { return false; }
            File.Delete(path);
            return true;
        }
    }

    // The caller's own session holds the seat for this role.
    internal static bool Holds(string folder, string session, string role) =>
        Read(folder).Seat is { } s && s.Role == role && string.Equals(s.Session, session, StringComparison.OrdinalIgnoreCase);

    static bool Valid(Holder s) => s.Version == Version && s.Role is { Length: > 0 and <= 64 } role
        && role.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && FleetSessionId.IsCanonical(s.Session) && s.From is { Length: > 0 and <= 200 };
}
