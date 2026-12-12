# Inbox update status (f-u)

The update-generation record and the Stopped-host availability answer for the runtime-neutral inbox ([contract §6, §7.2](../../../docs/protocol/inbox-contract.md)).
It is **inert**: nothing constructs it yet. The record is kept in the account store (`InboxStore.Update.cs`, f-u2), and `SupervisorRouter` (f-u3) is what the supervisor does with each authenticated request: a running host answers everything, a stopped one gets the availability answer and no custody taken. `TransportOwner` (f-u4) is the exclusive transport-owner lease that hands the one relay connection from a supervisor to its successor. The supervisor process, its packaging and the identity/cursor transfer are later f-u cuts; senders consulting the answer are e-s.
Readings still open are listed in the headers of `UpdateAvailability.cs`, `SupervisorRouter.cs` and `TransportOwner.cs`.
