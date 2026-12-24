# The merge-rule GitHub App

**Created 2026-11-04:** App ID 5607979, slug `agent-bridge-merge-rule`, installed on
`agent-bridge` only, with environment `merge-rule` limited to `main`. The workflow posts with it
since #623. Main's ruleset 26510567 is pinned: it accepts `merge-rule` only from this App, and
**auto-merge has been on since 2026-11-04 00:50 PT** (AGENTS.md, "Pull requests", rule 4). The
steps below are kept for rotating the key or recreating the App.

Main's ruleset requires the `merge-rule` status (quality/README.md §4.9). Before the App, the
`merge-rule` workflow posted it with its own `GITHUB_TOKEN`, as GitHub Actions. A same-repo
pull request can add a workflow of its own with `statuses: write` and post `merge-rule:
success` on its own head, also as GitHub Actions, and the ruleset can't tell the two apart.
So, until the ruleset accepted `merge-rule` only from this App, auto-merge stayed off and the
merge coordinator merged by hand after running `merge-rule --pr <n>` locally from a freshly
fetched `origin/main` checkout, never the pull request's worktree.

The App closes the gap: only it posts `merge-rule`, the ruleset accepts `merge-rule` only from
it, and its private key sits in an environment that only `main` can deploy from, so no pull
request's workflow can reach the key.

## What the App may do

- Repository permissions: **Commit statuses: Read and write**, and **Read-only** on **Actions**,
  **Checks**, **Contents** and **Pull requests** (Metadata: Read-only, which GitHub adds to every
  App). Nothing else.
- No webhook, no user authorization, installed on this account's `agent-bridge` only.
- The evaluator reads pull requests, checks, workflow runs and labels with the App's token too
  (`GH_TOKEN` and `MERGE_RULE_POST_TOKEN` are the same token): reads on the workflow's
  `GITHUB_TOKEN` drew on the repository's small Actions bucket and ran it out (run 47743144237,
  "rate limit exceeded for installation"), and the App's installation has a bucket of its own.
  The token is minted after the build and asks for exactly those permissions, so the App must
  hold every one of them: if it doesn't, minting fails and no `merge-rule` is posted. Granting
  them is the owner's: the App's page → **Permissions & events** → set the four to
  **Read-only** → **Save changes**, then accept the new permissions on the installation
  (**Install App** → the gear next to `danswett` → **Review request** → **Accept new permissions**).
  An `--all` writer reuses unchanged authorized `merge-rule-generation` pending/success checkpoints,
  otherwise posts pending on origin/main, even under `--allow-non-main`; legacy scoped runs post none, even widened.
  Unreadable/failed invalidation withholds head successes but permits failure/error revocations. A fresh main
  probe precedes final PR revalidation for each head success and completes each full drain even after errors;
  changed evidence restarts it without narrowing an already widened scope. Only a complete,
  error-free full drain records success, without reposting an identical success. The fingerprint includes
  gating facts, not diagnostic logs or non-gating progress; probe costs appear in `API` output.
  Checkpoint events are never judged by the workflow; a carried one (its target_url says `carried-from=`) starts the
  merge job alone, which reads everything afresh and trusts nothing in the event.

Fast writers use `--coalesce` within the non-cancelling single writer: only a matching successful
App checkpoint suppresses duplicate sweeps. Changed or unfinished evidence promotes the next writer
to recovery, giving its own shared head one turn first with the same invalidation safeguards.
Scoped heads are always judged, including while main stays red. Sweeps probe between heads at
20-second intervals and at completion; changed evidence or moved heads drain again.
Timer/manual writers use `--force-sweep` for unconditional drains with recovery probes.
Admission retains the active plus newest waiting run per key, never cancelling promoted recovery.
State lives on GitHub, not a runner. Sub-minute recovery is a target, not a hosted latency guarantee.
`FLEET_MERGERULE=off` keeps the legacy full-sweep path; verdict gates and fresh pre-success probes remain.

The judge runs on a fresh hosted runner unless the repository variable `AB_CI_CONTROL_RUNNER` is `true`. Then it takes
the control runner, `ab-ci-control`: a machine whose own start hook refuses every job but main's copy of
`merge-rule.yml`, so the key still never reaches a machine that pull-request code has run on (quality/README.md, "The
merge rule's control runner"). Deleting the variable sends the next run back to a hosted runner. The variable is set
only after the refusal proof has passed on that runner, and a new trigger here needs the runner's hook reinstalled
first. Only this job goes there: a job that can merge never shares that runner.

Generation and sweep checkpoints count every status in their case-insensitive context, including other posters,
across the paginated SHA history. At 999 statuses they reserve the last of GitHub's 1,000 slots
for pending invalidation and stop recording completion. An authorized pending checkpoint is
then permanent: changed generations still drain and probe, without consuming more slots or
coalescing on a retired generation. This trades the optimization for bounded storage without
new permissions. A SHA already exhausted with no authorized pending checkpoint fails visibly;
generation invalidation failure withholds new successes, including `fixes-main`, but not revocations.
A new main SHA starts a fresh budget. No runner-local state or permission expansion is required.
If both marker and budget reads fail, no blind marker invalidation is attempted. Head errors
fail closed; an old unchanged marker can defer their recovery until a scoped or forced judgement.

## Owner's steps (about 10 minutes, all in the browser)

Create the App:

1. On github.com, signed in as `danswett`: your avatar → **Settings** → **Developer settings**
   (bottom of the left sidebar) → **GitHub Apps** → **New GitHub App**.
2. **GitHub App name:** `agent-bridge-merge-rule` (names are global; if it's taken, use
   `agent-bridge-merge-rule-danswett`). The name's lowercase slug is the bot's login.
3. **Homepage URL:** `https://github.com/danswett/agent-bridge`.
4. Leave **Callback URL** empty, and leave **Request user authorization (OAuth) during
   installation** and **Enable Device Flow** unchecked.
5. **Webhook:** uncheck **Active**.
6. **Permissions → Repository permissions:** set **Commit statuses** to **Read and write**, and
   **Actions**, **Checks**, **Contents** and **Pull requests** to **Read-only**. Leave everything
   else at **No access** (Metadata shows as Read-only; that's mandatory). Leave Organization and
   Account permissions at No access, and subscribe to no events.
7. **Where can this GitHub App be installed?** **Only on this account**.
8. **Create GitHub App**. On the page that opens, note the **App ID** (a number) and the
   **Client ID** (starts with `Iv`).
9. Scroll to **Private keys** → **Generate a private key**. The browser downloads a `.pem`
   file. Never paste it into a chat, an issue, a PR or a log.

Install it on the repository:

10. In the App's left sidebar, **Install App** → **Install** next to `danswett` →
    **Only select repositories** → `agent-bridge` → **Install**.

Give only `main` the key:

11. In the repository: **Settings** → **Environments** → **New environment**, name
    `merge-rule` → **Configure environment**.
12. Leave **Required reviewers** and **Wait timer** off (the workflow runs unattended).
13. **Deployment branches and tags:** choose **Selected branches and tags** → **Add deployment
    branch or tag rule** → Ref type **Branch**, name pattern `main` → **Add rule**.
14. **Environment secrets** → **Add environment secret**: name `MERGE_RULE_APP_KEY`, value the
    whole `.pem` file's contents (including the `BEGIN` and `END` lines) → **Add secret**.
15. **Environment variables** → **Add environment variable**: name
    `MERGE_RULE_APP_CLIENT_ID`, value the Client ID from step 8 → **Add variable**.
16. Delete the downloaded `.pem` from your machine (GitHub can generate a new one; to rotate,
    generate a new key, replace the secret, then delete the old key on the App's page).
17. Tell the coordinator the **App ID** and the App's **slug** (the name from step 2, in
    lowercase). Neither is a secret.

The `carry` job of the same workflow (same environment, main only) mints a second token from this key: **Commit
statuses: write** and read-only **Actions**, **Checks** and **Contents**, each of which the App already holds. It posts
one status, the carried `merge-rule-generation` checkpoint on a merge commit, and never `merge-rule`.

Why an environment rather than a repository secret: any same-repo pull request's workflow can
read repository secrets. An environment limited to `main` gives its secrets only to jobs whose
ref is `main`: `pull_request_target`, `workflow_run`, `status`, `check_suite`, `schedule` and
`workflow_dispatch` on main. A `pull_request` run (ref `refs/pull/<n>/merge`) or a push to any
other branch is refused before the job starts.

## The follow-up PR (coordinator, after the steps above)

A sensitive change (`.github/**`, `quality/**`), so it needs an independent review like any
other.

1. `.github/workflows/merge-rule.yml`, job `evaluate`: add `environment: merge-rule`; drop
   `statuses: write` to `statuses: read`; add, before the judging step:

   ```yaml
         - name: Mint the merge-rule App's token
           id: app
           uses: actions/create-github-app-token@64ab729a6294000f5aa4a4bc0b73d1f32bc45510 # v3.3.0
           with:
             client-id: ${{ vars.MERGE_RULE_APP_CLIENT_ID }}
             private-key: ${{ secrets.MERGE_RULE_APP_KEY }}
             permission-statuses: write
   ```

   and give the judging step `MERGE_RULE_POST_TOKEN: ${{ steps.app.outputs.token }}` beside
   `GH_TOKEN` (the evaluator posts with it and reads with `GH_TOKEN`).
2. `quality/merge-rule.yml`: `status_poster:` the App's slug, so the evaluator recognises its
   own earlier posts.
3. `quality/ruleset-main.json`: the `merge-rule` required check's `integration_id` becomes the
   App ID (`quality-gate` stays 15368, GitHub Actions). The test that compares the ruleset with
   the workflows needs the same number.
4. After it merges: dispatch the workflow (`gh workflow run merge-rule.yml --repo
   danswett/agent-bridge`), check that a head's newest `merge-rule` comes from the App:

   ```
   gh api repos/danswett/agent-bridge/commits/<sha>/statuses --jq '.[] | select(.context=="merge-rule") | .creator.login' | Select-Object -First 1
   ```

   prints `<slug>[bot]`; then update the ruleset (`gh api -X PUT
   repos/danswett/agent-bridge/rulesets/<id> --input quality/ruleset-main.json`), and only then
   turn on auto-merge (`gh api -X PATCH repos/danswett/agent-bridge -F allow_auto_merge=true`)
   and update AGENTS.md rule 4 and docs/status.md §8 to say sessions use it.

Rollback: `gh api -X PATCH repos/danswett/agent-bridge -F allow_auto_merge=false` first, then
put the ruleset's `merge-rule` back to 15368 and revert the workflow.

What it still doesn't protect against: the owner's own account, which can change the ruleset,
the environment or the App. These are guards against honest mistakes by sessions sharing that
account, not against the account.
