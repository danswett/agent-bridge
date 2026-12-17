namespace AgentBridge.Host.Delivery;

// #6401: the host's own words left in a Copilot input box by an interrupted paste, kept across a host restart so a clear-only recovery
// can take them back out of the same process's box. The record proves only that these words were the host's in that process: it never
// authorizes an Enter, a redelivery or a clear of anything else, and every clear still passes the recovery's screen and key fences.
public sealed record PasteResidue(string Session, int ProcessId, DateTimeOffset ProcessStarted, string Request, string Words);

public interface IPasteResidues
{
    void Save(PasteResidue residue);
    void Drop(string session, string request);
    IReadOnlyList<PasteResidue> All();
}
