namespace AgentBridge.Host.Delivery;

// r-0 (docs/protocol/console-input-retirement.md, inbox-contract §6): who owns a session's input, read from the shared sessions gate.
// A session the gate does not name is legacy: a missing pre-upgrade record never means inbox. Nothing implements it in production yet;
// activation (r-t) binds it, with the inbox routes, before any session is published as inbox-owned.
public interface IInputOwnership
{
    const string ConsoleRetired = "unsupported:console-retired";

    bool InboxOwns(string sessionId);
}
