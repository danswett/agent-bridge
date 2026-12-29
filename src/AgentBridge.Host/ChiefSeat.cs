namespace AgentBridge.Host;

// #10503 S2: the host-local Chief seat (stub; red).
internal static class ChiefSeat
{
    internal const string FileName = "chief-seat.json";
    internal sealed record Holder(int Version, string Role, string Session, DateTimeOffset Since, string From);
    internal static (Holder? Seat, bool Readable) Read(string folder) => (null, true);
    internal static bool Write(string folder, Holder seat) => true;
}
