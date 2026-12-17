# Inbox supervisor identity: a host-signed delegation, never a moved key (design, dark)

Status: design only. Nothing here is built, and nothing changes runtime behaviour. It records Engineering's ruling of
Dec 13, 2026 (95c8584014bc4f7f, to LANE-MESSAGING) for the device-identity half of the f-u transfer
([inbox-contract.md §6](../protocol/inbox-contract.md): "transfer device identity/cursors under an exclusive
transport-owner lease"). The cursor half is in §5. Build order and tests are in §6 and §7.

## 1. Rules

1. **No key moves.** The relay device credential, the host's `hostSign` key and every other key stay where they
   are. Nothing is transferred between supervisors, copied, exported, or read by a builder or a person. SRE
   provisions nothing for this.
2. **Each inbox supervisor has its own identity.** A supervisor generates its own P-256 key pair at runtime, in
   its own DPAPI CurrentUser-sealed store. The private key never leaves that store.
3. **The host delegates, narrowly.** The host, which already holds its roster-bound `hostSign` key
   ([devices.md](../protocol/devices.md), "host key binding v1"), signs a short delegation naming the
   supervisor's public key. The delegation grants **inbox transport only**: no send, no launch, no config, and
   no other relay operation.
4. **Fail closed.** A missing, expired, revoked, tampered or out-of-scope delegation is refused.

## 2. The delegation record

```
SupervisorDelegation(Account, Generation, Host, Lease, Supervisor, Scope, NotAfter, Signature)
```

| Field | Meaning |
|---|---|
| `Account` | The account the host serves, as for every roster-bound record. |
| `Generation` | The roster generation the host's `hostSign` binding belongs to. |
| `Host` | The host's exact device id. The supervisor acts for this host only. |
| `Lease` | The transport-owner lease epoch (`TransportLease.Epoch`, [#7138](https://github.com/danswett/agent-bridge/pull/7138)) the delegation is for. |
| `Supervisor` | The supervisor's own P-256 public key (65-byte uncompressed point). |
| `Scope` | Exactly `inbox-transport`. Any other value is refused. |
| `NotAfter` | Expiry, Unix seconds. Short, and renewed by the host while the lease holds. |
| `Signature` | `hostSign`'s P-256 signature over the signing bytes below. |

Signing bytes use the roster framing ([devices.md](../protocol/devices.md), `F` with 4-byte length prefixes),
under a new label:

```
F("agent-bridge supervisor delegation v1", Account, Generation, Host, Lease, Supervisor, Scope, NotAfter)
```

## 3. Verification

The relay verifies a delegation exactly as it already verifies a host's relay target key
(`RelayTargetKeyStore`: `P256.Verify(device.HostSign, SigningBytes(record), record.Signature)`). The `hostSign`
point comes from the relay's own copy of the account's trusted roster, never from the connection. So **no new
enrollment trust record is needed**: the roster's existing host binding is the trust root. The relay requires all
of the following:

- `Account` is the connection's authenticated account, and `Generation` equals that account's current trusted
  roster generation (as `RelayTargetKeyStore.Verify` requires), so an unexpired delegation from an earlier roster
  stops verifying when the roster moves, even if the host key is carried over;
- the account's roster accepts `hostSign` and serves `Host` as a host device with a valid `HostSign` point, and
  that point does not collide with another device's signing key (`roster.SignerKeyCollides`, refused exactly as
  `RelayTargetKeyStore.Device` refuses it; a colliding key carries no authority);
- the signature verifies under that point, with the exact label and fields above;
- `Scope` is `inbox-transport`, and `NotAfter` is in the future and at most one hour ahead;
- `Lease` equals the relay's durable lease epoch for that host (§4); a host with no epoch notice yet has no valid
  delegation;
- the connecting supervisor proves possession of `Supervisor`'s private key (a fresh relay challenge signed with
  it), so a copied delegation alone is useless.

Receiving hosts follow the same pinned-key rule as O1 (`OwnPeers`). A frame that reaches them through a supervisor
is accepted only under a delegation that verifies against the sending host's pinned `hostSign`. Otherwise it is
refused, as a frame from an unknown host is today.

## 4. Revocation

- **Lease epoch.** A delegation is for one lease epoch. A local `TransportOwner.Accept` alone tells the relay
  nothing, so the relay learns the epoch only from the host. The host's signed **epoch notice** (same label family:
  `Account`, `Generation`, `Host`, `Lease`) is verified like a delegation (§3) and stored durably per host at the
  relay. The relay only ever raises it: a lower or equal notice is ignored, so a replayed old notice cannot roll it
  back. Raising it closes every open connection held under a lower epoch, and every later frame from one is refused.
  The ordering is fixed. The host's handoff is not complete, and the successor gets no delegation, until the relay
  has acknowledged the new epoch. Until then the transport stays down (fail closed), and the predecessor's key
  cannot reconnect, because its delegation names an epoch the relay has already passed. If the notice cannot be
  delivered, the handoff stays incomplete and no supervisor holds the transport.
- **Host revoke.** The host revokes a supervisor's delegation at once by raising the epoch: a signed epoch notice
  for a lease past the delegation's, with no successor delegated yet. That needs no separate revoke record, and it
  inherits the notice's durability and replay rules. The relay then refuses that supervisor's connection and every
  later frame.
- **Expiry.** `NotAfter` bounds any delegation the host can no longer revoke (the host stopped, say). The host
  renews it only while the lease holds.
- **Scope.** A supervisor holding a valid delegation is still refused any operation outside inbox transport.

## 5. The cursor

The relay resume cursor is not a secret. It is kept in the account store (`InboxStore`, beside the lease of
[#7138](https://github.com/danswett/agent-bridge/pull/7138)), keyed by lease epoch, and:

- advanced monotonically (compare-and-set, never backwards);
- written only by the lease holder at the current epoch (`TransportOwner.MayConnect`);
- read by a successor that accepted the lease, which resumes from the stored cursor; a stale owner's write
  (an older epoch) is refused;
- kept across a restart of either supervisor or the host.

## 6. Build order

1. This design doc (dark).
2. The delegation, in two sensitive slices with two-family reads:
   a. inert: the delegation and epoch-notice records, their signing bytes, relay verification (roster, scope,
      expiry, epoch, possession), and the durable, raise-only relay epoch store;
   b. wiring: host signing and renewal, closing connections held under a passed epoch, and the handoff's wait
      for the relay's acknowledgement.
3. The cursor PR: the store row, monotonic compare-and-set and lease fencing. Sensitive, with two-family reads.

Each slice stays inert until activation, like the rest of f-u.

## 7. Required tests (red first)

- A stale lease epoch's delegation is refused.
- A scope other than `inbox-transport`, or any non-transport operation under a valid delegation, is refused.
- A tampered delegation is refused: any field changed, the wrong label, a signature by another host's
  `hostSign`, or a host not served by the roster.
- An expired delegation is refused, and a revoked one is refused at once.
- A connection that cannot prove possession of the delegated key is refused.
- A delegation from an earlier roster generation, or for another account, is refused, even under the same host key.
- A delegation signed by a host whose `HostSign` collides with another device's key is refused.
- After an epoch notice, the predecessor cannot reconnect, and its open connection is closed. A replayed lower
  notice does not lower the relay's epoch. Without the relay's acknowledgement, the handoff does not complete.
- The cursor survives a restart, never moves backwards, and refuses a stale epoch's write.

## 8. Open, for the Chief only if it changes

The relay already keeps each account's roster and verifies `hostSign` records, so this needs no new enrollment
trust record and no owner call. If that ever changes (the relay must trust a key the roster does not bind), the
Chief takes it to the owner before any code.
