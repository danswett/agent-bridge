# Pure fleet placement recommendation

`FleetPlacement.Recommend` is an isolated, in-memory policy; it has no runtime
caller, registry reads, launch wiring, reservation, grant or effect authority.
Tracking: [placement](https://github.com/danswett/agent-bridge/issues/4911),
part of [beta fleet exit](https://github.com/danswett/agent-bridge/issues/4859).

The caller attests roster completeness and supplies each opaque exact device ID
paired with one `FleetLoadRecord` and complete eligibility facts for the same ID.
`FleetLoadRecord.Machine` is display-only, never an identity lookup. Missing,
duplicate (ordinal) or mismatched bindings and incomplete facts refuse the entire
recommendation. Offline, held, unproved settings/workspace eligibility, stale or
unknown load exclude that candidate. Eligibility and load timestamps both use
the caller's positive `FleetLoadLimits.MaxAgeSeconds`, inclusive at the boundary;
any future timestamp is excluded with zero tolerance.

The rule comes from the merged Fleet
[load register](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/pipeline-rules.md#L122)
and [Nov 18 owner decision](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/owner-decisions.md#L607),
not the proposed HA selector. Full means queue average / positive logical cores
**greater than one**. Rank ascending by that ratio, finite CPU percent (0..100),
nonnegative known session count, then ordinal device ID. Unknown, negative or
nonfinite required data excludes a candidate; null sessions never become zero.
Other generic load limits are deliberately ignored, including `NullFails`;
generic evaluators and final host admission are unchanged.

A future effect adapter must recheck the selected ID's current eligibility,
authority and load immediately before acting. An uncertain prior launch must
never cause re-placement or another launch. This pure helper cannot establish
those proofs and must not be used as permission to act.
