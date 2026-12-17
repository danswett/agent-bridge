// Claim-signing v2 crypto (#5118, docs/design/durable-message-claim-bytes.md, slice 4): the PWA
// signs, verifies and proves over the shared fixture's authenticated claim exactly as .NET does
// (DurableMessageAdmission.cs). Every published artifact verifies here, and the JavaScript one
// verifies in DurableMessageAdmissionTests.cs too.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  claimProofInput, deviceProof, verifyDeviceProof, signClaim, verifyClaimSignature, DEVICE_PROOF_DOMAIN,
} from '../../js/durable-message-claim-proof.js';
import { ClaimBytesError } from '../../js/durable-message-claim-bytes.js';
import { P256KeyPair } from '../../js/noise-p256.js';
import { readDer, isLowS, fromRaw, der } from '../../js/roster/p256.js';
import { base64Url, fromHex, hex } from '../../js/roster/codec.js';

const fixture = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/durable-message-claim.json', import.meta.url), 'utf8'));
const auth = fixture.authenticated;
const claim = () => structuredClone(auth.claim);
const N = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n;
const pub = (name) => fromHex(auth.keys[name].public);

async function pair(name) {
  const p = pub(name);
  return P256KeyPair.fromParameters(fromHex(auth.keys[name].d), p.subarray(1, 33), p.subarray(33));
}

async function signingKey(name) {
  const p = pub(name);
  const jwk = { kty: 'EC', crv: 'P-256', d: base64Url(fromHex(auth.keys[name].d)), x: base64Url(p.subarray(1, 33)), y: base64Url(p.subarray(33)) };
  return crypto.subtle.importKey('jwk', jwk, { name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign']);
}

const flip = (bytes, at = 0) => { const out = Uint8Array.from(bytes); out[at] ^= 1; return out; };

test('the nonce, HKDF info and frame are the published ones', async () => {
  const input = await claimProofInput(claim());
  assert.equal(hex(input.frame), auth.frame);
  assert.equal(hex(input.nonce), auth.frameSha256);
  assert.equal(hex(input.info), auth.hkdfInfo);
  assert.equal(DEVICE_PROOF_DOMAIN, auth.deviceProofDomain);
});

test('the device proof keeps the leading zero of the shared secret and matches from both ends', async () => {
  const sender = await pair('sender');
  const target = await pair('target');
  const shared = await sender.dh(pub('target'));
  assert.equal(shared.length, 32);
  assert.equal(shared[0], 0);
  assert.equal(hex(shared), auth.sharedSecret);
  assert.equal(hex(await deviceProof(sender, pub('target'), claim())), auth.proof);
  assert.equal(hex(await deviceProof(target, pub('sender'), claim())), auth.proof);
  assert.equal(await verifyDeviceProof(target, pub('sender'), claim(), fromHex(auth.proof)), true);
});

test('a device proof uses the original account when the claim changes while awaiting', async () => {
  const sender = await pair('sender');
  const c = claim();
  const pending = deviceProof(sender, pub('target'), c);
  c.binding.account = '8';
  assert.equal(hex(await pending), auth.proof);
});

test('a device proof is refused for a changed proof, claim, account or key', async () => {
  const target = await pair('target');
  const proof = fromHex(auth.proof);
  assert.equal(await verifyDeviceProof(target, pub('sender'), claim(), flip(proof, 31)), false);
  assert.equal(await verifyDeviceProof(target, pub('sender'), claim(), proof.subarray(0, 31)), false);
  assert.equal(await verifyDeviceProof(target, pub('sender'), claim(), new Uint8Array([...proof, 0])), false);
  assert.equal(await verifyDeviceProof(target, pub('sender'), claim(), hex(proof)), false);
  assert.equal(await verifyDeviceProof(target, pub('signer'), claim(), proof), false);
  for (const change of [
    (c) => { c.binding.account = '8'; },
    (c) => { c.binding.targetSession = 'other-session'; },
    (c) => { c.dataSha256 = base64Url(new Uint8Array(32)); },
  ]) {
    const c = claim();
    change(c);
    assert.equal(await verifyDeviceProof(target, pub('sender'), c, proof), false);
  }
  await assert.rejects(verifyDeviceProof(target, flip(pub('sender'), 64), claim(), proof));
});

test('every published artifact is strict low-S DER that verifies under the signer key', async () => {
  const producers = auth.artifacts.map((a) => a.producer);
  assert.ok(producers.some((p) => p.startsWith('.NET')));
  assert.ok(producers.some((p) => p.startsWith('JavaScript')));
  for (const a of auth.artifacts) {
    assert.equal(a.signingVersion, 2, a.producer);
    const signature = fromHex(a.signature);
    const rs = readDer(signature);
    assert.ok(rs && isLowS(rs.s), a.producer);
    assert.equal(await verifyClaimSignature(pub('signer'), claim(), signature), true, a.producer);
    assert.equal(await verifyClaimSignature(pub('sender'), claim(), signature), false, a.producer);
  }
});

test('a PWA signature is low-S DER over the frame and fails for another claim', async () => {
  const key = await signingKey('signer');
  for (let i = 0; i < 4; i++) {
    const signature = await signClaim(key, claim());
    const rs = readDer(signature);
    assert.ok(rs && isLowS(rs.s));
    assert.equal(await verifyClaimSignature(pub('signer'), claim(), signature), true);
    const c = claim();
    c.binding.request = '00112233-4455-6677-8899-aabbccddeef0';
    assert.equal(await verifyClaimSignature(pub('signer'), c, signature), false);
  }
  const c = claim();
  c.action = 'session.send';
  await assert.rejects(signClaim(key, c), (e) => e instanceof ClaimBytesError && e.code === 'action');
});

test('raw r||s converts to minimal low-S DER, and every other spelling of a signature is refused', async () => {
  const signature = fromHex(auth.artifacts[0].signature);
  const { r, s } = readDer(signature);
  const raw = (rv, sv) => fromHex(rv.toString(16).padStart(64, '0') + sv.toString(16).padStart(64, '0'));
  assert.deepEqual(fromRaw(raw(r, s)), signature);
  assert.deepEqual(fromRaw(raw(r, N - s)), signature);
  const refused = [
    der(r, N - s),
    raw(r, s),
    new Uint8Array([...signature, 0]),
    Uint8Array.from([0x30, signature[1] + 1, 0x02, signature[3] + 1, 0, ...signature.subarray(4)]),
    flip(signature, signature.length - 1),
    new Uint8Array(0),
  ];
  for (const bad of refused) assert.equal(await verifyClaimSignature(pub('signer'), claim(), bad), false, hex(bad));
  assert.equal(await verifyClaimSignature(flip(pub('signer'), 64), claim(), signature), false);
  assert.equal(await verifyClaimSignature(pub('signer').subarray(1), claim(), signature), false);
});
