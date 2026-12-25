// account-key.md sections 2/3/4; no sync caller until protected pin storage and cutover exist.
// Wrap/record primitives still require a verified manifest and exact ACTIVE person admission.
import { frame, utf8, sha256 } from './roster/framing.js';
import { isPoint, verify } from './roster/p256.js';
import { fromBase64Url, hex } from './roster/codec.js';
import { hashes, id, isPerson, parseAssertion, signature } from './roster/entry.js';
import { members, object, parseStrict, string } from './roster/strict-json.js';
import { RosterFormatError } from './roster/refusal.js';
import { presenceProof } from './roster/presence.js';
import { canonical } from './order-record.js';

export class AccountKeyError extends Error {
  constructor(code) { super(code); this.name = 'AccountKeyError'; this.code = code; }
}
const refuse = (code) => { throw new AccountKeyError(code); };
const label = (name) => utf8(`agent-bridge account ${name} v1`);
const fixed = (value, size) => {
  if (!(value instanceof Uint8Array) || value.length !== size) refuse('length');
  return new Uint8Array(value);
};
const unhex = (text, size) => {
  if (typeof text !== 'string' || text.length !== size * 2 || /[^0-9a-f]/.test(text)) refuse('context');
  return Uint8Array.from(text.match(/../g), (b) => parseInt(b, 16));
};
const equal = (a, b) => {
  let different = a.length ^ b.length;
  for (let i = 0; i < a.length; i++) different |= a[i] ^ b[i];
  return different === 0;
};
function context(c, wrap = false) {
  if (!c || typeof c.account !== 'string' || !/^[0-9]{1,20}$/.test(c.account)) refuse('context');
  const out = { account: c.account, generation: c.generation, epoch: unhex(c.epoch, 16) };
  unhex(out.generation, 16);
  if (wrap) {
    out.recipient = unhex(c.recipient, 16);
    out.add = unhex(c.add, 32);
    out.manifestHash = unhex(c.manifestHash, 32);
  }
  return out;
}
const parts = (c) => [utf8(c.account), utf8(c.generation)];
const ikm = (bytes, use) => crypto.subtle.importKey('raw', bytes, 'HKDF', false, [use]);
const hkdf = (salt, info) => ({ name: 'HKDF', hash: 'SHA-256', salt, info });
async function commitment(c, key) {
  const input = frame(label('key commitment'), ...parts(c), c.epoch, key);
  try { return await sha256(input); } finally { input.fill(0); }
}
const aad = (c, header) => frame(label('key wrap aad'), ...parts(c), c.manifestHash, c.add, header.subarray(0, 103));

function parseManifest(wrapper) {
  if (!(wrapper instanceof Uint8Array)) refuse('type');
  if (wrapper.length > 65536) refuse('size');
  const root = object(parseStrict(wrapper, 'manifest'), 'manifest');
  members(root, ['body', 'sig', 'uv'], ['body', 'sig'], 'manifest');
  const bodyBytes = fromBase64Url(string(root.get('body'), 'manifest.body'), 'manifest.body');
  const sig = signature(root.get('sig'), 'manifest.sig');
  let uv = null;
  if (root.has('uv')) {
    const u = object(root.get('uv'), 'manifest.uv');
    members(u, ['by'], [], 'manifest.uv');
    if (!u.has('by')) refuse('value');
    uv = parseAssertion(u.get('by'), 'manifest.uv.by');
  }
  const size = bodyBytes.length + sig.length + (uv ? uv.authenticatorData.length + uv.clientDataJSON.length + uv.signature.length : 0);
  if (size > 8192) refuse('size');
  const b = object(parseStrict(bodyBytes, 'body'), 'body');
  if (!b.has('v')) refuse('missing-member');
  if (b.get('v').t !== 'number' || b.get('v').raw !== '1') refuse('version');
  const fields = ['account', 'by', 'commitment', 'epoch', 'generation', 'heads', 'previous', 'v'];
  members(b, fields, fields, 'body');
  const text = (name) => string(b.get(name), `body.${name}`);
  const hash = (name) => fromBase64Url(text(name), `body.${name}`, 32);
  const account = text('account');
  if (!/^[0-9]{1,20}$/.test(account)) refuse('account');
  const by = id(b.get('by'), 'body.by'), commitment = hash('commitment'), epoch = id(b.get('epoch'), 'body.epoch');
  const generation = id(b.get('generation'), 'body.generation'), heads = hashes(b.get('heads'), 'body.heads', 1, 4);
  const previous = hash('previous');
  const body = { account, by, commitment: text('commitment'), epoch, generation, heads: heads.map((_, i) => b.get('heads').items[i].v), previous: text('previous'), v: 1 };
  if (!equal(bodyBytes, utf8(canonical(body)))) refuse('canonical');
  return { body, bodyBytes, sig, uv, commitment, heads, previous };
}
const sameHeads = (a, b) => a.length === b.length && a.every((h, i) => equal(h, b[i]));

function activePerson(roster, by) {
  const add = roster.state.activeAdd(by);
  if (add === null || !isPerson(roster.graph.at(add).body.device.kind)) refuse('signer');
  if (roster.onProbation(add) || roster.held.has(by)) refuse('probation');
  return add;
}
async function authenticateManifest(m, roster) {
  if (m.body.account !== roster.account) refuse('account');
  if (m.body.generation !== roster.generation) refuse('generation');
  if (!sameHeads(m.heads, roster.heads)) refuse('heads');
  const add = activePerson(roster, m.body.by), device = roster.graph.at(add).body.device;
  if (!(await verify(device.sign, frame(label('key manifest'), m.bodyBytes), m.sig))) refuse('signature');
  const presence = await presenceProof(m.bodyBytes, device, 'account-key', m.uv);
  if (presence !== null) refuse(presence);
  if (roster.signerKeyCollides(add)) refuse('host-key');
  return roster.graph.at(add).hash;
}

// Roster inputs are independently verified, stable RosterVerifier snapshots, NEVER relay keys.
// pinnedHash is this account/generation's protected accepted hash or authenticated peer anchor.
// readHistory(locator) returns received wrapper bytes, or null when missing/unavailable.
// Historical snapshots retain their local admission/probation evidence at the named frontier.
// No pin/key is persisted here; callers must condition acceptance on unchanged protected state.
export async function verifyEpochManifest(wrapper, { roster, pinnedHash, readHistory, historicalRosters = [] }) {
  try {
    const current = parseManifest(wrapper);
    const issuer = await authenticateManifest(current, roster);
    if (!(pinnedHash instanceof Uint8Array) || pinnedHash.length !== 32) refuse('pin');
    const pin = new Uint8Array(pinnedHash), hash = await sha256(current.bodyBytes), seen = new Set();
    let m = current, link = hash;
    while (!equal(link, pin)) {
      const key = hex(link);
      if (seen.has(key) || m.previous.every((b) => b === 0)) refuse('history');
      seen.add(key);
      link = m.previous;
      if (equal(link, pin)) break;
      if (typeof readHistory !== 'function') refuse('history');
      const predecessor = await readHistory(hex(link.subarray(0, 16)));
      if (!(predecessor instanceof Uint8Array)) refuse('history');
      m = parseManifest(predecessor);
      if (!equal(await sha256(m.bodyBytes), link)) refuse('history');
      const past = [roster, ...historicalRosters].find((r) =>
        r.account === roster.account && r.generation === roster.generation && sameHeads(m.heads, r.heads));
      if (!past || !m.heads.every((h) => roster.holds(h))) refuse('history');
      await authenticateManifest(m, past);
    }
    // Crypto/history awaits must not let a roster change admit a now-removed issuer.
    if (!sameHeads(current.heads, roster.heads)) refuse('heads');
    const add = activePerson(roster, current.body.by);
    if (!equal(issuer, roster.graph.at(add).hash)) refuse('signer');
    if (roster.signerKeyCollides(add)) refuse('host-key');
    return { body: current.body, bodyBytes: current.bodyBytes, hash, commitment: current.commitment };
  } catch (e) {
    if (e instanceof RosterFormatError) refuse(e.code);
    throw e;
  }
}

// Section 3's key commitment, for a manifest that names it (section 6's Phase 1 profile).
export async function keyCommitment(epochKey, c) {
  const key = fixed(epochKey, 32);
  try { return await commitment(context(c), key); } finally { key.fill(0); }
}

// Context uses protocol lowercase hex strings; keys, points and sealed objects are Uint8Arrays.
export async function deriveRecordKey(epochKey, c) {
  const ctx = context(c), kind = c.kind, id = c.id;
  if (!['order', 'marker'].includes(kind) || typeof id !== 'string' || !/^[a-z0-9-]{1,32}$/.test(id)) refuse('record');
  const key = fixed(epochKey, 32);
  try {
    return new Uint8Array(await crypto.subtle.deriveBits(hkdf(ctx.epoch,
      frame(label('record key'), ...parts(ctx), utf8(kind), utf8(id))), await ikm(key, 'deriveBits'), 256));
  } finally { key.fill(0); }
}
async function kek(privateKey, point, ephemeralPublic, c, use) {
  if (!isPoint(point)) refuse('point');
  const publicKey = await crypto.subtle.importKey('raw', point, { name: 'ECDH', namedCurve: 'P-256' }, false, []);
  const shared = new Uint8Array(await crypto.subtle.deriveBits({ name: 'ECDH', public: publicKey }, privateKey, 256));
  try {
    const salt = await sha256(frame(label('key wrap salt'), ...parts(c), c.epoch));
    const info = frame(label('key wrap'), c.recipient, c.add, ephemeralPublic);
    return await crypto.subtle.deriveKey(hkdf(salt, info), await ikm(shared, 'deriveKey'),
      { name: 'AES-GCM', length: 256 }, false, [use]);
  } finally { shared.fill(0); }
}
const gcm = (nonce, additionalData) => ({ name: 'AES-GCM', iv: nonce, additionalData, tagLength: 128 });

export async function wrapEpochKey(epochKey, c, recipientPoint) {
  const ctx = context(c, true), point = fixed(recipientPoint, 65);
  if (!isPoint(point)) refuse('point');
  const key = fixed(epochKey, 32);
  let ephemeral;
  try {
    if (!equal((await sha256(point)).subarray(0, 16), ctx.recipient)) refuse('recipient');
    ephemeral = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
    const pub = new Uint8Array(await crypto.subtle.exportKey('raw', ephemeral.publicKey));
    const out = new Uint8Array(163);
    out.set([65, 66, 75, 87, 1, 0]);
    out.set(ctx.epoch, 6); out.set(ctx.recipient, 22); out.set(pub, 38);
    out.set(crypto.getRandomValues(new Uint8Array(12)), 103);
    const aes = await kek(ephemeral.privateKey, point, pub, ctx, 'encrypt');
    out.set(new Uint8Array(await crypto.subtle.encrypt(gcm(out.subarray(103, 115), aad(ctx, out)), aes, key)), 115);
    return out;
  } finally {
    key.fill(0);
    // WebCrypto cannot erase CryptoKeys; non-extractable ephemeral material is never retained.
    ephemeral = null;
  }
}

// expectedCommitment MUST come from the already authenticated current manifest, not the wrap.
export async function unwrapEpochKey(recipientPrivateKey, c, sealed, expectedCommitment) {
  const ctx = context(c, true), object = fixed(sealed, 163), expected = fixed(expectedCommitment, 32);
  if (!equal(object.subarray(0, 6), Uint8Array.of(65, 66, 75, 87, 1, 0))) refuse('format');
  if (!equal(object.subarray(6, 22), ctx.epoch)) refuse('epoch');
  if (!equal(object.subarray(22, 38), ctx.recipient)) refuse('recipient');
  const pub = object.subarray(38, 103);
  const aes = await kek(recipientPrivateKey, pub, pub, ctx, 'decrypt');
  let key;
  try {
    key = new Uint8Array(await crypto.subtle.decrypt(gcm(object.subarray(103, 115), aad(ctx, object)), aes, object.subarray(115)));
  } catch (e) {
    if (e.name !== 'OperationError') throw e;
    refuse('tag');
  }
  try {
    if (!equal(await commitment(ctx, key), expected)) refuse('commitment');
    return new Uint8Array(key);
  } finally { key.fill(0); }
}
