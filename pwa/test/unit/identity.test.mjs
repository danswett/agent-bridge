import { test } from 'node:test';
import assert from 'node:assert/strict';
import { loadIdentity, keepStorage, DEVICE_ID } from '../../js/identity.js';

function browser() {
  const kept = new Map(), values = new Map();
  return {
    kept, values,
    store: async (mode, key, value) => { if (mode === 'readonly') { return kept.get(key); } kept.set(key, value); return undefined; },
    storage: { getItem: (k) => values.get(k) ?? null, setItem: (k, v) => values.set(k, v) },
  };
}

test('a first key is not a replaced one, and a kept key is the same device again', async () => {
  const b = browser();
  const first = await loadIdentity(b);
  assert.equal(first.replaced, false);
  assert.equal(b.values.get(DEVICE_ID), first.deviceId);
  const again = await loadIdentity({ ...b, signedIn: true });
  assert.deepEqual([again.deviceId, again.replaced], [first.deviceId, false]);
});

test('a key made where this browser had a device id, or a saved account, says it is a new device', async () => {
  const b = browser();
  const first = await loadIdentity(b);
  b.kept.clear();
  const lost = await loadIdentity(b);
  assert.notEqual(lost.deviceId, first.deviceId);
  assert.equal(lost.replaced, true);
  assert.equal(b.values.get(DEVICE_ID), lost.deviceId);
  const signedIn = browser();
  assert.equal((await loadIdentity({ ...signedIn, signedIn: true })).replaced, true);
});

test('storage is asked to persist only when it is not already, and a browser without the API is fine', async () => {
  const asked = [];
  await keepStorage({ persisted: async () => true, persist: async () => asked.push('persist') });
  await keepStorage({ persisted: async () => false, persist: async () => asked.push('persist') });
  assert.deepEqual(asked, ['persist']);
  assert.equal(await keepStorage(undefined), undefined);
  assert.equal(await keepStorage({ persisted: async () => { throw new Error('no'); } }), false);
});
