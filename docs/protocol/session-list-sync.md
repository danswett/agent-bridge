# Session-list sync: the client contract (#759, #767, #4977)

What every client (PWA, Windows, Apple) must do so a person's session order, pins and groups
match on all their devices, and a role's successor session takes its predecessor's place.
This page is the hand-off contract; it points at the normative specs rather than restating
them. The PWA (`pwa/js/order-roam*.js`, `session-order.js`, and `role-seats.js` for role
continuity) is the reference implementation; Windows `SessionOrder.cs` keeps the local order
that roaming builds on, and `OrderRoaming.cs` (#8200, landed by #8227) roams it.

**Change control.** The #759 owner owns this protocol. A client lane does not change a record
kind, id, field, limit or merge rule on its own: propose the change on #759 first, and it
lands here, in the normative spec and in the vectors before any client ships it.

## 1. Records

All records go through the relay's account records (`records.get`, `records.put`, CAS on
`expectedVersion`; 0 means absent; a conflict returns the winner's version). The relay never
sees what a sealed record holds: order, pins, groups, group names and session ids. It does see
metadata: the account, each record's kind and id (including keywrap recipient ids), the whole
`p1` manifest in plaintext (holder ids and pending public keys), the order header's epoch,
writer, counter and predecessor, and sizes, versions, times and traffic patterns
(account-key.md §5).

| Kind | Id | Sealed | Spec |
|---|---|---|---|
| `manifest` | `p1` | no, canonical JSON | [account-key.md §6](account-key.md#6-phase-1-grantless-profile-k2-owner-direction-dec-16-2026) |
| `keywrap` | recipient device id | wrap format | account-key.md §4 and §6 |
| `order` | `p1` | yes | [order-records.md §2-§6](order-records.md) |

`p1` is the Phase 1 id for Your order: it ties the record to the Phase 1 key. At the Phase 2
cutover (account-key.md §6) clients move to the Phase 2 epoch, and Your order's id becomes
`yours` (order-records.md §1).
The `marker` record is specified but not yet synced; read markers stay on the device.

## 2. Keying and sealing

- Phase 1 is grantless: the key is shared through the `p1` manifest and wraps
  (account-key.md §6 Flow). A device that is pending shows "Waiting for another of your
  devices" and never draws a key.
- Seal and open per order-records.md §2 (ABSR header, AES-256-GCM, the AAD it defines,
  record limit 65,536 bytes). Reject per §6.
- The key, the counters and the merge state stay in the client's protected local store
  (Keychain or equivalent on Apple; never logs, never a host channel). Turning sync off
  deletes this device's key copy and keeps its local order, with one exception: if this
  device's first manifest may have committed but its own wrap was never published (or the reply
  could not be reconciled), its copy may be the account key's only one. Keep it as a durable
  recovery hold so a later start can finish publishing; otherwise every start waits forever on
  a manifest that already exists (`stopOrderRoam` in `order-roam.js`; `order-roam-seal.test.mjs`).

## 3. The order plaintext and groups

The plaintext is order-records.md §3 canonical JSON `{v:1,d,h,r,m,g,x}`:

- `r`: a row's place and pin. `m`: a row's group (`null` is the plain Sessions list).
  `g`: a group's name. `x`: tombstones.
- Groups (#767) are just `g` and `m`: up to 32 groups, names at most 40 characters
  (order-records.md §5). Deleting a group tombstones it and moves its rows back to Sessions.
- Each field is a last-writer-wins register; merge per the design's §5 (higher counter, then
  higher device tag compared as bytes, tombstone first on a full tie).
- Never recorded, always per device: a group's collapse, the active sort, the active item,
  this-device-only order, and read markers.

## 4. Role continuity (#4977, R9 Phase 1)

A successor session with the same role ID takes its predecessor's place, pin and group.

- **Key.** A role's row key uses the reserved host string `role`: the key is
  `"role\n<account>/<roleId>"`, which on the wire is `<index of "role" in h>\n<account>/<roleId>`
  (design [session-order-roaming.md](../design/session-order-roaming.md) Phase 1;
  `roleKey` in `role-seats.js`). `<account>` is the account the seat-read answered for. A role
  ID is the same in every account, so the account part keeps one account from inheriting
  another account's row, pin and group. This is a plain v1 row; no schema change.
  (`r:<roleId>` is a proposed v2 key that v1 readers refuse; do not write it.) Windows
  `RoleSeats.RoleKey` still writes `role\n<roleId>` with no account; #10307 brings it in line.
- **Holders.** Read them from the relay's `seat-read` (capability `roleSeatsV1`): send
  `{t:'seat-read', id}`; the `seat-result` reply has `seats[]` with `roleId`, `roleClass`,
  `state`, `holderEpoch` and `binding {state, holderSessionId, activationId, expiresAt}`
  ([roster-seats-phase1.md](../design/roster-seats-phase1.md)). Ignore a binding that is not
  `active`, a holder that is not a valid UUID, a session said to hold two roles, a role
  said to be held by two sessions, and a holder session ID listed on more than one host (each
  such session keeps its own row). If the ambiguity appears after a session adopted a role, the
  session gets its own place, pin and group back (`#unadopt` in `session-order.js`;
  `role-order.test.mjs`).
- **Adoption.** The first time a session is seen holding a role: if the role has no row yet,
  the session's own row (place, pin, group) becomes the role's row; either way the session's
  own row is then tombstoned (written to `x`, never just deleted locally, so an older copy from
  another device cannot merge it back) and the session is shown at the role's row.
- A role's pin counts as its current holder's pin for notification filters.
- Re-read seats on connect and whenever the session list changes (upsert, remove, synced).
- **Which ID.** `roleId` is the seat id: a UUID-shaped SHA-256 of the catalog role name
  (`RoleSeatId.For`, RoleSeatContracts.cs), the same on every host. A successor hand-off
  changes only the holder and its epoch, never the id. Renaming the catalog role changes it.
  This is not a minted [role-ids.md](../design/role-ids.md) ID.
- **If minted IDs replace seat ids.** Clients will then remap each role row once, old key to
  new key. A new key that already has a row keeps it. Either way the old row is tombstoned, as
  in adoption above. The mapping will come from the relay; no client derives it.
- **Phase 2.** The seat source becomes person-approved succession. The row key does not change.

## 5. Per-account scope and consent

- The order slot is per account. Switching from account A to B never shows, merges or uploads
  A's order, groups or session ids under B.
- The opt-in is off by default. The PWA keeps it per account: its Settings switch "Sync order,
  pins and groups across your devices" edits only the signed-in account's choice and is hidden
  when signed out. Windows keeps one `SyncOrder` preference for the app, which applies to
  whichever account is signed in.
- Order data from before per-account scoping is never uploaded as is: the PWA adopts it once
  for the first account; Windows keeps it as a local-only order. The PWA's legacy unscoped
  "sync on" counts for no account; Windows' `SyncOrder` is already app-wide, as above.
- Storage names (PWA): switch `localStorage` `agent-bridge.order-roam:` + JSON(account);
  keyring `order-roam.keyring.<account>`; floors `order-roam.floors.<account>`. Other clients
  choose their own local names but keep the same scope.

## 6. Timing

Pull every 30 seconds while visible and on connect; push an edit after a 1 second debounce;
merge before every put; on a CAS conflict, pull, merge and put again.

Merging a pulled record and drawing it are separate steps. The merge happens at once; the
visible list changes only when it is quiet: never under the pointer, during a drag or while a
row menu is open (session-order-roaming.md §7). The merged record stays staged until then, also
across a reconnect or reload, and is drawn as one batch.

## 7. Conformance

- Vectors: [`vectors/order-records.json`](vectors/order-records.json) (seal, open, canonical
  form, limits, refusals) and [`vectors/account-key.json`](vectors/account-key.json). Every
  client must pass both.
- Reference tests: PWA `order-roam-seal`, `record-seal`, `marker-record`, `account-keyring`
  and `session-order`; `role-order` and `order-roam` exercise `role-seats.js`. Windows:
  `OrderRoamingTests`. `role-seats` has no unit test of its own (#8188 closed unmerged).
- A new client adds a test that A-to-B account switching uploads nothing of A's under B.
