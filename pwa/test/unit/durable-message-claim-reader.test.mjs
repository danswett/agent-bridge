import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { parseClaim, ClaimReaderError, MAX_JSON_BYTES } from '../../js/durable-message-claim-reader.js';
import { encodeClaim, ClaimBytesError } from '../../js/durable-message-claim-bytes.js';

const load = (name) => JSON.parse(readFileSync(new URL(`../../../docs/protocol/vectors/${name}.json`, import.meta.url), 'utf8'));
const fixture = load('durable-message-claim-reader');
const vectors = load('durable-message-claim');
const utf8 = (text) => new TextEncoder().encode(text);
const wrapper = (claim = vectors.vectors.find((v) => v.name === fixture.baseVector).claim) =>
  ({ claimSigningVersion: 2, claim: structuredClone(claim) });
const bytes = (value) => utf8(JSON.stringify(value));
const at = (root, path) => path ? path.split('.').reduce((value, key) => value[key], root) : root;
const reverse = (o) => o && typeof o === 'object'
  ? Object.fromEntries(Object.entries(o).reverse().map(([k, v]) => [k, reverse(v)])) : o;
const escape = (text) => text.replace(/[^\\"]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, '0')}`);
const escapedStrings = (json) => json.replace(/"(?:\\.|[^"\\])*"/g, (s) =>
  `"${Array.from(JSON.parse(s), (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, '0')}`).join('')}"`);

function refused(input, expected) {
  assert.throws(() => parseClaim(input), (e) =>
    (e instanceof ClaimReaderError || e instanceof ClaimBytesError) && e.code === expected);
}

test('reordered and fully escaped JSON reproduces every shared golden frame and hash', () => {
  for (const v of vectors.vectors) {
    const json = JSON.stringify(reverse(wrapper(v.claim)), null, 2);
    for (const text of [json, escapedStrings(json)]) {
      const claim = parseClaim(utf8(text));
      assert.deepEqual(claim, v.claim, v.name);
      const frame = encodeClaim(claim);
      assert.equal(Buffer.from(frame).toString('hex'), v.frame, v.name);
      assert.equal(createHash('sha256').update(frame).digest('hex'), v.sha256, v.name);
    }
  }
  const a = vectors.authenticated;
  assert.equal(Buffer.from(encodeClaim(parseClaim(bytes(wrapper(a.claim))))).toString('hex'), a.frame);
});

for (const schema of fixture.requiredMembers) {
  for (const member of schema.members) {
    test(`required ${schema.path}.${member} cannot be hidden by record defaults`, () => {
      const root = wrapper();
      delete at(root, schema.path)[member];
      refused(bytes(root), member === 'claimSigningVersion' ? 'signing-version' : 'missing-member');
    });
  }
  test(`unknown and duplicate decoded members refuse at ${schema.path || 'root'}`, () => {
    const root = wrapper();
    at(root, schema.path).senderId = 'override';
    refused(bytes(root), 'unknown-member');
    delete at(root, schema.path).senderId;
    for (const name of [schema.members[0], escape(schema.members[0])]) {
      const obj = at(root, schema.path);
      const original = JSON.stringify(obj);
      const duplicate = `${original.slice(0, -1)},"${name}":${JSON.stringify(obj[schema.members[0]])}}`;
      refused(utf8(JSON.stringify(root).replace(original, duplicate)), 'duplicate-member');
    }
    const original = JSON.stringify(at(root, schema.path));
    const unknown = `${original.slice(0, -1)},"__proto__":{}}`;
    refused(utf8(JSON.stringify(root).replace(original, unknown)), 'unknown-member');
  });
}

for (const v of fixture.invalidValues) {
  test(`shared wrapper refusal ${v.path} = ${v.rawValue ?? JSON.stringify(v.value)}`, () => {
    const root = wrapper();
    const parts = v.path.split('.');
    const member = parts.pop();
    const parent = at(root, parts.join('.'));
    parent[member] = v.rawValue === undefined ? v.value : 'raw-token-placeholder';
    const json = JSON.stringify(root).replace('"raw-token-placeholder"', v.rawValue ?? 'null');
    refused(utf8(json), v.refusedBy);
  });
}

test('null and empty launch fields stay distinct and no other string silently defaults', () => {
  for (const member of ['credential', 'launcher']) {
    const root = wrapper();
    root.claim.principal[member] = null;
    const absent = encodeClaim(parseClaim(bytes(root)));
    root.claim.principal[member] = '';
    assert.notDeepEqual(encodeClaim(parseClaim(bytes(root))), absent);
  }
  for (const schema of fixture.requiredMembers.slice(1)) {
    for (const member of schema.members) {
      if (['identity', 'credential', 'launcher', 'binding', 'principal', 'version'].includes(member)) continue;
      const root = wrapper();
      at(root, schema.path)[member] = null;
      refused(bytes(root), 'wrong-type');
    }
  }
});

test('multi-defect refusals preserve the .NET request, binding and identity precedence', () => {
  for (const [binding, principal, code] of [
    [{ request: null, version: '1' }, {}, 'wrong-type'],
    [{ request: null }, { identity: '' }, 'wrong-type'],
    [{ request: '00112233-4455-6677-8899-AABBCCDDEEFF', account: 7 }, {}, 'binding'],
    [{ request: '{00112233-4455-6677-8899-aabbccddeeff}' }, { identity: '' }, 'binding'],
    [{ request: '00000000-0000-0000-0000-000000000000' }, { identity: '' }, 'principal'],
    [{ account: 7 }, { identity: '' }, 'principal'],
  ]) {
    const root = wrapper();
    Object.assign(root.claim.binding, binding);
    Object.assign(root.claim.principal, principal);
    refused(bytes(root), code);
  }
});

test('request spelling never accepts a final line terminator in JSON or canonical bytes', () => {
  for (const suffix of ['\n', '\r', '\r\n', '\u2028', '\u2029']) {
    const root = wrapper();
    root.claim.binding.request += suffix;
    refused(bytes(root), 'binding');
    assert.throws(() => encodeClaim(root.claim), (e) => e instanceof ClaimBytesError && e.code === 'binding');
    root.claim.binding.account = 7;
    refused(bytes(root), 'binding');
  }
});

test('malformed UTF-8, BOM, lone surrogates, syntax, trailing data and excess depth refuse before schema checks', () => {
  const json = JSON.stringify(wrapper());
  for (const input of [
    new Uint8Array(), Uint8Array.of(0xff), Uint8Array.of(0xc0, 0xaf),
    Uint8Array.of(0xef, 0xbb, 0xbf, ...utf8(json)), utf8(`${json}\0`),
    utf8('{}{}'), utf8('/*comment*/{}'), utf8(`${json.slice(0, -1)},}`),
    utf8('['.repeat(17) + ']'.repeat(17)),
    utf8(json.replace('sender-session', '\\uD800')),
    utf8(json.replace('sender-session', '\\uDC00')),
    utf8('{"\\uD800":null}'),
  ]) refused(input, 'json');
  for (const replacement of ['\uFFFD', '\u00FF']) {
    refused(utf8(json.replace('sender-session', replacement)), 'principal');
  }
  for (const value of ['null', '[]', '1', 'true', '"claim"']) refused(utf8(value), 'wrong-type');
  for (const value of [null, undefined, json, new ArrayBuffer(16), [123, 125]]) refused(value, 'wrong-type');
});

test('the byte limit includes whitespace, applies before parsing and does not widen logical bounds', () => {
  const json = escapedStrings(JSON.stringify(wrapper(vectors.vectors.find((v) => v.name === 'max').claim)));
  const input = new Uint8Array(fixture.maxJsonBytes).fill(32);
  input.set(utf8(json));
  assert.equal(encodeClaim(parseClaim(input)).length, 1362);
  refused(Uint8Array.of(...input, 32), 'too-large');
  refused(new Uint8Array(MAX_JSON_BYTES + 1), 'too-large');
  const oversized = wrapper();
  oversized.claim.binding.targetSession = 't'.repeat(257);
  refused(bytes(oversized), 'binding');
  const unicodePadding = utf8(JSON.stringify(wrapper()).replace('sender-session', '\u00e9'.repeat(9000)));
  refused(unicodePadding, 'too-large');
});
