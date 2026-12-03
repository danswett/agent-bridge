import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { frame, utf8, sha256 } from '../../js/roster/framing.js';
import { der, fromRaw, readDer } from '../../js/roster/p256.js';
import { canonical } from '../../js/order-record.js';
import { deriveRecordKey, wrapEpochKey, unwrapEpochKey, verifyEpochManifest, AccountKeyError } from '../../js/account-key.js';
import { activationVectors, firstPinReference } from './account-key-activation-fixture.mjs';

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

test('additive activation vectors replay without changing any earlier vector', () => {
  const generated = activationVectors(v);
  if (process.env.UPDATE_PROTOCOL_VECTORS === '1') {
    assert.equal(v.activation, undefined, 'generation only appends a previously absent section');
    const source = readFileSync(file, 'utf8').trimEnd();
    writeFileSync(file, `${source.slice(0, -1).trimEnd()},\n  "activation": ${JSON.stringify(generated, null, 2)}\n}\n`);
    v.activation = generated;
  }
  assert.deepEqual(v.activation, generated);
});

// Independently verified roster snapshots are a trusted input, not supplied by the relay.
function manifestRoster(m = v.manifest, overrides = {}) {
  const body = JSON.parse(m.body), heads = body.heads.map((h) => new Uint8Array(Buffer.from(h, 'base64url')));
  const device = { kind: 'pwa', sign: points[2], presence: 'key' };
  return { account: c.account, generation: c.generation, heads,
    state: { activeAdd: (by) => by === body.by ? 0 : null },
    graph: { at: () => ({ hash: bytes('aa'.repeat(32)), body: { device } }) },
    onProbation: () => false, held: new Set(), signerKeyCollides: () => false,
    holds: (h) => [v.manifest, v.successor.manifest].some((m) => JSON.parse(m.body).heads.includes(b64(h))),
    ...overrides };
}
const manifestOptions = (m = v.manifest) => ({ roster: manifestRoster(m), pinnedHash: bytes(c.manifestHash) });
const checkManifest = (m = v.manifest, options = {}) => verifyEpochManifest(utf8(m.wrapper), { ...manifestOptions(m), ...options });
const changedWrapper = (changes) => ({ ...v.manifest, wrapper: JSON.stringify({ ...JSON.parse(v.manifest.wrapper), ...changes }) });
async function signedManifest(body) {
  const text = canonical(body), sig = fromRaw(new Uint8Array(await crypto.subtle.sign(
    { name: 'ECDSA', hash: 'SHA-256' }, await privateKey(3, 'ECDSA'), frame(utf8('agent-bridge account key manifest v1'), utf8(text)))));
  return { body: text, wrapper: JSON.stringify({ body: b64(utf8(text)), sig: b64(sig) }) };
}

async function open(object, context = c) {
  return unwrapEpochKey(await privateKey(2), context, object,
    new Uint8Array(Buffer.from(JSON.parse(v.manifest.body).commitment, 'base64url')));
}
test('the committed manifest signature and deterministic derivation bytes replay', async () => {
  for (const m of [v.manifest, v.successor.manifest]) {
    const accepted = await checkManifest(m);
    assert.deepEqual(accepted.bodyBytes, utf8(m.body));
    assert.equal(hex(accepted.hash), m === v.manifest ? c.manifestHash : v.successor.manifestHash);
    assert.equal(b64(accepted.commitment), JSON.parse(m.body).commitment);
    assert.equal(hex(frame(utf8('agent-bridge account key manifest v1'), utf8(m.body))), m.signed);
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
  const changed = JSON.parse(v.manifest.body); changed.epoch = 'ff'.repeat(16);
  await assert.rejects(() => checkManifest(changedWrapper({ body: b64(utf8(canonical(changed))) })), { code: 'signature' });
  assert.deepEqual(await open(bytes(v.wrap.sealed)), bytes(c.key));
});
test('manifest parsing refuses ambiguous JSON, noncanonical bodies, encodings and signatures in order', async () => {
  const w = JSON.parse(v.manifest.wrapper), body = JSON.parse(v.manifest.body), rs = readDer(bytes(v.manifest.sig));
  const high = der(rs.r, 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n - rs.s);
  const cases = [
    ['{', 'json'], [`{"body":"${w.body}","body":"${w.body}","sig":"${w.sig}"}`, 'duplicate-member'],
    [JSON.stringify({ ...w, other: 1 }), 'unknown-member'], [JSON.stringify({ body: w.body }), 'missing-member'],
    [JSON.stringify({ ...w, body: `${w.body}=` }), 'base64'],
    [JSON.stringify({ ...w, sig: b64(concat(bytes(v.manifest.sig), bytes('00'))) }), 'der'],
    [JSON.stringify({ ...w, sig: b64(high), body: b64(utf8('{')) }), 'high-s'],
    [JSON.stringify({ ...w, body: b64(utf8('{"v":1,"v":1}')) }), 'duplicate-member'],
    [JSON.stringify({ ...w, body: b64(utf8('{"v":1,"by":"\\ud800"}')) }), 'json'],
    [JSON.stringify({ ...w, body: b64(Uint8Array.of(0xff)) }), 'json'],
    [JSON.stringify({ ...w, body: b64(utf8(v.manifest.body + ' ')) }), 'canonical'],
    [JSON.stringify({ ...w, body: b64(utf8(canonical({ ...body, v: 2 }))) }), 'version'],
    [JSON.stringify({ ...w, body: b64(utf8(canonical({ ...body, account: '1\n' }))) }), 'account'],
    [JSON.stringify({ ...w, body: b64(utf8(canonical({ ...body, heads: [...body.heads, ...body.heads] }))) }), 'order'],
    [JSON.stringify({ ...w, body: b64(utf8(canonical({ ...body, commitment: 'AA' }))) }), 'length'],
    [JSON.stringify({ ...w, uv: {} }), 'value'],
    [JSON.stringify({ ...w, body: b64(utf8(' '.repeat(8192))) }), 'size'], [' '.repeat(65537), 'size'],
  ];
  for (const [wrapper, code] of cases) await assert.rejects(() => checkManifest({ ...v.manifest, wrapper }), { name: 'AccountKeyError', code });
});
test('manifest authority is the exact current ACTIVE person admission and frontier, with ordered refusals', async () => {
  const base = manifestRoster(), node = base.graph.at(0);
  for (const [changes, code] of [
    [{ account: '999', generation: 'ff'.repeat(16) }, 'account'], [{ generation: 'ff'.repeat(16) }, 'generation'],
    [{ heads: [] }, 'heads'], [{ state: { activeAdd: () => null } }, 'signer'],
    [{ graph: { at: () => ({ ...node, body: { device: { ...node.body.device, kind: 'host' } } }) } }, 'signer'],
    [{ onProbation: () => true, signerKeyCollides: () => true }, 'probation'],
    [{ held: new Set([JSON.parse(v.manifest.body).by]) }, 'probation'],
    [{ graph: { at: () => ({ ...node, body: { device: { ...node.body.device, sign: points[1] } } }) } }, 'signature'],
    [{ graph: { at: () => ({ ...node, body: { device: { ...node.body.device, presence: 'none' } } }) }, signerKeyCollides: () => true }, 'presence'],
    [{ signerKeyCollides: () => true }, 'host-key'],
  ]) await assert.rejects(() => checkManifest(v.manifest, { roster: { ...base, ...changes } }), { code });
  for (const pinnedHash of [null, new Uint8Array(31), 'relay hash']) {
    await assert.rejects(() => checkManifest(v.manifest, { pinnedHash }), { code: 'pin' });
  }
});
test('manifest presence binds the account-key role and exact bytes, never command or entry assertions', async () => {
  const credential = { rpId: 'example.com', key: points[2], backupEligible: false };
  const r = manifestRoster(), node = r.graph.at(0);
  r.graph.at = () => ({ ...node, body: { device: { ...node.body.device, presence: 'webauthn', webauthn: credential } } });
  for (const role of ['account-key', 'command', 'by']) {
    const challenge = await sha256(frame(utf8('agent-bridge presence v1'), utf8(role), utf8(v.manifest.body)));
    if (role === 'account-key') assert.equal(hex(challenge), v.manifest.presenceChallenge);
    const data = concat(await sha256(utf8(credential.rpId)), Uint8Array.of(5, 0, 0, 0, 0));
    const client = utf8(JSON.stringify({ type: 'webauthn.get', challenge: b64(challenge), origin: 'https://example.com' }));
    const sig = fromRaw(new Uint8Array(await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' },
      await privateKey(3, 'ECDSA'), concat(data, await sha256(client)))));
    const m = changedWrapper({ uv: { by: { authenticatorData: b64(data), clientDataJSON: b64(client), signature: b64(sig) } } });
    if (role === 'account-key') {
      await checkManifest(m, { roster: r });
      await assert.rejects(() => checkManifest(m), { code: 'presence' });
    } else await assert.rejects(() => checkManifest(m, { roster: r }), { code: 'presence' });
  }
  await assert.rejects(() => checkManifest(v.manifest, { roster: r }), { code: 'presence' });
});
test('manifest history reaches the protected full-hash pin through authenticated retained predecessors', async () => {
  const body = JSON.parse(v.successor.manifest.body);
  const latest = await signedManifest({ ...body, previous: b64(bytes(v.successor.manifestHash)) });
  const options = { ...manifestOptions(v.successor.manifest), historicalRosters: [manifestRoster()] };
  const locators = [];
  options.readHistory = async (id) => { locators.push(id); return utf8(v.successor.manifest.wrapper); };
  await checkManifest(latest, options);
  assert.deepEqual(locators, [v.successor.manifestHash.slice(0, 32)]);
  assert.equal(hex(options.pinnedHash), c.manifestHash, 'verification never overwrites the pin');
  for (const predecessor of [null, utf8(v.manifest.wrapper)]) {
    await assert.rejects(() => checkManifest(latest, { ...options, readHistory: async () => predecessor }), { code: 'history' });
  }
  await assert.rejects(() => checkManifest(v.manifest, { pinnedHash: bytes(v.successor.manifestHash) }), { code: 'history' });
  await assert.rejects(() => checkManifest(v.manifest, { pinnedHash: bytes('00'.repeat(32)) }), { code: 'history' });
  const bad = JSON.parse(v.successor.manifest.wrapper); bad.sig = b64(der(1n, 1n));
  await assert.rejects(() => checkManifest(latest, { ...options, readHistory: async () => utf8(JSON.stringify(bad)) }), { code: 'signature' });
  const differentFrontier = await signedManifest({ ...JSON.parse(v.manifest.body), epoch: 'ff'.repeat(16), previous: b64(bytes(c.manifestHash)) });
  const head = await signedManifest({ ...body, previous: b64(await sha256(utf8(differentFrontier.body))) });
  await assert.rejects(() => checkManifest(head, { ...options, historicalRosters: [], readHistory: async () => utf8(differentFrontier.wrapper) }), { code: 'history' });
  await checkManifest(head, { ...options, readHistory: async () => utf8(differentFrontier.wrapper) });
});
test('committed M0 to M2 history uses truncated locators but authenticates full hashes', async () => {
  const h = v.activation.history, m2 = h.m2;
  const roster = manifestRoster(m2, { holds: () => true }), seen = [];
  for (const [i, m] of [v.manifest, v.successor.manifest, m2].entries()) {
    assert.equal(hex(await sha256(utf8(m.body))), h.hashes[i]);
    assert.equal(h.locators[i], h.hashes[i].slice(0, 32));
  }
  const options = { roster, historicalRosters: [manifestRoster(), manifestRoster(v.successor.manifest)],
    pinnedHash: bytes(h.walk.at(-1)), readHistory: async (id) => {
      seen.push(id); assert.equal(id, h.locators[1]); return utf8(v.successor.manifest.wrapper);
    } };
  assert.equal(hex((await verifyEpochManifest(utf8(m2.wrapper), options)).hash), h.walk[0]);
  assert.deepEqual(seen, [h.locators[1]]);
  const wrongFullHash = h.hashes[1].slice(0, 32) + '00'.repeat(16);
  const head = await signedManifest({ ...JSON.parse(m2.body), previous: b64(bytes(wrongFullHash)) });
  await assert.rejects(() => verifyEpochManifest(utf8(head.wrapper), { ...options,
    readHistory: async () => utf8(v.successor.manifest.wrapper) }), { code: 'history' });
});
test('first-pin reference checks channel context, verified key and absent-only commit for pre-sync devices', async () => {
  const context = v.activation.firstPin, state = { pin: null };
  const offer = { context, manifest: v.successor.manifest, sealed: v.successor.sealed };
  const verify = async (o, trusted) => {
    const roster = manifestRoster(v.successor.manifest, { account: trusted.account, generation: trusted.generation,
      heads: trusted.heads.map((h) => new Uint8Array(Buffer.from(h, 'base64url'))) });
    const accepted = await checkManifest(o.manifest, { roster, pinnedHash: bytes(trusted.manifestHash) });
    const key = await unwrapEpochKey(await privateKey(2), { ...c, account: trusted.account,
      generation: trusted.generation, epoch: accepted.body.epoch, manifestHash: hex(accepted.hash),
      recipient: trusted.recipient, add: trusted.recipientAdd }, bytes(o.sealed), accepted.commitment);
    return { hash: hex(accepted.hash), key };
  };
  let live = context;
  const commit = (expected, accepted) => {
    if (state.pin !== null || canonical(expected) !== canonical(live)) throw new Error('commit-refused');
    state.pin = accepted.hash; return accepted.key;
  };
  const attempt = (o = offer, trusted = context, check = verify) =>
    firstPinReference(state, o, trusted, check, commit);
  for (const key of Object.keys(context)) {
    const changed = { ...context, [key]: key === 'heads' ? [] : 'different' };
    await assert.rejects(() => attempt({ ...offer, context: changed }), /binding/, key);
    assert.equal(state.pin, null);
  }
  await assert.rejects(() => attempt(offer, null), /binding/, 'relay-only bootstrap');
  assert.equal(state.pin, null);
  await assert.rejects(() => attempt({ ...offer, manifest: v.manifest }), { code: 'heads' });
  assert.equal(state.pin, null, 'a stale valid manifest cannot pick its own roster frontier');
  await assert.rejects(() => attempt({ ...offer, sealed: v.wrap.sealed }), { code: 'tag' });
  assert.equal(state.pin, null);
  const mismatch = await signedManifest({ ...JSON.parse(v.successor.manifest.body), commitment: b64(bytes('ff'.repeat(32))) });
  const mismatchHash = hex(await sha256(utf8(mismatch.body))), mismatchContext = { ...context, manifestHash: mismatchHash };
  const mismatchWrap = await wrapEpochKey(bytes(c.key), { ...c, manifestHash: mismatchHash }, points[1]);
  await assert.rejects(() => attempt({ context: mismatchContext, manifest: mismatch, sealed: hex(mismatchWrap) },
    mismatchContext), { code: 'commitment' });
  assert.equal(state.pin, null, 'the authenticated manifest supplies the commitment, not an earlier fixture');
  for (const [change, code] of [[{ recipient: '00'.repeat(16) }, 'recipient'], [{ recipientAdd: '00'.repeat(32) }, 'tag']]) {
    const trusted = { ...context, ...change };
    await assert.rejects(() => attempt({ ...offer, context: trusted }, trusted), { code });
    assert.equal(state.pin, null, 'wrap recipient and admission come from the trusted snapshot');
  }
  const descendant = await signedManifest({ ...JSON.parse(v.successor.manifest.body), previous: b64(bytes(context.manifestHash)) });
  const descendantHash = hex(await sha256(utf8(descendant.body)));
  const descendantWrap = await wrapEpochKey(bytes(c.key), { ...c, manifestHash: descendantHash }, points[1]);
  await assert.rejects(() => attempt({ ...offer, manifest: descendant, sealed: hex(descendantWrap) }), /manifest-hash/);
  assert.equal(state.pin, null, 'a chain extension is not the holder-offered first anchor');
  await assert.rejects(() => attempt(offer, context, async (o, trusted) => {
    const accepted = await verify(o, trusted); live = { ...context, holderAdd: 'ff'.repeat(32) }; return accepted;
  }), /commit-refused/, 'admission/frontier/channel changes during crypto work');
  assert.equal(state.pin, null);
  live = context;
  await assert.rejects(() => attempt(offer, context, async (o, trusted) => {
    const accepted = await verify(o, trusted); state.pin = c.manifestHash; return accepted;
  }), /commit-refused/, 'concurrent pin is never replaced');
  assert.equal(state.pin, c.manifestHash);
  for (const pin of [c.manifestHash, undefined]) {
    state.pin = pin;
    await assert.rejects(() => attempt(), /pin-present-or-unreadable/);
    assert.equal(state.pin, pin);
  }
  // A losing creator has this same no-pin state after destroying its candidate (section 1).
  state.pin = null;
  assert.deepEqual(await attempt(), bytes(c.key));
  assert.equal(state.pin, context.manifestHash);
});
test('historical presence and admission cannot be replayed or replaced by an unverified frontier', async () => {
  const body = JSON.parse(v.manifest.body), past = await signedManifest({ ...body, previous: b64(bytes(c.manifestHash)) });
  const latest = await signedManifest({ ...JSON.parse(v.successor.manifest.body), previous: b64(await sha256(utf8(past.body))) });
  const options = { ...manifestOptions(v.successor.manifest), readHistory: async () => utf8(past.wrapper) };
  const snapshot = manifestRoster(), node = snapshot.graph.at(0);
  for (const [changes, code] of [
    [{ state: { activeAdd: () => null } }, 'signer'],
    [{ held: new Set([body.by]) }, 'probation'],
    [{ graph: { at: () => ({ ...node, body: { device: { ...node.body.device, presence: 'webauthn' } } }) } }, 'presence'],
    [{ signerKeyCollides: () => true }, 'host-key'],
  ]) await assert.rejects(() => checkManifest(latest, { ...options, historicalRosters: [{ ...snapshot, ...changes }] }), { code });
  await assert.rejects(() => checkManifest(latest, { ...options, roster: manifestRoster(v.successor.manifest, { holds: () => false }),
    historicalRosters: [snapshot] }), { code: 'history' });
  for (const [change, code] of [
    [(r) => { r.heads = []; }, 'heads'],
    [(r) => { r.state = { activeAdd: () => null }; }, 'signer'],
    [(r) => { r.graph = { at: () => ({ ...node, hash: bytes('bb'.repeat(32)) }) }; }, 'signer'],
  ]) {
    const roster = manifestRoster(v.successor.manifest);
    await assert.rejects(() => checkManifest(latest, { ...options, roster, historicalRosters: [snapshot],
      readHistory: async () => { change(roster); return utf8(past.wrapper); } }), { code });
  }
});
test('a cycle refuses even if a hostile history source can repeat a hash', async (t) => {
  const link = bytes('11'.repeat(32));
  const past = await signedManifest({ ...JSON.parse(v.manifest.body), previous: b64(link) });
  const latest = await signedManifest({ ...JSON.parse(v.successor.manifest.body), previous: b64(link) });
  mock.method(crypto.subtle, 'digest', async (_, input) =>
    bytes(hex(input) === hex(utf8(past.body)) ? '11'.repeat(32) : '22'.repeat(32)).buffer);
  t.after(() => mock.restoreAll());
  let reads = 0;
  await assert.rejects(() => checkManifest(latest, { ...manifestOptions(v.successor.manifest),
    historicalRosters: [manifestRoster()], readHistory: async () => { reads++; return utf8(past.wrapper); } }), { code: 'history' });
  assert.equal(reads, 2);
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
