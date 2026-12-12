# Inbox update status (f-u)

The update-generation record and the Stopped-host availability answer for the runtime-neutral inbox ([contract §6, §7.2](../../../docs/protocol/inbox-contract.md)).
It is **inert**: nothing constructs it yet. `SupervisorRouter` (f-u3) is what the supervisor does with each authenticated request: a running host answers everything, a stopped one gets the availability answer and no custody taken. Durable storage in the control budget, the supervisor process, its packaging and transport ownership are later f-u cuts; senders consulting the answer are e-s.
Readings still open are listed in the headers of `UpdateAvailability.cs` and `SupervisorRouter.cs`.
