namespace AgentBridge.Local.Updates;

// The host's two ends of the supervisor's switch (#8403, epic #8397): what IHostProcesses.AskHandOver and ReadProof talk
// to on the local pipe (docs/protocol/local-pipe.md, "The switch's ops"). Kept here, beside the switch, and out of
// HostOps: they are the supervisor's, not the app's Settings'. Nothing in the product calls either yet.
public static class HostUpdateOps
{
    // "Leave now." Data: none (anything sent is ignored). Answer: HandOverResult. There is no refusal to carry: a
    // delivery in progress, a typed send, a headless turn, either latch that refuses host.stop and an earlier ask all get
    // the same answer. A host whose installation is not the supervisor's (UpdateOwner), like a host from before this op,
    // answers "unknown op".
    public const string HandOver = "host.handover";
}

// Leaving: always true. WithinMs: how long from this answer until the host has exited by its own clock, whoever is
// watching; a second ask gets what is left of the first one's time, never a new term.
public sealed record HandOverResult(bool Leaving, int WithinMs);
