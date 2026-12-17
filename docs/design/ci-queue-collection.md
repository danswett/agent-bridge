# Read-only queue-window collection

Completes the collection side of [the queue-report issue](https://github.com/danswett/agent-bridge/issues/5531),
building on [the offline report](ci-runners.md#offline-queue-window-report).
That document's percentile, Windows-label, threshold, capacity and exit-code semantics remain unchanged.

```
agent-bridge-quality ci-queue --repository OWNER/REPO --from 2026-12-05T00:00:00-08:00 --until 2026-12-06T00:00:00-08:00 --capacity capacity.json
```

The repo-side Quality tool reads `ci.yml` runs through the existing `gh` login or
process-only workflow token. It only issues GETs: no writes, runner changes, polling,
automatic retries, credentials setup or host operations. This is not an engine capability.
Invoke only with permission to read that repository's Actions evidence.

One paginated run-window query is followed by paginated jobs reads for every attempt
of each selected run, including failed attempts superseded by a rerun. Selection is
main pushes and PR runs created in `[from, until)`, not attempts started in that interval.
The report's main sample remains one maximum wait per run across its attempts.
Each PR wait includes `runAttempt`; legacy offline snapshots without it report null.
All page totals must agree and match the received population; run/job IDs must be
positive and unique, with each job bound to its requested run and attempt.
Selected runs and their jobs must explicitly be `completed`; queued/in-progress
or missing statuses are refused even if the API supplies non-null start clocks.
More than 100 attempts per run is explicitly refused. API truncation (including the
Actions search cap), malformed evidence and failed reads produce no partial report;
narrow the window rather than interpreting a partial population as complete.

`--capacity` is an optional JSON array of the offline contract's `from`, `until`,
`idle` intervals, supplied by a source that can attest historical compatible hosted
Windows capacity. Current runner inventory cannot establish that history. Omission,
gaps or nulls remain unknown for long PR waits; no capacity is inferred.
The existing `--snapshot FILE` mode remains fully offline. Fake-only tests validate
collection/reporting, not a live reservation qualification or a historical-capacity provider.
