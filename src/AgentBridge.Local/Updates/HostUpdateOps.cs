namespace AgentBridge.Local.Updates;

// The host's pipe ops for the update supervisor (#8403, epic #8397). docs/protocol/local-pipe.md has each row.
public static class HostUpdateOps
{
    // "What do you say of your start?" Data: none. Answer: HostProof, as it stands now. A read, like host.status: any caller
    // the pipe admits may ask. Answered only where the supervisor owns updates (UpdateOwner); anywhere else, and from a
    // host before this op, "unknown op", which a reader takes as no proof yet.
    public const string Proof = "host.proof";
}
