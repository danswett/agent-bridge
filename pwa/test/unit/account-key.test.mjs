import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { frame, utf8, sha256 } from '../../js/roster/framing.js';
import { verify, checkRosterSignature } from '../../js/roster/p256.js';
import { deriveRecordKey, wrapEpochKey, unwrapEpochKey, AccountKeyError } from '../../js/account-key.js';

const file = new URL('../../../docs/protocol/vectors/account-key.json', import.meta.url);
const hex = (b) => Buffer.from(b).toString('hex');
const bytes = (s) => new Uint8Array(Buffer.from(s, 'hex'));
const b64 = (b) => Buffer.from(b).toString('base64url');
const concat = (...parts) => new Uint8Array(Buffer.concat(parts));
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
async function gcm(op, key, nonce, aad, data) {
  const k = await crypto.subtle.importKey('raw', key, 'AES-GCM', false, [op]);
  return new Uint8Array(await crypto.subtle[op]({ name: 'AES-GCM', iv: nonce, additionalData: aad, tagLength: 128 }, k, data));
}
const v = JSON.parse(readFileSync(file, 'utf8')), c = v.context;

async function open(object, context = c) {
  return unwrapEpochKey(await privateKey(2), context, object,
    new Uint8Array(Buffer.from(JSON.parse(v.manifest.body).commitment, 'base64url')));
}
test('the committed manifest signature and deterministic derivation bytes replay', async () => {
  for (const m of [v.manifest, v.successor.manifest]) {
    checkRosterSignature(bytes(m.sig), 'manifest');
    assert.equal(hex(frame(utf8('agent-bridge account key manifest v1'), utf8(m.body))), m.signed);
    assert.ok(await verify(bytes(m.public), bytes(m.signed), bytes(m.sig)));
    assert.equal(hex(await sha256(frame(utf8('agent-bridge presence v1'), utf8('account-key'), utf8(m.body)))), m.presenceChallenge);
    assert.equal(JSON.parse(m.wrapper).body, b64(utf8(m.body)));
    assert.equal(JSON.parse(m.wrapper).sig, b64(bytes(m.sig)));
  }
  assert.equal(hex(await sha256(utf8(v.manifest.body))), c.manifestHash);
  assert.equal(hex(await sha256(utf8(v.successor.manifest.body))), v.successor.manifestHash);
  const first = JSON.parse(v.manifest.body), next = JSON.parse(v.successor.manifest.body);
  assert.equal(next.previous, b64(bytes(c.manifestHash)));
  assert.equal(next.epoch, first.epoch); assert.equal(next.commitment, first.commitment);
  assert.equal(first.epoch, c.epoch); assert.equal(first.account, c.account); assert.equal(first.generation, c.generation);
  const changed = bytes(v.manifest.signed); changed[changed.length - 2] ^= 1;
  assert.equal(await verify(bytes(v.manifest.public), changed, bytes(v.manifest.sig)), false);
  assert.deepEqual(await open(bytes(v.wrap.sealed)), bytes(c.key));
});
test('a verified successor retaining the key needs a wrap refreshed against its new hash', async () => {
  const next = { ...c, manifestHash: v.successor.manifestHash };
  assert.deepEqual(await open(bytes(v.successor.sealed), next), bytes(c.key));
  await assert.rejects(() => open(bytes(v.wrap.sealed), next), { name: 'AccountKeyError', code: 'tag' });
  await assert.rejects(() => open(bytes(v.successor.sealed), c), { name: 'AccountKeyError', code: 'tag' });
});
test('HKDF separates record names, accounts, generations, epochs and the wrap purpose', async () => {
  for (const change of [{ kind: 'marker' }, { id: 'o-0123456789abcdef' }, { account: '12346' }, { generation: '50'.repeat(16) }, { epoch: '60'.repeat(16) }]) {
    const other = { ...c, ...change };
    assert.notEqual(hex(await deriveRecordKey(bytes(c.key), other)), v.record.key);
  }
  const ikm = await crypto.subtle.importKey('raw', bytes(v.wrap.shared), 'HKDF', false, ['deriveBits']);
  const wrong = new Uint8Array(await crypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256',
    salt: bytes(v.wrap.salt), info: frame(utf8('agent-bridge command v1')) }, ikm, 256));
  await assert.rejects(() => gcm('decrypt', wrong, bytes(v.wrap.header).slice(103), bytes(v.wrap.aad), bytes(v.wrap.sealed).slice(115)));
});
test('wraps refuse context substitution, corruption, bad points, format and sizes', async () => {
  for (const change of v.refusedContexts) {
    const code = change.epoch ? 'epoch' : change.recipient ? 'recipient' : 'tag';
    await assert.rejects(() => open(bytes(v.wrap.sealed), { ...c, ...change }), { name: 'AccountKeyError', code });
  }
  for (const [at, code] of [[0, 'format'], [4, 'format'], [5, 'format'], [6, 'epoch'], [22, 'recipient'],
    [38, 'point'], [70, 'point'], [103, 'tag'], [115, 'tag'], [162, 'tag']]) {
    const altered = bytes(v.wrap.sealed); altered[at] ^= 1;
    await assert.rejects(() => open(altered), { name: 'AccountKeyError', code }, `byte ${at}`);
  }
  for (const object of [new Uint8Array(), bytes(v.wrap.sealed).slice(0, -1), concat(bytes(v.wrap.sealed), bytes('00'))]) {
    await assert.rejects(() => open(object), { name: 'AccountKeyError', code: 'length' });
  }
  const header = bytes(v.wrap.header), wrongKey = new Uint8Array(32);
  const validTagWrongKey = concat(header, await gcm('encrypt', bytes(v.wrap.kek), header.slice(103), bytes(v.wrap.aad), wrongKey));
  await assert.rejects(() => open(validTagWrongKey), /commitment/);
});
test('production derivation and fresh wraps replay the exact vectors without a public entropy seam', async (t) => {
  const derive = crypto.subtle.deriveBits.bind(crypto.subtle), deriveKey = crypto.subtle.deriveKey.bind(crypto.subtle);
  let firstShared;
  const record = mock.method(crypto.subtle, 'deriveBits', async (...args) => {
    const result = await derive(...args);
    if (args[0].name === 'ECDH' && firstShared === undefined) firstShared = hex(new Uint8Array(result));
    return result;
  });
  t.after(() => mock.restoreAll());
  assert.equal(hex(await deriveRecordKey(bytes(c.key), c)), v.record.key);
  const algorithm = record.mock.calls[0].arguments[0];
  assert.equal(hex(algorithm.salt), v.record.salt); assert.equal(hex(algorithm.info), v.record.info);
  const wrapping = mock.method(crypto.subtle, 'deriveKey', async (algorithm, key, ...rest) => {
    assert.equal(hex(algorithm.salt), v.wrap.salt);
    return deriveKey(algorithm, key, ...rest);
  });
  let n = 0;
  const generated = mock.method(crypto.subtle, 'generateKey', async (algorithm, extractable, usages) => {
    assert.deepEqual(algorithm, { name: 'ECDH', namedCurve: 'P-256' });
    assert.equal(extractable, false); assert.deepEqual(usages, ['deriveBits']);
    const scalar = n++ === 0 ? 1 : 4;
    return { privateKey: await privateKey(scalar), publicKey: await crypto.subtle.importKey('raw',
      points[scalar - 1], { name: 'ECDH', namedCurve: 'P-256' }, true, []) };
  });
  const random = mock.method(crypto, 'getRandomValues', (out) => {
    assert.equal(out.length, 12);
    out.set(bytes(n === 1 ? '707172737475767778797a7b' : '808182838485868788898a8b'));
    return out;
  });
  const encryption = mock.method(crypto.subtle, 'encrypt');
  const sealed = await wrapEpochKey(bytes(c.key), c, points[1]);
  assert.equal(hex(sealed), v.wrap.sealed);
  assert.equal(hex(sealed.subarray(0, 115)), v.wrap.header);
  assert.equal(hex(encryption.mock.calls[0].arguments[0].additionalData), v.wrap.aad);
  assert.equal(firstShared, v.wrap.shared);
  assert.equal(hex(wrapping.mock.calls[0].arguments[0].info), v.wrap.info);
  const shared = new Uint8Array(await record.mock.calls[1].result);
  assert.equal(hex(shared), '00'.repeat(32), 'the ECDH buffer is erased');
  assert.equal(hex(await wrapEpochKey(bytes(c.key), { ...c, manifestHash: v.successor.manifestHash }, points[1])), v.successor.sealed);
  assert.equal(generated.mock.callCount(), 2); assert.equal(random.mock.callCount(), 2);
});
test('invalid contexts and recipients refuse without yielding keys', async () => {
  for (const change of [{ account: '' }, { account: '1\n' }, { generation: 'A'.repeat(32) }, { epoch: '00' }]) {
    await assert.rejects(() => deriveRecordKey(bytes(c.key), { ...c, ...change }), AccountKeyError);
  }
  for (const kind of ['keywrap', 'manifest', 'fleet', 'command']) {
    await assert.rejects(() => deriveRecordKey(bytes(c.key), { ...c, kind }), AccountKeyError);
  }
  await assert.rejects(() => wrapEpochKey(bytes(c.key), { ...c, recipient: '00'.repeat(16) }, points[1]), /recipient/);
  await assert.rejects(() => wrapEpochKey(bytes(c.key), c, new Uint8Array(65)), /point/);
  for (const change of [{ recipient: 'A'.repeat(32) }, { add: '00' }, { manifestHash: 'A'.repeat(64) }]) {
    const invalid = { ...c, ...change };
    await assert.rejects(() => wrapEpochKey(bytes(c.key), invalid, points[1]), { name: 'AccountKeyError', code: 'context' });
    await assert.rejects(() => open(bytes(v.wrap.sealed), invalid), { name: 'AccountKeyError', code: 'context' });
  }
  await assert.rejects(() => privateKey(1).then((key) => unwrapEpochKey(key, c, bytes(v.wrap.sealed),
    bytes('00'.repeat(32)))), { name: 'AccountKeyError', code: 'tag' });
});
test('real wraps use fresh ephemerals and nonces and preserve caller key bytes', async () => {
  const key = bytes(c.key), first = await wrapEpochKey(key, c, points[1]), second = await wrapEpochKey(key, c, points[1]);
  assert.notDeepEqual(first.slice(38, 103), second.slice(38, 103));
  assert.notDeepEqual(first.slice(103, 115), second.slice(103, 115));
  assert.deepEqual(await open(first), key); assert.deepEqual(await open(second), key);
  assert.equal(hex(key), c.key);
});
test('a failed commitment erases decrypted bytes and never returns the key', async (t) => {
  const decrypt = mock.method(crypto.subtle, 'decrypt');
  const digest = mock.method(crypto.subtle, 'digest');
  t.after(() => mock.restoreAll());
  await assert.rejects(() => privateKey(2).then((key) => unwrapEpochKey(key, c, bytes(v.wrap.sealed), new Uint8Array(32))), /commitment/);
  assert.equal(hex(new Uint8Array(await decrypt.mock.calls[0].result)), '00'.repeat(32));
  assert.ok(digest.mock.calls.at(-1).arguments[1].every((byte) => byte === 0), 'the commitment frame is erased');
});
