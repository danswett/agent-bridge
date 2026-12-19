namespace AgentBridge.Host.Delivery;

// r-0 (docs/protocol/console-input-retirement.md, inbox-contract §6): who owns a session's input, read from the shared sessions gate.
// A session the gate does not name is legacy: a missing pre-upgrade record never means inbox. Nothing implements it in production yet;
// activation (r-t) binds it, with the inbox routes, before any session is published as inbox-owned.
public interface IInputOwnership
{
    const string ConsoleRetired = "unsupported:console-retired";

    bool InboxOwns(string sessionId);

    // Why the gate cannot be read now (a short cause such as an exception type, never a path), or null when it reads. While it is set
    // InboxOwns fails closed, so a caller says it could not check rather than that a session is owned (Eng R5, Dec 18).
    string? Unreadable => null;
}
