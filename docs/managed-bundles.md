# Managed bundles: local pin and switch

First slice of [managed bundles](https://github.com/danswett/agent-bridge/issues/3236): a person runs
`agent-bridge-host bundles pin <manifest.json>`. Agents, app processes and script credentials cannot approve pins.
The manifest has exactly three fields; install roots must be new or empty, never adopted:

```json
{"repository":"https://example.test/owner/content.git","commit":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","installPath":"C:\\bundles\\example"}
```

Only credential-free HTTPS and lowercase full Git SHA-1 commits are accepted; metadata is limited to 65,536 UTF-8 bytes.
Redirects, hooks, inherited Git overrides, links, submodules and interactive credentials are refused or disabled.
Preparation has a two-minute budget; Ctrl+C cancels it through Git's child-process cleanup, preserving the active pin.
Separate `versions\<commit>-<slot>` directories are selected by a flushed, atomically replaced `current.json` (current/previous).
Resolve `agent-bridge-host bundles show <installPath>` once per operation and use `current.path`; no in-place checkout or junction.
Existing readers retain their directory. Exclusive writer/shared reader locks exclude partial publication; busy `show` returns nonzero.
Failed preparation/publication preserves the pin. Old/failed directories remain; missing selected directories report corruption.
Content stays inert: no restart, hooks, fleet-tools changes or smoke execution. Canary, rollback, keep-current and app/PWA skew are later slices.
