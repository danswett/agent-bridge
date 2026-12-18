// One relay app's machine roster (docs/protocol/roster.md): a small JSON blob per account
// listing its hosts and when each was last seen, so a device can show a machine that is
// offline and a person can forget one that is gone. Kept apart from the blob store, whose
// lifecycle rule deletes every blob a day after it is written.
//
// Reachable by the app's managed identity alone, with Storage Blob Data Contributor on the
// one container: no key exists anywhere (shared key access is off), no SAS is signed (no
// delegator role), and no browser reaches it (no CORS). Blob names are an HMAC of the account
// id under a key only the relay holds, so a name says nothing about whose roster it is.

@description('Azure region.')
param location string

@description('Storage account name: globally unique, 3-24 lowercase letters and digits.')
param name string

@description('Principal id of the relay app\'s managed identity.')
param relayPrincipalId string

@description('Create the role seat table (roleSeatsV1) and give the relay read and write on it alone.')
param roleSeats bool = false

@description('Create the review record table (reviewRecordsV1) and give the relay read and write on it alone.')
param reviewRecords bool = false

@description('Tags for every resource.')
param tags object

var container = 'roster'
var devicesContainer = 'devices'
var seatTable = 'roleseats'
var reviewTable = 'reviewrecords'
var tablesOn = roleSeats || reviewRecords

var roles = {
  // Read, write and delete blobs: given on the one container only.
  blobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  // Read, write and delete entities: given on the seat table only.
  tableDataContributor: '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'
}

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: name
  location: location
  tags: tags
  // LRS, Hot: a few KiB per account, rewritten every few minutes while a host is online. Losing
  // it loses only "last seen" for offline machines; online ones are listed again as they connect.
  sku: { name: 'Standard_LRS' }
  kind: 'StorageV2'
  properties: {
    accessTier: 'Hot'
    allowSharedKeyAccess: false
    defaultToOAuthAuthentication: true
    allowBlobPublicAccess: false
    allowCrossTenantReplication: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    publicNetworkAccess: 'Enabled'
    encryption: {
      keySource: 'Microsoft.Storage'
      services: { blob: { enabled: true, keyType: 'Account' } }
    }
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: account
  name: 'default'
  properties: {
    // The signed device roster lives in a container of its own, but under this blob service, so
    // soft delete keeps a deleted or overwritten blob (the trust log included) for 14 days.
    deleteRetentionPolicy: { enabled: true, days: 14 }
    containerDeleteRetentionPolicy: { enabled: true, days: 14 }
    isVersioningEnabled: false
    changeFeed: { enabled: false }
    // Only the relay reads and writes here; no browser does.
    cors: { corsRules: [] }
  }
}

resource roster 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: container
  properties: { publicAccess: 'None' }
}

// The signed device roster (docs/protocol/devices.md) is in a container of its own, outside the
// lifecycle rule below: it is what an account's trust rests on, not a last-seen list.
resource devices 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: devicesContainer
  properties: { publicAccess: 'None' }
}

// An online host's roster is rewritten every ten minutes, so only an account none of whose
// hosts has connected for half a year is ever old enough to go: its list of offline machines
// goes with it, and comes back as they connect. Also what clears a smoke test's throwaway
// accounts. Lifecycle runs once a day.
// Only machine rosters (roster/v1/) and hourly stats (roster/stats/) are matched: the account
// records (records/...) must never age out, as reads do not refresh a blob's age.
resource lifecycle 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: account
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          name: 'delete-untouched-for-180-days'
          enabled: true
          type: 'Lifecycle'
          definition: {
            filters: { blobTypes: ['blockBlob'], prefixMatch: ['roster/v1/', 'roster/stats/'] }
            actions: { baseBlob: { delete: { daysAfterModificationGreaterThan: 180 } } }
          }
        }
      ]
    }
  }
}

resource dataAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(roster.id, relayPrincipalId, roles.blobDataContributor)
  scope: roster
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.blobDataContributor)
    principalId: relayPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource devicesAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(devices.id, relayPrincipalId, roles.blobDataContributor)
  scope: devices
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.blobDataContributor)
    principalId: relayPrincipalId
    principalType: 'ServicePrincipal'
  }
}

// Role seats (src/AgentBridge.Relay/TableRoleSeatStore.cs): one small row per seat plus a fence row per account, under a
// partition that is an HMAC of the account id, rewritten in entity-group transactions. The relay never creates the table.
resource tableService 'Microsoft.Storage/storageAccounts/tableServices@2023-05-01' = if (tablesOn) {
  parent: account
  name: 'default'
  properties: {
    cors: { corsRules: [] }
  }
}

resource seats 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' = if (roleSeats) {
  parent: tableService
  name: seatTable
}

resource seatsAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (roleSeats) {
  name: guid(seats.id, relayPrincipalId, roles.tableDataContributor)
  scope: seats
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.tableDataContributor)
    principalId: relayPrincipalId
    principalType: 'ServicePrincipal'
  }
}

// Review records (src/AgentBridge.Relay/TableReviewRecordStore.cs): a row per repository, pull request, head and family, plus
// webhook delivery and review-needed rows, under the same HMAC partition and fence as the seats. The relay never creates it.
resource reviews 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' = if (reviewRecords) {
  parent: tableService
  name: reviewTable
}

resource reviewsAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (reviewRecords) {
  name: guid(reviews.id, relayPrincipalId, roles.tableDataContributor)
  scope: reviews
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.tableDataContributor)
    principalId: relayPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output accountUrl string = account.properties.primaryEndpoints.blob
output container string = container
output tableEndpoint string = tablesOn ? account.properties.primaryEndpoints.table : ''
output seatTable string = roleSeats ? seatTable : ''
output reviewTable string = reviewRecords ? reviewTable : ''
