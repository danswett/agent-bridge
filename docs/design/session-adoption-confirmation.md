# Session adoption confirmation model (AP3c, first slice)

Part of [AP3c](https://github.com/danswett/agent-bridge/issues/1299) and
[AP3](https://github.com/danswett/agent-bridge/issues/721).
The [adoption design](agent-principals.md#35-adoption) remains authoritative.

`AdoptSessionViewModel` is an offline-testable confirmation model, not a new
credential issuer. Opening its question sends nothing, Cancel is the default,
and only Confirm invokes the supplied adoption callback. Read is the default;
read+reply must be selected before opening the question. Launch is never offered.
The scope shown stays fixed until that confirmation is cancelled or submitted.

The future session-card integration must bind one model to one session, set
`isLocal` only for this computer, and supply current eligibility: a discovered,
still-current session without a launch or adopted credential. It must recheck
these facts via the eligibility callback and call `Refresh` on snapshot changes
and while displaying the host's deadline. The adoption callback must call
`agent.adopt` with non-generic `CallAsync`, returning the raw `JsonElement` over
this machine's person-authenticated local pipe, never a relay connection.
Generic `CallAsync<T>` is not suitable here: it reports a successful null result
as `HostErrorException`, indistinguishable from an explicit refusal.
The host remains the authority for process identity and
issuance. No token is returned to or stored in this model.

A matching host answer means allowed, but claim status is unknown: an app retry
can return an already-issued credential's deadline rather than a pending
adoption's deadline. The exact host deadline is retained; expiry does not
establish whether a credential was claimed or is still valid.
Refusals and uncertain delivery have distinct fixed wording, never host error
text, and are not automatically retried. Null, missing or malformed successful
results are unconfirmed, not refusals, and do not fault confirmation.
Another attempt needs a new confirmation.
The model runs only inside the app; closing it loses the UI state, not the host's
pending window or credential. This slice adds no background component or storage.

Session-card exposure, local-pipe composition, XAML, Windows app build and visual
acceptance remain for later slices; this change enables no adoption UI by itself.
