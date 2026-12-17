@export()
@description('One relay app in a stamp.')
type appConfig = {
  @description('Container App name; its FQDN derives from it, so production keeps the live name.')
  name: string
  @description('Full image reference. infra/deploy.ps1 passes what is running now, so a stamp deploy never rolls an image; relay.yml does that.')
  image: string
  @description('Build the image came from (the commit SHA), reported by /healthz.')
  version: string
  identityName: string
  @description('Globally unique, 3-24 characters.')
  keyVaultName: string
  minReplicas: int
  @description('1 until relay homes/forwarding (design §5.8) exist: presence is in memory, so a second replica would split accounts.')
  @maxValue(1)
  maxReplicas: int
  @description('vCPU as a string, for example \'0.25\'.')
  cpu: string
  @description('Memory, for example \'0.5Gi\' (twice the vCPU on consumption).')
  memory: string
  @description('The vault holds github-client-secret: the relay then revokes each GitHub token as soon as sign-in has read the account id.')
  githubClientSecret: bool?
  purgeProtection: bool?
  @description('Public hostname served with an Azure-managed certificate, such as relay.bad-duck.com. Needs a CNAME to the app\'s FQDN and a TXT asuid.<host> with the environment\'s verification id; deploy.ps1 prints both.')
  customDomain: string?
  @description('More hostnames served directly by the same app, each with its own managed certificate (e.g. a new name while the old one keeps working). Their steps are the aligned states in the module parameter extraDomainStates.')
  extraCustomDomains: string[]?
  @description('Keep a system-assigned identity alongside the app\'s own (production, which was created with one).')
  keepSystemIdentity: bool?
  @description('Storage account for this app\'s blob store (modules/blob-store.bicep): globally unique, 3-24 lowercase letters and digits. Unset: no blob store, and devices keep files under 256 KiB.')
  blobStorageName: string?
  @description('Storage account for this app\'s machine roster (modules/roster-store.bicep): globally unique, 3-24 lowercase letters and digits. Unset: the relay keeps the roster in memory, and a restart forgets every offline machine.')
  rosterStorageName: string?
  @description('Serve role seats (roleSeatsV1) from a roleseats table in this app\'s roster storage account (needs rosterStorageName). Unset or false: no table, and the relay neither advertises nor answers seat messages.')
  roleSeats: bool?
  @description('Keep durable review records (reviewRecordsV1, docs/design/review-records.md) in a reviewrecords table in the roster storage account (needs roleSeats: the account kill is the seat fence). Unset or false: no table, and the relay neither advertises nor answers review messages.')
  reviewRecords: bool?
  @description('The vault holds github-webhook-secret (generated there by the SRE): the relay verifies GitHub App webhook deliveries with it (POST /v1/github/webhook; needs reviewRecords). Set only after the secret exists, or the revision cannot start.')
  githubWebhook: bool?
  @description('Relay:GitHubWebhook:Installations, "installationId:owner/name=accountId" entries separated by ";" (ids, no secret). Unset: every delivery is acknowledged and dropped.')
  githubWebhookInstallations: string?
  @description('Name of a user-assigned identity that may only READ this app\'s feedback container (Storage Blob Data Reader, no condition). Unset: none. Staging only for now; docs/relay-deploy.md says how the inbox gets a token as it.')
  feedbackReaderIdentityName: string?
  @description('True once this app\'s feedback retention policy is locked: the deploy no longer PUTs it (a locked policy refuses even an identical one). Unset: false, the template creates and keeps the policy (#7446).')
  feedbackRetentionLocked: bool?
  @description('Name of an existing assignment of the relay\'s create-only feedback role, to adopt instead of the template\'s computed name (#7446). Unset: the computed name.')
  feedbackAccessName: string?
}
