import { test } from 'node:test';
import assert from 'node:assert/strict';
import { orderSealer, orderTransport, startOrderRoam, stopOrderRoam } from '../../js/order-roam.js';
import { canonical, fromMergeForm } from '../../js/order-record.js';
import { hex } from '../../js/roster/codec.js';

const ACCOUNT = '12345';
const GROUP = '0f8fad5b-d9cb-469f-a165-70867728950e';

function relayRecords() {
  const rows = new Map();
  const at = (kind, id) => `${kind}/${id}`;
  return {
    rows,
    async get(kind, id) {
      const r = rows.get(at(kind, id));
      return r ? { error: null, version: r.version, body: r.body.slice() } : { error: 'not-found', version: 0, body: null };
    },
    async put(kind, id, expected, body) {
      const version = rows.get(at(kind, id))?.version ?? 0;
      if (version !== expected) { return { error: 'conflict', version, body: null }; }
      rows.set(at(kind, id), { version: version + 1, body: body.slice() });
      return { error: null, version: version + 1, body: null };
    },
  };
}
const memory = () => { let v = null; return { get: async () => v, put: async (x) => { v = x; }, delete: async () => { v = null; } }; };
const record = (groups = {}) => canonical(fromMergeForm({ rows: {}, membership: {}, groups }, { nowDay: 0 }));
function textStore(text = record()) {
  const s = { text, drawn: text, read: () => s.text, write: (t) => { s.text = t; }, applyBatch: (t) => { s.drawn = t; } };
  return s;
}

async function device(records, order = textStore()) {
  const kp = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
  const pub = new Uint8Array(await crypto.subtle.exportKey('raw', kp.publicKey));
  const deviceId = hex(new Uint8Array(await crypto.subtle.digest('SHA-256', pub)).subarray(0, 16));
  const d = { deviceId, kept: memory(), floors: memory(), order };
  d.start = () => startOrderRoam({ records, account: ACCOUNT, identity: { deviceId, key: { privateKey: kp.privateKey, public: pub } },
    kept: d.kept, floors: d.floors, order, clock: { now: () => 0 } });
  return d;
}

test('two devices of one person roam one sealed order record', async () => {
  const records = relayRecords();
  const named = record({ [GROUP]: { value: 'Builds', counter: 1, deviceTag: 'a'.repeat(32) } });
  const a = await device(records, textStore(named)), b = await device(records);
  const first = await a.start();
  assert.equal(first.state, 'ready');
  assert.equal((await first.sync.push()).state, 'synced');
  const sealed = records.rows.get('order/p1').body;
  assert.ok(!new TextDecoder().decode(sealed).includes('Builds'), 'the relay holds only sealed bytes');

  assert.equal((await b.start()).state, 'waiting', 'no holder has wrapped to it yet');
  assert.equal((await a.start()).state, 'ready');
  const second = await b.start();
  assert.equal(second.state, 'ready');
  assert.equal((await second.sync.pull()).state, 'synced');
  assert.equal(b.order.text, named);
  assert.notEqual(b.order.drawn, named, 'a pulled record is drawn only at releaseBatch');
  assert.equal(second.sync.releaseBatch(), true);
  assert.equal(b.order.drawn, named);

  await stopOrderRoam(b);
  assert.equal(await b.kept.get(), null);
  assert.equal(await b.floors.get(), null);
});

test('the sealer spends a counter per object and refuses an older object from a writer', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const deviceId = 'cd'.repeat(16);
  const floors = memory();
  const one = await orderSealer({ key, account: ACCOUNT, deviceId, floors, now: () => 5 });
  const old = await one.seal(record());
  const newer = await one.seal(record());
  assert.deepEqual((await floors.get()).next, '7');
  const reader = await orderSealer({ key, account: ACCOUNT, deviceId: 'ef'.repeat(16), floors: memory() });
  assert.equal(await reader.open(newer), record());
  await assert.rejects(reader.open(old), { code: 'backward-counter' });

  const cleared = await orderSealer({ key, account: ACCOUNT, deviceId, floors: memory(), now: () => 5 });
  await assert.doesNotReject(cleared.open(newer));
  const after = await cleared.seal(record());
  await assert.doesNotReject(reader.open(after), 'a device whose floors were cleared keeps counting up');

  const other = await orderSealer({ key: { ...key, epochKey: crypto.getRandomValues(new Uint8Array(32)) }, account: ACCOUNT, deviceId, floors: memory() });
  await assert.rejects(other.open(newer), { code: 'bad-tag' });
});

test('the transport maps relay outcomes to order-sync states', async () => {
  const t = (r) => orderTransport({ get: async () => r, put: async () => r });
  assert.deepEqual(await t({ error: 'not-found' }).get(), { status: 'ok', version: 0, body: null });
  assert.deepEqual(await t({ error: 'needs-device-approval' }).get(), { status: 'waiting' });
  assert.deepEqual(await t({ error: 'conflict', version: 3 }).put({ version: 1, body: new Uint8Array(1) }), { status: 'conflict' });
  assert.deepEqual(await t({ error: 'unavailable' }).put({ version: 1, body: new Uint8Array(1) }), { status: 'error', reason: 'unavailable' });
  const down = orderTransport({ get: () => Promise.reject(new Error('closed')), put: () => Promise.reject(new Error('closed')) });
  assert.equal((await down.get()).status, 'error');
  assert.equal((await down.put({ version: 0, body: new Uint8Array(1) })).status, 'error');
});
