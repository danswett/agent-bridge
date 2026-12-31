import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { BridgeConnection, PROBE_AFTER_MS, PROBE_TIMEOUT_MS, QUIET_AFTER_MS, REGISTRY_BASELINE_MS, REPLACED_GUARD_MS, REPLACED_WORDING } from '../../js/connection.js';
import { CONNECTION_CHANGED } from '../../js/channels.js';
import { LIVE_WINDOW_MS } from '../../js/fleet-registry-view.js';
import { AnswerService } from '../../js/answer-service.js';

const flush = async () => { for (let i = 0; i < 5; i++) { await Promise.resolve(); } };

// A page whose visibility the test turns, and relays that connect at once and record closing.
function page(extra = {}) {
  const listeners = [];
  const doc = {
    visibilityState: 'visible',
    addEventListener(type, fn) { if (type === 'visibilitychange') { listeners.push(fn); } },
    removeEventListener(type, fn) { const i = listeners.indexOf(fn); if (i >= 0) { listeners.splice(i, 1); } },
  };
  const win = { document: doc, addEventListener() {}, removeEventListener() {}, ...extra };
  const show = (visible) => { doc.visibilityState = visible ? 'visible' : 'hidden'; for (const fn of [...listeners]) { fn(); } };
  return { win, show };
}

// refuse(n): an error the nth relay (from 0) is refused with while connecting, if any.
function connected({ busy = () => false, winExtra = {}, now = undefined, refuse = () => null, capabilities = ['registryStreamV1'] } = {}) {
  const { win, show } = page(winExtra);
  const relays = [];
  const makeRelay = () => {
    const n = relays.length;
    const r = {
      open: false,
      closed: null,
      onClose: null,
      capabilities,
      watched: 0,
      watchRegistry() { return ++this.watched; },
      async connect() { const e = refuse(n); if (e) { throw e; } this.open = true; return this; },
      close(code, reason) { this.open = false; this.closed = { code, reason }; this.onClose?.({ code, reason }); },
    };
    relays.push(r);
    return r;
  };
  const conn = new BridgeConnection({ base: 'http://relay.invalid', key: {}, deviceId: 'me', name: 'phone', account: { token: 't' }, win, busy, makeRelay, ...(now ? { now } : {}) });
  const lost = [];
  conn.on('lost', (e) => lost.push(e));
  const states = [];
  conn.on('state', ({ state }) => states.push(state));
  return { conn, relays, show, lost, states };
}

test('timings use the connected account token and discard disconnected measurements', async (t) => {
  const requests = [];
  t.mock.method(globalThis, 'fetch', async (url, request) => { requests.push({ url, request }); return { status: 202 }; });
  const { conn } = connected();
  let drains = 0;
  const drain = () => { drains++; return [{ app: 'PWA', ms: 10, at: 1700000000 }]; };
  await conn.reportTimings(drain);
  assert.equal(drains, 1);
  assert.equal(requests.length, 0);
  await conn.start();
  await conn.reportTimings(drain);
  assert.equal(requests[0].url, 'http://relay.invalid/v1/stats/app-timings');
  assert.equal(requests[0].request.headers.Authorization, 'Bearer t');
  conn.stop();
  await conn.reportTimings(drain);
  assert.equal(drains, 3);
  assert.equal(requests.length, 1);
});

test('out of sight for 15 s, the app closes its relay connection, stays closed, and connects again at once when back', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays, show, lost } = connected();
  await conn.start();
  assert.equal(conn.state, 'connected');

  show(false);
  t.mock.timers.tick(QUIET_AFTER_MS - 1);
  assert.equal(relays[0].closed, null, 'not before 15 s');
  t.mock.timers.tick(1);
  await flush();
  assert.equal(conn.state, 'resting');
  assert.deepEqual(relays[0].closed, { code: 1000, reason: 'resting' });
  assert.equal(conn.ready, false);
  assert.deepEqual(lost.map((e) => e.resting), [true], 'every channel goes, as on a drop, said to be a rest');

  // No reconnecting while out of sight, however long.
  t.mock.timers.tick(10 * 60 * 1000);
  await flush();
  assert.equal(relays.length, 1);

  show(true);
  await flush();
  assert.equal(relays.length, 2, 'connected again at once, with no backoff');
  assert.equal(conn.state, 'connected');
  conn.stop();
});

test('a rest is said before its channels go, so the machines shown still know which of them were current', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, show } = connected();
  await conn.start();
  const order = [];
  const attach = conn.channels.attach.bind(conn.channels);
  conn.channels.attach = (r) => { order.push(r ? 'attached' : 'detached'); return attach(r); };
  conn.on('lost', (e) => order.push(e.resting ? 'rest' : 'drop'));

  show(false);
  t.mock.timers.tick(QUIET_AFTER_MS);
  await flush();

  assert.deepEqual(order, ['rest', 'detached']);
  conn.stop();
});

test('a quick look at another app keeps the connection as it was', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays, show } = connected();
  await conn.start();
  show(false);
  t.mock.timers.tick(QUIET_AFTER_MS - 5000);
  show(true);
  t.mock.timers.tick(QUIET_AFTER_MS);
  await flush();
  assert.equal(relays.length, 1);
  assert.equal(relays[0].closed, null);
  assert.equal(conn.state, 'connected');
  conn.stop();
});

test('with an answer or reply on its way, the connection stays until it is done, then rests', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let sending = true;
  const { conn, relays, show } = connected({ busy: () => sending });
  await conn.start();
  show(false);
  t.mock.timers.tick(QUIET_AFTER_MS);
  await flush();
  assert.equal(relays[0].closed, null, 'not while something is on its way');
  assert.equal(conn.state, 'connected');

  sending = false;
  t.mock.timers.tick(QUIET_AFTER_MS);
  await flush();
  assert.equal(conn.state, 'resting');
  assert.notEqual(relays[0].closed, null);
  conn.stop();
});

test('put away while the relay is still admitting it, the attempt is let go, and coming back connects afresh', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { win, show } = page();
  const relays = [];
  const makeRelay = () => {
    const first = relays.length === 0;
    const r = {
      open: false,
      closed: null,
      onClose: null,
      // The first is never admitted; the next is at once.
      connect() { return first ? new Promise(() => {}) : Promise.resolve().then(() => { this.open = true; return this; }); },
      close(code, reason) { this.open = false; this.closed = { code, reason }; this.onClose?.({ code, reason }); },
    };
    relays.push(r);
    return r;
  };
  const conn = new BridgeConnection({ base: 'http://relay.invalid', key: {}, deviceId: 'me', name: 'phone', account: { token: 't' }, win, busy: () => false, makeRelay });
  conn.start();
  await flush();
  assert.equal(conn.state, 'connecting');

  show(false);
  t.mock.timers.tick(QUIET_AFTER_MS);
  await flush();
  assert.equal(conn.state, 'resting');
  assert.deepEqual(relays[0].closed, { code: 1000, reason: 'resting' });

  show(true);
  await flush();
  assert.equal(relays.length, 2, 'a new attempt, not the one left waiting');
  assert.equal(conn.state, 'connected');
  conn.stop();
});

// The relay closing the open connection because another window of this device took it (4009).
const replace = (relay) => { relay.open = false; relay.onClose({ code: 4009, reason: 'replaced' }); };
const refusedAs = (code) => Object.assign(new Error(`the relay closed the connection (${code})`), { code, reason: '' });

test('replaced while in sight, the window takes the connection back once, and says nothing', async () => {
  const { conn, relays, states } = connected();
  await conn.start();
  states.length = 0;

  replace(relays[0]);
  await flush();

  assert.equal(relays.length, 2, 'one take-back');
  assert.equal(conn.state, 'connected');
  assert.ok(!states.includes('replaced'), 'no banner, no paused strip');
  conn.stop();
});

test('replaced again within a minute of the take-back, the window stops for good, in plain words, and Use here restarts it', async () => {
  const clock = { t: 5000 };
  const { conn, relays, show } = connected({ now: () => clock.t });
  await conn.start();
  replace(relays[0]);
  await flush();
  clock.t += REPLACED_GUARD_MS - 1;

  replace(relays[1]);
  await flush();

  assert.equal(conn.state, 'replaced');
  assert.equal(conn.detail, REPLACED_WORDING.browser);
  assert.equal(relays.length, 2, 'no third connection, however it is woken');
  show(false);
  show(true);
  await flush();
  assert.equal(conn.state, 'replaced');
  assert.equal(relays.length, 2);

  conn.start();
  await flush();
  assert.equal(conn.state, 'connected');
  assert.equal(relays.length, 3, 'Use here connects');
  conn.stop();
});

test('replaced a minute or more after the take-back, the window takes the connection back again', async () => {
  const clock = { t: 5000 };
  const { conn, relays, states } = connected({ now: () => clock.t });
  await conn.start();
  replace(relays[0]);
  await flush();
  clock.t += REPLACED_GUARD_MS;

  replace(relays[1]);
  await flush();

  assert.equal(relays.length, 3);
  assert.equal(conn.state, 'connected');
  assert.ok(!states.includes('replaced'));
  conn.stop();
});

test('replaced out of sight, the window stays stopped without a word, and takes the connection back once when it is next in front', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays, show, states } = connected();
  await conn.start();
  show(false);
  states.length = 0;

  replace(relays[0]);
  await flush();
  t.mock.timers.tick(10 * 60 * 1000);
  await flush();
  assert.equal(relays.length, 1, 'not while out of sight, however long');
  assert.ok(!states.includes('replaced'), 'nothing said');
  assert.equal(conn.ready, false);

  show(true);
  await flush();
  assert.equal(relays.length, 2, 'one take-back');
  assert.equal(conn.state, 'connected');
  assert.ok(!states.includes('replaced'));
  conn.stop();
});

test('replaced out of sight within a minute of an earlier take-back, the window stops for good when next in front', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const clock = { t: 5000 };
  const { conn, relays, show } = connected({ now: () => clock.t });
  await conn.start();
  replace(relays[0]);
  await flush();
  show(false);
  clock.t += 1000;
  replace(relays[1]);
  await flush();
  assert.equal(relays.length, 2);

  // However long it is out of sight: it was replaced within the guard, and that is what counts.
  clock.t += 10 * REPLACED_GUARD_MS;
  show(true);
  await flush();

  assert.equal(conn.state, 'replaced');
  assert.equal(relays.length, 2, 'the guard holds across the hours out of sight');
  conn.stop();
});

test('the wording leaves out tabs for an installed app, and keeps them in a browser tab', async () => {
  const said = async (winExtra) => {
    const { conn, relays } = connected({ winExtra });
    await conn.start();
    replace(relays[0]);
    await flush();
    replace(relays[1]);
    await flush();
    const { state, detail } = conn;
    conn.stop();
    return { state, detail };
  };

  const tab = await said({ matchMedia: () => ({ matches: false }) });
  const standalone = await said({ matchMedia: (q) => ({ matches: q === '(display-mode: standalone)' }) });
  const home = await said({ navigator: { standalone: true } });

  assert.deepEqual(tab, { state: 'replaced', detail: 'This app is open in another window or tab.' });
  assert.deepEqual(standalone, { state: 'replaced', detail: 'This app is open in another window.' });
  assert.deepEqual(home, standalone);
});

test('replaced while it was still connecting is never left stuck: the first attempt takes back once, the take-back stops for good', async () => {
  const first = connected({ refuse: (n) => (n === 0 ? refusedAs(4009) : null) });
  await first.conn.start();
  assert.equal(first.relays.length, 2, 'taken back once');
  assert.equal(first.conn.state, 'connected');
  first.conn.stop();

  const again = connected({ refuse: (n) => (n === 1 ? refusedAs(4009) : null) });
  await again.conn.start();
  replace(again.relays[0]);
  await flush();
  assert.equal(again.conn.state, 'replaced', 'the take-back was itself replaced');
  assert.equal(again.relays.length, 2);

  again.conn.start();
  await flush();
  assert.equal(again.conn.state, 'connected', 'Use here is not refused');
  again.conn.stop();
});

// Relays that can be probed (#1128): each probe is noted, and answers only when the test says,
// or says no once its deadline passes.
function probed() {
  const { win } = page();
  const relays = [];
  const makeRelay = () => {
    const r = {
      open: false,
      closed: null,
      onClose: null,
      onReceive: null,
      lastReceivedAt: 0,
      probes: [],
      async connect() { this.open = true; return this; },
      close(code, reason) { this.open = false; this.closed = { code, reason }; this.onClose?.({ code, reason }); },
      probe(ms) {
        return new Promise((resolve) => {
          const timer = setTimeout(() => resolve(false), ms);
          this.probes.push({ ms, answer: () => { clearTimeout(timer); resolve(true); } });
        });
      },
    };
    relays.push(r);
    return r;
  };
  const conn = new BridgeConnection({ base: 'http://relay.invalid', key: {}, deviceId: 'me', name: 'phone', account: { token: 't' }, win, makeRelay });
  const logs = [];
  conn.on('log', (line) => logs.push(line));
  return { conn, relays, logs };
}

test('a message unanswered for 5 s has the relay probed, and an answer keeps the connection', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = probed();
  await conn.start();

  conn.channels.onSent();
  t.mock.timers.tick(PROBE_AFTER_MS - 1);
  assert.equal(relays[0].probes.length, 0, 'not before 5 s');
  t.mock.timers.tick(1);
  await flush();
  assert.deepEqual(relays[0].probes.map((p) => p.ms), [PROBE_TIMEOUT_MS]);

  relays[0].probes[0].answer();
  await flush();
  t.mock.timers.tick(60000);
  await flush();
  assert.equal(relays.length, 1);
  assert.equal(relays[0].closed, null);
  assert.equal(conn.state, 'connected');
  conn.stop();
});

test('a probe unanswered within its deadline gives the socket up and connects again at once, saying why', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays, logs } = probed();
  await conn.start();

  conn.channels.onSent();
  t.mock.timers.tick(PROBE_AFTER_MS);
  await flush();
  t.mock.timers.tick(PROBE_TIMEOUT_MS);
  await flush();
  assert.deepEqual(relays[0].closed, { code: 1000, reason: 'unresponsive' });
  assert.equal(conn.state, 'reconnecting');
  assert.ok(logs.some((l) => l.startsWith('relay connection lost (1000 unresponsive), ')), logs.join('\n'));

  t.mock.timers.tick(1);
  await flush();
  assert.equal(relays.length, 2, 'with no backoff');
  assert.equal(conn.state, 'connected');
  conn.stop();
});

test('a message answered within 5 s has nothing probed', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = probed();
  await conn.start();

  conn.channels.onSent();
  t.mock.timers.tick(1000);
  relays[0].onReceive();
  t.mock.timers.tick(60000);
  await flush();
  assert.equal(relays[0].probes.length, 0);
  assert.equal(relays[0].closed, null);
  conn.stop();
});

test('an answer on a socket given up for silence goes again once, with its same request, on the next connection', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = probed();
  await conn.start();
  const sends = [];
  let client = null;
  // A channel to the machine per connection: the first never hears back, the next answers at once.
  const open = (answers) => {
    const c = {
      closed: false,
      reject: null,
      answer(data) {
        sends.push({ client: c, request: data.request });
        conn.channels.onSent();
        return answers ? Promise.resolve({ outcome: 'delivered', reason: null }) : new Promise((_, reject) => { c.reject = reject; });
      },
    };
    client = c;
    return c;
  };
  let n = 0;
  const service = new AnswerService({ current: () => (client ? { client, hostId: 'h' } : null), uuid: () => `req-${++n}` });
  open(false);
  conn.on('lost', () => {
    client.closed = true;
    client.reject?.(Object.assign(new Error(`session.answer: ${CONNECTION_CHANGED}`), { reason: CONNECTION_CHANGED }));
  });
  conn.on('ready', () => { open(true); service.ready('h'); });

  service.submit({ hostId: 'h', sessionId: 's', questionId: 'q', answer: { text: 'yes' } });
  await flush();
  t.mock.timers.tick(PROBE_AFTER_MS);
  await flush();
  t.mock.timers.tick(PROBE_TIMEOUT_MS);
  await flush();
  t.mock.timers.tick(1);
  await flush();
  relays[1].onReceive();
  t.mock.timers.tick(10 * 60 * 1000);
  await flush();

  assert.equal(relays.length, 2);
  assert.equal(sends.length, 2, 'once on each connection, never twice on either');
  assert.notEqual(sends[0].client, sends[1].client);
  assert.equal(sends[0].request, sends[1].request, 'the same request, which the machine carries out once');
  assert.equal(service.get('h', 's', 'q').outcome, 'delivered');
  conn.stop();
});

test('the registry is watched once per relay socket and its frames build one snapshot of the account', async () => {
  const { conn, relays } = connected();
  await conn.start();
  assert.equal(relays[0].watched, 1);
  const events = [];
  conn.on('registry', () => events.push(1));
  const machine = 'aaaaaaaaaaaaaaaa';
  relays[0].onRegistry(registryPart(machine));
  assert.deepEqual(conn.registry.snapshot(), []);
  relays[0].onRegistry(registryKnown());
  assert.equal(conn.registry.snapshot()[0].live, true);
  relays[0].onRegistry({ t: 'registry-changed', machine, removed: true, generation: '0123456789abcdef', revision: 6 });
  assert.deepEqual(conn.registry.snapshot(), []);
  assert.equal(events.length, 2);
});

const registryPart = (machine, extra = {}, at = new Date().toISOString()) => ({ t: 'registry', id: 1, part: 1, of: 1, generation: '0123456789abcdef', revision: 5, machine, name: 'box', online: true, lastSeen: at, record: { v: 1, machine, epoch: '0123456789abcdef', seq: 1, at, truncated: false, sessions: [] }, ...extra });
const registryKnown = (extra = {}) => ({ t: 'registry', id: 1, known: [], generation: '0123456789abcdef', revision: 5, ...extra });

test('a change heard while the get reply arrives outlives that snapshot, unless at or below its watermark', async () => {
  for (const [revision, left] of [[6, 0], [5, 1]]) {
    const { conn, relays } = connected();
    await conn.start();
    relays[0].onRegistry(registryPart('aaaaaaaaaaaaaaaa', { generation: '0123456789abcdef', revision: 5 }));
    relays[0].onRegistry({ t: 'registry-changed', machine: 'aaaaaaaaaaaaaaaa', removed: true, generation: '0123456789abcdef', revision });
    relays[0].onRegistry(registryKnown());
    relays[0].onRegistry({ t: 'registry-changed', machine: 'aaaaaaaaaaaaaaaa', removed: true, generation: '0123456789abcdef', revision: 5 });
    assert.equal(conn.registry.snapshot().length, left);
  }
});

for (const ending of ['sign-in refused', 'stop']) {
  test(`after a ${ending} the registry keeps none of the account's machines, not even offline`, async () => {
    const { conn, relays } = connected();
    await conn.start();
    relays[0].onRegistry(registryPart('aaaaaaaaaaaaaaaa'));
    relays[0].onRegistry(registryKnown());
    assert.equal(conn.registry.snapshot().length, 1);
    if (ending === 'stop') { conn.stop(); } else { relays[0].close(4001, 'auth'); }
    assert.deepEqual(conn.registry.snapshot(), []);
  });
}

test('a registry get the relay never answers is asked again', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = connected();
  await conn.start();
  assert.equal(relays[0].watched, 1);
  t.mock.timers.tick(REGISTRY_BASELINE_MS - 1);
  assert.equal(relays[0].watched, 1);
  t.mock.timers.tick(1);
  t.mock.timers.tick(1000);
  assert.equal(relays[0].watched, 2);
  relays[0].onRegistry(registryPart('aaaaaaaaaaaaaaaa', { id: 2 }));
  relays[0].onRegistry(registryKnown({ id: 2 }));
  t.mock.timers.tick(10 * REGISTRY_BASELINE_MS);
  assert.equal(relays[0].watched, 2, 'an answered get sets no deadline');
});

test('a live record is drawn again, stale, when its minute is up without a frame', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'], now: Date.parse('2026-12-16T12:00:00Z') });
  const { conn, relays } = connected();
  let drawn = 0;
  conn.on('registry', () => { drawn++; });
  await conn.start();
  relays[0].onRegistry(registryPart('aaaaaaaaaaaaaaaa'));
  relays[0].onRegistry(registryKnown());
  assert.equal(conn.registry.snapshot()[0].live, true);
  const before = drawn;
  t.mock.timers.tick(LIVE_WINDOW_MS);
  assert.equal(drawn, before);
  t.mock.timers.tick(1);
  assert.equal(drawn, before + 1);
  assert.equal(conn.registry.snapshot()[0].live, false);
  conn.stop();
});

test('closed again and again as a slow registry subscriber, the app waits longer each time', async (t) => {
  t.mock.method(Math, 'random', () => 0.999);
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = connected();
  await conn.start();
  const waits = [];
  for (const code of [1013, 1013, 1013, 1006, 1006]) {
    relays.at(-1).close(code, 'x');
    const wait = conn.retryAt - Date.now();
    waits.push(wait);
    t.mock.timers.tick(wait + 1);
    await flush();
  }
  assert.ok(waits[0] < 1000 && waits[1] > 1500 && waits[2] > 3000, `${waits}`);
  assert.ok(waits[4] < 1000, `an ordinary drop after a good connection starts over: ${waits}`);
});

for (const ending of ['drop', 'stop']) {
  test(`a slow-down refusal of the registry get is logged and asked again later; any other is logged, and a ${ending} leaves nothing live`, async (t) => {
    const { conn, relays } = connected();
    const logs = [];
    conn.on('log', (line) => logs.push(line));
    await conn.start();
    t.mock.timers.enable({ apis: ['setTimeout'] });
    relays[0].onRegistry({ t: 'registry', id: 1, error: 'slow-down' });
    t.mock.timers.tick(1000);
    relays[0].onRegistry({ t: 'registry', id: 2, error: 'too-large-for-client-update-needed' });
    t.mock.timers.tick(60_000);
    assert.equal(relays[0].watched, 2);
    assert.match(logs.join('\n'), /slow-down[\s\S]*too-large-for-client-update-needed/);
    conn.stop(); await conn.start();
    relays[1].onRegistry(registryPart('aaaaaaaaaaaaaaaa'));
    relays[1].onRegistry(registryKnown());
    assert.equal(conn.registry.snapshot()[0].live, true);
    if (ending === 'stop') {
      conn.stop();
      assert.deepEqual(conn.registry.snapshot(), []);
    } else {
      relays[1].close(1006, 'gone');
      assert.equal(conn.registry.snapshot()[0].live, false);
    }
    conn.stop();
  });
}

for (const buffered of [false, true]) {
  test(`stream revisions advance in ${buffered ? 'buffered replay' : 'live changes'}; duplicates cannot undo offline, and gaps resync`, async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const { conn, relays } = connected();
    await conn.start();
    const r = relays[0], machine = 'aaaaaaaaaaaaaaaa';
    const online = { ...registryPart(machine), t: 'registry-changed', revision: 6 };
    r.onRegistry(registryPart(machine));
    if (!buffered) { r.onRegistry(registryKnown()); }
    r.onRegistry(online);
    r.onRegistry({ ...online, revision: 7, online: false, record: null });
    r.onRegistry(online);
    if (buffered) { r.onRegistry(registryKnown()); }
    assert.equal(conn.registry.snapshot()[0].live, false);
    r.onRegistry({ ...online, revision: 9 });
    assert.equal(conn.registry.snapshot()[0].live, false);
    t.mock.timers.tick(1000);
    assert.equal(r.watched, 2);
    r.onRegistry(registryPart(machine, { id: 2, revision: 9 }));
    r.onRegistry(registryKnown({ id: 2, revision: 9 }));
    assert.equal(conn.registry.snapshot()[0].live, true);
    conn.stop();
  });
}

test('a changed generation invalidates before publication and an old get cannot complete the resync', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = connected();
  await conn.start();
  const r = relays[0], machine = 'aaaaaaaaaaaaaaaa';
  r.onRegistry(registryPart(machine)); r.onRegistry(registryKnown());
  r.onRegistry({ ...registryPart(machine), t: 'registry-changed', generation: 'fedcba9876543210', revision: 1 });
  assert.equal(conn.registry.snapshot()[0].live, false);
  t.mock.timers.tick(1000);
  r.onRegistry(registryPart(machine)); r.onRegistry(registryKnown());
  assert.equal(conn.registry.snapshot()[0].live, false);
  conn.stop();
});

for (const extra of [{ of: 2 }, { revision: 4 }, { generation: 'fedcba9876543210' }, { part: 2 }]) {
  test(`an incomplete or inconsistent baseline (${JSON.stringify(extra)}) is never published`, async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const { conn, relays } = connected();
    await conn.start();
    relays[0].onRegistry(registryPart('aaaaaaaaaaaaaaaa', extra)); relays[0].onRegistry(registryKnown());
    assert.deepEqual(conn.registry.snapshot(), []);
    t.mock.timers.tick(1000);
    assert.equal(relays[0].watched, 2);
    conn.stop();
  });
}

test('an unsupported legacy stream cannot publish an unordered baseline that resurrects a removal', async () => {
  const { conn, relays } = connected({ capabilities: [] });
  await conn.start();
  relays[0].onRegistry(registryPart('aaaaaaaaaaaaaaaa'));
  relays[0].onRegistry({ t: 'registry-changed', machine: 'aaaaaaaaaaaaaaaa', removed: true });
  relays[0].onRegistry({ t: 'registry', known: [] });
  assert.deepEqual(conn.registry.snapshot(), []);
  assert.equal(relays[0].watched, 0);
  conn.stop();
});

test('bootstrap overflow releases pending changes, cancels retries on disconnect, and cannot republish', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { conn, relays } = connected();
  await conn.start();
  const r = relays[0], change = { ...registryPart('aaaaaaaaaaaaaaaa'), t: 'registry-changed', revision: 6 };
  r.onRegistry(change, 2 * 1024 * 1024);
  r.onRegistry({ ...change, revision: 7 }, 1);
  r.onRegistry(registryPart('aaaaaaaaaaaaaaaa')); r.onRegistry(registryKnown());
  assert.deepEqual(conn.registry.snapshot(), []);
  conn.stop();
  t.mock.timers.tick(60_000);
  assert.equal(r.watched, 1);
});

test('a relay-forced sign-out does not redraw the cleared page from the registry event stop() sends (#8913)', () => {
  const source = readFileSync(new URL('../../js/main.js', import.meta.url), 'utf8');
  const registry = source.match(/^ {2}const undrawRoster = connection\.on\('registry'[^\n]*$/m)[0];
  const signedOut = source.match(/connection\.on\('signed-out', \(\) => \{[\s\S]*?\n {2}\}\);/)[0];
  const listeners = new Map(), events = [];
  const emit = (type) => { for (const fn of [...(listeners.get(type) ?? [])]) { fn(); } };
  const connection = {
    on(type, fn) { if (!listeners.has(type)) { listeners.set(type, new Set()); } listeners.get(type).add(fn); return () => listeners.get(type).delete(fn); },
    stop() { events.push('stop'); emit('registry'); },
  };
  const none = { clear() {}, forget() {}, stop() {} };
  vm.runInNewContext(`${registry}\n${signedOut}`, {
    connection, $: () => ({}), sentImages: { clear: async () => {} }, setLinked() {}, hosts: none, fleet: none,
    forgets: none, updates: none, diagnose: none, reading: none, feedbackDialog: { open: false },
    page: { clear: () => events.push('clear'), drawMachines: () => events.push('draw') },
    shell: { route: 'machines', rest: [] }, accountStore: { clear: async () => {} }, dropKeptUsage() {},
    notices: { forget: async () => {} }, showSignIn() {}, console, roaming: { signedOut: async () => {} },
  });
  emit('registry');
  assert.deepEqual(events, ['draw'], 'a registry event draws the signed-in page');
  events.length = 0;
  emit('signed-out');
  assert.deepEqual(events, ['clear', 'stop'], 'the retired page is not drawn again');
  emit('registry');
  assert.deepEqual(events, ['clear', 'stop']);
});

// A first create's reply may still be on its way: roaming's sign-out waits for it before taking
// the key, so the relay stays open until then (#8195 review). Nothing reaches a machine or shows
// the account meanwhile: before anything is awaited, hosts close, the page clears and the sign-in
// starts clearing (#8195 review).
test('sign-out keeps the relay open until order roaming has signed out, with machines closed, the account hidden, the page and sign-in cleared before any wait', async () => {
  const calls = [];
  let finish;
  const pending = new Promise((resolve) => { finish = resolve; });
  const elements = { signout: {}, feedback: {}, sessions: {}, account: {}, notify: {} };
  const source = readFileSync(new URL('../../js/main.js', import.meta.url), 'utf8');
  const handler = source.match(/\$\('signout'\)\.onclick = async \(\) => \{[\s\S]*?\n  \};/)[0];
  vm.runInNewContext(`let earlyLink, followLink;\n${handler}`, {
    $: (id) => elements[id], shell: { setSignedIn: (v) => calls.push(`signed-in ${v}`) }, seatReader: { stop: () => calls.push('seats') }, connection: { stop: () => calls.push('stop') }, setLinked() {},
    sentImages: { clear: () => { calls.push('images'); return pending; } },
    hosts: { close: () => calls.push('close') }, fleet: { clear() {} }, page: { clear: () => calls.push('clear') },
    reading: { stop() {} }, feedbackDialog: { open: false },
    roaming: { signedOut: () => { calls.push('roaming'); return pending.then(() => { calls.push('roamed'); }); } },
    accountStore: { clear: async () => { calls.push('account'); } },
    notices: { forget: async () => {} }, dropKeptUsage: async () => {}, setTimeout() {},
    location: { pathname: '/', replace() {} },
  });
  const signingOut = elements.signout.onclick();
  await flush();
  assert.deepEqual(calls, ['close', 'seats', 'clear', 'signed-in false', 'roaming', 'account', 'images']);
  assert.deepEqual(['sessions', 'account', 'notify'].map((id) => elements[id].hidden), [true, true, true], 'nothing of the account stays on screen');
  finish(); await signingOut;
  assert.deepEqual(calls, ['close', 'seats', 'clear', 'signed-in false', 'roaming', 'account', 'images', 'roamed', 'stop']);
});

// Roaming's second sign-out returns at once, so a second click must not close the relay early.
test('a second sign-out click while the first is pending does not close the relay', async () => {
  const calls = [];
  let finish;
  const pending = new Promise((resolve) => { finish = resolve; });
  let first = true;
  const elements = { signout: {}, feedback: {}, sessions: {}, account: {}, notify: {} };
  const source = readFileSync(new URL('../../js/main.js', import.meta.url), 'utf8');
  const handler = source.match(/\$\('signout'\)\.onclick = async \(\) => \{[\s\S]*?\n  \};/)[0];
  vm.runInNewContext(`let earlyLink, followLink;\n${handler}`, {
    $: (id) => elements[id], shell: { setSignedIn() {} }, seatReader: { stop() {} }, connection: { stop: () => calls.push('stop') }, sentImages: { clear: async () => {} }, setLinked() {},
    hosts: { close() {} }, fleet: { clear() {} }, page: { clear() {} },
    reading: { stop() {} }, feedbackDialog: { open: false },
    roaming: {
      signedOut: () => {
        calls.push('roaming');
        if (!first) { return Promise.resolve(); }
        first = false;
        return pending.then(() => { calls.push('roamed'); });
      },
    },
    accountStore: { clear: async () => {} },
    notices: { forget: async () => {} }, dropKeptUsage: async () => {}, setTimeout() {},
    location: { pathname: '/', replace() {} },
  });
  const signingOut = elements.signout.onclick();
  await flush();
  const again = elements.signout.onclick();
  await flush();
  assert.deepEqual(calls, ['roaming']);
  finish(); await Promise.all([signingOut, again]);
  assert.deepEqual(calls, ['roaming', 'roamed', 'stop']);
});

for (const frame of ['baseline', 'change']) {
  test(`sign-out rejects a late registry ${frame} while account cleanup is pending`, async (t) => {
    const { conn, relays } = connected();
    t.after(() => conn.stop());
    await conn.start();
    const r = relays[0], machine = 'aaaaaaaaaaaaaaaa';
    r.onRegistry(registryPart(machine));
    if (frame === 'change') { r.onRegistry(registryKnown()); }
    let finish, clearing = false;
    const pending = new Promise((resolve) => { finish = resolve; });
    const elements = { signout: {}, feedback: {}, sessions: {}, account: {}, notify: {} };
    const source = readFileSync(new URL('../../js/main.js', import.meta.url), 'utf8');
    const handler = source.match(/\$\('signout'\)\.onclick = async \(\) => \{[\s\S]*?\n  \};/)[0];
    vm.runInNewContext(`let earlyLink, followLink;\n${handler}`, {
      $: (id) => elements[id], shell: { setSignedIn() {} }, seatReader: { stop() {} }, connection: conn, sentImages: { clear: async () => {} }, setLinked() {},
      hosts: { close() {} }, fleet: { clear: () => conn.registry.applyGet([]) }, page: { clear() {} },
      reading: { stop() {} }, feedbackDialog: { open: false },
      roaming: { signedOut: async () => {} },
      accountStore: { clear() { clearing = true; return pending; } },
      notices: { forget: async () => {} }, dropKeptUsage: async () => {}, setTimeout() {},
      location: { pathname: '/', replace() {} },
    });
    const signingOut = elements.signout.onclick();
    await flush();
    assert.equal(clearing, true);
    if (frame === 'baseline') { r.onRegistry(registryKnown()); }
    else { r.onRegistry({ ...registryPart(machine), t: 'registry-changed', revision: 6 }); }
    const rows = conn.registry.snapshot();
    finish(); await signingOut;
    assert.deepEqual(rows, []);
    assert.deepEqual(conn.registry.snapshot(), []);
  });
}