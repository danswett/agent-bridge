namespace AgentBridge.Local.Updates;

// The host's pipe ops for the update supervisor (#8403, epic #8397). docs/protocol/local-pipe.md has each row.
public static class HostUpdateOps
{
    // "What do you say of your start?" Data: none. Answer: HostProof, as it stands now. A read, like host.status: any caller
    // the pipe admits may ask. Answered only where the supervisor owns updates (UpdateOwner); anywhere else, and from a
    // host before this op, "unknown op", which a reader takes as no proof yet.
    public const string Proof = "host.proof";

    // "Leave now": what IHostProcesses.AskHandOver sends. Data: none (anything sent is ignored). Answer: HandOverResult.
    // There is no refusal to carry: a delivery in progress, a typed send, a headless turn, either latch that refuses
    // host.stop and an earlier ask all get the same answer. Answered only where the supervisor owns updates (UpdateOwner);
    // anywhere else, and from a host before this op, "unknown op".
    public const string HandOver = "host.handover";
}

// Leaving: always true. WithinMs: how long from this answer until the host has exited by its own clock, whoever is
// watching; a second ask gets what is left of the first one's time, never a new term.
public sealed record HandOverResult(bool Leaving, int WithinMs);
