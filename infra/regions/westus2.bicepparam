// West US 2, in the "Visual Studio Enterprise Subscription" (0e38f344-908e-4ff3-88ac-4d499a1f51f8),
// resource group rg-agent-bridge-relay. infra/deploy.ps1 deploys here by default. Production
// is served at relay.bad-duck.com and relay.slipgates.com, both directly (DNS at Cloudflare; see docs/relay-deploy.md).
using '../main.bicep'

param location = 'westus2'
// deploy.ps1 adopts whatever environment and workspace a live production app runs on; these
// names are what a stamp built from nothing gets.
param logAnalyticsName = readEnvironmentVariable('RELAY_LOG_ANALYTICS_NAME', 'log-agent-bridge-relay-wus2')
param environmentName = readEnvironmentVariable('RELAY_ENVIRONMENT_NAME', 'cae-agent-bridge-relay-wus2')
param workloadProfiles = [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
param manageEnvironment = bool(readEnvironmentVariable('RELAY_MANAGE_ENVIRONMENT', 'true'))
param registryName = 'abrelaywus2'
// The "Agent Bridge (dev)" GitHub App, device flow. A client id is public.
param githubClientId = 'Iv23liXL0Mvqs2dckn5U'
// app.slipgates.com is the PWA's new address (#393). The github.io origin stays listed so the
// move can be rolled back and the old address keeps working until it is retired.
param allowedOrigins = ['https://danswett.github.io', 'https://app.slipgates.com']
// Staging only: the throwaway preview site for real-device testing (#1068). Never in allowedOrigins.
param stagingExtraAllowedOrigins = ['https://preview.slipgates.com']

param production = {
  name: 'agent-bridge-relay'
  image: readEnvironmentVariable('RELAY_PRODUCTION_IMAGE', '')
  version: readEnvironmentVariable('RELAY_PRODUCTION_VERSION', '')
  identityName: 'id-agent-bridge-relay'
  keyVaultName: 'kv-abrelay-prod-wus2'
  minReplicas: 1
  maxReplicas: 1
  cpu: '0.25'
  memory: '0.5Gi'
  customDomain: 'relay.bad-duck.com'
  extraCustomDomains: ['relay.slipgates.com']
  blobStorageName: 'abblobprodwus2'
  // Production's 30-day feedback retention is locked: the deploy leaves it alone (#7446).
  feedbackRetentionLocked: true
  // The relay's create-only feedback role was assigned before the template named it: adopt that assignment (#7446).
  feedbackAccessName: 'cef7828f-1393-4b80-a198-0b0e3e26ab50'
  rosterStorageName: 'abrosterprodwus2'
  // Role seats (roleSeatsV1, docs/relay-deploy.md): on in staging since #7123; here only after staging's what-if, deploy and smoke.
  roleSeats: true
}

param staging = {
  name: 'agent-bridge-relay-staging'
  image: readEnvironmentVariable('RELAY_STAGING_IMAGE', '')
  version: readEnvironmentVariable('RELAY_STAGING_VERSION', '')
  identityName: 'id-agent-bridge-relay-staging'
  keyVaultName: 'kv-abrelay-stg-wus2'
  customDomain: 'relay-staging.slipgates.com'
  blobStorageName: 'abblobstgwus2'
  rosterStorageName: 'abrosterstgwus2'
  // Role seats (roleSeatsV1, docs/relay-deploy.md): staging first; production after staging's what-if, deploy and smoke.
  roleSeats: true
  // Review records (reviewRecordsV1, docs/design/review-records.md; needs roleSeats): the reviewrecords table, its table-scoped
  // data role and Relay__ReviewRecords__*. Staging first; production after #7306. Provisioning only: the relay on main does not read
  // these settings until S2b-1 (#7288) ships, and hosts send no review messages until their review settings are on. The GitHub
  // webhook (githubWebhook) is a later step, once its Key Vault secret exists.
  reviewRecords: true
  feedbackReaderIdentityName: 'id-agent-bridge-feedback-reader-staging'
  minReplicas: 0
  maxReplicas: 1
  cpu: '0.25'
  memory: '0.5Gi'
}

param productionDomainState = readEnvironmentVariable('RELAY_PRODUCTION_DOMAIN_STATE', 'none')
param stagingDomainState = readEnvironmentVariable('RELAY_STAGING_DOMAIN_STATE', 'none')
param productionExtraDomainStates = split(readEnvironmentVariable('RELAY_PRODUCTION_EXTRA_DOMAIN_STATES', ''), ',')
param stagingExtraDomainStates = split(readEnvironmentVariable('RELAY_STAGING_EXTRA_DOMAIN_STATES', ''), ',')
param stagingDeployerPrincipalId = readEnvironmentVariable('RELAY_STAGING_DEPLOYER', '')
param productionDeployerPrincipalId = readEnvironmentVariable('RELAY_PRODUCTION_DEPLOYER', '')
param deployApps = bool(readEnvironmentVariable('RELAY_DEPLOY_APPS', 'true'))
param deployProduction = bool(readEnvironmentVariable('RELAY_DEPLOY_PRODUCTION', 'false'))
// infra/ci-apply.sh sets it false for production's apply, which leaves the staging app to staging's own run.
param deployStaging = bool(readEnvironmentVariable('RELAY_DEPLOY_STAGING', 'true'))
// infra/ci-apply.sh sets it true for staging's run, which leaves production and the shared saved searches alone.
param stagingOnly = bool(readEnvironmentVariable('RELAY_STAGING_ONLY', 'false'))

param operatorPrincipalId = readEnvironmentVariable('RELAY_OPERATOR', '')

// Monitoring (modules/monitoring.bicep, ops/alerts.md). The alert address is never in this file:
// deploy.ps1 sets RELAY_ALERT_EMAIL from -AlertEmail or the existing action group.
param alertEmail = readEnvironmentVariable('RELAY_ALERT_EMAIL', '')
param appInsightsName = 'appi-agent-bridge-relay-wus2'
param budgetAmount = 40
// deploy.ps1 sets it: the existing budget's start date, or the first of the current month.
param budgetStartDate = readEnvironmentVariable('RELAY_BUDGET_START', '')
