namespace AgentBridge.Host.Delivery;

// #8623: a Claude or Codex session whose box may still hold words of a stopped handoff the host could not take back out, kept across
// a host restart so a reply after one is still refused as occupied. Only the process is kept (id and start time), never the words.
public sealed record FragmentMark(string Session, int ProcessId, DateTimeOffset ProcessStarted);

public interface IFragmentMarks
{
    void Save(FragmentMark mark);
    void Drop(string session);
    IReadOnlyList<FragmentMark> All();
}
