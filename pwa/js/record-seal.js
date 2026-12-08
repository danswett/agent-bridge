// order-records.md §2: opaque bytes only. No key derivation, persistence or sync activation.
import { LIMITS } from './order-record.js';

export class RecordSealError extends Error {
  constructor(code) { super(code); this.name = 'RecordSealError'; this.code = code; }
}
const refuse = (code) => { throw new RecordSealError(code); };
const fixed = (b, length, code) => {
  if (!(b instanceof Uint8Array) || b.length !== length) { refuse(code); }
  return b;
};
const writerId = (writer) => Array.from(fixed(writer, 16, 'bad-header'), (b) => b.toString(16).padStart(2, '0')).join('');
function uint64(value) {
  if (typeof value === 'number' && Number.isSafeInteger(value)) { value = BigInt(value); }
  if (typeof value !== 'bigint' || value < 0n || value >= (1n << 64n)) { refuse('bad-counter'); }
  return value;
}
function checkCounter(writer, counter, counters) {
  const floor = counters.get(writerId(writer));
  if (floor !== undefined && uint64(counter) < uint64(floor)) { refuse('backward-counter'); }
}
function aad({ account, kind, id }, header) {
  if (typeof account !== 'string' || !account.length || account.length > 20 || /[^0-9]/.test(account) ||
      !['order', 'marker', 'keywrap', 'manifest', 'fleet'].includes(kind) ||
      typeof id !== 'string' || !id.length || id.length > 32 || /[^a-z0-9-]/.test(id)) { refuse('bad-context'); }
  const prefix = new TextEncoder().encode(`abr1\0${account}\0${kind}\0${id}\0`);
  const out = new Uint8Array(prefix.length + 78);
  out.set(prefix);
  out.set(header.subarray(0, 78), prefix.length);
  return out;
}
function objectBytes(bytes) {
  if (!(bytes instanceof Uint8Array)) { refuse('bad-object'); }
  if (bytes.length > LIMITS.bytes) { refuse('too-large'); }
  if (bytes.length < LIMITS.overhead) { refuse('too-short'); }
  const copy = new Uint8Array(bytes);
  if (copy[0] !== 65 || copy[1] !== 66 || copy[2] !== 83 || copy[3] !== 82 ||
      copy[4] !== 1 || copy[5] !== 0) { refuse('bad-format'); }
  return copy;
}
const importKey = (key, use) => crypto.subtle.importKey('raw', fixed(key, 32, 'bad-key'), 'AES-GCM', false, [use]);

export function sealedSize(plaintextBytes) {
  if (!(plaintextBytes instanceof Uint8Array)) { refuse('bad-plaintext'); }
  return plaintextBytes.length + LIMITS.overhead;
}

// counters is a per-record Map<lowercase writer hex, uint64>; retain only authenticated floors.
// Equal counters allow rereads. Callers advance their seal counter and persist history themselves.
export async function chainFields({ writer, counter }, { counters = new Map(), lastSealed = null } = {}) {
  writer = new Uint8Array(fixed(writer, 16, 'bad-header'));
  counter = uint64(counter);
  checkCounter(writer, counter, counters);
  const predecessor = lastSealed === null ? new Uint8Array(32)
    : new Uint8Array(await crypto.subtle.digest('SHA-256', objectBytes(lastSealed)));
  return { writer, counter, predecessor };
}

// All byte inputs are Uint8Arrays; counters are bigint (or safe nonnegative integers).
// Nonces have no public injection seam: tests mock getRandomValues, never supply a nonce.
export async function seal(recordKey, fields, plaintextBytes) {
  const size = sealedSize(plaintextBytes);
  if (size > LIMITS.bytes) { refuse('too-large'); }
  const out = new Uint8Array(size);
  out.set([65, 66, 83, 82, 1, 0]);
  out.set(fixed(fields.epochId, 16, 'bad-header'), 6);
  out.set(fixed(fields.writer, 16, 'bad-header'), 22);
  new DataView(out.buffer).setBigUint64(38, uint64(fields.counter), false);
  out.set(fixed(fields.predecessor, 32, 'bad-header'), 46);
  const additionalData = aad(fields, out);
  out.set(crypto.getRandomValues(new Uint8Array(12)), 78);
  const plaintext = new Uint8Array(plaintextBytes);
  const key = await importKey(recordKey, 'encrypt');
  out.set(new Uint8Array(await crypto.subtle.encrypt({
    name: 'AES-GCM', iv: out.subarray(78, 90), additionalData, tagLength: 128,
  }, key, plaintext)), 90);
  return out;
}

// This authenticates the envelope, not the plaintext schema or roster/epoch admission.
// Supply retained per-record counters to refuse backward objects before using any plaintext.
export async function open(recordKey, context, sealedBytes, { counters = new Map() } = {}) {
  const sealed = objectBytes(sealedBytes);
  const additionalData = aad(context, sealed);
  const key = await importKey(recordKey, 'decrypt');
  let plaintextBytes;
  try {
    plaintextBytes = new Uint8Array(await crypto.subtle.decrypt({
      name: 'AES-GCM', iv: sealed.subarray(78, 90), additionalData, tagLength: 128,
    }, key, sealed.subarray(90)));
  } catch (e) {
    if (e.name !== 'OperationError') { throw e; }
    refuse('bad-tag');
  }
  const writer = sealed.slice(22, 38), counter = new DataView(sealed.buffer).getBigUint64(38, false);
  checkCounter(writer, counter, counters);
  return { epochId: sealed.slice(6, 22), writer, counter, predecessor: sealed.slice(46, 78),
    nonce: sealed.slice(78, 90), plaintextBytes };
}
