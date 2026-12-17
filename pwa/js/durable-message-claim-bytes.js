// Claim-signing version 2 (docs/design/durable-message-claim-bytes.md): the one byte spelling of a
// durable message claim, the same bytes as the .NET codec (DurableMessageClaimBytes.cs) for every
// claim and the same refusal category for every claim or frame it refuses. Five roster-framed
// parts: the admission-v2 domain, the eight-part binding frame, the nine-part principal frame,
// dataSha256 and action. Only the named fields are read, so a property's order in the claim object,
// JSON escaping and a computed sender id never reach the bytes. Pure: nothing signs or sends these
// bytes yet (signing is a later slice).
import { frame } from './roster/framing.js';
import { tryBase64Url, isId } from './roster/codec.js';

export const SIGNING_VERSION = 2;
export const ADMISSION_DOMAIN = 'agent-bridge durable message admission v2';
// The largest frame the field bounds allow once senderPrincipal is derived from machine/session.
export const MAX_FRAME_BYTES = 1362;

// code is one of 'binding', 'principal', 'body-hash', 'action', 'size', 'format', 'signing-version'.
export class ClaimBytesError extends Error {
  constructor(code) {
    super(`durable message claim refused: ${code}`);
    this.name = 'ClaimBytesError';
    this.code = code;
  }
}

const refuse = (code) => { throw new ClaimBytesError(code); };
const REQUEST = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const NIL_REQUEST = '00000000-0000-0000-0000-000000000000';
export const isRequestSpelling = (value) => typeof value === 'string' && REQUEST.test(value);

// Printable non-space ASCII (33-126) only, so each character is exactly one byte.
function text(value, max) {
  if (typeof value !== 'string' || value.length < 1 || value.length > max) return false;
  for (let i = 0; i < value.length; i++) {
    const c = value.charCodeAt(i);
    if (c < 33 || c > 126) return false;
  }
  return true;
}

const account = (v) => typeof v === 'string' && /^(0|[1-9][0-9]{0,19})$/.test(v);

// The exact unpadded length is checked first, so an oversized value is refused before decoding.
const base64 = (v, bytes) => typeof v === 'string' && v.length === Math.floor((bytes * 4 + 2) / 3) && tryBase64Url(v)?.length === bytes;

// Launch metadata is null (absent) or a string; empty is present and signed distinctly from null.
const optional = (v, ok) => v === null || v === '' || (typeof v === 'string' && ok(v));

function check(claim) {
  const b = claim?.binding;
  if (!b || typeof b !== 'object') refuse('binding');
  if (!account(b.account) || !isId(b.senderHost) || !isId(b.targetHost) || !text(b.targetSession, 256) ||
    !text(b.targetInstance, 256) || !isRequestSpelling(b.request) ||
    b.request === NIL_REQUEST || b.version !== 1) refuse('binding');
  const p = claim.principal;
  if (!p || typeof p !== 'object') refuse('principal');
  if (p.machine !== b.senderHost || !base64(p.add, 32) || !text(p.session, 128) || !base64(p.instance, 12) ||
    !optional(p.credential, (v) => base64(v, 16)) || !text(p.agent, 64) || !optional(p.launcher, (v) => text(v, 64)) ||
    p.kind !== 'agent' || p.identity !== null || b.senderPrincipal !== `agent:${p.machine}/${p.session}`) refuse('principal');
  if (!base64(claim.dataSha256, 32)) refuse('body-hash');
  if (claim.action !== 'session.reply') refuse('action');
}

// Only ever called on checked values, so every character is 33-126 (one byte each).
const ascii = (value) => Uint8Array.from(value, (c) => c.charCodeAt(0));
const encodeOptional = (value) => (value === null ? Uint8Array.of(0) : Uint8Array.of(1, ...ascii(value)));

export function encodeClaim(claim) {
  check(claim);
  const b = claim.binding;
  const p = claim.principal;
  const bytes = frame(
    ascii(ADMISSION_DOMAIN),
    frame(ascii(b.account), ascii(b.senderHost), ascii(b.senderPrincipal), ascii(b.targetHost),
      ascii(b.targetSession), ascii(b.targetInstance), ascii(b.request), ascii('1')),
    frame(ascii(p.machine), ascii(p.add), ascii(p.session), ascii(p.instance), encodeOptional(p.credential),
      ascii(p.agent), encodeOptional(p.launcher), ascii(p.kind), Uint8Array.of(0)),
    ascii(claim.dataSha256), ascii(claim.action));
  return bytes.length <= MAX_FRAME_BYTES ? bytes : refuse('size');
}

// Exactly `count` length-prefixed parts filling the bytes; each length is checked against the
// bytes actually left before anything is read.
function parts(bytes, count, code) {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const out = [];
  let at = 0;
  for (let i = 0; i < count; i++) {
    if (bytes.length - at < 4) refuse(code);
    const length = view.getUint32(at);
    if (length > bytes.length - at - 4) refuse(code);
    out.push(bytes.subarray(at + 4, at + 4 + length));
    at += 4 + length;
  }
  return at === bytes.length ? out : refuse(code);
}

// Byte-for-character (Latin-1), so a non-ASCII byte becomes a character the checks refuse rather
// than a replacement character.
const latin1 = (bytes) => String.fromCharCode(...bytes);

function decodeOptional(part) {
  if (part.length === 1 && part[0] === 0) return null;
  if (part.length >= 1 && part[0] === 1) return latin1(part.subarray(1));
  return refuse('principal');
}

export function decodeClaim(bytes) {
  if (!(bytes instanceof Uint8Array)) refuse('format');
  if (bytes.length > MAX_FRAME_BYTES) refuse('size');
  const top = parts(bytes, 5, 'format');
  if (latin1(top[0]) !== ADMISSION_DOMAIN) refuse('signing-version');
  const b = parts(top[1], 8, 'binding');
  const p = parts(top[2], 9, 'principal');
  // As in .NET, the request spelling and version are refused before the principal's markers.
  if (!isRequestSpelling(latin1(b[6])) || latin1(b[7]) !== '1') refuse('binding');
  if (p[8].length !== 1 || p[8][0] !== 0) refuse('principal');
  const claim = {
    binding: {
      account: latin1(b[0]), senderHost: latin1(b[1]), senderPrincipal: latin1(b[2]), targetHost: latin1(b[3]),
      targetSession: latin1(b[4]), targetInstance: latin1(b[5]), request: latin1(b[6]), version: 1,
    },
    principal: {
      machine: latin1(p[0]), add: latin1(p[1]), session: latin1(p[2]), instance: latin1(p[3]),
      credential: decodeOptional(p[4]), agent: latin1(p[5]), launcher: decodeOptional(p[6]), kind: latin1(p[7]), identity: null,
    },
    dataSha256: latin1(top[3]),
    action: latin1(top[4]),
  };
  check(claim);
  return claim;
}
