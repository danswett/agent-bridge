import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { frame, utf8, sha256 } from '../../js/roster/framing.js';
import { fromRaw, verify, checkRosterSignature, isPoint } from '../../js/roster/p256.js';

const file = new URL('../../../docs/protocol/vectors/account-key.json', import.meta.url);
const hex = (b) => Buffer.from(b).toString('hex');
const bytes = (s) => new Uint8Array(Buffer.from(s, 'hex'));
const b64 = (b) => Buffer.from(b).toString('base64url');
const concat = (...parts) => new Uint8Array(Buffer.concat(parts));
const canonical = (o) => JSON.stringify(o, Object.keys(o).sort());
const label = (name) => utf8(`agent-bridge account ${name} v1`);
const scalar = (n) => b64(bytes(n.toString(16).padStart(64, '0')));
// Public test scalars 1/4 (ephemerals), 2 (recipient), 3 (signer); never product keys.
const points = [
  '046b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c2964fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5',
  '047cf27b188d034f7e8a52380304b51ac3c08969e277f21b35a60b48fc4766997807775510db8ed040293d9ac69f7430dbba7dade63ce982299e04b79d227873d1',
  '045ecbe4d1a6330a44c8f7ef951d4bf165e6c6b721efada985fb41661bc6e7fd6c8734640c4998ff7e374b06ce1a64a2ecd82ab036384fb83d9a79b127a27d5032',
  '04e2534a3532d08fbba02dde659ee62bd0031fe2db785596ef509302446b030852e0f1575a4c633cc719dfee5fda862d764efc96c3f30ee0055c42c23f184ed8c6',
].map(bytes);
async function privateKey(n, name = 'ECDH') {
  const p = points[n - 1];
  return crypto.subtle.importKey('jwk', { kty: 'EC', crv: 'P-256', x: b64(p.slice(1, 33)), y: b64(p.slice(33)), d: scalar(n) },
    { name, namedCurve: 'P-256' }, false, [name === 'ECDH' ? 'deriveBits' : 'sign']);
}
async function dh(key, point) {
  assert.ok(isPoint(point), 'point');
  const pub = await crypto.subtle.importKey('raw', point, { name: 'ECDH', namedCurve: 'P-256' }, false, []);
  return new Uint8Array(await crypto.subtle.deriveBits({ name: 'ECDH', public: pub }, key, 256));
}
async function hkdf(ikm, salt, info) {
  const key = await crypto.subtle.importKey('raw', ikm, 'HKDF', false, ['deriveBits']);
  return new Uint8Array(await crypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt, info }, key, 256));
}
const commitment = (c, key) => sha256(frame(label('key commitment'), utf8(c.account), utf8(c.generation), bytes(c.epoch), key));
const recordInfo = (c) => frame(label('record key'), utf8(c.account), utf8(c.generation), utf8(c.kind), utf8(c.id));
const saltOf = (c) => sha256(frame(label('key wrap salt'), utf8(c.account), utf8(c.generation), bytes(c.epoch)));
const infoOf = (c, pub) => frame(label('key wrap'), bytes(c.recipient), bytes(c.add), pub);
const aadOf = (c, header) => frame(label('key wrap aad'), utf8(c.account), utf8(c.generation), bytes(c.manifestHash), bytes(c.add), header.slice(0, 103));
async function gcm(op, key, nonce, aad, data) {
  const k = await crypto.subtle.importKey('raw', key, 'AES-GCM', false, [op]);
  return new Uint8Array(await crypto.subtle[op]({ name: 'AES-GCM', iv: nonce, additionalData: aad, tagLength: 128 }, k, data));
}
async function manifest(body, savedSig) {
  const signed = frame(label('key manifest'), utf8(body));
  const sig = savedSig ? bytes(savedSig) : fromRaw(new Uint8Array(await crypto.subtle.sign(
    { name: 'ECDSA', hash: 'SHA-256' }, await privateKey(3, 'ECDSA'), signed)));
  return { body, public: hex(points[2]), signed: hex(signed), sig: hex(sig),
    presenceChallenge: hex(await sha256(frame(utf8('agent-bridge presence v1'), utf8('account-key'), utf8(body)))),
    wrapper: JSON.stringify({ body: b64(utf8(body)), sig: b64(sig) }) };
}
async function generate(saved = {}) {
  const c = { account: '12345', generation: '404142434445464748494a4b4c4d4e4f', epoch: '202122232425262728292a2b2c2d2e2f',
    key: hex(Uint8Array.from({ length: 32 }, (_, i) => i)), recipient: hex((await sha256(points[1])).slice(0, 16)),
    add: '55'.repeat(32), kind: 'order', id: 'yours' };
  const body = canonical({ account: c.account, by: c.recipient, commitment: b64(await commitment(c, bytes(c.key))),
    epoch: c.epoch, generation: c.generation, heads: [b64(bytes('66'.repeat(32)))], previous: b64(new Uint8Array(32)), v: 1 });
  c.manifestHash = hex(await sha256(utf8(body)));
  const current = await manifest(body, saved.manifest?.sig);
  const salt = await saltOf(c), info = infoOf(c, points[0]), shared = await dh(await privateKey(1), points[1]);
  const kek = await hkdf(shared, salt, info), nonce = bytes('707172737475767778797a7b');
  const header = concat(utf8('ABKW'), bytes('0100'), bytes(c.epoch), bytes(c.recipient), points[0], nonce);
  const aad = aadOf(c, header);
  const nextBody = canonical({ ...JSON.parse(body), heads: [b64(bytes('99'.repeat(32)))], previous: b64(bytes(c.manifestHash)) });
  const next = { ...c, manifestHash: hex(await sha256(utf8(nextBody))) };
  const nextHeader = concat(header.slice(0, 38), points[3], bytes('808182838485868788898a8b'));
  const nextKek = await hkdf(await dh(await privateKey(4), points[1]), salt, infoOf(next, points[3]));
  return { about: 'PUBLIC TEST-ONLY scalars 1/4(ephemerals), 2(recipient), 3(signer); fixed entropy, never production keys.',
    context: c, manifest: current,
    record: { salt: c.epoch, info: hex(recordInfo(c)), key: hex(await hkdf(bytes(c.key), bytes(c.epoch), recordInfo(c))) },
    wrap: { header: hex(header), shared: hex(shared), salt: hex(salt), info: hex(info), kek: hex(kek), aad: hex(aad),
      sealed: hex(concat(header, await gcm('encrypt', kek, nonce, aad, bytes(c.key)))) },
    successor: { manifest: await manifest(nextBody, saved.successor?.manifest.sig), manifestHash: next.manifestHash,
      sealed: hex(concat(nextHeader, await gcm('encrypt', nextKek, nextHeader.slice(103), aadOf(next, nextHeader), bytes(c.key)))) },
    refusedContexts: [{ account: '12346' }, { generation: '50'.repeat(16) }, { epoch: '60'.repeat(16) },
      { recipient: '00'.repeat(16) }, { add: '77'.repeat(32) }, { manifestHash: '88'.repeat(32) }] };
}
if (process.env.UPDATE_PROTOCOL_VECTORS === '1') writeFileSync(file, `${JSON.stringify(await generate(), null, 2)}\n`);
const v = JSON.parse(readFileSync(file, 'utf8')), c = v.context;

async function open(object, context = c) {
  assert.equal(object.length, 163, 'size');
  assert.equal(hex(object.slice(0, 6)), hex(concat(utf8('ABKW'), bytes('0100'))), 'format');
  assert.equal(hex(object.slice(6, 22)), context.epoch, 'epoch');
  assert.equal(hex(object.slice(22, 38)), context.recipient, 'recipient');
  const pub = object.slice(38, 103), salt = await saltOf(context);
  const kek = await hkdf(await dh(await privateKey(2), pub), salt, infoOf(context, pub));
  const key = await gcm('decrypt', kek, object.slice(103, 115), aadOf(context, object), object.slice(115));
  assert.equal(b64(await commitment(context, key)), JSON.parse(v.manifest.body).commitment, 'commitment');
  return key;
}
test('the committed manifest signature and deterministic derivation bytes replay', async () => {
  assert.deepEqual(await generate(v), v);
  for (const m of [v.manifest, v.successor.manifest]) {
    checkRosterSignature(bytes(m.sig), 'manifest');
    assert.ok(await verify(bytes(m.public), bytes(m.signed), bytes(m.sig)));
  }
  const changed = bytes(v.manifest.signed); changed[changed.length - 2] ^= 1;
  assert.equal(await verify(bytes(v.manifest.public), changed, bytes(v.manifest.sig)), false);
  assert.deepEqual(await open(bytes(v.wrap.sealed)), bytes(c.key));
});
test('a verified successor retaining the key needs a wrap refreshed against its new hash', async () => {
  const next = { ...c, manifestHash: v.successor.manifestHash };
  assert.deepEqual(await open(bytes(v.successor.sealed), next), bytes(c.key));
  await assert.rejects(() => open(bytes(v.wrap.sealed), next));
  await assert.rejects(() => open(bytes(v.successor.sealed), c));
});
test('HKDF separates record names, accounts, generations, epochs and the wrap purpose', async () => {
  for (const change of [{ kind: 'marker' }, { id: 'o-0123456789abcdef' }, { account: '12346' }, { generation: '50'.repeat(16) }, { epoch: '60'.repeat(16) }]) {
    const other = { ...c, ...change };
    assert.notEqual(hex(await hkdf(bytes(c.key), bytes(other.epoch), recordInfo(other))), v.record.key);
  }
  const wrong = await hkdf(bytes(v.wrap.shared), bytes(v.wrap.salt), frame(utf8('agent-bridge command v1')));
  await assert.rejects(() => gcm('decrypt', wrong, bytes(v.wrap.header).slice(103), bytes(v.wrap.aad), bytes(v.wrap.sealed).slice(115)));
});
test('wraps refuse context substitution, corruption, bad points, format and sizes', async () => {
  for (const change of v.refusedContexts) {
    await assert.rejects(() => open(bytes(v.wrap.sealed), { ...c, ...change }));
  }
  for (const at of [0, 4, 5, 6, 22, 38, 70, 103, 115, 162]) {
    const altered = bytes(v.wrap.sealed); altered[at] ^= 1;
    await assert.rejects(() => open(altered), `byte ${at}`);
  }
  for (const object of [new Uint8Array(), bytes(v.wrap.sealed).slice(0, -1), concat(bytes(v.wrap.sealed), bytes('00'))]) {
    await assert.rejects(() => open(object));
  }
  const header = bytes(v.wrap.header), wrongKey = new Uint8Array(32);
  const validTagWrongKey = concat(header, await gcm('encrypt', bytes(v.wrap.kek), header.slice(103), bytes(v.wrap.aad), wrongKey));
  await assert.rejects(() => open(validTagWrongKey), /commitment/);
});
