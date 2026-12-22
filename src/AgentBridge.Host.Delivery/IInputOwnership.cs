namespace AgentBridge.Host.Delivery;

// r-0 (docs/protocol/console-input-retirement.md, inbox-contract §6): who owns a session's input, read from the shared sessions gate.
// A session the gate does not name is legacy: a missing pre-upgrade record never means inbox. Nothing implements it in production yet;
// activation (r-t) binds it, with the inbox routes, before any session is published as inbox-owned.
public interface IInputOwnership
{
    const string ConsoleRetired = "unsupported:console-retired";

    bool InboxOwns(string sessionId);

    // One read that tells "owned" from "can't tell" (Q13 P1, Eng R5, Dec 18): Unreadable is a short cause (an exception type, never a
    // path) when the gate could not be read, and InboxOwns then fails closed; a caller says it could not check rather than that a session
    // is owned. Per call, so a concurrent read that succeeds cannot clear another's cause.
    OwnershipRead Read(string sessionId) => new(InboxOwns(sessionId), null);

    // #8564: the read under a caller's deadline (launch.options' budget); an implementation that can stop early watches the token.
    OwnershipRead Read(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Read(sessionId);
    }
}

public readonly record struct OwnershipRead(bool Owned, string? Unreadable);
