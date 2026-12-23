import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Keyring, readManifest, encodeManifest, P1 } from '../../js/account-keyring.js';
import { recordResult } from '../../js/relay.js';
import { hex } from '../../js/roster/codec.js';

const ACCOUNT = '12345';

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

async function device(records) {
  const kp = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
  const pub = new Uint8Array(await crypto.subtle.exportKey('raw', kp.publicKey));
  const deviceId = hex(new Uint8Array(await crypto.subtle.digest('SHA-256', pub)).subarray(0, 16));
  let kept = null;
  const store = { get: async () => kept, put: async (v) => { kept = v; }, delete: async () => { kept = null; } };
  return { deviceId, store, ring: new Keyring({ records, account: ACCOUNT, store, identity: { deviceId, key: { privateKey: kp.privateKey, public: pub } } }) };
}

const manifestOf = async (records) => readManifest((await records.get('manifest', P1.id)).body, ACCOUNT);

test('a second device waits, a holder wraps to it, and both then hold the same key', async () => {
  const records = relayRecords();
  const a = await device(records), b = await device(records);
  const first = await a.ring.pull();
  assert.equal(first.state, 'ready');
  assert.deepEqual((await manifestOf(records)).holders, [a.deviceId]);
  assert.ok(records.rows.has(`keywrap/${a.deviceId}`), 'the creator wraps to itself');

  assert.equal((await b.ring.pull()).state, 'waiting');
  assert.deepEqual((await manifestOf(records)).pending.map((p) => p.id), [b.deviceId]);
  assert.equal((await b.ring.pull()).state, 'waiting', 'asking twice adds nothing');

  assert.equal((await a.ring.pull()).state, 'ready');
  const m = await manifestOf(records);
  assert.deepEqual(m.holders, [a.deviceId, b.deviceId]);
  assert.equal(m.pending.length, 0);

  const second = await b.ring.pull();
  assert.equal(second.state, 'ready');
  assert.deepEqual(second.key.epochKey, first.key.epochKey);
  assert.equal(second.key.epoch, first.key.epoch);
});

test('a device whose storage was cleared recovers the key from its own wrap', async () => {
  const records = relayRecords();
  const a = await device(records);
  const { key } = await a.ring.pull();
  await a.store.delete();
  const again = await a.ring.pull();
  assert.equal(again.state, 'ready');
  assert.deepEqual(again.key.epochKey, key.epochKey);
});

test('a pending entry whose point is not its id is dropped and never wrapped to', async () => {
  const records = relayRecords();
  const a = await device(records), b = await device(records);
  await a.ring.pull();
  await b.ring.pull();
  const m = JSON.parse(new TextDecoder().decode((await records.get('manifest', P1.id)).body));
  const forged = { id: 'f'.repeat(32), dh: m.pending[0].dh };
  const row = records.rows.get('manifest/p1');
  row.body = encodeManifest({ ...m, pending: [...m.pending, forged] });
  assert.equal((await manifestOf(records)).dropped, 1);

  await a.ring.pull();
  const after = await manifestOf(records);
  assert.deepEqual(after.holders, [a.deviceId, b.deviceId]);
  assert.equal(after.dropped, 0);
  assert.equal(records.rows.has(`keywrap/${forged.id}`), false);
});

test('a kept key that does not match the manifest commitment is discarded', async () => {
  const records = relayRecords();
  const a = await device(records), b = await device(records);
  await a.ring.pull();
  await b.store.put({ epoch: (await manifestOf(records)).epoch, epochKey: new Uint8Array(32).fill(7) });
  assert.equal((await b.ring.pull()).state, 'waiting');
  assert.equal(await b.store.get(), null);
});

test('of two devices creating at once, one key wins and the other device waits for it', async () => {
  const records = relayRecords();
  const a = await device(records), b = await device(records);
  const [ra, rb] = await Promise.all([a.ring.pull(), b.ring.pull()]);
  assert.deepEqual([ra.state, rb.state].sort(), ['ready', 'waiting']);
  assert.equal((await manifestOf(records)).holders.length, 1);
});

test('a creator whose manifest write committed but lost its reply still holds and wraps the key', async () => {
  const records = relayRecords();
  const put = records.put;
  let lose = true;
  records.put = async (kind, id, expected, body) => {
    const r = await put(kind, id, expected, body);
    if (kind === 'manifest' && lose) { lose = false; return { error: 'disconnected', version: 0, body: null }; }
    return r;
  };
  const a = await device(records);
  assert.deepEqual(await a.ring.pull(), { state: 'unavailable', reason: 'disconnected' });
  const again = await a.ring.pull();
  assert.equal(again.state, 'ready', 'the staged candidate is the committed key');
  assert.ok(records.rows.has(`keywrap/${a.deviceId}`), 'and it wraps to itself once it knows');
  await a.store.delete();
  assert.deepEqual((await a.ring.pull()).key.epochKey, again.key.epochKey);
});

test('a creator whose manifest write commits only after a retry found none reuses its staged key, so the committed one is kept', async () => {
  const records = relayRecords();
  const put = records.put;
  let held = null;
  records.put = async (kind, id, expected, body) => {
    // The first manifest write is still on its way when the client gives up on it.
    if (kind === 'manifest' && !held) { held = () => put(kind, id, expected, body); return { error: 'disconnected', version: 0, body: null }; }
    return put(kind, id, expected, body);
  };
  const a = await device(records);
  assert.deepEqual(await a.ring.pull(), { state: 'unavailable', reason: 'disconnected' });
  const putNow = records.put;
  records.put = async (kind, id, expected, body) => {
    // The retry finds no manifest; the first write commits just before the retry's.
    if (kind === 'manifest' && held) { const late = held; held = () => {}; await late(); }
    return putNow(kind, id, expected, body);
  };
  const again = await a.ring.pull();
  assert.equal(again.state, 'ready');
  const m = await manifestOf(records);
  assert.equal(again.key.epoch, m.epoch, 'the key held is the committed one');
  assert.ok(records.rows.has(`keywrap/${a.deviceId}`), 'and it wraps to itself');
  await a.store.delete();
  assert.deepEqual((await a.ring.pull()).key.epochKey, again.key.epochKey);
});

test('two first pulls sharing one store, whose winning manifest write lost its reply, keep the winning key', async () => {
  const records = relayRecords();
  const put = records.put;
  let lose = true;
  records.put = async (kind, id, expected, body) => {
    const r = await put(kind, id, expected, body);
    if (kind === 'manifest' && lose && !r.error) { lose = false; return { error: 'disconnected', version: 0, body: null }; }
    return r;
  };
  const a = await device(records);
  const tab = new Keyring({ records, account: ACCOUNT, store: a.store, identity: a.ring.identity });
  await Promise.all([a.ring.pull(), tab.pull()]);
  const again = await a.ring.pull();
  assert.equal(again.state, 'ready', 'the committed key is still kept');
  assert.ok(records.rows.has(`keywrap/${a.deviceId}`), 'and it wraps to itself');
  await a.store.delete();
  assert.deepEqual((await tab.pull()).key.epochKey, again.key.epochKey);
});

test('a creator whose self-wrap failed retries it, so clearing its storage later still recovers the key', async () => {
  const records = relayRecords();
  const put = records.put;
  let fail = true;
  records.put = async (kind, id, expected, body) => {
    if (kind === 'keywrap' && fail) { fail = false; return { error: 'disconnected', version: 0, body: null }; }
    return put(kind, id, expected, body);
  };
  const a = await device(records);
  const { key } = await a.ring.pull();
  assert.equal(records.rows.has(`keywrap/${a.deviceId}`), false);
  assert.equal((await a.ring.pull()).state, 'ready');
  assert.ok(records.rows.has(`keywrap/${a.deviceId}`), 'the next pull repairs the missing self-wrap');
  await a.store.delete();
  const again = await a.ring.pull();
  assert.equal(again.state, 'ready');
  assert.deepEqual(again.key.epochKey, key.epochKey);
});

test('a manifest that is not canonical, or names another account, is refused', async () => {
  const records = relayRecords();
  const a = await device(records);
  await a.ring.pull();
  const body = (await records.get('manifest', P1.id)).body;
  assert.ok(await readManifest(body, ACCOUNT));
  assert.equal(await readManifest(body, '999'), null);
  const loose = new TextEncoder().encode(JSON.stringify(JSON.parse(new TextDecoder().decode(body)), null, 1));
  assert.equal(await readManifest(loose, ACCOUNT), null);
  assert.equal(await readManifest(new TextEncoder().encode('{"v":"p1"}'), ACCOUNT), null);
});

test('a refused relay read leaves the keyring unavailable without drawing a key', async () => {
  const records = relayRecords();
  records.get = async () => ({ error: 'needs-device-approval', version: 0, body: null });
  const a = await device(records);
  assert.deepEqual(await a.ring.pull(), { state: 'unavailable', reason: 'needs-device-approval' });
  assert.equal(await a.store.get(), null);
});

test('a listed device whose wrap the relay refused to read reports why, not that it waits', async () => {
  const records = relayRecords();
  const a = await device(records), b = await device(records);
  await a.ring.pull(); await b.ring.pull(); await a.ring.pull();
  const get = records.get;
  records.get = async (kind, id) => (kind === 'keywrap' && id === b.deviceId
    ? { error: 'transport', version: 0, body: null } : get(kind, id));
  assert.deepEqual(await b.ring.pull(), { state: 'unavailable', reason: 'transport' });
  records.get = get;
  assert.equal((await b.ring.pull()).state, 'ready');
});

test('a pending device whose wrap the relay refuses is dropped, while one that only failed for now is retried', async () => {
  const records = relayRecords();
  const a = await device(records), b = await device(records);
  await a.ring.pull(); await b.ring.pull();
  const put = records.put;
  let fail = 'conflict';
  records.put = async (kind, id, expected, body) => {
    if (kind === 'keywrap' && id === b.deviceId && fail) { return { error: fail, version: 0, body: null }; }
    return put(kind, id, expected, body);
  };
  await a.ring.pull();
  assert.deepEqual((await manifestOf(records)).pending.map((p) => p.id), [b.deviceId]);
  fail = 'bad-request';
  await a.ring.pull();
  const m = await manifestOf(records);
  assert.equal(m.pending.length, 0);
  assert.deepEqual(m.holders, [a.deviceId]);
  assert.equal(records.rows.has(`keywrap/${b.deviceId}`), false);
});

test('a record result decodes its base64 body and keeps the relay outcome', () => {
  assert.deepEqual(recordResult({ t: 'records.get-result', error: null, version: 3, body: base64(Uint8Array.of(1, 2, 255)) }),
    { error: null, version: 3, body: Uint8Array.of(1, 2, 255) });
  assert.deepEqual(recordResult({ error: 'conflict', version: 5 }), { error: 'conflict', version: 5, body: null });
  assert.equal(recordResult({ error: null, version: 1, body: '%%' }).error, 'bad-response');
});

const base64 = (bytes) => Buffer.from(bytes).toString('base64');
