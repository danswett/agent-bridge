#!/usr/bin/env bash
# infra/ci-apply.sh against a stand-in az: nothing here signs in to or changes Azure. Run by relay.yml's infra job.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/bin"
rg=/subscriptions/s/resourceGroups/rg/providers

# The stand-in answers each read from the files below and records what-if's inputs and every deployment.
cat > "$work/bin/az" <<'EOF'
#!/usr/bin/env bash
case "$*" in
  "config set"*) ;;
  "bicep build-params"*) cat "$AZ_DIR/params.json" ;;
  "containerapp list"*)
    name=$(sed -E "s/.*name=='([^']+)'.*/\1/" <<< "$*")
    if [ "$name" = "${AZ_MISSING:-}" ]; then echo null; else cat "$AZ_DIR/$name.json"; fi ;;
  "containerapp env show"*) echo '{"name":"cae-live","resourceGroup":"rg","properties":{"appLogsConfiguration":{"logAnalyticsConfiguration":{"customerId":"c1"}}}}' ;;
  "monitor log-analytics workspace list"*) echo log-live ;;
  "identity show"*)
    name=$(sed -E 's/.* -n ([^ ]+).*/\1/' <<< "$*")
    case "$name" in id-stg) echo P-STG ;; id-prod) echo p-prod ;; *) echo "ResourceNotFound $name" >&2; exit 3 ;; esac ;;
  "containerapp env certificate list"*)
    domain=$(sed -E "s/.*subjectName=='([^']+)'.*/\1/" <<< "$*")
    if [ "$domain" = "${AZ_UNBOUND:-}" ]; then echo Pending; else echo Succeeded; fi ;;
  "deployment group what-if"*)
    echo "what-if apps=$RELAY_DEPLOY_APPS staging-app=$RELAY_DEPLOY_STAGING staging-only=$RELAY_STAGING_ONLY production=$RELAY_DEPLOY_PRODUCTION manage=$RELAY_MANAGE_ENVIRONMENT env=$RELAY_ENVIRONMENT_NAME logs=$RELAY_LOG_ANALYTICS_NAME staging=$RELAY_STAGING_IMAGE@$RELAY_STAGING_VERSION:$RELAY_STAGING_DOMAIN_STATE production=$RELAY_PRODUCTION_IMAGE@$RELAY_PRODUCTION_VERSION:$RELAY_PRODUCTION_DOMAIN_STATE/$RELAY_PRODUCTION_EXTRA_DOMAIN_STATES deployers=$RELAY_STAGING_DEPLOYER$RELAY_PRODUCTION_DEPLOYER$RELAY_OPERATOR$RELAY_ALERT_EMAIL" >> "$AZ_LOG"
    cat "$AZ_DIR/what-if.json" ;;
  "deployment group create"*) echo "create $*" >> "$AZ_LOG" ;;
  *) echo "unexpected az $*" >&2; exit 1 ;;
esac
EOF
chmod +x "$work/bin/az"
export PATH="$work/bin:$PATH" AZ_DIR="$work" AZ_LOG="$work/az.log" SUBSCRIPTION=s RESOURCE_GROUP=rg GITHUB_RUN_ID=7

jq -n '{parametersJson: ({parameters: {
  staging: {value: {name: "app-stg", identityName: "id-stg", keyVaultName: "kv-stg", blobStorageName: "blobstg", rosterStorageName: "rosterstg",
    feedbackReaderIdentityName: "id-reader-stg", customDomain: "relay-staging.example.com"}},
  production: {value: {name: "app-prod", identityName: "id-prod", keyVaultName: "kv-prod", blobStorageName: "blobprod", rosterStorageName: "rosterprod",
    customDomain: "relay.example.com", extraCustomDomains: ["relay.example.org"]}},
  registryName: {value: "reg"}, appInsightsName: {value: "appi"}, logAnalyticsName: {value: "log-default"}}} | tojson)}' > "$work/params.json"
app() { jq -n --arg i "$2" --arg v "$3" '{properties: {managedEnvironmentId: "/env/cae-live", template: {containers: [{image: $i, env: [{name: "Relay__Version", value: $v}]}]}}}' > "$work/$1.json"; }
app app-stg reg.azurecr.io/relay@sha256:s1 v-stg
app app-prod reg.azurecr.io/relay@sha256:p1 v-prod

# what_if <change>... : each change is "<type> <resource id>"; a Modify is real unless its type ends in :noise.
what_if() {
  printf '%s\n' "$@" | jq -R -s '{status: "Succeeded", changes: [split("\n")[] | select(. != "") | split(" ") as [$t, $id]
    | {changeType: ($t | sub(":noise$"; "")), resourceId: $id}
      + (if $t == "Modify" then {delta: [{path: "properties.x", propertyChangeType: "Modify"}]}
         elif $t == "Modify:noise" then {delta: [{path: "properties", propertyChangeType: "Modify", children: [{path: "y", propertyChangeType: "NoEffect"}]}]}
         else {} end)]}' > "$work/what-if.json"
}

failures=0
# run <name> <expected exit> <target> <mode>
run() {
  local name="$1" want="$2" code=0
  : > "$AZ_LOG"
  GITHUB_STEP_SUMMARY="$work/summary" "$here/ci-apply.sh" "$3" "$4" > "$work/out" 2>&1 || code=$?
  if [ "$code" -ne "$want" ]; then
    echo "FAIL: $name (exit $code, wanted $want)"; cat "$work/out"; failures=$((failures + 1))
  else
    echo "ok: $name"
  fi
}
logged() { if ! grep -qF -- "$2" "$AZ_LOG"; then echo "FAIL: $1 (no '$2' in the az log)"; cat "$AZ_LOG"; failures=$((failures + 1)); fi; }
not_logged() { if grep -qF -- "$2" "$AZ_LOG"; then echo "FAIL: $1 ('$2' in the az log)"; failures=$((failures + 1)); fi; }

what_if "Modify $rg/Microsoft.App/containerApps/app-stg" "Create $rg/Microsoft.Storage/storageAccounts/rosterstg/tableServices/default/tables/roleseats" \
  "Create $rg/Microsoft.Storage/storageAccounts/rosterstg/tableServices/default/tables/roleseats/providers/Microsoft.Authorization/roleAssignments/g1" \
  "NoChange $rg/Microsoft.ContainerRegistry/registries/reg" "Ignore $rg/Microsoft.Authorization/roleAssignments/old" \
  "Modify:noise $rg/Microsoft.OperationalInsights/workspaces/log-live"
run "staging's own changes pass the what-if" 0 staging what-if
not_logged "a what-if deploys nothing" "create "
logged "staging re-states its running image and leaves production and the environment alone" \
  "what-if apps=true staging-app=true staging-only=true production=false manage=false env=cae-live logs=log-live staging=reg.azurecr.io/relay@sha256:s1@v-stg:bound production=@:none/ deployers="
run "and apply deploys them" 0 staging apply
logged "under a name for the run" "create deployment group create -g rg -n infra-ci-staging-7"

what_if "Modify $rg/Microsoft.ContainerRegistry/registries/reg"
run "a shared resource changing on a staging run fails" 1 staging apply
not_logged "and nothing is deployed" "create "
run "but passes on production's run" 0 production what-if
logged "which re-states production's image, manages the environment and leaves the staging app to staging's run" \
  "staging-app=false staging-only=false production=true manage=true env=cae-live logs=log-live staging=reg.azurecr.io/relay@sha256:s1@v-stg:none production=reg.azurecr.io/relay@sha256:p1@v-prod:bound/bound"

what_if "Modify $rg/Microsoft.App/containerApps/app-prod"
run "a production change fails a staging run" 1 staging what-if
what_if "Create $rg/Microsoft.Storage/storageAccounts/stranger"
run "a resource outside the stamp fails even production's run" 1 production apply
not_logged "and nothing is deployed" "create "
what_if "Delete $rg/Microsoft.App/containerApps/app-stg"
run "a delete fails, even of staging's own" 1 staging what-if
what_if "Modify:noise $rg/Microsoft.ContainerRegistry/registries/reg"
run "a Modify that is only what-if's noise passes" 0 staging what-if
jq '.status = "Failed"' "$work/what-if.json" > "$work/w" && mv "$work/w" "$work/what-if.json"
run "a what-if that didn't succeed fails" 1 staging what-if

# role <change> <principal> <role>: a pull role assignment under the shared registry, as what-if shows it (the identities'
# live principals come from the stand-in's identity show: id-stg's is P-STG, id-prod's p-prod).
# An optional fourth and fifth argument are the live and the template's condition (each with condition version 2.0).
role() {
  jq -n --arg t "$1" --arg p "$2" --arg r "$3" --arg rg "$rg" --arg cb "${4:-}" --arg ca "${5:-}" '
    def cond($c): if $c == "" then {} else {condition: $c, conditionVersion: "2.0"} end; {status: "Succeeded", changes: [
    {changeType: "NoChange", resourceId: "\($rg)/Microsoft.ManagedIdentity/userAssignedIdentities/id-stg"},
    {changeType: $t, resourceId: "\($rg)/Microsoft.ContainerRegistry/registries/reg/providers/Microsoft.Authorization/roleAssignments/a1",
     before: (if $t == "Create" then null else {properties: ({principalId: $p, roleDefinitionId: "/subscriptions/s/providers/Microsoft.Authorization/roleDefinitions/acrpull"} + cond($cb))} end),
     after: {properties: ({principalId: "[reference(...).principalId]", roleDefinitionId: "/subscriptions/s/providers/Microsoft.Authorization/roleDefinitions/\($r)"} + cond($ca))},
     delta: [{path: "properties.principalId", propertyChangeType: "Modify"}]}]}' > "$work/what-if.json"
}
role Modify p-stg acrpull
run "a re-stated role assignment of staging's own identity under a shared resource passes on staging" 0 staging what-if
role Modify p-prod acrpull
run "but production's identity's fails" 1 staging what-if
run "though production's run may (the registry is one of its shared resources)" 0 production what-if
role Modify p-other acrpull
run "and so does a stranger's" 1 staging what-if
role Modify p-stg owner
run "and a different role" 1 staging what-if
role Create p-stg acrpull
run "and a new one" 1 staging what-if
role Modify p-stg acrpull "@Resource[name] StringEquals 'c1'"
run "and one that drops the live condition (widening it)" 1 staging what-if
role Modify p-stg acrpull "@Resource[name] StringEquals 'c1'" "@Resource[name] StringEquals 'c2'"
run "and one that changes it" 1 staging what-if
role Modify p-stg acrpull "@Resource[name] StringEquals 'c1'" "@Resource[name] StringEquals 'c1'"
run "but an unchanged condition passes" 0 staging what-if
# unresolved <scope>: an assignment whose id what-if couldn't resolve, judged by the scope it names.
unresolved() {
  jq -n --arg id "[extensionResourceId('$1', 'Microsoft.Authorization/roleAssignments', guid('$1', reference('$rg/Microsoft.ManagedIdentity/userAssignedIdentities/id-stg').principalId, 'r'))]" \
    '{status: "Succeeded", changes: [{changeType: "Unsupported", resourceId: $id}]}' > "$work/what-if.json"
}
unresolved "$rg/Microsoft.Storage/storageAccounts/blobstg"
run "an unresolved assignment at staging's own account passes on staging" 0 staging what-if
unresolved "$rg/Microsoft.Storage/storageAccounts/blobprod"
run "but not at production's, though it names staging's identity" 1 staging what-if

what_if
AZ_UNBOUND=relay-staging.example.com run "a custom domain without a bound certificate stops before the what-if" 1 staging what-if
not_logged "before the what-if" "what-if apps"
AZ_UNBOUND=relay.example.org run "production's extra domains are checked on production's run" 1 production what-if
AZ_UNBOUND=relay.example.org run "but not on staging's" 0 staging what-if
AZ_UNBOUND=relay-staging.example.com run "and staging's aren't on production's, which leaves the staging app alone" 0 production what-if
AZ_MISSING=app-stg run "a stamp without staging is deploy.ps1's" 1 staging what-if
run "an unknown target is refused" 2 prod apply

if [ "$failures" -ne 0 ]; then echo "$failures failed"; exit 1; fi
echo "all passed"
