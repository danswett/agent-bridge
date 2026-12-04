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
`agent.adopt` over this machine's person-authenticated local pipe; it must not
use a relay connection. The host remains the authority for process identity and
issuance. No token is returned to or stored in this model.

A matching host answer means allowed and waiting for the session to claim,
not proof that it claimed a credential. The host's exact deadline is retained;
expiry does not claim that a previously collected credential was revoked.
Refusals and uncertain delivery have distinct fixed wording, never host error
text, and are not automatically retried. Another attempt needs a new confirmation.
The model runs only inside the app; closing it loses the UI state, not the host's
pending window or credential. This slice adds no background component or storage.

Session-card exposure, local-pipe composition, XAML, Windows app build and visual
acceptance remain for later slices; this change enables no adoption UI by itself.
