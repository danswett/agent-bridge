// One relay app of a stamp (design §5.8): its identity, its Key Vault, and the Container App.
// Production and staging are two instances of this module, each with its own identity and
// vault, so staging can never read production's signing keys.

@description('Azure region.')
param location string

@description('Container Apps environment the app runs in.')
param environmentId string

@description('Log Analytics workspace for this vault\'s audit logs, including before the app deploys.')
param workspaceId string

@description('The stamp\'s registry; the app pulls with its own identity.')
param registryName string

@description('Settings for this app.')
param app appConfig

@description('Deploy the Container App itself. False on the first pass, which creates the identity, vault and role assignments the app needs before its first revision can start.')
param deployApp bool

@description('GitHub App (device flow) client id.')
param githubClientId string

@description('Web origins allowed to call the sign-in API and open sockets: the PWA.')
param allowedOrigins array

@description('Object id of the CI service principal that rolls this app\'s image (empty: none).')
param deployerPrincipalId string = ''

@description('Grant the deployer read access to this app\'s vault (the staging smoke test mints a token with the staging token key).')
param deployerReadsSecrets bool = false

@description('Object id of the person running infra/deploy.ps1, who seeds the vault\'s secrets (empty: none).')
param operatorPrincipalId string = ''

@description('Workload profile to run on, in an environment that has them (empty: none).')
param workloadProfileName string = ''

@description('Where the app\'s custom domain (app.customDomain) stands: none (no DNS yet), added (hostname on the app, no certificate; DNS proves ownership) or bound (managed certificate, SNI). infra/deploy.ps1 works it out and steps it forward.')
@allowed(['none', 'added', 'bound'])
param domainState string = 'none'

@description('The same steps for app.extraCustomDomains, by position. Each hostname moves on its own, so a name still waiting for DNS never touches one that is already bound.')
param extraDomainStates string[] = []

@description('Create this app\'s blob store (app.blobStorageName) and point the relay at it. Production\'s waits for the cutover flag, like the app itself, so a staging deploy never touches it.')
param deployBlobStore bool = false

@description('Create this app\'s machine roster store (app.rosterStorageName) and point the relay at it. Production\'s waits for the cutover flag, as the blob store\'s does.')
param deployRosterStore bool = false

@description('Application Insights connection string for the relay\'s metrics export (#569). Empty: the setting is left out and nothing is exported. An ingestion key only: it can send telemetry, not read it.')
param appInsightsConnectionString string = ''

@description('Tags for every resource.')
param tags object

import { appConfig } from 'types.bicep'

var roles = {
  acrPull: '7f951dda-4ed3-4680-a7ca-43fe172d538d'
  keyVaultSecretsUser: '4633458b-17de-408a-b874-0445c86b69e6'
  keyVaultSecretsOfficer: 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7'
  contributor: 'b24988ac-6180-42a0-ab88-20f7382dd24c'
  managedIdentityOperator: 'f1a07417-d97a-45cb-824c-7a7467783830'
}

var customDomain = app.?customDomain ?? ''
var blobStorageName = app.?blobStorageName ?? ''
var blobsOn = deployBlobStore && !empty(blobStorageName)
var rosterStorageName = app.?rosterStorageName ?? ''
var rosterOn = deployRosterStore && !empty(rosterStorageName)
var seatsOn = rosterOn && (app.?roleSeats ?? false)
// Review records need the seats (the account kill is the seat fence); the webhook needs review records to write to.
var reviewsOn = seatsOn && (app.?reviewRecords ?? false)
var webhookOn = reviewsOn && (app.?githubWebhook ?? false)
var webhookInstallations = app.?githubWebhookInstallations ?? ''
var domainOn = !empty(customDomain) && domainState != 'none'
var environmentName = last(split(environmentId, '/'))
var certificateName = 'mc-${replace(customDomain, '.', '-')}'
var extraDomains = app.?extraCustomDomains ?? []
var extraStates = [for (d, i) in extraDomains: i < length(extraDomainStates) ? extraDomainStates[i] : 'none']

var extraCandidates = [for (d, i) in extraDomains: {
  name: d
  on: extraStates[i] == 'added' || extraStates[i] == 'bound'
  bindingType: extraStates[i] == 'bound' ? 'SniEnabled' : 'Disabled'
  certificateId: extraStates[i] == 'bound' ? '${environmentId}/managedCertificates/mc-${replace(d, '.', '-')}' : null
}]
var extraBindings = map(filter(extraCandidates, b => b.on), b => { name: b.name, bindingType: b.bindingType, certificateId: b.certificateId })

resource environment 'Microsoft.App/managedEnvironments@2025-01-01' existing = {
  name: environmentName
}

// Azure-managed (free, renewed by the platform while the CNAME stays in place). It can only be
// issued once the hostname is on the app, hence the added step before this one.
resource certificate 'Microsoft.App/managedEnvironments/managedCertificates@2025-01-01' = if (deployApp && domainOn && domainState == 'bound') {
  parent: environment
  name: certificateName
  location: location
  tags: tags
  properties: {
    subjectName: customDomain
    domainControlValidation: 'CNAME'
  }
}

resource extraCertificates 'Microsoft.App/managedEnvironments/managedCertificates@2025-01-01' = [for (d, i) in extraDomains: if (deployApp && extraStates[i] == 'bound') {
  parent: environment
  name: 'mc-${replace(d, '.', '-')}'
  location: location
  tags: tags
  properties: {
    subjectName: d
    domainControlValidation: 'CNAME'
  }
}]

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: registryName
}

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: app.identityName
  location: location
  tags: tags
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: app.keyVaultName
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
    // Purge protection is irreversible and pins the vault name for 90 days after a delete;
    // turn it on (infra/README) once the subscription is permanent.
    enablePurgeProtection: app.?purgeProtection == true ? true : null
    publicNetworkAccess: 'Enabled'
  }
}

resource vaultAudit 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'audit-to-workspace'
  scope: vault
  properties: {
    workspaceId: workspaceId
    logs: [
      {
        categoryGroup: 'audit'
        enabled: true
      }
    ]
  }
}

resource pull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, identity.id, roles.acrPull)
  scope: registry
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.acrPull)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource readSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, identity.id, roles.keyVaultSecretsUser)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsUser)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource deployerSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(deployerPrincipalId) && deployerReadsSecrets) {
  name: guid(vault.id, deployerPrincipalId, roles.keyVaultSecretsUser)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsUser)
    principalId: deployerPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource operatorSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(operatorPrincipalId)) {
  name: guid(vault.id, operatorPrincipalId, roles.keyVaultSecretsOfficer)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsOfficer)
    principalId: operatorPrincipalId
    principalType: 'User'
  }
}

// The deployer may assign this identity (an image roll re-submits the app with it), and
// nothing else in the resource group.
resource deployerIdentity 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(deployerPrincipalId)) {
  name: guid(identity.id, deployerPrincipalId, roles.managedIdentityOperator)
  scope: identity
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.managedIdentityOperator)
    principalId: deployerPrincipalId
    principalType: 'ServicePrincipal'
  }
}

var secretRefs = concat(
  [
    { name: 'token-key', keyVaultUrl: '${vault.properties.vaultUri}secrets/token-key', identity: identity.id }
    { name: 'vapid-key', keyVaultUrl: '${vault.properties.vaultUri}secrets/vapid-key', identity: identity.id }
  ],
  app.?githubClientSecret == true
    ? [{ name: 'github-client-secret', keyVaultUrl: '${vault.properties.vaultUri}secrets/github-client-secret', identity: identity.id }]
    : [],
  webhookOn
    ? [{ name: 'github-webhook-secret', keyVaultUrl: '${vault.properties.vaultUri}secrets/github-webhook-secret', identity: identity.id }]
    : []
)

var originEnv = [for (o, i) in allowedOrigins: { name: 'Relay__AllowedOrigins__${i}', value: o }]

// Before the app, so its identity's storage roles exist when its first revision starts.
module blobStore 'blob-store.bicep' = if (blobsOn) {
  name: '${app.name}-blobs'
  params: {
    location: location
    name: blobStorageName
    relayPrincipalId: identity.properties.principalId
    feedbackReaderIdentityName: app.?feedbackReaderIdentityName ?? ''
    feedbackRetentionLocked: app.?feedbackRetentionLocked ?? false
    feedbackAccessName: app.?feedbackAccessName ?? ''
    allowedOrigins: allowedOrigins
    tags: tags
  }
}

// Ids and a URL, no secret: the relay signs in as its identity (Blobs.cs).
var blobEnv = blobsOn
  ? [
      { name: 'Relay__Blobs__Backend', value: 'azure' }
      { name: 'Relay__Blobs__AccountUrl', value: blobStore!.outputs.accountUrl }
      { name: 'Relay__Blobs__Container', value: blobStore!.outputs.container }
      { name: 'Relay__Blobs__ManagedIdentityClientId', value: identity.properties.clientId }
      { name: 'Relay__Feedback__Backend', value: 'azure' }
      { name: 'Relay__Feedback__AccountUrl', value: blobStore!.outputs.accountUrl }
      { name: 'Relay__Feedback__Container', value: blobStore!.outputs.feedbackContainer }
      { name: 'Relay__Feedback__ManagedIdentityClientId', value: identity.properties.clientId }
    ]
  : []

// Before the app too, for the same reason.
module rosterStore 'roster-store.bicep' = if (rosterOn) {
  name: '${app.name}-roster'
  params: {
    location: location
    name: rosterStorageName
    relayPrincipalId: identity.properties.principalId
    roleSeats: seatsOn
    reviewRecords: reviewsOn
    tags: tags
  }
}

// Ids and a URL, no secret, as for the blob store (Roster.cs).
var rosterEnv = rosterOn
  ? [
      { name: 'Relay__Roster__Backend', value: 'azure' }
      { name: 'Relay__Roster__AccountUrl', value: rosterStore!.outputs.accountUrl }
      { name: 'Relay__Roster__Container', value: rosterStore!.outputs.container }
      { name: 'Relay__Roster__ManagedIdentityClientId', value: identity.properties.clientId }
    ]
  : []

// Role seats (RoleSeatBackend.cs): the relay refuses to start with these on and no token key, which it always has here.
var seatEnv = seatsOn
  ? [
      { name: 'Relay__RoleSeats__Enabled', value: 'true' }
      { name: 'Relay__RoleSeats__TableEndpoint', value: rosterStore!.outputs.tableEndpoint }
      { name: 'Relay__RoleSeats__TableName', value: rosterStore!.outputs.seatTable }
      { name: 'Relay__RoleSeats__ManagedIdentityClientId', value: identity.properties.clientId }
    ]
  : []

// Review records and the GitHub webhook (docs/relay-deploy.md "Review records"): ids, a URL and a Key Vault reference, never a value.
var reviewEnv = concat(
  reviewsOn
    ? [
        { name: 'Relay__ReviewRecords__Enabled', value: 'true' }
        { name: 'Relay__ReviewRecords__TableEndpoint', value: rosterStore!.outputs.tableEndpoint }
        { name: 'Relay__ReviewRecords__TableName', value: rosterStore!.outputs.reviewTable }
        { name: 'Relay__ReviewRecords__ManagedIdentityClientId', value: identity.properties.clientId }
      ]
    : [],
  webhookOn ? [{ name: 'Relay__GitHubWebhook__Secret', secretRef: 'github-webhook-secret' }] : [],
  webhookOn && !empty(webhookInstallations) ? [{ name: 'Relay__GitHubWebhook__Installations', value: webhookInstallations }] : []
)

resource relay 'Microsoft.App/containerApps@2025-01-01' = if (deployApp) {
  name: app.name
  location: location
  // The production job in relay.yml refuses an app without this tag: rolling a new image
  // onto an app infra/ has not adopted would skip its secrets and probes.
  tags: union(tags, { 'agent-bridge-managed': 'infra' })
  identity: {
    // Production keeps the system identity it was created with, so the adoption removes nothing
    // an earlier revision (the rollback target) might rely on.
    type: app.?keepSystemIdentity == true ? 'SystemAssigned,UserAssigned' : 'UserAssigned'
    userAssignedIdentities: { '${identity.id}': {} }
  }
  properties: {
    environmentId: environmentId
    workloadProfileName: empty(workloadProfileName) ? null : workloadProfileName
    configuration: {
      // One revision at a time: presence is in memory, so two live revisions would split an
      // account's devices between them (design §5.8; see docs/relay-deploy.md).
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        traffic: [{ latestRevision: true, weight: 100 }]
        customDomains: concat(
          domainOn
            ? [
                {
                  name: customDomain
                  bindingType: domainState == 'bound' ? 'SniEnabled' : 'Disabled'
                  certificateId: domainState == 'bound' ? certificate.id : null
                }
              ]
            : [],
          extraBindings
        )
      }
      registries: [{ server: registry.properties.loginServer, identity: identity.id }]
      secrets: secretRefs
    }
    template: {
      // The relay sends every device 1012 at SIGTERM and stops within 20 s (RelayApp).
      terminationGracePeriodSeconds: 30
      containers: [
        {
          name: 'relay'
          image: app.image
          resources: { cpu: json(app.cpu), memory: app.memory }
          env: concat(
            [
              { name: 'Relay__GitHubClientId', value: githubClientId }
              { name: 'Relay__TokenKey', secretRef: 'token-key' }
              { name: 'Relay__VapidPrivateKey', secretRef: 'vapid-key' }
              { name: 'Relay__Version', value: app.version }
              { name: 'Logging__Console__FormatterName', value: 'json' }
            ],
            app.?githubClientSecret == true ? [{ name: 'Relay__GitHubClientSecret', secretRef: 'github-client-secret' }] : [],
            empty(appInsightsConnectionString) ? [] : [{ name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsightsConnectionString }],
            originEnv,
            blobEnv,
            rosterEnv,
            seatEnv,
            reviewEnv
          )
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/healthz', port: 8080 }
              periodSeconds: 2
              failureThreshold: 30
              timeoutSeconds: 2
            }
            {
              type: 'Liveness'
              httpGet: { path: '/healthz', port: 8080 }
              periodSeconds: 10
              failureThreshold: 3
              timeoutSeconds: 3
            }
            {
              // Fails once the relay starts draining, so ingress stops sending it new sockets.
              type: 'Readiness'
              httpGet: { path: '/readyz', port: 8080 }
              periodSeconds: 5
              failureThreshold: 3
              successThreshold: 1
              timeoutSeconds: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: app.minReplicas
        maxReplicas: app.maxReplicas
      }
    }
  }
  dependsOn: [pull, readSecrets, extraCertificates]
}

resource deployerApp 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployApp && !empty(deployerPrincipalId)) {
  name: guid(resourceId('Microsoft.App/containerApps', app.name), deployerPrincipalId, roles.contributor)
  scope: relay
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.contributor)
    principalId: deployerPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output fqdn string = deployApp ? relay!.properties.configuration.ingress.fqdn : ''
output customDomain string = customDomain
output extraCustomDomains array = extraDomains
output identityPrincipalId string = identity.properties.principalId
output vaultName string = vault.name
output blobAccountUrl string = blobsOn ? blobStore!.outputs.accountUrl : ''
output rosterAccountUrl string = rosterOn ? rosterStore!.outputs.accountUrl : ''
