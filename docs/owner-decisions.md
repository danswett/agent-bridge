# Owner decisions

Dated product decisions, Pacific time. Standing pipeline rules remain in the
[Fleet register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md).

## Dec 1, 2026

**18:40 PT (as relayed by Chief S24): minimal roster identity unpause.**
The [owner decision on the roster design](https://github.com/danswett/agent-bridge/pull/4979#issuecomment-7333002362)
unpauses ONLY display-role metadata and canonical successor-stable role-ID/presentation
binding, under the existing verification rules. Role-ID routing, holder authority,
grants and autonomous succession remain paused. This first implementation slice
publishes explicit launch display metadata only; it introduces no role IDs,
successor inheritance, authority, rollout or host changes.
