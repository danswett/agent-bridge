# Owner decisions

Dated product decisions, Pacific time. Standing pipeline rules remain in the
[Fleet register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md).

## Dec 1, 2026

**18:46 PT (as relayed by Chief S24): single real-time session authority.**
The [owner requirement recorded on the roster epic](https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7333195312)
is that the roster be the SINGLE real-time authority on everything about every
session. Every consumer, including Reaper (health/ending), placement,
messaging/delivery, role routing and dashboards, must be able to decide from the
roster alone, with no side reads of HA, ledgers, transcripts or per-machine files.
Every roster read and lookup must be sub-second regardless of roster size.
This is the product target for the epic, not a claim that this metadata slice
delivers the full contract, consumer migration or performance requirement, nor
permission for a display claim to authorize an action.

**18:40 PT (as relayed by Chief S24): minimal roster identity unpause.**
The [owner decision on the roster design](https://github.com/danswett/agent-bridge/pull/4979#issuecomment-7333002362)
unpauses ONLY display-role metadata and canonical successor-stable role-ID/presentation
binding, under the existing verification rules. Role-ID routing, holder authority,
grants and autonomous succession remain paused. This first implementation slice
publishes explicit launch display metadata only; it introduces no role IDs,
successor inheritance, authority, rollout or host changes.
