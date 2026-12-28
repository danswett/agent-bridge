#!/bin/bash
# Merge rule control runner: the JOB_STARTED gate (quality/README.md, "The merge rule's control runner").
# The runner that carries the merge-rule App's key takes a job only from main's copy of merge-rule.yml, on an event
# that workflow declares, and refuses everything else, unreadable input included. It is installed read-only for the
# runner's account, beside two one-line files: `repository` (OWNER/REPO, the only repository it serves) and `work-root`
# (the runner's own _work folder, the only place it may empty).
set -u
ev="${GITHUB_EVENT_NAME:-}"; wf="${GITHUB_WORKFLOW_REF:-}"; repo="${GITHUB_REPOSITORY:-}"
refuse() { echo "::error title=ab-ci-control refused::$1 (event='$ev' workflow='$wf' repo='$repo' run='${GITHUB_RUN_ID:-}'). This runner takes only main's merge-rule.yml."; exit 1; }
here=$(cd "$(dirname "$0")" 2>/dev/null && pwd) || refuse "hook directory unreadable"
[ -r "$here/repository" ] || refuse "repository file unreadable"
# A file an operator typed: a carriage return or trailing space is dropped, and GitHub's names ignore case.
line() { head -n 1 "$1" | sed 's/[[:space:]]*$//'; }
want=$(line "$here/repository")
case "$want" in ?*/?*) ;; *) refuse "repository file names no repository";; esac
[ -n "$ev" ] && [ -n "$wf" ] && [ -n "$repo" ] || refuse "event, workflow or repository unreadable"
[ "${repo,,}" = "${want,,}" ] || refuse "repository is not $want"
# A pull request that points a job at this runner runs its own copy of a workflow, at refs/pull/N/merge or its branch:
# only main's file has this ref, and pull_request_target, status, check_suite, workflow_run, schedule and a push to
# main (merge-rule.yml declares branches: [main]) always run it.
# The repository part ignores case; the file and the branch do not (refs/heads/Main is another branch).
pre="${wf:0:${#want}}"; rest="${wf:${#want}}"
[ "${pre,,}" = "${want,,}" ] && [ "$rest" = "/.github/workflows/merge-rule.yml@refs/heads/main" ] || refuse "workflow is not main's merge-rule.yml"
# The triggers merge-rule.yml declares, and no others (MergeRuleControlRunnerTests keeps the two lists equal).
allowed_events="pull_request_target status workflow_run check_suite schedule workflow_dispatch push"
case "$ev" in *[!a-z_]*) refuse "event name is malformed";; esac
case " $allowed_events " in *" $ev "*) ;; *) refuse "event $ev is not one merge-rule.yml declares";; esac
# The last job's tree never reaches this one (the runner empties its own temp folder for every job). The reset is an
# rm -rf, so the tree must be the runner's own: named, with no ".." in it, and once resolved, inside work-root.
[ -r "$here/work-root" ] || refuse "work-root file unreadable"
[ "$(grep -c . "$here/work-root")" = 1 ] || refuse "work-root file must hold one line"
root=$(line "$here/work-root"); d="${GITHUB_WORKSPACE:-}"
[ -n "$root" ] && [ -n "$d" ] || refuse "work tree unreadable"
case "/${d//\\//}/" in */../*) refuse "work tree path has a .. segment: $d";; esac
if command -v cygpath >/dev/null 2>&1; then d=$(cygpath -u "$d"); root=$(cygpath -u "$root"); fi
case "$d" in /*) ;; *) refuse "work tree is not an absolute path: $d";; esac
d=$(realpath -m -- "$d") && root=$(realpath -m -- "$root") || refuse "work tree unresolvable"
case "$d" in "$root"/?*) ;; *) refuse "work tree is outside the runner's work folder: $d";; esac
if [ -d "$d" ]; then find "$d" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} + || refuse "work tree reset failed"; fi
echo "ab-ci-control gate: allowed $ev $wf; work tree reset"
exit 0
