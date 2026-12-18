#!/bin/bash
# Merge rule control runner: the JOB_STARTED gate (quality/README.md, "The merge rule's control runner").
# The runner that carries the merge-rule App's key takes a job only from main's copy of merge-rule.yml, on an event
# that workflow declares, and refuses everything else, unreadable input included. It is installed read-only for the
# runner's account, beside a one-line file `repository` (OWNER/REPO) that names the only repository it serves.
set -u
ev="${GITHUB_EVENT_NAME:-}"; wf="${GITHUB_WORKFLOW_REF:-}"; repo="${GITHUB_REPOSITORY:-}"
refuse() { echo "::error title=ab-ci-control refused::$1 (event='$ev' workflow='$wf' repo='$repo' run='${GITHUB_RUN_ID:-}'). This runner takes only main's merge-rule.yml."; exit 1; }
here=$(cd "$(dirname "$0")" 2>/dev/null && pwd) || refuse "hook directory unreadable"
[ -r "$here/repository" ] || refuse "repository file unreadable"
want=$(head -n 1 "$here/repository" | tr -d '\r')
case "$want" in ?*/?*) ;; *) refuse "repository file names no repository";; esac
[ -n "$ev" ] && [ -n "$wf" ] && [ -n "$repo" ] || refuse "event, workflow or repository unreadable"
[ "$repo" = "$want" ] || refuse "repository is not $want"
# A pull request that points a job at this runner runs its own copy of a workflow, at refs/pull/N/merge or its branch:
# only main's file has this ref, and pull_request_target, status, check_suite, workflow_run and schedule always run it.
[ "$wf" = "$want/.github/workflows/merge-rule.yml@refs/heads/main" ] || refuse "workflow is not main's merge-rule.yml"
# The triggers merge-rule.yml declares, and no others (MergeRuleControlRunnerTests keeps the two lists equal).
allowed_events="pull_request_target status workflow_run check_suite schedule workflow_dispatch"
case "$ev" in *[!a-z_]*) refuse "event name is malformed";; esac
case " $allowed_events " in *" $ev "*) ;; *) refuse "event $ev is not one merge-rule.yml declares";; esac
# The last job's tree never reaches this one (the runner empties its own temp folder for every job).
d="${GITHUB_WORKSPACE:-}"
if [ -n "$d" ]; then
  command -v cygpath >/dev/null 2>&1 && d=$(cygpath -u "$d")
  case "$d" in */_work/*) ;; *) refuse "work tree is outside _work: $d";; esac
  if [ -d "$d" ]; then find "$d" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} + || refuse "work tree reset failed"; fi
fi
echo "ab-ci-control gate: allowed $ev $wf; work tree reset"
exit 0
