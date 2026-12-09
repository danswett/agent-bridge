// Unwired logical import only: JSON is neither signing input nor current authorization.
import { encodeClaim, ClaimBytesError, isRequestSpelling } from './durable-message-claim-bytes.js';
import { parseStrict, object, members, string } from './roster/strict-json.js';
import { RosterFormatError } from './roster/refusal.js';

export const MAX_JSON_BYTES = 16384;
export class ClaimReaderError extends Error {
  constructor(code) {
    super(`durable message claim wrapper refused: ${code}`);
    this.name = 'ClaimReaderError';
    this.code = code;
  }
}

const WRAPPER = ['claimSigningVersion', 'claim'];
const CLAIM = ['binding', 'principal', 'dataSha256', 'action'];
const BINDING = ['account', 'senderHost', 'senderPrincipal', 'targetHost', 'targetSession', 'targetInstance', 'request', 'version'];
const PRINCIPAL = ['machine', 'add', 'session', 'instance', 'credential', 'agent', 'launcher', 'kind', 'identity'];
const refuse = (code) => { throw new ClaimBytesError(code); };
const number = (node, raw) => node?.t === 'number' && node.raw === raw;
const text = (node, name) => string(node.get(name), name);
const optional = (node, name) => node.get(name).t === 'null' ? null : text(node, name);
const texts = (node, names) => Object.fromEntries(names.map((name) => [name, text(node, name)]));
function schema(node, names, where) {
  const obj = object(node, where);
  members(obj, names, names, where);
  return obj;
}

export function parseClaim(utf8) {
  if (!(utf8 instanceof Uint8Array)) throw new ClaimReaderError('wrong-type');
  if (utf8.length > MAX_JSON_BYTES) throw new ClaimReaderError('too-large');
  try {
    const root = object(parseStrict(utf8, 'claim-wrapper'), 'claim-wrapper');
    if (!number(root.get('claimSigningVersion'), '2')) refuse('signing-version');
    members(root, WRAPPER, WRAPPER, 'claim-wrapper');
    const c = schema(root.get('claim'), CLAIM, 'claim');
    const b = schema(c.get('binding'), BINDING, 'binding');
    const p = schema(c.get('principal'), PRINCIPAL, 'principal');
    // Match .NET's request type/spelling checks before identity and other string fields.
    const request = text(b, 'request');
    if (!number(b.get('version'), '1') || !isRequestSpelling(request)) refuse('binding');
    if (p.get('identity').t !== 'null') refuse('principal');
    const claim = {
      binding: { ...texts(b, BINDING.slice(0, -2)), request, version: 1 },
      principal: {
        ...texts(p, ['machine', 'add', 'session', 'instance', 'agent', 'kind']),
        credential: optional(p, 'credential'), launcher: optional(p, 'launcher'), identity: null,
      },
      dataSha256: text(c, 'dataSha256'), action: text(c, 'action'),
    };
    // The byte codec owns all semantic bounds and canonical spellings.
    encodeClaim(claim);
    return claim;
  } catch (e) {
    if (e instanceof RosterFormatError) throw new ClaimReaderError(e.code === 'type' ? 'wrong-type' : e.code);
    throw e;
  }
}
