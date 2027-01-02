namespace AgentBridge.Local.Updates;

// #8403 (decision D3): a typed send the host before this one had begun and not finished when it ended: the message may
// not have arrived. Pid: the console's process. Sessions: the sessions bound to it then (usually one; none when that was
// not known). At: when the send began; null when a file did not say (Copilot on #10798). HostProof left room for these
// (a CutSends member) in the host's proof.
public sealed record CutSend(int Pid, IReadOnlyList<string> Sessions, DateTimeOffset? At);
