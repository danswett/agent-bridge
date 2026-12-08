// The sealed order record's plaintext (docs/protocol/order-records.md §3, §5, §6), replayed from the shared
// vectors in docs/protocol/vectors/order-records.json (#759, S2): what a reader accepts and refuses, the exact
// expansion to the merge form, limits and the writer's non-destructive fit.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { canonical, fromMergeForm, LIMITS, OrderRecordError, parseOrder, toMergeForm } from '../../js/order-record.js';
import { mergeOrder } from '../../js/order-merge.js';
import { fitOrder } from '../../js/order-writer.js';
import { seal } from '../../js/record-seal.js';
import { generateWriterVectors } from './order-record-vector-helpers.mjs';

const fixture = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/order-records.json', import.meta.url), 'utf8'));
const v = fixture.order;
const LF = String.fromCharCode(10);
const pad = (n, w) => String(n).padStart(w, '0');
const sid = (i, series = 8) => `00000000-0000-4000-${series}000-${pad(i, 12)}`; // a session id the size of a real one

// The records of "limits": built by the rule the file's "about" gives.
function build({ rows, memberships, groups, tombstones }) {
  const o = { d: ['0'.repeat(31) + '1'], h: ['h0', 'h1', 'h2'].slice(0, Math.min(3, Math.max(rows, memberships ? 3 : 1))), v: 1, g: {}, m: {}, r: {}, x: { g: {}, m: {}, r: {} } };
  for (let n = 0; n < groups; n += 1) { o.g[`00000000-0000-4000-8000-${pad(n, 12)}`] = [900 + n, 0, `Group ${n}`]; }
  for (let i = 0; i < rows; i += 1) { o.r[`${i % 3}${LF}${sid(i)}`] = [i + 1, 0, `k${i.toString(36).padStart(3, '0')}`, i % 20 === 0 ? 1 : 0]; }
  for (let j = 0; j < memberships; j += 1) { o.m[`${(4 * j) % 3}${LF}${sid(4 * j)}`] = [300 + j, 0, `00000000-0000-4000-8000-${pad(j % groups, 12)}`]; }
  for (let t = 0; t < tombstones; t += 1) { o.x.r[`0${LF}${sid(t, 9)}`] = [2000 + t, 0, 20400]; }
  return canonical(o);
}
const refuses = (text, code, name) => assert.throws(() => parseOrder(text), (e) => e instanceof OrderRecordError && e.code === code, name);

test('every valid record reads, and writes back as the same bytes', () => {
  for (const c of v.valid) { assert.equal(canonical(parseOrder(c.text)), c.text, c.name); }
});

test('every refused record is refused for its reason', () => {
  for (const c of v.refused) { refuses(c.text, c.code, c.name); }
});

test('the compact form expands to the merge form of order-merge.js and back, exactly', () => {
  for (const c of v.merge) {
    const merged = toMergeForm(parseOrder(c.text));
    assert.deepEqual(merged, c.mergeForm, c.name);
    assert.equal(canonical(fromMergeForm(c.mergeForm, { nowDay: 0 })), c.text, `${c.name}: back, whatever order the merge form lists its devices and hosts`);
    assert.deepEqual(JSON.parse(JSON.stringify(mergeOrder(merged, merged))), merged, c.name);
  }
});

test('the limits: 500 rows, 500 memberships, 32 groups, and the size, measured in canonical bytes', () => {
  for (const c of v.limits) {
    const text = build(c);
    if (c.ok) {
      assert.doesNotThrow(() => parseOrder(text), c.name);
      assert.ok(Buffer.byteLength(text) < 46000, `${c.name}: ${Buffer.byteLength(text)} bytes`);
      // The merge form of the same state would not fit: why the record is compact.
      assert.ok(JSON.stringify(toMergeForm(parseOrder(text))).length > LIMITS.bytes, 'the merge form is over 64 KiB');
      assert.ok(Buffer.byteLength(text) + 106 <= LIMITS.bytes, 'and its sealed object fits 64 KiB');
    } else { refuses(text, c.code, c.name); }
  }
  refuses(build({ rows: 1, memberships: 0, groups: 0, tombstones: 4000 }), 'too-large', 'a record whose sealed object would pass 65,536 bytes');
});

test('a deeply nested input is refused with a code, not a stack overflow', () => {
  refuses('['.repeat(30000) + ']'.repeat(30000), 'not-canonical', 'nesting');
});

test('writer vectors match the opt-in shared generator', () => assert.deepEqual(fixture.writer, generateWriterVectors()));

function writerInput(c) {
  const state = { rows: {}, membership: {}, groups: {} };
  const key = (i) => `h\ns${pad(i, 4)}${c.long ? '\u{10000}'.repeat(123) : ''}`;
  const reg = (value) => ({ counter: 1, deviceTag: '0'.repeat(32), value });
  for (let i = 0; i < c.rows; i += 1) { state.rows[key(i)] = reg({ key: pad(i, 4), pinned: false }); }
  for (let i = 0; i < (c.memberships ?? 0); i += 1) { state.membership[key(i)] = reg(null); }
  for (let i = 0; i < (c.groups ?? 0); i += 1) { state.groups[sid(i)] = reg('\u{10000}'.repeat(c.nameCharacters ?? 1)); }
  for (const [i, day] of (c.days ?? []).entries()) {
    for (const name of Object.keys(state)) {
      state[name][name === 'groups' ? sid(i, 9) : `old\nt${i}`] = { counter: 2, deviceTag: '1'.repeat(32), tombstone: true, day };
    }
  }
  return { state, key, ended: Object.fromEntries((c.ended ?? []).map((n, i) => [key(n), i])) };
}

test('section 5 vectors leave out only expired tombstones, excess rows and oldest ended rows', async () => {
  const fields = { account: '1', kind: 'order', id: 'yours', epochId: new Uint8Array(16),
    writer: new Uint8Array(16), counter: 1n, predecessor: new Uint8Array(32) };
  for (const c of fixture.writer.fit) {
    const { state, key, ended } = writerInput(c), snapshot = structuredClone(state);
    const result = fitOrder(state, { nowDay: 100, ended });
    assert.deepEqual(state, snapshot, `${c.name}: local state`);
    if (c.kept === null) {
      assert.deepEqual(result, { text: null, fullySynced: false, omitted: [], reason: c.reason }, c.name);
      continue;
    }
    const output = toMergeForm(parseOrder(result.text));
    assert.equal(Object.keys(output.rows).filter((k) => !output.rows[k].tombstone).length, c.kept, c.name);
    const omitted = (c.omitted ?? (c.ended ?? []).slice(0, c.rows - c.kept)).map(key);
    assert.deepEqual(result.omitted, omitted, c.name);
    assert.equal(result.fullySynced, omitted.length === 0, c.name);
    for (const k of omitted) { delete snapshot.rows[k]; delete snapshot.membership[k]; }
    for (const map of Object.values(snapshot)) {
      for (const [k, r] of Object.entries(map)) { if (r.tombstone && 100 - r.day > 30) { delete map[k]; } }
    }
    assert.deepEqual(output, snapshot, `${c.name}: exact projection`);
    assert.ok((await seal(new Uint8Array(32), fields, new TextEncoder().encode(result.text))).length <= 65536, c.name);
    if (c.ended && omitted.length) {
      const last = omitted.at(-1);
      snapshot.rows[last] = state.rows[last];
      snapshot.membership[last] = state.membership[last];
      const tooBig = new TextEncoder().encode(canonical(fromMergeForm(snapshot, { nowDay: 100 })));
      await assert.rejects(seal(new Uint8Array(32), fields, tooBig), (e) => e.code === 'too-large', `${c.name}: stop at first fit`);
    }
  }
});

test('the 500-row boundary uses fractional key, then device tag, then real row key', () => {
  const { state, key } = writerInput({ rows: 502 });
  for (const r of Object.values(state.rows)) { r.value.key = 'a'; }
  state.rows[key(0)].deviceTag = 'f'.repeat(32);
  const forward = fitOrder(state, { nowDay: 100 });
  const reverse = fitOrder({ ...state, rows: Object.fromEntries(Object.entries(state.rows).reverse()) }, { nowDay: 100 });
  assert.deepEqual(forward.omitted, [key(501), key(0)]);
  assert.deepEqual(reverse, forward);
});

test('merge and local persistence retain tombstone days before writer aging', () => {
  const { state } = writerInput({ rows: 1, days: [69, 70, 101] });
  const before = structuredClone(state);
  const persisted = JSON.parse(JSON.stringify(mergeOrder(state, state)));
  const result = fitOrder(persisted, { nowDay: 100 });
  const output = toMergeForm(parseOrder(result.text));
  for (const name of ['rows', 'membership', 'groups']) {
    const old = name === 'groups' ? sid(0, 9) : 'old\nt0';
    const boundary = name === 'groups' ? sid(1, 9) : 'old\nt1';
    const future = name === 'groups' ? sid(2, 9) : 'old\nt2';
    assert.equal(Object.hasOwn(output[name], old), false);
    assert.equal(output[name][boundary].day, 70);
    assert.equal(output[name][future].day, 101);
  }
  assert.deepEqual(state, before);
});

test('writer refuses undated tombstones on successive days without changing local state', () => {
  for (const name of ['rows', 'membership', 'groups']) {
    for (const written of [undefined, null]) {
      const { state } = writerInput({ rows: 1 });
      const key = name === 'groups' ? sid(0, 9) : 'old\nt0';
      state[name][key] = {
        counter: 2, deviceTag: '1'.repeat(32), tombstone: true,
        ...(written === undefined ? {} : { day: written }),
      };
      const before = structuredClone(state);
      for (const nowDay of [100, 101]) {
        assert.throws(() => fitOrder(state, { nowDay }), (e) => e instanceof OrderRecordError && e.code === 'range');
        assert.deepEqual(state, before);
      }
    }
  }
});

test('writer rejects invalid group keys before conversion or tombstone aging', () => {
  for (const key of ['__proto__', 'constructor', 'not-a-uuid', '00000000-0000-4000-8000-ABCDEF000010']) {
    for (const tombstone of [false, true]) {
      const { state } = writerInput({ rows: 1 });
      state.groups = Object.fromEntries([[key, {
        counter: 1, deviceTag: '0'.repeat(32), ...(tombstone ? { tombstone: true, day: 69 } : { value: 'Work' }),
      }]]);
      const before = structuredClone(state);
      assert.throws(() => fitOrder(state, { nowDay: 100 }), (e) => e.code === 'bad-key');
      assert.deepEqual(state, before);
    }
  }
});

test('writer refuses reader-invalid values and invalid local day inputs without modifying them', () => {
  for (const name of [' Work', 'bad\u007f', '\ud800']) {
    const { state } = writerInput({ rows: 1, groups: 1 });
    state.groups[sid(0)].value = name;
    assert.equal(fitOrder(state, { nowDay: 100 }).reason, 'range');
  }
  const { state } = writerInput({ rows: 1 });
  for (const nowDay of [-1, 0.5, 100001, undefined]) {
    assert.throws(() => fitOrder(state, { nowDay }), (e) => e.code === 'range');
  }
  assert.throws(() => fitOrder(state, { nowDay: 100, ended: { 'h\ns': -1 } }), (e) => e.code === 'range');
  for (const map of ['rows', 'membership']) {
    const invalid = { ...state, [map]: { 'r:role': state.rows[Object.keys(state.rows)[0]] } };
    assert.throws(() => fitOrder(invalid, { nowDay: 100 }), (e) => e.code === 'bad-key');
  }
  for (const value of [null, undefined]) {
    const invalid = { ...state, rows: { 'h\ns': { counter: 1, deviceTag: '0'.repeat(32), value } } };
    assert.throws(() => fitOrder(invalid, { nowDay: 100 }), (e) => e.code === 'bad-shape');
  }
});
