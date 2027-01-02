namespace AgentBridge.Local.Updates;

// The host's pipe ops for the update supervisor (#8403, epic #8397). docs/protocol/local-pipe.md has each row.
public static class HostUpdateOps
{
    // "Leave now": what IHostProcesses.AskHandOver sends. Data: none (anything sent is ignored). Answer: HandOverResult.
    // There is no refusal to carry: a delivery in progress, a typed send, a headless turn, either latch that refuses
    // host.stop and an earlier ask all get the same answer. Answered only where the supervisor owns updates (UpdateOwner);
    // anywhere else, and from a host before this op, "unknown op".
    public const string HandOver = "host.handover";
}

// Leaving: always true. WithinMs: how long from this answer until the host has exited by its own clock, whoever is
// watching; a second ask gets what is left of the first one's time, never a new term.
public sealed record HandOverResult(bool Leaving, int WithinMs);
