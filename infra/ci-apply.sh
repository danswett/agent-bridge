#!/usr/bin/env bash
# Applies infra/main.bicep to the existing relay stamp from infra-deploy.yml (owner ruling AUTOMATE, Dec 13 2026, 16:39 PT):
# what infra/deploy.ps1 does by hand for a stamp that already exists, behind a what-if gate.
# Usage: infra/ci-apply.sh <staging|production> <what-if|apply>
#   staging:    staging's app and its own resources (identity, vault, blob and roster stores, certificates) may change, and
#               a re-stated role assignment of its own identity's under a shared resource (its pull on the registry).
#               Production and the workspace's saved searches aren't defined (stagingOnly true), so aren't re-stated.
#   production: production's and the shared ones (environment, workspace, registry, Application Insights) may too, but
#               the staging app isn't defined (deployStaging false): staging's own run, which takes turns with relay.yml's
#               staging rollouts, applies it, so this never re-states a staging image a rollout has just replaced.
# Anything else the what-if would change (a resource outside those, or any delete) fails before anything is applied.
#
# Like deploy.ps1 it re-states each app's running image and version (relay.yml rolls images) and adopts the environment
# and workspace production runs on. It passes no deployer, operator or alert address, so the template skips those role
# assignments and production's monitoring, and incremental mode leaves the existing ones as they are. Left to deploy.ps1,
# by hand: a new stamp, seeding or copying Key Vault keys, a custom domain whose certificate isn't bound yet, the alert
# address, and the deployer and operator role assignments.
#
# The what-if is never printed or kept: with production it can hold the workspace's shared key. Only each change's type
# and resource id are shown.
set -euo pipefail

target="${1:-}"
mode="${2:-}"
case "$target/$mode" in
  staging/what-if | staging/apply | production/what-if | production/apply) ;;
  *) echo "::error::usage: infra/ci-apply.sh <staging|production> <what-if|apply>"; exit 2 ;;
esac
: "${SUBSCRIPTION:?}" "${RESOURCE_GROUP:?}"
here=$(cd "$(dirname "$0")" && pwd)
template="$here/main.bicep"
params="$here/regions/${REGION:-westus2}.bicepparam"
summary="${GITHUB_STEP_SUMMARY:-/dev/null}"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
fail() { echo "::error title=infra-deploy ($target)::$1"; exit 1; }
az() { command az "$@" --subscription "$SUBSCRIPTION"; }

command az config set extension.use_dynamic_install=yes_without_prompt > /dev/null 2>&1
command az bicep build-params -f "$params" --stdout > "$work/params.json" || fail "couldn't build $params"
param() { jq -c --arg k "$1" '.parametersJson | fromjson | .parameters[$k].value' "$work/params.json"; }
param staging > "$work/staging.json"
param production > "$work/production.json"

# Each app as it runs now: this deploy re-states its image and version, never rolls them.
for app in staging production; do
  name=$(jq -r .name "$work/$app.json")
  az containerapp list -g "$RESOURCE_GROUP" --query "[?name=='$name'] | [0]" -o json > "$work/$app-app.json"
  [ "$(jq -r type "$work/$app-app.json")" = object ] || fail "$name doesn't exist; a new stamp is infra/deploy.ps1's, by hand"
done
image() { jq -r '.properties.template.containers[0].image // ""' "$work/$1-app.json"; }
version() { jq -r '[.properties.template.containers[0].env[]? | select(.name == "Relay__Version") | .value][0] // ""' "$work/$1-app.json"; }

# The environment and workspace production runs on, left as they are unless production is deployed.
az containerapp env show --ids "$(jq -r .properties.managedEnvironmentId "$work/production-app.json")" -o json > "$work/env.json"
[ "$(jq -r .resourceGroup "$work/env.json")" = "$RESOURCE_GROUP" ] || fail "production's environment isn't in $RESOURCE_GROUP"
RELAY_ENVIRONMENT_NAME=$(jq -r .name "$work/env.json")
customer=$(jq -r '.properties.appLogsConfiguration.logAnalyticsConfiguration.customerId // ""' "$work/env.json")
if [ -n "$customer" ]; then
  RELAY_LOG_ANALYTICS_NAME=$(az monitor log-analytics workspace list -g "$RESOURCE_GROUP" --query "[?customerId=='$customer'].name | [0]" -o tsv)
  [ -n "$RELAY_LOG_ANALYTICS_NAME" ] || fail "production's environment logs to a workspace outside $RESOURCE_GROUP"
  export RELAY_LOG_ANALYTICS_NAME
fi
export RELAY_ENVIRONMENT_NAME

# Every custom domain of a deployed app must already have its managed certificate: stepping one is deploy.ps1's.
domains() { jq -r '([.customDomain] + (.extraCustomDomains // []))[] | select(. != null and . != "")' "$work/$1.json"; }
apps=staging
if [ "$target" = production ]; then apps=production; fi
for app in $apps; do
  while IFS= read -r domain; do
    state=$(az containerapp env certificate list -g "$RESOURCE_GROUP" -n "$RELAY_ENVIRONMENT_NAME" --managed-certificates-only \
      --query "[?properties.subjectName=='$domain'] | [0].properties.provisioningState" -o tsv < /dev/null) || fail "couldn't read $domain's certificate"
    [ "$state" = Succeeded ] || fail "$domain has no bound certificate (${state:-none}); stepping a custom domain is infra/deploy.ps1's, by hand"
  done < <(domains "$app")
done
bound() { if [ -n "$(jq -r '.customDomain // ""' "$work/$1.json")" ]; then echo bound; else echo none; fi; }
extra() { jq -r '(.extraCustomDomains // []) | map("bound") | join(",")' "$work/$1.json"; }

export RELAY_DEPLOY_APPS=true RELAY_STAGING_DEPLOYER='' RELAY_PRODUCTION_DEPLOYER='' RELAY_OPERATOR='' RELAY_ALERT_EMAIL='' RELAY_BUDGET_START=''
RELAY_STAGING_IMAGE=$(image staging)
RELAY_STAGING_VERSION=$(version staging)
RELAY_STAGING_DOMAIN_STATE=$(bound staging)
RELAY_STAGING_EXTRA_DOMAIN_STATES=$(extra staging)
if [ -z "$RELAY_STAGING_IMAGE" ] || [ -z "$RELAY_STAGING_VERSION" ]; then fail "couldn't read staging's running image and version"; fi
export RELAY_STAGING_IMAGE RELAY_STAGING_VERSION RELAY_STAGING_DOMAIN_STATE RELAY_STAGING_EXTRA_DOMAIN_STATES
if [ "$target" = production ]; then
  RELAY_PRODUCTION_IMAGE=$(image production)
  RELAY_PRODUCTION_VERSION=$(version production)
  if [ -z "$RELAY_PRODUCTION_IMAGE" ] || [ -z "$RELAY_PRODUCTION_VERSION" ]; then fail "couldn't read production's running image and version"; fi
  RELAY_PRODUCTION_DOMAIN_STATE=$(bound production)
  RELAY_PRODUCTION_EXTRA_DOMAIN_STATES=$(extra production)
  RELAY_DEPLOY_PRODUCTION=true
  RELAY_MANAGE_ENVIRONMENT=true
  # The staging app is staging's own run's, which holds relay-staging; this run holds relay-production.
  RELAY_DEPLOY_STAGING=false
  RELAY_STAGING_ONLY=false
  RELAY_STAGING_DOMAIN_STATE=none
  RELAY_STAGING_EXTRA_DOMAIN_STATES=''
else
  RELAY_PRODUCTION_IMAGE=''
  RELAY_PRODUCTION_VERSION=''
  RELAY_PRODUCTION_DOMAIN_STATE=none
  RELAY_PRODUCTION_EXTRA_DOMAIN_STATES=''
  RELAY_DEPLOY_PRODUCTION=false
  RELAY_MANAGE_ENVIRONMENT=false
  RELAY_DEPLOY_STAGING=true
  # Production's identity, vault and role assignments and the workspace's saved searches aren't staging's to re-state.
  RELAY_STAGING_ONLY=true
fi
export RELAY_PRODUCTION_IMAGE RELAY_PRODUCTION_VERSION RELAY_PRODUCTION_DOMAIN_STATE RELAY_PRODUCTION_EXTRA_DOMAIN_STATES RELAY_DEPLOY_PRODUCTION RELAY_MANAGE_ENVIRONMENT
export RELAY_DEPLOY_STAGING RELAY_STAGING_ONLY RELAY_STAGING_DOMAIN_STATE RELAY_STAGING_EXTRA_DOMAIN_STATES

# What may change: names that are path segments of a changed resource's id (a role assignment, certificate or diagnostic
# setting sits under the resource it belongs to).
names() { jq -c '[.name, .identityName, .keyVaultName, .blobStorageName, .rosterStorageName, .feedbackReaderIdentityName]
  + (([.customDomain] + (.extraCustomDomains // [])) | map(select(. != null and . != "") | "mc-" + gsub("\\."; "-")))
  | map(select(. != null and . != ""))' "$work/$1.json"; }
allowed=$(names staging)
if [ "$target" = production ]; then
  shared=$(jq -nc --arg e "$RELAY_ENVIRONMENT_NAME" --arg l "${RELAY_LOG_ANALYTICS_NAME:-$(param logAnalyticsName | jq -r .)}" \
    --argjson r "$(param registryName)" --argjson a "$(param appInsightsName)" '[$e, $l, $r, $a]')
  allowed=$(jq -nc --argjson s "$allowed" --argjson p "$(names production)" --argjson x "$shared" '$s + $p + $x')
fi
allowed=$(jq -c 'map(ascii_downcase)' <<< "$allowed")
# The target's own identities: a role assignment of one of them may sit under a shared resource (staging's pull on the registry).
identities() { jq -c '[.identityName, .feedbackReaderIdentityName] | map(select(. != null and . != ""))' "$work/$1.json"; }
owned=$(identities staging)
if [ "$target" = production ]; then owned=$(jq -nc --argjson s "$owned" --argjson p "$(identities production)" '$s + $p'); fi
owned=$(jq -c 'map(ascii_downcase)' <<< "$owned")
# Their live principals (an identity that doesn't exist yet has none, and so no role assignment to re-state).
principals=$(for n in $(jq -r '.[]' <<< "$owned"); do
  az identity show -g "$RESOURCE_GROUP" -n "$n" --query principalId -o tsv 2>/dev/null || true
done | jq -R -s -c 'split("\n") | map(rtrimstr("\r") | ascii_downcase | select(. != ""))')

az deployment group what-if -g "$RESOURCE_GROUP" -f "$template" -p "$params" --result-format FullResourcePayloads --no-pretty-print -o json \
  > "$work/what-if.json" || fail "the what-if failed"
# A Modify counts only if some leaf property really changes: what-if marks its own noise NoEffect.
# A role assignment can't change principal or role in place (RoleAssignmentUpdateNotPermitted), so a Modify of one whose live
# principal is one of the target's own identities', with the same role and the same condition (dropping or changing one could
# widen it), can't grant anyone anything new; a Create or a foreign principal stays DENY. An id what-if couldn't resolve
# ([extensionResourceId('<scope>', ...)]) is judged by its scope.
jq -r --argjson allowed "$allowed" --argjson principals "$principals" '
  def ours: .changeType == "Modify" and (.resourceId | ascii_downcase | test("/providers/microsoft.authorization/roleassignments/[^/]+$"))
      and ((.before.properties.principalId // "" | ascii_downcase) as $p | $p != "" and ($principals | index($p)))
      and ((.before.properties.roleDefinitionId // "" | ascii_downcase | split("/") | last)
           == (.after.properties.roleDefinitionId // "-" | ascii_downcase | split("/") | last))
      and ((.before.properties.condition // null) == (.after.properties.condition // null))
      and ((.before.properties.conditionVersion // null) == (.after.properties.conditionVersion // null));
  def segments: .resourceId | (capture("^\\[extensionResourceId\\(\u0027(?<s>[^\u0027]+)\u0027") // {s: .}).s | ascii_downcase | split("/");
  def real: if .changeType == "Modify" then ([.delta[]? | .. | objects | select(has("propertyChangeType") and ((.children // []) | length) == 0)
              | .propertyChangeType] | any(. != "NoEffect"))
            else (.changeType != "NoChange" and .changeType != "Ignore") end;
  (if (.status // "") != "Succeeded" then "DENY\tstatus \(.status // "none")\t-" else empty end),
  (.changes[]? | select(real) | segments as $segments
    | (if .changeType != "Delete" and (any($segments[]; . as $s | $allowed | index($s)) or ours) then "ok" else "DENY" end) + "\t" + .changeType + "\t" + .resourceId)
' "$work/what-if.json" > "$work/changes.tsv" || fail "couldn't read the what-if"

{
  echo "### Infra what-if: $target"
  if [ -s "$work/changes.tsv" ]; then
    echo "| | Change | Resource |"; echo "|---|---|---|"
    while IFS=$'\t' read -r verdict change id; do echo "| $verdict | $change | \`$id\` |"; done < "$work/changes.tsv"
  else
    echo "No changes."
  fi
} >> "$summary"
while IFS=$'\t' read -r verdict change id; do echo "$verdict $change $id"; done < "$work/changes.tsv"
if grep -q '^DENY' "$work/changes.tsv"; then
  fail "the what-if would change something outside $target's expected resources, or delete something (DENY above); nothing was applied"
fi
[ "$mode" = apply ] || exit 0

az deployment group create -g "$RESOURCE_GROUP" -n "infra-ci-$target-${GITHUB_RUN_ID:-local}" -f "$template" -p "$params" -o none \
  || fail "the deployment failed"
echo "applied $target" | tee -a "$summary"
