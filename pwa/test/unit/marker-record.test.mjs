import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { canonical, decodeMarkers, encodeMarkers, fitMarkers, MARKER_LIMIT, mergeMarkerRecords, OrderRecordError, parseMarker } from '../../js/order-record.js';
import { seal } from '../../js/record-seal.js';

const file = new URL('../../../docs/protocol/vectors/order-records.json', import.meta.url);
const source = readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
const vectors = JSON.parse(source);
const record = (h = ['a'], t = { '0\ns': 1 }) => ({ h, t, v: 1 });
function generate() {
  const valid = [
    { name: 'empty', text: '{"h":[],"t":{},"v":1}', markers: {} },
    { name: 'host indices and a marker without a row', text: '{"h":["","z"],"t":{"0\\norphan":0,"1\\ns":9007199254740991},"v":1}', markers: { '\norphan': 0, 'z\ns': 9007199254740991 } },
  ];
  const refused = [];
  const bad = (name, value, code) => refused.push({ name, text: typeof value === 'string' ? value : canonical(value), code });
  bad('bad JSON', '{', 'bad-json');
  bad('whitespace', '{ "h":[],"t":{},"v":1}', 'not-canonical');
  bad('key order', '{"v":1,"h":[],"t":{}}', 'not-canonical');
  bad('duplicate JSON key', '{"h":[],"h":[],"t":{},"v":1}', 'not-canonical');
  bad('fraction spelling', '{"h":[],"t":{},"v":1.0}', 'not-canonical');
  bad('not an object', [], 'bad-shape');
  bad('missing field', { h: [], v: 1 }, 'missing-field');
  bad('unknown field', { ...record(), x: {} }, 'unknown-field');
  bad('version', { ...record(), v: 2 }, 'bad-version');
  bad('not a host table', { ...record(), h: {} }, 'bad-shape');
  bad('not a turn map', { ...record(), t: [] }, 'bad-shape');
  for (const host of ['h'.repeat(65), 'a\nb', '\u007f', '\u0085', '\ud800', 1]) {
    bad(`bad host ${JSON.stringify(host)}`, record([host]), 'range');
  }
  bad('unsorted hosts', record(['z', 'a']), 'unsorted');
  bad('duplicate hosts', record(['a', 'a']), 'duplicate');
  bad('unused host', record(['a', 'z']), 'unused');
  bad('65 hosts', record(Array.from({ length: 65 }, (_, i) => String(i).padStart(2, '0'))), 'limit');
  for (const key of ['s', '00\ns', '-1\ns', '0\n', '0\ns\ns', 'r:role', `0\n${'s'.repeat(129)}`, '0\n\u009f', '0\n\udfff']) {
    bad(`bad row key ${JSON.stringify(key)}`, record(['a'], { [key]: 1 }), 'bad-key');
  }
  bad('host index', record(['a'], { '1\ns': 1 }), 'index');
  for (const turn of [-1, 0.5, 9007199254740992, '1', null, [], {}, true]) {
    bad(`turn ${JSON.stringify(turn)}`, record(['a'], { '0\ns': turn }), 'range');
  }
  bad('91 entries', record(['a'], Object.fromEntries(Array.from({ length: 91 }, (_, i) => [`0\ns${i}`, i]))), 'limit');
  return { valid, refused,
    merge: [{ a: { 'z\ns': 9, 'a\norphan': 0 }, b: { 'z\ns': 2, '\ns': 3 }, result: { 'z\ns': 9, 'a\norphan': 0, '\ns': 3 } }],
    fit: [
      { name: 'ended oldest first then tail of device order', count: 93, ended: { 'h\ns0': 10, 'h\ns1': 9 }, omitted: ['h\ns1', 'h\ns0', 'h\ns92'] },
      { name: 'exact cap', count: 90, ended: {}, omitted: [] },
    ],
    sizing: { hosts: 64, hostCharacters: 64, sessionCharacters: 128, turn: 9007199254740991, entries: 90, sealedBytes: 64931, nextRoundEntries: 100, nextRoundSealedBytes: 70291 },
  };
}
const generated = generate();
if (process.env.UPDATE_PROTOCOL_VECTORS === '1') {
  const start = source.indexOf('\n "marker": ');
  const base = (start < 0 ? source.trimEnd().slice(0, -1) : source.slice(0, start)).trimEnd().replace(/,$/, '');
  const formatted = Object.entries(generated).map(([key, value]) => `  ${JSON.stringify(key)}: ${Array.isArray(value)
    ? `[\n${value.map((c) => `   ${JSON.stringify(c)}`).join(',\n')}\n  ]` : JSON.stringify(value)}`).join(',\n');
  writeFileSync(file, `${base},\n "marker": {\n${formatted}\n }\n}\n`);
  vectors.marker = generated;
}
const v = vectors.marker;
const refuses = (code) => (e) => e instanceof OrderRecordError && e.code === code;
test('marker vectors are stable and rewrite only with explicit opt-in', () => assert.deepEqual(v, generated));
test('marker encode and decode use canonical table indices, including rowless sessions', () => {
  for (const c of v.valid) {
    assert.deepEqual(decodeMarkers(c.text), c.markers, c.name);
    assert.equal(encodeMarkers(c.markers), c.text, c.name);
  }
});
test('every malformed marker is refused whole with its code', () => {
  for (const c of v.refused) { assert.throws(() => parseMarker(c.text), refuses(c.code), c.name); }
  assert.throws(() => parseMarker(null), refuses('bad-json'));
  assert.throws(() => parseMarker('['.repeat(30000) + ']'.repeat(30000)), refuses('not-canonical'));
  assert.throws(() => parseMarker(' '.repeat(65536)), refuses('too-large'));
});
test('merging resolves hosts before max-merge and retains rowless and over-cap local markers', () => {
  for (const c of v.merge) {
    const result = mergeMarkerRecords(encodeMarkers(c.a), encodeMarkers(c.b));
    assert.deepEqual({ ...result }, c.result);
    assert.deepEqual(result, mergeMarkerRecords(encodeMarkers(c.b), encodeMarkers(c.a)));
    assert.deepEqual(result, mergeMarkerRecords(encodeMarkers(result), encodeMarkers(result)));
  }
  const markers = Object.fromEntries(Array.from({ length: MARKER_LIMIT }, (_, i) => [`h\ns${i}`, i]));
  assert.equal(Object.keys(mergeMarkerRecords(encodeMarkers(markers), encodeMarkers({ 'h\nextra': 0 }))).length, MARKER_LIMIT + 1);
});
test('fit leaves ended markers out first without deleting or changing the local copy', () => {
  for (const c of v.fit) {
    const markers = Object.fromEntries(Array.from({ length: c.count }, (_, i) => [`h\ns${i}`, i]));
    const snapshot = structuredClone(markers);
    const result = fitMarkers(markers, { ended: c.ended, rowOrder: Object.keys(markers) });
    assert.deepEqual(result.omitted, c.omitted, c.name);
    assert.equal(result.fullySynced, c.omitted.length === 0);
    assert.equal(Object.keys(decodeMarkers(result.text)).length, 90);
    assert.deepEqual(markers, snapshot);
  }
  const markers = Object.fromEntries(Array.from({ length: 65 }, (_, i) => [`h${i}\ns`, 0]));
  assert.deepEqual(fitMarkers(markers), { text: null, fullySynced: false, omitted: [], reason: 'limit' });
  assert.throws(() => encodeMarkers({ 'h\ns': -1 }), refuses('range'));
  assert.throws(() => fitMarkers({ 'h\ns': 0 }, { ended: { 'h\ns': -1 } }), refuses('range'));
});
test('the largest round marker cap seals within 65536 even at worst-case Unicode widths', async () => {
  const c = v.sizing;
  const h = Array.from({ length: c.hosts }, (_, i) => String.fromCodePoint(0x10000 + i).repeat(c.hostCharacters)).sort();
  const worst = (count) => canonical(record(h, Object.fromEntries(Array.from({ length: count }, (_, i) => [
    `${(i + 10) % 64}\n${String.fromCodePoint(0x10100 + i).repeat(c.sessionCharacters)}`, c.turn,
  ]))));
  const fields = { account: '1', kind: 'marker', id: 'all', epochId: new Uint8Array(16), writer: new Uint8Array(16), counter: 1n, predecessor: new Uint8Array(32) };
  const text = worst(c.entries);
  parseMarker(text);
  assert.equal((await seal(new Uint8Array(32), fields, new TextEncoder().encode(text))).length, c.sealedBytes);
  assert.equal(Buffer.byteLength(worst(c.nextRoundEntries)) + 106, c.nextRoundSealedBytes);
  await assert.rejects(seal(new Uint8Array(32), fields, new TextEncoder().encode(worst(c.nextRoundEntries))), (e) => e.code === 'too-large');
});
