// The account key's Phase 1 grantless keying (account-key.md §6, #759 K2): one shared epoch key
// for the person's own devices, so their order roams before signed-roster enforcement. Trust is
// the relay's same-account person admission; Phase 2 adds ACTIVE roster admission before every
// wrap. Records and storage are passed in, so nothing here talks to a socket or a database.
import { frame, utf8, sha256 } from './roster/framing.js';
import { base64Url, tryBase64Url, hex, isId } from './roster/codec.js';
import { isPoint } from './roster/p256.js';
import { canonical } from './order-record.js';
import { keyCommitment, wrapEpochKey, unwrapEpochKey } from './account-key.js';

export const P1 = Object.freeze({ id: 'p1', generation: '0'.repeat(32), holders: 64, pending: 16 });
const label = (name) => utf8(`agent-bridge account p1 ${name} v1`);
const unhex = (text) => Uint8Array.from(text.match(/../g), (b) => parseInt(b, 16));

export const addHash = async (dh) => hex(await sha256(frame(label('add'), dh)));
// Only the fields that never change, so moving an id from pending to holders needs no rewrap.
export const manifestHash = async (m) =>
  hex(await sha256(frame(label('manifest'), utf8(m.account), unhex(m.epoch), tryBase64Url(m.commitment))));

export const encodeManifest = (m) => utf8(canonical({
  v: 'p1', account: m.account, epoch: m.epoch, commitment: m.commitment,
  holders: m.holders, pending: m.pending.map(({ id, dh }) => ({ id, dh })),
}));

// The manifest as stored, or null if it is not one this account can use. A pending entry whose
// point is not its id's is dropped, not fatal: holders drop it on their next pass (§6 Flow 3).
export async function readManifest(bytes, account) {
  let v;
  try { v = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes)); } catch { return null; }
  if (v === null || typeof v !== 'object' || Array.isArray(v)) { return null; }
  if (Object.keys(v).sort().join() !== 'account,commitment,epoch,holders,pending,v') { return null; }
  if (v.v !== 'p1' || v.account !== account || typeof v.epoch !== 'string' || !/^[0-9a-f]{32}$/.test(v.epoch)) { return null; }
  if (tryBase64Url(v.commitment)?.length !== 32 || base64Url(tryBase64Url(v.commitment)) !== v.commitment) { return null; }
  const { holders, pending } = v;
  if (!Array.isArray(holders) || holders.length < 1 || holders.length > P1.holders || !holders.every(isId)) { return null; }
  if (new Set(holders).size !== holders.length || !Array.isArray(pending) || pending.length > P1.pending) { return null; }
  if (!pending.every((p) => p && typeof p === 'object' && !Array.isArray(p) && Object.keys(p).sort().join() === 'dh,id')) { return null; }
  try {
    if (canonical(v) !== new TextDecoder().decode(bytes)) { return null; }
  } catch { return null; }
  const valid = [];
  for (const p of pending) {
    const dh = typeof p.dh === 'string' ? tryBase64Url(p.dh) : null;
    if (!isId(p.id) || holders.includes(p.id) || valid.some((q) => q.id === p.id)) { continue; }
    if (dh?.length !== 65 || !isPoint(dh) || hex((await sha256(dh)).subarray(0, 16)) !== p.id) { continue; }
    valid.push({ id: p.id, dh: p.dh, point: dh });
  }
  return { account, epoch: v.epoch, commitment: v.commitment, holders, pending: valid, dropped: pending.length - valid.length };
}

// Web Locks span tabs; without them, a per-name chain still orders the keyrings in this realm.
const chains = new Map();
const serial = (name, task) => {
  if (globalThis.navigator?.locks?.request) { return navigator.locks.request(name, task); }
  const run = (chains.get(name) ?? Promise.resolve()).then(task, task);
  const tail = run.catch(() => {});
  chains.set(name, tail);
  tail.then(() => { if (chains.get(name) === tail) { chains.delete(name); } });
  return run;
};

// records: { get(kind, id), put(kind, id, expectedVersion, bytes) } resolving to relay.js's
// { error, version, body }. identity: { deviceId, key: { privateKey, public } } (identity.js).
// store: { get(), put(value), delete() } for this account's kept key, in IndexedDB.
export class Keyring {
  constructor({ records, identity, account, store }) {
    Object.assign(this, { records, identity, account, store });
  }

  #context(m, recipient, add) {
    return { account: this.account, generation: P1.generation, epoch: m.epoch, recipient, add, manifestHash: m.hash };
  }

  // One pass: { state: 'ready', key } with key { epochKey, epoch }, or { state: 'waiting' } for a
  // device no holder has wrapped to yet, or { state: 'unavailable', reason }.
  // Serialized per account across keyrings and tabs: two first pulls sharing a kept-key slot would
  // otherwise each stage a candidate there, and the loser could discard the committed winner.
  pull() { return serial(`account-key-p1:${this.account}`, () => this.#pull()); }

  async #pull() {
    const got = await this.records.get('manifest', P1.id);
    if (got.error === 'not-found') { return this.#create(); }
    if (got.error) { return { state: 'unavailable', reason: got.error }; }
    const m = await readManifest(got.body, this.account);
    if (!m) { return { state: 'unavailable', reason: 'manifest' }; }
    m.hash = await manifestHash(m);
    m.version = got.version;
    const me = this.identity.deviceId;
    let key = await this.#kept(m);
    if (!key && (m.holders.includes(me) || m.pending.some((p) => p.id === me))) {
      const unwrapped = await this.#unwrap(m);
      if (unwrapped.error) { return { state: 'unavailable', reason: unwrapped.error }; }
      key = unwrapped.key;
      if (key) { this.#selfWrapped = true; }
    }
    if (!key) {
      if (!m.holders.includes(me) && !m.pending.some((p) => p.id === me)) { await this.#ask(m); }
      return { state: 'waiting' };
    }
    if (m.holders.includes(me) && !this.#selfWrapped) { this.#selfWrapped = await this.#ensureSelfWrap(m, key.epochKey); }
    if (m.holders.includes(me) && (m.pending.length > 0 || m.dropped > 0)) { await this.#serve(m, key.epochKey); }
    return { state: 'ready', key };
  }

  // A kept key counts only for the manifest's epoch and commitment; any other is stale and goes.
  async #kept(m) {
    const kept = await this.store.get();
    if (!kept) { return null; }
    if (kept.epoch === m.epoch && kept.epochKey instanceof Uint8Array && kept.epochKey.length === 32
      && base64Url(await keyCommitment(kept.epochKey, { account: this.account, generation: P1.generation, epoch: m.epoch })) === m.commitment) {
      if (kept.staged) { await this.store.put({ epoch: m.epoch, epochKey: kept.epochKey }); }
      return { epochKey: new Uint8Array(kept.epochKey), epoch: m.epoch };
    }
    await this.store.delete();
    return null;
  }

  // A wrap the relay refused to read is that error; a missing or unusable one is no key yet.
  async #unwrap(m) {
    const me = this.identity.deviceId;
    const wrap = await this.records.get('keywrap', me);
    if (wrap.error && wrap.error !== 'not-found') { return { key: null, error: wrap.error }; }
    if (wrap.body?.length !== 163) { return { key: null, error: null }; }
    const c = this.#context(m, me, await addHash(this.identity.key.public));
    try {
      const epochKey = await unwrapEpochKey(this.identity.key.privateKey, c, wrap.body, tryBase64Url(m.commitment));
      await this.store.put({ epoch: m.epoch, epochKey });
      return { key: { epochKey, epoch: m.epoch }, error: null };
    } catch { return { key: null, error: null }; }
  }

  async #create() {
    // A candidate staged by an earlier attempt is reused: that attempt's write may still commit
    // after this one found no manifest, and a fresh candidate would then replace the only copy of
    // the committed key. The same key and epoch make the same manifest, so whichever write lands,
    // the key kept is the one it commits.
    const staged = await this.store.get();
    const reuse = staged?.staged === true && typeof staged.epoch === 'string' && /^[0-9a-f]{32}$/.test(staged.epoch)
      && staged.epochKey instanceof Uint8Array && staged.epochKey.length === 32;
    const epochKey = reuse ? new Uint8Array(staged.epochKey) : crypto.getRandomValues(new Uint8Array(32));
    const epoch = reuse ? staged.epoch : hex(crypto.getRandomValues(new Uint8Array(16)));
    const commitment = base64Url(await keyCommitment(epochKey, { account: this.account, generation: P1.generation, epoch }));
    const m = { account: this.account, epoch, commitment, holders: [this.identity.deviceId], pending: [] };
    // Staged before it is published: if the relay commits but the reply is lost, the next pull
    // keeps it because it matches the manifest's commitment, and discards it if another won.
    if (!reuse) { await this.store.put({ epoch, epochKey, staged: true }); }
    const put = await this.records.put('manifest', P1.id, 0, encodeManifest(m));
    // Another device created it first: its key is the account's, so this candidate goes unused.
    if (put.error === 'conflict') { return this.#pull(); }
    if (put.error) { return { state: 'unavailable', reason: put.error }; }
    await this.store.put({ epoch, epochKey });
    // Its own wrap (§4), so it can recover the key if this browser's storage is cleared.
    m.hash = await manifestHash(m);
    this.#selfWrapped = await this.#wrapTo(m, epochKey, { id: this.identity.deviceId, point: this.identity.key.public }).catch(() => 'retry') === 'wrapped';
    return { state: 'ready', key: { epochKey, epoch } };
  }

  // A holder's own wrap, checked once per keyring and repaired until it is in place, so a failed
  // first wrap does not leave the only holder unable to recover after its kept key goes.
  #selfWrapped = false;
  async #ensureSelfWrap(m, epochKey) {
    const me = this.identity.deviceId, point = this.identity.key.public;
    const wrap = await this.records.get('keywrap', me);
    if (wrap.error && wrap.error !== 'not-found') { return false; }
    if (!wrap.error && wrap.body?.length === 163) {
      try {
        await unwrapEpochKey(this.identity.key.privateKey, this.#context(m, me, await addHash(point)), wrap.body, tryBase64Url(m.commitment));
        return true;
      } catch { /* not this key's wrap: replace it */ }
    }
    return await this.#wrapTo(m, epochKey, { id: me, point }).catch(() => 'retry') === 'wrapped';
  }

  async #ask(m) {
    if (m.pending.length >= P1.pending || m.holders.length >= P1.holders) { return; }
    const next = { ...m, pending: [...m.pending, { id: this.identity.deviceId, dh: base64Url(this.identity.key.public) }] };
    // A conflict means another device changed it; the next pass reads it again.
    await this.records.put('manifest', P1.id, m.version, encodeManifest(next));
  }

  // 'refused' means no retry can succeed: the wrap can't be built, or the relay rejects it as malformed.
  async #wrapTo(m, epochKey, { id, point }) {
    let sealed;
    try {
      sealed = await wrapEpochKey(epochKey, this.#context(m, id, await addHash(point)), point);
    } catch { return 'refused'; }
    const current = await this.records.get('keywrap', id);
    if (current.error && current.error !== 'not-found') { return 'retry'; }
    const { error } = await this.records.put('keywrap', id, current.error ? 0 : current.version, sealed);
    if (!error) { return 'wrapped'; }
    return error === 'bad-request' || error === 'too-large' ? 'refused' : 'retry';
  }

  // Wraps to every pending device, then moves those it wrapped to into holders and drops those
  // the relay refused (§6 Flow 3).
  async #serve(m, epochKey) {
    const moved = [], refused = [];
    for (const p of m.pending) {
      if (m.holders.length + moved.length >= P1.holders) { break; }
      const outcome = await this.#wrapTo(m, epochKey, p).catch(() => 'retry');
      if (outcome === 'wrapped') { moved.push(p.id); } else if (outcome === 'refused') { refused.push(p.id); }
    }
    const next = { ...m, holders: [...m.holders, ...moved], pending: m.pending.filter((p) => !moved.includes(p.id) && !refused.includes(p.id)) };
    if (moved.length === 0 && refused.length === 0 && m.dropped === 0) { return; }
    await this.records.put('manifest', P1.id, m.version, encodeManifest(next));
  }
}

// This device's kept key for an account, in the identity store (identity.js), never localStorage.
export const keptKey = ({ kvGet, kvPut, kvDelete }, account) => ({
  get: () => kvGet(`account-key-p1:${account}`),
  put: (value) => kvPut(`account-key-p1:${account}`, value),
  delete: () => kvDelete(`account-key-p1:${account}`),
});
