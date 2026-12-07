# A bad relay deploy

**Alerts:** A-BAKE (the bake rolled back on its own, once DEP-1 ships), or any relay alert
within an hour of a production deploy.

**Rule: roll back first, diagnose after.** Rolling back returns production to an image it ran
before the deploy, and costs each device one reconnect.

## Recovery (automatic smoke rollback; manual recovery for later faults)

1. Inspect automatic recovery first. For manual recovery, use the pre-rollout "Rollback target"
   summary, not the roll script's template hint. Or list what production has run:
   ```powershell
   az containerapp revision list --subscription $sub -g $rg -n $app --all --query "[].{created: properties.createdTime, image: properties.template.containers[0].image, version: properties.template.containers[0].env[?name=='Relay__Version'].value | [0]}" -o table
   ```
2. Rollback queues behind any active deploy/recovery under `relay-production`
   (`cancel-in-progress: false`). Do not cancel an active production job; no approval gate exists.
3. Run the rollback (docs/relay-deploy.md "Rollback"):
   ```powershell
   gh workflow run relay.yml -R danswett/agent-bridge --ref main -f rollback_to=sha256:<digest>
   ```
   The `rollback` job proceeds automatically. `infra/rollback-target.sh` refuses digests production
   hasn't run; smoke follows ([runbook](../../docs/relay-deploy.md#rollback)).
4. Confirm: `pwsh ops/tools/relay-probe.ps1 -ExpectVersion <old sha>`.

## Keep it from coming back

- Revert the PR on `main`, or land a fix: each qualifying merge automatically promotes after
  staging smoke, then production smoke and same-job recovery on failure.
- Note the bad digest in the incident issue.

## Find the cause

- What did staging's smoke test cover that production's didn't? Production's smoke runs
  without a token (no presence, echo or blobs) until the canary (SYN-1) exists.
- Compare the two revisions' `warnings` and `connections` in
  [queries/relay.kql](../queries/relay.kql).
- If the bake should have caught it and didn't, tune DEP-1's checks.
