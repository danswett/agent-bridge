# Sealed order and marker records (#759, slice S2)

Status: **owner-approved relay direction** (Dec 2, 2026, 09:21 PT): one sealed relay record per
order; version compare-and-swap writes, client rebase via the existing merge function on conflict,
offline cache and pending-edit queue; collapse stays per device. Sync stays off pending roster
enforcement and the [account key](account-key.md) activation prerequisites. What roams is in
[session-order-roaming.md](../design/session-order-roaming.md) §§2-5 and §9; this file is the byte
level. The relay's store for these records is slice S3 (#3044), the epoch key and its wrap are K1
([account-key.md](account-key.md)), and sealing and opening them in code is K2. **This slice holds no relay
code and no key code.** The worked examples are [vectors/order-records.json](vectors/order-records.json).

The relay sees ciphertext, a size, a version and a time, nothing else. Hosts never hold the key.

**Phase 1 admission (grantless, Dec 16, 2026).** Until the account's device roster is in Enforce
mode, the relay lets any person socket (app, PWA, phone) signed in to the account read and write that
account's records; hosts and other kinds are still refused, and one account never reaches another's.
The records stay sealed end to end. Once the roster is enforced the strict check (an approved person
device) applies with no other change; a roster the relay cannot read refuses. Enforce latches: once the
relay has seen the account in Enforce, a roster that goes missing or back to Observe refuses rather than
reopening records, and a socket tagged pending is always refused.

## 1. Records

| Kind | Id | Holds | Written |
|---|---|---|---|
| `order` | Your order: **`p1` in Phase 1** (the grantless key, [account-key.md §6](account-key.md#6-phase-1-grantless-profile-k2-owner-direction-dec-16-2026)), which every client writes and reads today; `yours` only after the Phase 2 cutover. A named order (later, at most 8) is `o-` and 16 lowercase hex characters | the order record (§3) | rarely, coalesced |
| `marker` | `all` | the marker record (§4) | in batches |

A relay name is `records/<account>/<kind>/<id>`; the id is `[a-z0-9-]`, at most 32 characters. This
device's order, the active order, a group's collapse and the active item never leave the device: no
record. Each synced order is its own object, so Your order never shares its 64 KiB with another.
The sealed vector's context uses `yours`; it is a known-answer test of the seal with a valid id,
not the id to write. A client must take the id from its phase, never from the vector.

## 2. The sealed object

The body the relay stores for one record, **at most 65,536 bytes in all** (the relay checks the
size of what it is sent, never the plaintext). All integers are big-endian.

| Bytes | Field |
|---|---|
| 0-3 | `ABSR` |
| 4 | format, `0x01`; a reader refuses any other |
| 5 | `0x00`; a reader refuses any other |
| 6-21 | epoch id, 16 bytes (K1) |
| 22-37 | writer: the writing device's id, 16 bytes (the 32 hex characters of [roster.md](roster.md)) |
| 38-45 | counter: the writer's seal counter for this record and epoch, 8 bytes; never goes backward for one writer within that epoch |
| 46-77 | predecessor: SHA-256 of the sealed object this writer last read for this record; 32 zero bytes if none |
| 78-89 | nonce: 12 random bytes, fresh for every seal |
| 90- | AES-256-GCM ciphertext, then its 16-byte tag |

So the object is 106 bytes more than the plaintext. **AAD** is the bytes
`"abr1" 00 <account> 00 <kind> 00 <id> 00` (the account as the relay names it, ASCII) followed by
bytes 0-77 of the header, so the epoch, writer, counter, predecessor and the record's own name are all
authenticated: an object moved to another record, account, epoch or writer fails to open. The record
key (HKDF from the epoch key) and the refusal of a replayed or backward counter are K1's and K2's;
the vectors give the record key as an input.

Counter floors are scoped to the exact account/generation/epoch/kind/id and writer
admission (device id AND add-entry hash), as in [account-key.md section 3.1](account-key.md#31-shared-seal-accounting-activation-prerequisite).
A fresh epoch starts fresh counters; retaining the key/id does not. Callers select
the floor map for the independently accepted epoch and record when invoking either
RecordSeal primitive; neither primitive manages epoch admission or floor storage.
Never select a fresh floor merely because an unauthenticated header names another epoch.
Predecessors still hash the last authenticated sealed object read, including across
an authorized rotation; changing epoch does not discard that continuity.

## 3. The order record (plaintext)

Canonical JSON, UTF-8: no insignificant whitespace, object keys in UTF-16 code unit order at every
level, integers only (no fraction or exponent). It carries the merge state of §5 of the design
(`pwa/js/order-merge.js`, `OrderMerge.cs`) in a compact form, because the merge form does not fit
64 KiB at the design's 500 rows: the record of vector `limits` (500 rows, 125 group memberships, 32
groups, 20 tombstones) is 43,616 bytes in the form below, 87 a row, and 97,610 bytes in the merge
form (more with 32-hex host ids). The expansion is exact; the JavaScript merge preserves a
tombstone's original day through local persistence.

```jsonc
{ "v": 1,
  "d": ["<device tag, 32 lowercase hex>", …],  // the writers of the registers below, by index
  "h": ["<host id, 0 to 64 characters>", …],   // the hosts of the row keys, by index
  "r": { "<h>\n<session id>": [counter, d, "<fractional key>", pinned] },  // pinned 0 or 1
  "m": { "<h>\n<session id>": [counter, d, "<group id>" | null] },         // null: in Sessions
  "g": { "<group id>": [counter, d, "<name>"] },
  "x": { "r": { "<h>\n<session id>": [counter, d, day] }, "m": { … }, "g": { … } } }  // tombstones
```

- A register is the design's `(value, counter, deviceTag)`: `counter` is an integer from 0 to 2^53-1
  and `d` an index into `d`. The merge rules are unchanged (higher counter, then higher device tag
  compared as bytes, a tombstone before a value on a full tie), and the expansion to and from the
  merge form is exact: the host index and device index are replaced by the strings they name.
- A key lives in its live map or in `x`, never both. `day` is the UTC day number (milliseconds / 86,400,000,
  rounded down, at most 100,000) on the writer's clock when it wrote the tombstone; it is read only to
  age the tombstone (§5), never to order anything. A `day` after the reader's today is aged as today.
  Copies of the same tombstone with conflicting known days are refused; a legacy copy without
  a day keeps its dated peer's day. Locally created group tombstones record the deletion day.
- A row key is the host index (decimal), a line feed and the session id (1 to 128 characters, no
  control character). A fractional key is 1 to 32 characters of `[0-9a-z]`, compared as strings. A
  group id is a lowercase UUID, 36 characters. A group name is 1 to 40 characters, trimmed, with no
  control character; duplicates differing in case can arise from a merge and are not refused here.
  *Trimmed*: neither end is U+0009-000D, 0020, 00A0, 1680, 2000-200A, 2028, 2029, 202F, 205F, 3000
  or FEFF. *Control character*: U+0000-001F, 007F-009F. Every string is well-formed (no lone surrogate).
- `d` and `h` are strictly ascending in code unit order (so one state is one record), at most 64
  entries each. An entry no register names is refused. The legacy key is the only key form of version 1 (the stable `r:<role>` key of CHANGE C1
  needs `v` 2, and a reader of `v` 1 refuses it, so an old client cannot overwrite it).

## 4. The marker record (plaintext)

```jsonc
{ "v": 1, "h": ["<host id>", …], "t": { "<h>\n<session id>": <turn> } }   // turn: integer ≥ 0
```

Merged by the maximum turn per key; a marker for a session with no row is kept. At most 90
entries in the single `all` record. Row keys and host entries follow §3. This is the largest
multiple of ten that always fits: 64 hosts of 64 four-byte characters, 90 session ids of 128
four-byte characters and maximum safe turns seal to 64,931 bytes (100 entries: 70,291).
An over-limit writer leaves out ended sessions first, oldest first, then entries past the limit
in this device's row order. Left-out markers stay on this device, not deleted.
The marker codec, merge and fit vectors are in [vectors/order-records.json](vectors/order-records.json),
replayed by `pwa/test/unit/marker-record.test.mjs`.

## 5. Limits, aging and what goes first

| Limit | Value |
|---|---|
| Sealed object | 65,536 bytes; 1 MiB and 30 writes a minute for an account (S3d, S3b) |
| Live rows (`r`) | 500; live memberships (`m`) 500; live groups (`g`) 32 |
| Group name | 40 characters |
| Tombstone age | 30 days: a writer leaves a tombstone out once `today - day > 30` |

A writer refuses undated local tombstones until a one-time migration has persisted a stable
deletion day; fitting never invents or changes that day.

If a record would exceed 65,536 bytes: tombstones older than 30 days go first, then rows of ended
sessions, oldest first (with their membership registers). If it still does not fit, the writer keeps
the change on this device, shows "Not fully synced", and drops nothing else. Rows past 500 (the last in
the order: fractional key, then device tag, then row key) live only on this device. A writer checks what
it writes with the reader's rules (§6) and sends nothing a reader would refuse. A row left out of an object is not deleted: it is not a tombstone, and a device that
holds it keeps it. A writer's ended rows and their day are its own input; which sessions are ended is
a client's knowledge, never in the record. Writer vectors (`writer` and `marker.fit`) are in
[vectors/order-records.json](vectors/order-records.json), replayed by `order-record.test.mjs`
and `marker-record.test.mjs`.

## 6. A reader refuses

A reader refuses, and uses nothing of, an object or plaintext that: is over 65,536 bytes or under 106;
has another format, a non-zero byte 5, or a bad tag for its AAD; opens to JSON that is not canonical
(refused, so every writer gives one byte string for one record); has `v` other than 1, a key outside
the tables above, a register of another shape, an index out of range, a key in both a live map and
`x`, a value out of range, more than the limits of §5, or a field it does not know.
