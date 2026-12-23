# Managed bundles: local pin and switch

`agent-bridge-host bundles pin <manifest.json>` is the first [managed-bundle slice](https://github.com/danswett/agent-bridge/issues/3236).
Only a person can approve pins (no agents, app processes or script credentials); manifests have exactly three fields and new/empty install roots:

```json
{"repository":"https://example.test/owner/content.git","commit":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","installPath":"C:\\bundles\\example"}
```

Only credential-free HTTPS and lowercase full Git SHA-1 commits are accepted; metadata is limited to 65,536 UTF-8 bytes.
Git 2.36 or newer is required; redirects, hooks, Git environment/config overrides, links, submodules and interactive credentials are refused or disabled.
Preparation has a two-minute budget; Ctrl+C cancels it through Git's child-process cleanup, preserving the active pin.
Separate `versions\<commit>-<slot>` directories are selected by a flushed, atomically replaced `current.json` (current/previous).
Resolve `agent-bridge-host bundles show <installPath>` once per operation and use `current.path`; no in-place checkout or junction.
Existing readers retain their directory. Exclusive writer/shared reader locks exclude partial publication; busy `show` returns nonzero.
Failed preparation/publication preserves the pin. Old/failed directories remain; missing selected directories report corruption.
Non-`GIT_*` environment entries remain inherited, including proxy/TLS settings; each decoded Git output stream is capped at 1,048,576 UTF-16 code units, including the recursive tree listing.
Content stays inert: no restart, hooks, fleet-tools changes or smoke execution. Canary, rollback, keep-current and app/PWA skew are later slices.
