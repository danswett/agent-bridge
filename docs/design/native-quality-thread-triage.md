# Repo-side Quality thread triage

Part of [thread triage](https://github.com/danswett/agent-bridge/issues/5842).
The native `thread-triage` Quality command is a one-shot repo-side operation,
not a host policy, watcher, publisher identity or merge grant.

Quality's existing approved publisher supplies `--repo`, `--pr`, the full
lowercase `--head`, GraphQL `--thread` ID, `--role quality`, the **current**
`--holder-session-id` (nonempty lowercase canonical session UUID), `--action` and `--body-file`.
Without `--apply` it reads evidence and previews only. `addressed` and
`not-defect` post a reasoned reply, then resolve; `fix` posts a head-pinned
FIX request, leaves the thread unresolved and uses generic
`agent-bridge-host send --session-id ... --text-file -` to notify that holder.
The host retains its routing, trust, authorization and refusal safeguards.
GitHub receives the full rationale via JSON stdin (up to 50,000 characters);
the bounded host notification links to that reply rather than copying its body.

Role/holder inputs are explicit declarations, **not authenticated role
authority**. Non-Quality declared roles are refused; workers remain forbidden
to apply. The approved publisher and GitHub permissions remain the write
boundary. A trusted native caller-role adapter and role-ID lookup are deferred;
this command does not invent them or mint/read/copy credentials.

The command refuses moved/closed heads, resolved/missing threads and truncated
thread evidence (more than 100 threads). It rechecks after a confirmed reply
before resolving or notifying. GitHub has no atomic head guard for these
mutations: reconcile concurrent pushes and partial effects manually.
Exit 2 is refusal/failure, including uncertain effects; exit 6 is queued, not
delivered. No mutation/send is retried. Do not rerun a partial operation blindly.
Durable evidence lives in the GitHub thread; there is no local daemon or
machine-bound state. A departing node leaves that evidence intact.
