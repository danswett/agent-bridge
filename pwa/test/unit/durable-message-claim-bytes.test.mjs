// Claim-signing v2 (#5118, docs/design/durable-message-claim-bytes.md, slice 3): the PWA's codec
// replays the shared fixture, docs/protocol/vectors/durable-message-claim.json, which C#
// (DurableMessageClaimBytesTests.cs) replays too. Same bytes and the same refusal category for
// every claim and frame, so a PWA signer and a .NET verifier agree on what was signed.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { encodeClaim, decodeClaim, ClaimBytesError, SIGNING_VERSION, ADMISSION_DOMAIN, MAX_FRAME_BYTES } from '../../js/durable-message-claim-bytes.js';
import { frame as F, utf8 } from '../../js/roster/framing.js';
import { base64Url, fromHex, hex } from '../../js/roster/codec.js';

const fixture = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/durable-message-claim.json', import.meta.url), 'utf8'));
const vector = (name) => fixture.vectors.find((v) => v.name === name);
const clone = (claim) => structuredClone(claim);
const C0 = () => clone(vector('C0').claim);
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');

function code(fn) {
  try {
    fn();
  } catch (e) {
    if (e instanceof ClaimBytesError) return e.code;
    throw e;
  }
  return null;
}

test('every fixture claim encodes to exactly its published bytes, nested lengths and hash, and decodes back', () => {
  for (const v of fixture.vectors) {
    const bytes = encodeClaim(v.claim);
    assert.equal(hex(bytes), v.frame, v.name);
    assert.equal(bytes.length, v.frameBytes, v.name);
    assert.equal(sha256(bytes), v.sha256, v.name);
    const view = new DataView(bytes.buffer, bytes.byteOffset);
    const binding = view.getUint32(4 + 41);
    assert.equal(binding, v.bindingFrameBytes, v.name);
    assert.equal(view.getUint32(4 + 41 + 4 + binding), v.principalFrameBytes, v.name);
    assert.deepEqual(decodeClaim(bytes), v.claim, v.name);
    if (v.body !== undefined) assert.equal(base64Url(createHash('sha256').update(v.body).digest()), v.claim.dataSha256, v.name);
  }
  const a = fixture.authenticated;
  const bytes = encodeClaim(a.claim);
  assert.equal(hex(bytes), a.frame);
  assert.equal(sha256(bytes), a.frameSha256);
});

test('the fixture pins the version, domain, ceiling and the design note C0 and C1 hashes', () => {
  assert.equal(fixture.signingVersion, SIGNING_VERSION);
  assert.equal(fixture.admissionDomain, ADMISSION_DOMAIN);
  assert.equal(fixture.maxFrameBytes, MAX_FRAME_BYTES);
  assert.equal(vector('max').frameBytes, 1362);
  assert.equal(vector('C0').sha256, 'a724eb97f40cc229d6ce645425b169fea798435c171766bf72aca73385873c8a');
  assert.equal(vector('C1').sha256, '5346ec2f069c61b5086cb0cf83386eda5cb3aaf76da0a4464d89701fd055d5c4');
});

test('the order a claim object was built in changes nothing, and serializer JSON is never the signed bytes', () => {
  const reversed = (o) => Object.fromEntries(Object.entries(o).reverse().map(([k, v]) => [k, v && typeof v === 'object' ? reversed(v) : v]));
  for (const name of ['C0', 'C1', 'normal']) {
    const claim = vector(name).claim;
    assert.equal(hex(encodeClaim(reversed(claim))), vector(name).frame, name);
    assert.notEqual(hex(utf8(JSON.stringify(claim))), vector(name).frame, name);
  }
});

test('punctuation JSON would escape stays literal, and neither JSON nor a computed sender id is signed', () => {
  const c1 = vector('C1').claim;
  const text = String.fromCharCode(...encodeClaim(c1));
  assert.ok(text.includes('\0\0\0\x07s<>&\'"\\\0\0\0'));
  assert.ok(!text.includes('{'));
  const withSenderId = clone(c1);
  withSenderId.principal.senderId = 'someone-else';
  assert.equal(hex(encodeClaim(withSenderId)), vector('C1').frame);
  assert.ok(!('senderId' in decodeClaim(encodeClaim(withSenderId)).principal));
  assert.ok(hex(encodeClaim(c1)).slice(0, -2 * (4 + 43 + 4 + 13)).endsWith('0000000100'));
});

test('absent and empty launch metadata have distinct signed presence markers', () => {
  for (const [field, at] of [['credential', 4], ['launcher', 6]]) {
    const absent = C0();
    absent.principal[field] = null;
    const empty = C0();
    empty.principal[field] = '';
    const a = encodeClaim(absent);
    const e = encodeClaim(empty);
    assert.equal(hex(a), hex(frameOf((t, b, p) => { p[at] = Uint8Array.of(0); })), field);
    assert.equal(hex(e), hex(frameOf((t, b, p) => { p[at] = Uint8Array.of(1); })), field);
    assert.notEqual(hex(a), hex(e), field);
    assert.deepEqual(decodeClaim(a), absent, field);
    assert.deepEqual(decodeClaim(e), empty, field);
  }
});

const session = (s) => (c) => { c.principal.session = s; c.binding.senderPrincipal = `agent:${c.principal.machine}/${s}`; };
const badClaims = [
  ['binding', (c) => { c.binding.account = '07'; }],
  ['binding', (c) => { c.binding.account = '9'.repeat(21); }],
  ['binding', (c) => { c.binding.account = ''; }],
  ['binding', (c) => { c.binding.account = 7; }],
  ['binding', (c) => { c.binding.senderHost = 'A'.repeat(32); }],
  ['binding', (c) => { c.binding.targetHost = 'b'.repeat(31); }],
  ['binding', (c) => { c.binding.senderHost = 'a'.repeat(33); }],
  ['binding', (c) => { c.binding.targetSession = 'target session'; }],
  ['binding', (c) => { c.binding.targetSession = 't'.repeat(257); }],
  ['binding', (c) => { c.binding.targetInstance = 'i'.repeat(257); }],
  ['binding', (c) => { c.binding.targetInstance = 'incarnation-\u00e9'; }],
  ['binding', (c) => { c.binding.request = '00000000-0000-0000-0000-000000000000'; }],
  ['binding', (c) => { c.binding.request = c.binding.request.toUpperCase(); }],
  ['binding', (c) => { c.binding.request = `{${c.binding.request}}`; }],
  ['binding', (c) => { c.binding.version = 2; }],
  ['binding', (c) => { c.binding.version = '1'; }],
  ['binding', (c) => { c.binding = null; }],
  ['principal', session('s'.repeat(129))],
  ['principal', session('sender\tsession')],
  ['principal', session('sender-\ud83d')],
  ['principal', (c) => { c.principal.machine = 'c'.repeat(32); }],
  ['principal', (c) => { c.binding.senderPrincipal = `agent:${c.binding.senderHost}/other`; }],
  ['principal', (c) => { c.principal.add += '='; }],
  ['principal', (c) => { c.principal.add = 'A'.repeat(4096); }],
  ['principal', (c) => { c.principal.instance = base64Url(new Uint8Array(13)); }],
  ['principal', (c) => { c.principal.credential = `${'A'.repeat(21)}B`; }],
  ['principal', (c) => { c.principal.credential = undefined; }],
  ['principal', (c) => { delete c.principal.launcher; }],
  ['principal', (c) => { c.principal.agent = 'a'.repeat(65); }],
  ['principal', (c) => { c.principal.launcher = ' '; }],
  ['principal', (c) => { c.principal.launcher = 'l'.repeat(65); }],
  ['principal', (c) => { c.principal.kind = 'script'; }],
  ['principal', (c) => { c.principal.identity = ''; }],
  ['principal', (c) => { delete c.principal.identity; }],
  ['principal', (c) => { c.principal = null; }],
  ['body-hash', (c) => { c.dataSha256 = c.dataSha256.replace('-', '+'); }],
  ['body-hash', (c) => { c.dataSha256 = base64Url(new Uint8Array(31)); }],
  ['body-hash', (c) => { c.dataSha256 = null; }],
  ['action', (c) => { c.action = 'session.send'; }],
  ['action', (c) => { c.action = undefined; }],
];

test('a claim outside the v2 bounds is refused with its fixed category instead of encoded', () => {
  for (const [expected, mutate] of badClaims) {
    const claim = C0();
    mutate(claim);
    assert.equal(code(() => encodeClaim(claim)), expected, mutate.toString());
  }
  assert.equal(code(() => encodeClaim(null)), 'binding');
});

// The C0 frame's parts, for building frames no valid claim encodes to.
function frameOf(edit) {
  const c = C0();
  const b = c.binding;
  const p = c.principal;
  const top = [utf8(ADMISSION_DOMAIN), utf8(c.dataSha256), utf8(c.action)];
  const binding = [b.account, b.senderHost, b.senderPrincipal, b.targetHost, b.targetSession, b.targetInstance, b.request, '1'].map(utf8);
  const principal = [utf8(p.machine), utf8(p.add), utf8(p.session), utf8(p.instance), Uint8Array.of(1, ...utf8(p.credential)), utf8(p.agent), Uint8Array.of(1, ...utf8(p.launcher)), utf8(p.kind), Uint8Array.of(0)];
  edit(top, binding, principal);
  return F(top[0], F(...binding), F(...principal), ...top.slice(1));
}

const badFrames = [
  ['signing-version', (t) => { t[0] = utf8('agent-bridge durable message admission v1'); }],
  ['format', (t) => { t.push(new Uint8Array(0)); }],
  ['format', (t) => { t.splice(2, 1); }],
  ['body-hash', (t) => { [t[1], t[2]] = [t[2], t[1]]; }],
  ['binding', (t, b) => { [b[0], b[1]] = [b[1], b[0]]; }],
  ['binding', (t, b) => { b.push(new Uint8Array(0)); }],
  ['binding', (t, b) => { b[6] = utf8(vector('C0').claim.binding.request.toUpperCase()); }],
  ['binding', (t, b) => { b[6] = utf8('{00112233-4455-6677-8899-aabbccddeeff}'); }],
  ['binding', (t, b) => { b[7] = utf8('01'); }],
  ['binding', (t, b) => { b[4] = Uint8Array.of(...utf8('target-'), 0xc3, 0xa9); }],
  ['binding', (t, b) => { b[5] = Uint8Array.of(...utf8('incarnation-'), 0xff); }],
  ['principal', (t, b, p) => { p[8] = utf8('0'); }],
  ['principal', (t, b, p) => { p[8] = new Uint8Array(0); }],
  ['principal', (t, b, p) => { p[8] = new Uint8Array(4); }],
  ['principal', (t, b, p) => { p.splice(8, 1); }],
  ['principal', (t, b, p) => { p[4] = utf8('AAAAAAAAAAAAAAAAAAAAAA'); }],
  ['principal', (t, b, p) => { p[6] = utf8('terminal'); }],
  ['principal', (t, b, p) => { p[4] = Uint8Array.of(0, 1); }],
  ['principal', (t, b, p) => { p[6] = Uint8Array.of(2); }],
  ['principal', (t, b, p) => { p[6] = new Uint8Array(0); }],
];

test('a frame with another order, spelling, domain or null marker is refused', () => {
  assert.equal(hex(frameOf(() => {})), vector('C0').frame);
  for (const [expected, edit] of badFrames) assert.equal(code(() => decodeClaim(frameOf(edit))), expected, edit.toString());
});

test('truncated, appended or oversized frames are refused before any field is read', () => {
  const bytes = fromHex(vector('C0').frame);
  assert.equal(code(() => decodeClaim(bytes.slice(0, -1))), 'format');
  assert.equal(code(() => decodeClaim(Uint8Array.of(...bytes, 0))), 'format');
  assert.equal(code(() => decodeClaim(new Uint8Array(3))), 'format');
  assert.equal(code(() => decodeClaim(Uint8Array.of(0xff, 0xff, 0xff, 0xff, ...bytes))), 'format');
  // The binding frame's first part (Account) claims more bytes than the binding frame holds.
  const nested = bytes.slice();
  nested.fill(0xff, 4 + 41 + 4, 4 + 41 + 8);
  assert.equal(code(() => decodeClaim(nested)), 'binding');
  const max = fromHex(vector('max').frame);
  assert.equal(code(() => decodeClaim(Uint8Array.of(...max, 0))), 'size');
  assert.equal(code(() => decodeClaim('not bytes')), 'format');
});
