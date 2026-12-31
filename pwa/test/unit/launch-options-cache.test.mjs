import test from 'node:test';
import assert from 'node:assert/strict';
import { LaunchOptionsCache } from '../../js/launch-options-cache.js';

const settle = () => new Promise((r) => setTimeout(r, 0));

test('a machine asked once keeps its answer and the time it came', async () => {
  const cache = new LaunchOptionsCache({ now: () => 1234 });
  await cache.ask('a', async () => ({ agents: [] }));
  assert.deepEqual(cache.get('a'), { options: { agents: [] }, at: 1234, error: null, asking: false });
});

test('a failed ask keeps the last good answer and says why it failed', async () => {
  const cache = new LaunchOptionsCache();
  await cache.ask('a', async () => ({ n: 1 }));
  await assert.rejects(cache.ask('a', async () => { throw new Error('timed out'); }));
  const got = cache.get('a');
  assert.deepEqual(got.options, { n: 1 });
  assert.equal(got.error, 'timed out');
});

test('a machine that never answered has no options and carries the reason', async () => {
  const cache = new LaunchOptionsCache();
  await assert.rejects(cache.ask('a', async () => { throw new Error('not connected'); }));
  assert.equal(cache.get('a').options, null);
  assert.equal(cache.get('a').error, 'not connected');
});

test('two asks of one machine at once share a single request', async () => {
  const cache = new LaunchOptionsCache();
  let calls = 0;
  const load = async () => { calls += 1; return { ok: true }; };
  await Promise.all([cache.ask('a', load), cache.ask('a', load)]);
  assert.equal(calls, 1);
});

test('sync asks each open machine once, one at a time, and not again while it stays open', async () => {
  const cache = new LaunchOptionsCache();
  const log = [];
  const mk = (id) => ({ hostId: id, load: async () => { log.push(`start ${id}`); await settle(); log.push(`end ${id}`); return { id }; } });
  cache.sync([mk('a'), mk('b')]);
  cache.sync([mk('a'), mk('b')]);
  await settle(); await settle(); await settle(); await settle();
  assert.deepEqual(log, ['start a', 'end a', 'start b', 'end b']);
  cache.sync([mk('a'), mk('b')]);
  await settle();
  assert.equal(log.length, 4);
});

test('a machine marked stale is asked again by the next sync, and a watcher hears each answer', async () => {
  const cache = new LaunchOptionsCache();
  const heard = [];
  cache.watch((id) => heard.push(id));
  let n = 0;
  const m = { hostId: 'a', load: async () => ({ n: ++n }) };
  cache.sync([m]);
  await settle(); await settle();
  cache.stale('a');
  cache.sync([m]);
  await settle(); await settle();
  assert.equal(cache.get('a').options.n, 2);
  assert.deepEqual(heard, ['a', 'a']);
});

test('an ask made fresh after an event is not answered by one sent before it, whose late answer is dropped', async () => {
  const cache = new LaunchOptionsCache();
  let release;
  const old = cache.ask('a', () => new Promise((r) => { release = () => r({ n: 'old' }); }));
  const fresh = cache.ask('a', async () => ({ n: 'new' }), { fresh: true });
  assert.deepEqual(await fresh, { n: 'new' });
  release();
  await old;
  assert.deepEqual(cache.get('a').options, { n: 'new' });
});

test('a machine marked stale is not answered from an ask already on its way, and is asked again', async () => {
  const cache = new LaunchOptionsCache();
  const started = Promise.withResolvers();
  const firstReply = Promise.withResolvers();
  const refreshed = Promise.withResolvers();
  let calls = 0;
  cache.watch(() => { if (calls === 2) { refreshed.resolve(); } });
  const load = () => {
    calls += 1;
    if (calls === 1) {
      started.resolve();
      return firstReply.promise;
    }
    return { calls };
  };
  cache.sync([{ hostId: 'a', load }]);
  await started.promise;
  cache.stale('a');
  cache.sync([{ hostId: 'a', load }]);
  firstReply.resolve({ calls: 1 });
  await refreshed.promise;
  assert.equal(calls, 2);
  assert.equal(cache.get('a').options.calls, 2);
});
// #7707: a host that announces changes keeps its answer current until it names another version.
test('an answer from a host that announces changes is current until a notice names another version', async () => {
  const cache = new LaunchOptionsCache();
  cache.sync([{ hostId: 'a', load: async () => ({ version: 3 }), notice: true }]);
  await settle(); await settle();
  assert.equal(cache.current('a'), true);
  assert.equal(cache.changed('a', 3), false);
  assert.equal(cache.current('a'), true);
  assert.equal(cache.changed('a', 4), true);
  assert.equal(cache.current('a'), false);
  await cache.ask('a', async () => ({ version: 4 }), { fresh: true });
  assert.equal(cache.current('a'), true);
  // A restarted host may count again from the start: any other version is a change.
  assert.equal(cache.changed('a', 1), true);
});

test('an answer from a host without the notice, without a version, or after a failed ask is never current', async () => {
  const cache = new LaunchOptionsCache();
  cache.sync([{ hostId: 'a', load: async () => ({ version: 1 }) }, { hostId: 'b', load: async () => ({}), notice: true }]);
  await settle(); await settle(); await settle(); await settle();
  assert.equal(cache.current('a'), false);
  assert.equal(cache.current('b'), false);
  assert.equal(cache.current('none'), false);
  const c = new LaunchOptionsCache();
  c.sync([{ hostId: 'a', load: async () => ({ version: 1 }), notice: true }]);
  await settle(); await settle();
  await assert.rejects(c.ask('a', async () => { throw new Error('timed out'); }, { fresh: true }));
  assert.equal(c.current('a'), false);
});

test('a channel that opened again drops currency, and an answer asked for before then never restores it', async () => {
  const cache = new LaunchOptionsCache();
  const open = (load) => [{ hostId: 'a', load, notice: true }];
  cache.sync(open(async () => ({ version: 1 })));
  await settle(); await settle();
  let release;
  const late = cache.ask('a', () => new Promise((r) => { release = r; }), { fresh: true });
  await settle();
  cache.stale('a');
  assert.equal(cache.current('a'), false);
  release({ version: 1 });
  await late;
  assert.equal(cache.current('a'), false);
  cache.sync(open(async () => ({ version: 2 })));
  await settle(); await settle();
  assert.equal(cache.current('a'), true);
});

test('an ask on its way when a change is announced is not joined by the next one', async () => {
  const cache = new LaunchOptionsCache();
  let release;
  const first = cache.ask('a', () => new Promise((r) => { release = r; }));
  await settle();
  assert.equal(cache.changed('a', 2), true);
  let calls = 0;
  const second = cache.ask('a', async () => { calls += 1; return { version: 2 }; });
  release({ version: 1 });
  await Promise.all([first, second]);
  assert.equal(calls, 1);
  assert.equal(cache.get('a').options.version, 2);
});
// #7697 H2: each ask names the version of the answer kept from the channel open now, and an unchanged answer keeps it.
test('an ask names the version kept from this channel only, and an unchanged answer keeps that answer', async () => {
  const cache = new LaunchOptionsCache({ now: () => 5 });
  const named = [];
  const load = (answer) => async (ifVersion) => { named.push(ifVersion); return answer; };
  const first = await cache.ask('a', load({ version: 3 }));
  assert.equal(await cache.ask('a', load({ unchanged: true, version: 3 })), first);
  assert.deepEqual(cache.get('a'), { options: first, at: 5, error: null, asking: false });
  // Unchanged for a version it was not asked about answers nothing.
  await assert.rejects(cache.ask('a', load({ unchanged: true, version: 2 })));
  assert.equal(cache.get('a').options, first);
  // A channel opened again: its host stamped nothing on it (and may have restarted), so asked in full.
  cache.stale('a');
  await cache.ask('a', load({ version: 1 }));
  assert.deepEqual(named, [null, 3, 3, null]);
});
