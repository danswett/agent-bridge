# Beta feedback inbox

The inbox is a separate worker from the relay. The relay's feedback upload is write-only
and carries ciphertext; this worker reads the dedicated private feedback container using
its own identity. It never uses a relay read URL or the relay's identity.

The first slice defines the processing boundary:

- `IEncryptedFeedbackBundleSource` lists and reads bounded encrypted bundles, then records
  completion only after the private record and any public update have succeeded. The
  read-only staging identity cannot delete the retention-protected blobs.
- `IFeedbackEnvelopeDecryptor` and `IFeedbackPrivateKeyProvider` isolate the envelope and
  key custody. Azure Key Vault's EC keys cannot perform v1 X25519 agreement; SRE's proposed
  production design uses a dedicated account with separately protected key material.
- `IFeedbackPrivateStore` is the only destination for decrypted content. Before listing
  or decrypting bundles, the processor requires an explicit confirmation that the
  configured repository is private. A confirmed-public result pauses the worker, and an
  unavailable result is retried; neither permits processing. It must upsert idempotently
  by bundle name and group by fingerprint.
- `IPublicFeedbackIssueStore` receives a separate, validated type that has no free text,
  logs, screenshots, paths, names, session content or decrypted payload. It owns durable
  hourly creation limiting and fingerprint-based create-or-update behavior.

The public tester count remains `unknown`. A key inside client-encrypted feedback is
still client-controlled and forgeable, so the processor does not accept or count it.
Only a future backend-authenticated identity source could safely support that count.

Public error and stage values must match the explicit `PublicErrorTypes` and `PublicStages`
allowlists. Both default to empty, so an unrecognized code stays private until the #738
envelope vocabulary is reviewed and configured. Public versions accept only numeric
components of up to four digits with an optional `alpha`, `beta` or `preview` channel and
numeric suffix. This accommodates workflow build numbers such as `0.1.1108`. Unclassified
decrypted feedback retains its original metadata and private content in the private store
for possible later classification.

Public titles and labels follow #740: `[beta-feedback] <error type> at <stage> (<fp8>)`,
`beta-feedback`, and `fb-kind:<error-type>`. The body is a deterministic rendering of
allowlisted error type and stage, versions, OS, architecture, an `unknown` tester count,
and the fingerprint. The worker is disabled unless explicitly enabled;
`Enabled` is its kill switch, and the default public creation cap is ten per hour.
Adapters must translate retryable I/O failures to `FeedbackInboxTransientException`; the
worker logs them and retries on the next poll without discarding pending bundles.
The private-repository verifier returns `false` only for an explicitly confirmed public
repository, returns `null` when the status is unavailable, and throws
`FeedbackInboxTransientException` for retryable GitHub I/O failures.
Envelope parsers must map malformed/authentication failures to `FeedbackEnvelopeException`;
key-provider outages must use `FeedbackInboxTransientException`, not
`CryptographicException`.

The inbox uses the shared v1 envelope parser to validate the client header, ciphertext
length and canonical zero-padded bucket. The shared decryptor authenticates with X25519, HKDF-SHA-256 and
AES-256-GCM. Both HKDF info and AES-GCM additional authenticated data are the UTF-8 bytes
of `slipgates feedback envelope v1`, followed directly by the ASCII key ID and the 16 raw
bundle ID bytes. This matches the #1068 client at
`69030152bb1bc7a530981f7fd821269819568da2`. It leaves all decrypted client v1 bundles unclassified and private until
their public classification vocabulary has been reviewed. The key provider must keep
keys outside the repository, report an unknown key ID as an envelope failure, and report
temporarily unavailable keys as transient failures.

`AzureFeedbackBlobReader` accepts a container client supplied by the host, lists and reads
only, and bounds downloads to the relay's 8 MiB limit. `FeedbackBlobSource` filters
completed blob names through `IFeedbackProcessedReceipts` instead of deleting blobs.
Receipts must be durable and idempotent, private, and scoped to the container; write one
only after private and public work succeeds. Replays before the receipt must remain safe
through the private and public stores' idempotent upserts.

`FileFeedbackProcessedReceipts` (#6309) is that store: one file per bundle, named by a hash of the
bundle name (it holds no name or content), flushed to disk and renamed into place, under a folder
of the worker's own scoped to the container URI. Recording one that exists is success, and any I/O
failure is `FeedbackInboxTransientException`, so the bundle stays pending for the next poll. The
same folder holds the single-writer lock (`IFeedbackInboxWriterLock`): `FeedbackInboxWorker`, given
it, sweeps only while it alone holds the lock, and a sweep that finds another worker writing is
skipped and retried on the next poll; a disabled worker touches neither. The container's folder is created private to the
worker's identity (owner-only on Unix; a protected, owner-only ACL on Windows), and one that already
exists is checked to be just as private before any receipt in it is trusted: otherwise the sweep stops, transiently.

This slice is tested with fakes only. It does not configure a real private repository,
key provider, storage identity or schedule deployment. Those adapters must be wired with
least-privilege identities and secrets held outside the repository before live feedback is
processed. The intended private issue destination is `danswett/slipgates-feedback`; its
privacy must still be confirmed at runtime before processing.

The shared `AgentBridge.FeedbackEnvelope` project provides v1 `Seal`, `Parse` and `Open`
for Windows senders and the inbox. `Seal` takes nonempty plaintext, a validated key ID, a
32-byte X25519 public key and a 16-byte bundle ID; it generates an ephemeral key, salt
and nonce. `Open` takes the envelope and the 32-byte recipient private key and returns
plaintext bytes. Callers must clear returned plaintext and private-key buffers when finished.
The key ID and bundle ID are authenticated alongside the label
`slipgates feedback envelope v1`; their concatenation is both HKDF info and AES-GCM AAD.
The envelope uses 4 KiB-to-8 MiB canonical zero-padded buckets and matches the client v1
format. This library does not select or persist keys, send feedback, or enable the inbox.
`FeedbackEnvelopeSharedTests.Synthetic_vectors_interoperate_with_independent_webcrypto`
exercises both directions across bucket boundaries with freshly generated, synthetic
keys; no fixture private key is checked in. Run the process-category test explicitly
when validating interoperability, since the local fast ring excludes process tests.

`FeedbackGitHubPrivateStore` is a private-issue adapter for the fixed repository
`danswett/slipgates-feedback`. It confirms that exact repository is private before each
write and does not follow redirects. The token provider is supplied by the host; this
slice does not provision or store credentials. The GitHub identity must not have permission
to change repository visibility, and administrators must keep it private throughout
processing: GitHub's privacy check and issue write are separate requests, not an atomic
operation.

The adapter records each feedback bundle as bounded JSON chunks in comments on its private
group issue, with a completion marker written last. Retries reuse completed chunks; a
private first-seen timestamp marker keeps chunk content stable across retries, even when
the processor observes a different time. A completed bundle is not written twice even
when its receipt has not yet been saved.
Unclassified bundles use a separate issue keyed by a hash of the bundle name. Each issue's title and header say what the report is (`FeedbackIssueSummary`): its kind (`crash`, `hang`, `unclean-exit`, `clean-exit` or `feedback`), app version, report time, and for a previous-run report its start, exception type and HResult (with a name for common ones). The person's note follows in a fenced block, verbatim except that `PublicFeedbackCheck.Mask` (the #7456 check's own patterns, Eng ruling m242) replaces each identifying word with a typed placeholder: `<path>`, `<user>`, `<machine>`, `<email>`, `<secret>` (bearer values, key or token pairs, long opaque tokens), `<url>` (with a query or user info), `<ip>` and `<id>`. The reporters' user and machine names the worker is given (`FEEDBACK_MASK_USERS` and `FEEDBACK_MASK_MACHINES`, comma lists in its environment, from the workflow's secrets) are masked wherever they appear. If masking fails, nothing is posted for that report and it stays in storage. Every value is checked against a strict shape, so a value that fails it shows as `unknown` and no other sender text reaches the title. A crash report's `Frames` (#7765) are listed under the header in a fenced block, and the first of the app's own methods goes in the title (`· at Type.Method`) when its name is plain letters; they are checked again here by the same grammar the app writes them in (at most 20, each `[external]`, `[app]` or an `AgentBridge.…` name), and one entry out of shape shows none of them. An issue filed before this, titled only with its group, is retitled once. The record stays in the comments. This design
requires exactly one writer at a time; the deployment must enforce that invariant. Duplicate
group issues stop processing for manual reconciliation. The receipt store and the scheduled
worker's writer lock are `FileFeedbackProcessedReceipts` and `FeedbackInboxWorker` above.

The host binds the two credentials (#6310); both are tested only against fakes.
`FeedbackKeyVaultSecrets.Reader` is `FeedbackSecretKeyProvider`'s binding to the worker's vault,
through a `SecretClient` the host builds with the worker's managed identity. A configured name may
pin the immutable version the custody packet records (`name/version`), and the secret's content type
must be `x25519-raw-base64url`. A missing secret is an unavailable key, and a vault that cannot be
reached or refuses just now is transient; an unknown key id stays an envelope failure.
`FeedbackGitHubAppTokenProvider` is `FeedbackGitHubPrivateStore`'s credential: a GitHub App
installation token for `slipgates-feedback` alone with issues write and metadata read, bought with an
RS256 JWT of nine minutes signed by the app key the host supplies, and kept until five minutes before
it expires. A failed exchange is transient and says only its status. No key, JWT, token or response
body appears in an exception or a log.

## Run once

`feedback-inbox-run` (`tools/AgentBridge.FeedbackInboxRun`, logic in `FeedbackInboxRunOnce`) is one sweep for the beta
worker: a scheduled workflow in `danswett/slipgates-feedback` signs in to Azure through GitHub OIDC (`azure/login`, read
by `DefaultAzureCredential`) and runs it with that repository's `GITHUB_TOKEN`. It takes `--container` and `--vault`
(https only), `--key` (the recipient key ID), `--secret` and an optional `--secret-version`, and `--public-key`, the
recorded public key. The secret must carry content type `x25519-raw-base64url` and derive that public key. The key is read and checked
once at the start of every run, before any bundle is listed, even when the container is empty, and that one read serves the
whole run; any other key stops the run before anything is filed (#7449). Because the key comes first, a key that is wrong or
cannot be read ends the run (1, 4 or 5 below) before the repository's visibility is checked, so a public repository then
exits with that code, not 3; either way no bundle is listed. The read key serves only the configured `--key`: a bundle
sealed under any other key ID is filed as `invalid-envelope`, with nothing decrypted and no second read. Every bundle is filed as a private issue through `FeedbackGitHubPrivateStore`;
there is no public issue store and no receipt store, so each run reads every stored bundle again and the private store
files each one once. The workflow's concurrency group keeps one writer. It prints one fixed line and exits 0 (done),
1 (failed: names the exception type only), 2 (usage), 3 (paused: the repository is public), 4 (unavailable for now:
pending bundles retry at the next run; a missing secret, Key Vault throttling, 5xx or an unreachable vault) or 5 (denied:
Key Vault returned 403 for the recipient key, so the worker's identity lacks permission on it; a configuration error that
no retry fixes, printed as a fixed line without the vault, key URL or tenant). It never prints decrypted content, a key or an exception message.

When `FEEDBACK_SCREENSHOTS_DIR` is set and the run's `GITHUB_SERVER_URL`, `GITHUB_REPOSITORY` and `GITHUB_RUN_ID` are
present, each report it files with a top-level `screenshotPng` (a valid PNG of at most 1 MiB) is written there as
`<bundle hash>.png`, and its issue gets one comment per run naming the file and linking the run. The workflow is to upload
that folder as the run's short-lived `feedback-screenshots` artifact (slipgates-feedback#50, not yet merged; until then
the folder is not set and nothing is written), so repository readers can view the image with no write
permission added (slipgates-feedback#49, option 1). A screenshot that cannot be written is skipped; the record keeps it.

## Dispatch

GitHub drops sub-hourly scheduled runs, so a small Azure Function, `feedback-dispatch` (`src/AgentBridge.FeedbackDispatch`,
slipgates-feedback#10), starts the workflows itself as the `slipgates-dispatch` GitHub App (Actions write, installed on
agent-bridge and slipgates-feedback only). A bundle arriving in the `feedback` container (Event Grid `BlobCreated`, filtered
to that container) starts slipgates-feedback `inbox.yml`. A timer starts agent-bridge `publish-pending.yml` every 15
minutes, and the inbox again hourly as a backstop. `GitHubWorkflowDispatch` holds the logic:
- It signs the App's JWT through Key Vault. The key is a non-exportable Key Vault key the Function's identity may only sign with.
- It takes an installation token for the one repository and Actions write, and refuses any wider grant.
- It calls `workflow_dispatch` for that one fixed workflow on `main` with no inputs, then revokes the token.
Nothing from the event reaches GitHub. A failed dispatch throws, so Event Grid retries it (capped, then dead-lettered). The
inbox is idempotent and single-writer, so a repeat does nothing. Settings: `DISPATCH_APP_ID`, `DISPATCH_INSTALLATION_ID`,
`DISPATCH_KEY_ID` (the Key Vault key URI) and `AZURE_CLIENT_ID`, none secret. The infrastructure (S2) and its deploy
workflow (S3) follow.

## Public text check (#7456)

Before the feedback triage creates or edits a public `agent-bridge` issue, it runs
`agent-bridge-host feedback-check --file <json> [--deny <file>] [--known-ids <file>]` on the exact
final public text: a JSON object of exactly `title`, `body`, `labels`, `repro` and `reportId`. It
prints `allow` (exit 0) or `block <code>` (exit 1); anything unexpected, a usage error or an
unreadable file included, blocks. A blocked report stays private and is labelled `needs-owner`.
`PublicFeedbackCheck` (Host.Core Diagnostics) is deterministic and fails closed:

- The body is fields only, one fixed template per line or blank: `Version:`, `OS:`, `Area:`,
  `Reason:`, `Symptom:`, `Exception:` (System, Microsoft or AgentBridge types), `Count:`, the
  headings `## Summary`, `## Details`, `## Frames` and `## Report`, frames `at AgentBridge.<...>`
  (our namespaces, no paths or arguments) and exactly one `Report: <reportId>`.
- The title and each triager-written repro step are generic words. In order, each has its own code:
  `quoted-text` (any quote or a `>` quote), `url`, `path`, `email`, `foreign-guid` (any GUID not on
  `--known-ids`), `name` (a `--deny` entry, or this machine's name or user, as whole words, also inside
  our identifiers; a listed number of four or more digits anywhere in the digits of the text, even padded or split between adjacent digits),
  `machine-name`, `opaque-token` (16 or more characters with a digit), `character` for anything
  outside letters, digits, spaces and `.,:;()?!+-`, then `unknown-word` for any word not on the reviewed
  list (`PublicFeedbackWords`), so an alias nobody listed, a secret or encoded data cannot pass. Labels
  and the Area, Symptom and Reason values get the same rules; each part of a frame or exception name
  must be a reviewed word (an acronym such as `IO` in `System.IO.IOException` is one part).
- `non-ascii` blocks any character outside printable ASCII anywhere, which takes Unicode
  lookalikes and invisible characters with it; `length`, `label`, `report-id` (`fb-<private issue
  number>`, no reporter, host or path), `known-id` (a `--known-ids` entry that is not a GUID or a
  report id), `body-line`, `foreign-frame`, `malformed` and `internal` complete the codes. A one-line
  value (title, label, step, report id) with a trailing newline blocks, and `Count:` is at most five
  digits. The `--deny` list is private and never committed.
