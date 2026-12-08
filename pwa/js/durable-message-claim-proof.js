// Claim-signing v2 crypto (docs/design/durable-message-claim-bytes.md, "What is authenticated"):
// the PWA's side of what .NET's DurableMessageAdmission signs and proves. ECDSA P-256/SHA-256 over
// the whole canonical frame as strict minimal low-S DER, and a device proof keyed by HKDF over the
// full 32-byte ECDH x-coordinate. Pure and unwired: nothing sends these yet.
import { encodeClaim } from './durable-message-claim-bytes.js';
import { frame, utf8, sha256, hmacSha256 } from './roster/framing.js';
import { isPoint, readDer, isLowS, fromRaw, verify } from './roster/p256.js';

export const DEVICE_PROOF_DOMAIN = 'agent-bridge durable message device proof v2';
// Wire.ProofMac's label: part of the relay's proof, so it keeps its s4 spelling.
const PROOF_LABEL = utf8('agent-bridge-s4-relay-proof');

// The frame, its SHA-256 (the proof's salt and nonce) and the HKDF info; ClaimBytesError passes through.
export async function claimProofInput(claim) {
  const bytes = encodeClaim(claim);
  const b = claim.binding;
  const info = frame(utf8(DEVICE_PROOF_DOMAIN), utf8(b.account), utf8(b.senderHost), utf8(b.targetHost));
  return { frame: bytes, nonce: await sha256(bytes), info };
}

// local is a P256KeyPair (noise-p256.js); its dh throws for a peer that is not a curve point.
export async function deviceProof(local, peer, claim) {
  const { nonce, info } = await claimProofInput(claim);
  const shared = await local.dh(peer);
  let key;
  try {
    const ikm = await crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveBits']);
    key = new Uint8Array(await crypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: nonce, info }, ikm, 256));
    const account = utf8(claim.binding.account);
    const data = new Uint8Array(PROOF_LABEL.length + nonce.length + account.length);
    data.set(PROOF_LABEL, 0);
    data.set(nonce, PROOF_LABEL.length);
    data.set(account, PROOF_LABEL.length + nonce.length);
    return await hmacSha256(key, data);
  } finally {
    shared.fill(0);
    key?.fill(0);
  }
}

export async function verifyDeviceProof(local, peer, claim, proof) {
  if (!(proof instanceof Uint8Array) || proof.length !== 32) return false;
  const expected = await deviceProof(local, peer, claim);
  let diff = 0;
  for (let i = 0; i < 32; i++) diff |= expected[i] ^ proof[i];
  return diff === 0;
}

// privateKey is an ECDSA P-256 CryptoKey with 'sign'; WebCrypto's raw r||s becomes low-S DER.
export async function signClaim(privateKey, claim) {
  const bytes = encodeClaim(claim);
  return fromRaw(new Uint8Array(await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, privateKey, bytes)));
}

// False for a key that is not an uncompressed curve point, non-minimal or trailing DER, high S,
// or a signature over any other frame.
export async function verifyClaimSignature(signingPublic, claim, signature) {
  if (!(signingPublic instanceof Uint8Array) || !isPoint(signingPublic)) return false;
  if (!(signature instanceof Uint8Array)) return false;
  const rs = readDer(signature);
  if (!rs || !isLowS(rs.s)) return false;
  return verify(signingPublic, encodeClaim(claim), signature);
}
