# Inbox host (e)

Custody/restart core for the runtime-neutral inbox ([contract §3, §7](../../../docs/protocol/inbox-contract.md)) over the a2 store and one `IInboxAdapter`.
The host is **inert**: nothing constructs it yet. It dispatches messages (`append`) only; launch-once across restart is cut f, update-generation status is f-u/e-s.
Readings still open are listed in the header of `InboxHost.cs`.
