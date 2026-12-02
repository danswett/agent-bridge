// account-key.md sections 3/4 primitives only; NOT manifest or roster authentication.
// Callers MUST first verify the manifest/history/presence and exact ACTIVE person admission.
// No production caller until those gates, protected storage and epoch cutover are implemented.
import { frame, utf8, sha256 } from './roster/framing.js';
import { isPoint } from './roster/p256.js';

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
