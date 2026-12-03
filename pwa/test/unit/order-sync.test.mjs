import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createOrderSync } from '../../js/order-sync.js';
import { canonical, LIMITS, parseOrder } from '../../js/order-record.js';

const tag = (n) => String(n).repeat(32);
const group = '00000000-0000-4000-8000-000000000001';
const record = (n, counter = 1) => canonical({
  v: 1, d: [tag(n)], h: ['host'], r: { [`0\nrow${n}`]: [counter, 0, 'a', 1] },
  m: { [`0\nrow${n}`]: [counter, 0, group] }, g: { [group]: [counter, 0, `Group ${n}`] },
  x: { r: {}, m: {}, g: {} },
});
const fakeSealer = {
  async seal(text) {
    const body = new Uint8Array(LIMITS.overhead + Buffer.byteLength(text));
    body.set(new TextEncoder().encode(text), LIMITS.overhead);
    return body;
  },
  async open(body) { return new TextDecoder().decode(body.subarray(LIMITS.overhead)); },
};
function relay() {
  return {
    version: 0, body: null, calls: [], gets: 0, mode: 'online',
    async get() {
      this.gets += 1;
      if (this.mode === 'offline') { throw new Error('offline'); }
      return { status: 'ok', version: this.version, body: this.body?.slice() ?? null };
    },
    async put({ version, body }) {
      this.calls.push({ version, body: body.slice() });
      if (this.mode === 'offline') { throw new Error('offline'); }
      if (version !== this.version) { return { status: 'conflict' }; }
      this.body = body.slice(); this.version += 1;
      if (this.mode === 'lost-ack') { throw new Error('ack lost after commit'); }
      return { status: 'ok', version: this.version };
    },
  };
}
function device(server, initial, clock = { now: () => 0 }) {
  let local = initial, drawn = initial;
  const batches = [];
  const order = {
    read: () => local,
    write: (text) => { local = text; },
    applyBatch: (text) => { drawn = text; batches.push(text); },
  };
  return {
    sync: createOrderSync({ transport: server, sealer: fakeSealer, order, clock }),
    edit: (text) => { local = text; },
    get local() { return local; }, get drawn() { return drawn; }, batches,
  };
}
for (const arrival of [[1, 2], [2, 1]]) {
  test(`two devices and an offline editor converge in arrival order ${arrival}`, async () => {
    const server = relay(), devices = [1, 2, 3].map((n) => device(server, record(n)));
    const offline = devices[2];
    server.mode = 'offline';
    assert.equal((await offline.sync.push()).state, 'not-fully-synced');
    assert.equal(offline.local, record(3));
    server.mode = 'online';
    for (const n of arrival) { await devices[n - 1].sync.push(); }
    await offline.sync.pull();
    for (const d of devices) {
      await d.sync.pull();
      const rec = parseOrder(d.local);
      assert.deepEqual(Object.keys(rec.r).sort(), ['0\nrow1', '0\nrow2', '0\nrow3']);
      assert.equal(Object.keys(rec.m).length, 3);
      assert.equal(rec.g[group][2], 'Group 3');
      assert.ok(Object.values(rec.r).every((r) => r[3] === 1));
      d.sync.releaseBatch();
    }
    assert.equal(devices[0].local, offline.local);
    assert.equal(devices[1].drawn, offline.drawn);
  });
}
test('a concurrent CAS loss re-reads and merges rather than overwriting either edit', async () => {
  const server = relay(), original = server.put.bind(server);
  let race = true;
  server.put = async (request) => {
    if (race) { race = false; server.body = await fakeSealer.seal(record(2)); server.version = 1; }
    return original(request);
  };
  const a = device(server, record(1));
  assert.equal((await a.sync.push()).state, 'synced');
  assert.deepEqual(server.calls.map((c) => c.version), [0, 1]);
  assert.equal(Object.keys(parseOrder(await fakeSealer.open(server.body)).r).length, 2);
  assert.equal(a.drawn, record(1));
});
test('remote changes persist but draw only one latest batch at explicit release', async () => {
  const server = relay(), a = device(server, record(1)), b = device(server, record(2));
  await b.sync.push(); await a.sync.onChanged(server.version);
  b.edit(record(2, 2)); await b.sync.push(); await a.sync.onChanged(server.version);
  assert.equal(a.drawn, record(1)); assert.equal(a.batches.length, 0);
  assert.equal(a.sync.releaseBatch(), true);
  assert.equal(a.drawn, a.local); assert.equal(a.batches.length, 1);
  assert.equal(a.sync.releaseBatch(), false);
});
test('a stale read after an advertised newer version is not-fully-synced until a read reaches it', async () => {
  const server = relay(), a = device(server, record(1)), b = device(server, record(2));
  await b.sync.push();
  assert.equal((await a.sync.onChanged(server.version)).state, 'synced');
  const stale = { status: 'ok', version: server.version, body: server.body.slice() };
  b.edit(record(2, 2)); await b.sync.push();
  const get = server.get.bind(server);
  server.get = async () => ({ ...stale, body: stale.body.slice() });
  const result = await a.sync.onChanged(server.version);
  assert.deepEqual([result.state, result.reason], ['not-fully-synced', 'remote-behind']);
  assert.equal((await a.sync.pull()).state, 'not-fully-synced');
  server.get = get;
  assert.equal((await a.sync.pull()).state, 'synced');
  assert.equal(parseOrder(a.local).r['0\nrow2'][0], 2);
});
test('invalid, future and oversized records are ignored whole and keep pending local edits', async () => {
  const invalid = JSON.parse(record(2)); invalid.sort = 'machine';
  const future = JSON.parse(record(2)); future.v = 2;
  for (const body of [await fakeSealer.seal(canonical(invalid)), await fakeSealer.seal(canonical(future)), new Uint8Array(65537)]) {
    const server = relay(), a = device(server, record(1));
    server.body = body; server.version = 1;
    assert.equal((await a.sync.push()).state, 'not-fully-synced');
    assert.equal(a.local, record(1)); assert.equal(a.sync.releaseBatch(), false);
    assert.equal(server.calls.length, 0);
    server.body = null; server.version = 0;
    assert.equal((await a.sync.pull()).state, 'synced');
    assert.equal(server.calls.length, 1);
  }
});
test('the fake-clock rolling budget queues and coalesces the 31st write until reconnect', async () => {
  let now = 0;
  const server = relay(), a = device(server, record(1), { now: () => now });
  for (let n = 1; n <= 31; n += 1) { a.edit(record(1, n)); await a.sync.push(); }
  assert.equal(server.calls.length, 30); assert.equal(parseOrder(a.local).r['0\nrow1'][0], 31);
  assert.equal((await a.sync.push()).state, 'not-fully-synced');
  now = 60000; assert.equal((await a.sync.pull()).state, 'synced');
  assert.equal(server.calls.length, 31);
  assert.equal(parseOrder(await fakeSealer.open(server.body)).r['0\nrow1'][0], 31);
});
test('account-local fields and noncanonical input never enter the transport', async () => {
  for (const key of ['sort', 'activeOrder', 'deviceOrder', 'collapsedGroups', 'activeItem', 'title', 'markers']) {
    const server = relay(), value = JSON.parse(record(1)); value[key] = 'PRIVATE';
    const a = device(server, canonical(value));
    assert.equal((await a.sync.push()).state, 'not-fully-synced');
    assert.equal(server.calls.length, 0); assert.equal(a.local, canonical(value));
  }
  const server = relay(), a = device(server, ` ${record(1)}`);
  assert.equal((await a.sync.push()).state, 'not-fully-synced');
  assert.equal(server.calls.length, 0);
});
test('a lost put acknowledgement is reconciled by reading, not blindly replayed', async () => {
  const server = relay(), a = device(server, record(1));
  server.mode = 'lost-ack';
  assert.equal((await a.sync.push()).state, 'not-fully-synced');
  server.mode = 'online';
  assert.equal((await a.sync.pull()).state, 'synced');
  assert.equal(server.calls.length, 1); assert.ok(server.gets >= 2);
});
test('retry exhaustion keeps edits and reports a closed failure state', async () => {
  const server = relay(); server.put = async (req) => { server.calls.push(req); return { status: 'conflict' }; };
  const a = device(server, record(1));
  assert.equal((await a.sync.push()).state, 'not-fully-synced');
  assert.equal(server.calls.length, 3); assert.equal(a.local, record(1));
});
test('simultaneous pushes coalesce and edits made while writing are not lost', async () => {
  const server = relay(), a = device(server, record(1));
  const results = await Promise.all([a.sync.push(), a.sync.push(), a.sync.push()]);
  assert.ok(results.every((r) => r.state === 'synced')); assert.equal(server.calls.length, 1);
  const b = device(server, record(2));
  const original = server.put.bind(server);
  server.put = async (req) => {
    const next = JSON.parse(b.local); next.r['0\nrow2'][0] = 4;
    b.edit(canonical(next)); return original(req);
  };
  assert.equal((await b.sync.push()).state, 'synced');
  assert.ok(parseOrder(b.local).r['0\nrow1']);
  assert.equal(parseOrder(await fakeSealer.open(server.body)).r['0\nrow2'][0], 4);
});
test('tombstone days survive merging and omitted rows are not deleted', async () => {
  const server = relay(), dead = JSON.parse(record(2));
  delete dead.r['0\nrow2']; dead.x.r['0\nrow2'] = [2, 0, 100];
  const a = device(server, record(1)), b = device(server, canonical(dead));
  await b.sync.push(); await a.sync.pull(); await a.sync.push();
  assert.ok(server.body instanceof Uint8Array);
  const rec = parseOrder(await fakeSealer.open(server.body));
  assert.equal(rec.x.r['0\nrow2'][2], 100);
  assert.ok(rec.r['0\nrow1']);
});
test('wire row limits and over-limit unions preserve the entire local record', async () => {
  const many = JSON.parse(record(2));
  many.r = Object.fromEntries(Array.from({ length: 501 }, (_, n) => [`0\nitem${n}`, [1, 0, 'a', 0]]));
  const server = relay(), a = device(server, record(1));
  server.body = await fakeSealer.seal(canonical(many)); server.version = 1;
  assert.equal((await a.sync.pull()).state, 'not-fully-synced');
  delete many.r['0\nitem500'];
  server.body = await fakeSealer.seal(canonical(many));
  assert.equal((await a.sync.pull()).state, 'not-fully-synced');
  assert.equal(a.local, record(1)); assert.equal(server.calls.length, 0);
  assert.equal(a.sync.releaseBatch(), false);
});
test('waiting and sealer failures are explicit and preserve pending edits', async () => {
  const server = relay(), a = device(server, record(1));
  assert.equal(a.sync.result.state, 'waiting');
  const get = server.get.bind(server);
  server.get = async () => ({ status: 'waiting' });
  assert.equal((await a.sync.push()).state, 'waiting'); assert.equal(a.local, record(1));
  server.get = get;
  const order = { read: () => record(1), write: () => assert.fail('unexpected write'), applyBatch() {} };
  const sync = createOrderSync({ transport: server, order, clock: { now: () => 0 },
    sealer: { ...fakeSealer, seal: async () => { throw new Error('test-only refusal'); } } });
  assert.equal((await sync.push()).reason, 'sealer-seal'); assert.equal(server.calls.length, 0);
  assert.equal((await a.sync.pull()).state, 'synced');
});
test('conflicting days on the same tombstone identity are refused without inventing a tie rule', async () => {
  const dead = JSON.parse(record(1)); delete dead.r['0\nrow1']; dead.x.r['0\nrow1'] = [2, 0, 100];
  const server = relay(), local = canonical(dead), a = device(server, local);
  dead.x.r['0\nrow1'][2] = 101; server.body = await fakeSealer.seal(canonical(dead)); server.version = 1;
  assert.equal((await a.sync.pull()).state, 'not-fully-synced');
  assert.equal(a.local, local); assert.equal(server.calls.length, 0);
});
test('writes delayed by sealing reserve budget at actual send time', async () => {
  let now = 0, local = record(1);
  const server = relay();
  const sync = createOrderSync({ transport: server, clock: { now: () => now },
    order: { read: () => local, write: (text) => { local = text; }, applyBatch() {} },
    sealer: { ...fakeSealer, seal: async (text) => { if (!server.calls.length) { now = 60000; } return fakeSealer.seal(text); } } });
  for (let n = 1; n <= 31; n += 1) { local = record(1, n); await sync.push(); }
  assert.equal(server.calls.length, 30);
});
test('a push from completion microtasks is not stranded on the retiring flight', async () => {
  const server = relay();
  let local = record(1), late, queued = false;
  const sync = createOrderSync({ transport: server, sealer: fakeSealer, clock: { now: () => 0 },
    order: {
      read() {
        if (server.version === 1 && !queued) {
          queued = true;
          queueMicrotask(() => queueMicrotask(() => { local = record(1, 2); late = sync.push(); }));
        }
        return local;
      },
      write: (text) => { local = text; },
      applyBatch() {},
    } });
  await sync.push(); await late;
  assert.equal(parseOrder(await fakeSealer.open(server.body)).r['0\nrow1'][0], 2);
  assert.equal(sync.result.state, 'synced');
});
test('a synchronous transport callback shares the flight before its first await', async () => {
  const server = relay(), get = server.get.bind(server);
  let reentered = false, extra;
  const a = device(server, record(1));
  server.get = () => {
    if (!reentered) { reentered = true; extra = a.sync.push(); }
    return get();
  };
  await a.sync.push(); await extra;
  assert.equal(server.calls.length, 1);
  assert.equal(a.sync.result.state, 'synced');
});
