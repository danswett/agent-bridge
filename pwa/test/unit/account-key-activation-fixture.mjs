// PUBLIC TEST-ONLY oracle and state model, never a production bootstrap path.
import { createHash } from 'node:crypto';
import { der } from '../../js/roster/p256.js';
import { frame, utf8 } from '../../js/roster/framing.js';
import { canonical } from '../../js/order-record.js';

const hash = (b) => createHash('sha256').update(b).digest();
const b64 = (b) => Buffer.from(b).toString('base64url');
export function activationVectors(v) {
  const m0 = hash(v.manifest.body).toString('hex'), m1 = hash(v.successor.manifest.body).toString('hex');
  const body = canonical({ ...JSON.parse(v.successor.manifest.body),
    heads: [b64(Buffer.alloc(32, 0xcc))], previous: b64(Buffer.from(m1, 'hex')) });
  // Fixed ECDSA nonce 1 and public scalar 3; ONLY for this immutable test fixture.
  const n = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n;
  const r = 0x6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296n;
  const z = BigInt(`0x${hash(frame(utf8('agent-bridge account key manifest v1'), utf8(body))).toString('hex')}`);
  const s = (z + 3n * r) % n, sig = der(r, s > n / 2n ? n - s : s);
  const m2 = hash(body).toString('hex');
  return {
    about: 'PUBLIC TEST-ONLY. M0/M1 refer to the unchanged manifest/successor. Synthetic verified roster ancestry is M0 < M1 < M2; not a roster proof. First-pin context is authenticated Noise application data, not a relay anchor.',
    history: { hashes: [m0, m1, m2], locators: [m0, m1, m2].map((h) => h.slice(0, 32)),
      m2: { body, wrapper: JSON.stringify({ body: b64(utf8(body)), sig: b64(sig) }) },
      walk: [m2, m1, m0] },
    firstPin: { account: v.context.account, generation: v.context.generation,
      handshake: 'ab'.repeat(32), holder: '11'.repeat(16), holderAdd: '22'.repeat(32),
      recipient: v.context.recipient, recipientAdd: v.context.add,
      heads: JSON.parse(v.successor.manifest.body).heads, manifestHash: m1 },
  };
}

// Trusted input is the independently authenticated channel and current roster snapshot.
// The callback models their recheck plus protected absent-only atomic commit.
export async function firstPinReference(state, offer, trusted, verify, commit) {
  if (state.pin !== null) throw new Error('pin-present-or-unreadable');
  if (!trusted || canonical(offer.context) !== canonical(trusted)) throw new Error('binding');
  const accepted = await verify(offer, trusted);
  if (accepted.hash !== trusted.manifestHash) throw new Error('manifest-hash');
  return commit(trusted, accepted);
}
