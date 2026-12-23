# Host-local fleet reads

Each authenticated host connection publishes immutable registry/presence views from the revisioned relay stream; queries do no I/O, reuse-timer waits or writer-cache locking.
Presence reconciles known-only/offline names without inventing sessions or reviving expired records. Disconnect/gap refuses action/fresh reads; ordinary listing may retain same-account display history, while account replacement clears it.
An observed gap or publication failure permanently fences earlier captures from completion, even after the same connection and stream generation recover. Healthy ordinary delta/presence updates preserve usable immutable nonfresh captures; new captures after successful recovery work normally.
Duplicate host IDs in either online or known presence refuse publication without escaping the receive callback. The refusal exposes no duplicate ID; repairing presence permits new captures, never completion of a pre-failure capture.
`fresh: true` requires the captured view to match the connection's latest registry and presence snapshots; `fleet.list`/`fleet.find` check again at reply completion and refuse publication lag. It triggers no network read, waits for no update and proves no relay observation after the request arrived. A send-time name check has only this local-publication guarantee, not an atomic rename/send fence.
Paging retains that same view. A cursor's own `fresh: true` can therefore refuse after an ordinary delta even if a nonfresh continuation would work; that completion refusal discards the held pages, and the caller must request a new first page. The 15-second monotonic cursor lifetime is checked again inside the snapshot completion fence, after entering the account gate.
Membership, 60-second liveness, monotonic 24-hour history and completion fences apply; caching never grants verification.
Projection, including paging, precedes the narrow completion gate. Live authority is rebuilt on reconnect/node loss. The bounded, profile-local [reader checkpoint](fleet-session-registry.md#offline-machines-and-the-cache) restores only stale display rows and replay order, never routing authority; new baselines still validate/replay completely before replacement. Relay deployment and disposable-Azure latency/concurrency proof remain separate.

Exact-id lookups use a fleet-wide node/UUID index built with each immutable publication.
Hits project candidate machines and truncated-machine fallback rows; misses retain all
in-scope machines so unavailable evidence cannot become authoritative absence.
Duplicate matches remain ambiguous. Expiry, missing/gapped views and completion fences
still refuse. Custom scoped roster readers
without an index retain their existing read path. Bootstrap/resync remains owned by the
connection's single stream task, never by lookup callers.

Exact-ID queries require the latest local publication through completion. No live match
reports `notFound` with `basis: "coverage"` when every in-scope machine is online, recorded,
complete and verified or own-account, or `basis: "terminal"` when such a machine's current
row records the ID ended, even beside an offline bystander. A machine offline for over 24
hours by its `lastSeen` (a host constant) is lapsed: it stops blocking `basis: "coverage"`
when every other in-scope machine covers, and the answer lists it as `lapsed: [machine ids]`.
Otherwise an empty scope, a scope of only lapsed machines, or an
offline (not lapsed; no `lastSeen` never lapses), unrecorded or untrusted machine reports `coverageUnknown`; a matching row that is
stale, not ended or cached from an offline machine, lapsed or not, reports `targetUnreachable`; truncation retains `incomplete`.
An unknown ID beside a briefly offline bystander stays `coverageUnknown`, never `notFound`.
A by-ID send still refuses on `notFound`, lapsed or not; nothing is sent.
The host retries transient registry/publication and I/O failures, `coverageUnknown` and
`targetUnreachable` after 1, 2 and 4 seconds (seven seconds of injected/cancellable delay,
at most four attempts), then returns the last code. Publication lag exhausts as
`registryIncomplete`, other outages as `lookupUnavailable`.
Authority/account refusals and unsupported registry-stream capability are not retried.
Signed-in reconnect gaps also use that backoff: the lookup pins the current sign-in
account even when no connection exists yet. Only that typed reconnect failure is
transient, not arbitrary `notConnected` refusals. A later account switch, sign-out,
kill or credential revocation refuses before another account's records can be read.
The `unsupported` refusal is preserved. This default bounded recovery does not cover a
30-second outage; a caller that sends `waitMs` (#6877, at most 35000) instead gets one
deadline-bounded wait, woken by each registry or presence publication with a jittered
1–3 s fallback poll, that refuses `lookupUnavailable` (never `notFound`) if the outage
outlasts it. [6308, done-when 4](https://github.com/danswett/agent-bridge/issues/6308)'s
30-second blip is met when the caller opts in; a request without `waitMs` is unchanged.
The host's own `sessions find` and `send`'s first look (not its fresh re-check) opt in with `waitMs` 30000 and a 45-second
reply wait, so a send waits up to 30 s for a target whose host is restarting (for an update, say) instead of refusing
`targetUnreachable` after the 7-second backoff. The MCP door and `fleet end`'s target read (which runs inside `fleet.end`'s own reply wait) do not yet.
Each ID query writes one text/token-free `host.log` line,
`fleet.find outcome=<found|stale|notFound|coverageUnknown|targetUnreachable|unavailable|registryIncomplete|ambiguous>`,
after completion or final failure; unverified matches and read failures log `unavailable`.

**Deployment order:** deploy the [PR #4814 relay](https://github.com/danswett/agent-bridge/pull/4814) advertising `registryStreamV1` before activating this host path. Without it, fleet list/find, Lite roster reads and registry-dependent named sends refuse with `unsupported`, naming the missing capability and directing deployment of a compatible relay before host fleet-read activation, without a per-query fetch fallback. This note is a prerequisite, not deployment evidence.
