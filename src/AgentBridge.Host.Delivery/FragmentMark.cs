namespace AgentBridge.Host.Delivery;

// #8623: a stopped Claude/Codex handoff's occupied mark (#8504), kept across a host restart so a reply is still refused onto words the
// host could not take back out of that same process's box. It holds no words: it only ever refuses, never clears or sends anything.
public sealed record FragmentMark(string Session, int ProcessId, DateTimeOffset ProcessStarted);

public interface IFragmentMarks
{
    void Save(FragmentMark mark);
    void Drop(string session, int processId);
    IReadOnlyList<FragmentMark> All();
}
