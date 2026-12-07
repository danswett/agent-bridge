# Managed bundles: local pin and switch

First slice of [managed bundles](https://github.com/danswett/agent-bridge/issues/3236).
A person runs `agent-bridge-host bundles pin <manifest.json>` in their own terminal.
Agents, app processes and script credentials cannot approve a pin. No host restart,
live fleet modification, hook installation or smoke command is performed.

The manifest has exactly three fields:

```json
{
  "repository": "https://example.test/owner/content.git",
  "commit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "installPath": "C:\\bundles\\example"
}
```

Only credential-free HTTPS URLs and lowercase full Git SHA-1 commits are accepted.
Redirects, Git hooks, inherited Git overrides, links and submodules are refused or
disabled. This initial transport supports repositories readable without an
interactive credential flow. Each operation has a two-minute preparation budget.
The install root must be new or empty on first use; existing content is never adopted.

Content lives in separate `versions\<commit>-<slot>` directories. A flushed,
atomically replaced `current.json` selects both current and previous directories.
Manifest and selector metadata each have a 65,536-byte UTF-8 limit.
Consumers resolve `agent-bridge-host bundles show <installPath>` once per operation,
then use its `current.path`; there is deliberately no in-place checkout or mutable
`current` junction. Existing readers keep their old directory. Writers are serialized
by an exclusive file lock. A failed preparation/publication never replaces the pin.
`show` takes a shared read lock; while a writer holds its lock, it returns nonzero
rather than observing a partly published selection. Read-only callers may retry later.
Old and failed preparations are retained, not automatically deleted.
Missing selected directories are reported as corruption, never silently forgotten.

Canary distribution, smoke execution, automatic rollback, unattended keep-current,
app/PWA progress and skew alerts remain later slices. This command installs inert
content only; it neither runs that content nor changes a fleet-tools setting.
