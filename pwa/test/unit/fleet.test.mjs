import { test } from 'node:test';
import assert from 'node:assert/strict';
import { FleetStatus, PROBE_EVERY_MS } from '../../js/fleet.js';
import { UsageBook } from '../../js/usage.js';
import { SessionsStore } from '../../js/sessions-store.js';
import { readUpdateState } from '../../js/update.js';
import { HostClient, HostError } from '../../js/host-client.js';

const flush = async () => { for (let i = 0; i < 10; i++) { await new Promise((r) => setImmediate(r)); } };
const usage = (percent) => ({ agents: [{ agent: 'copilot', label: 'GitHub Copilot', account: 'octo', source: 'api', measuredAt: '2026-10-28T20:00:00.000Z', windows: [{ key: 'plan', label: 'Plan', percent }] }] });

function listeners() {
  const map = new Map();
  return {
    on(type, fn) { if (!map.has(type)) { map.set(type, new Set()); } map.get(type).add(fn); return () => map.get(type).delete(fn); },
    emit(type, detail) { for (const fn of map.get(type) ?? []) { fn(detail); } },
  };
}

// A relay connection whose channels go to scripted hosts: each answers hello and usage.get.
function fakeConnection(hosts) {
  const l = listeners();
  const opened = [];
  let open = 0;
  let mostAtOnce = 0;
  return {
    ...l,
    ready: true,
    presence: Object.keys(hosts).map((id) => ({ id, name: id, kind: 'host' })),
    opened,
    get mostAtOnce() { return mostAtOnce; },
    async openChannel(id) {
      opened.push(id);
      open++;
      mostAtOnce = Math.max(mostAtOnce, open);
      await flush();
      return { id, closed: false, close() { if (!this.closed) { this.closed = true; open--; } } };
    },
    hosts,
  };
}

function fakeClient(connection) {
  return (channel) => ({
    channel,
    async hello() { const h = connection.hosts[channel.id]; if (h.fail) { throw new Error('no answer'); } return { machine: h.machine, capabilities: h.capabilities }; },
    async usage() { return connection.hosts[channel.id].usage; },
    async updateState() { return readUpdateState(connection.hosts[channel.id].update); },
    async request(op, data) {
      const h = connection.hosts[channel.id];
      (h.requests ??= []).push({ op, data });
      return h.answer?.(op, data) ?? {};
    },
    close() { channel.close(); },
  });
}

// The machines shown, as HostSession has them: each a link with its own channel and store.
function fakeHosts() {
  const l = listeners();
  const s = listeners();
  return {
    shown: [],
    onChange: (fn) => l.on('change', fn),
    change() { l.emit('change'); },
    sessions: { onChange: (fn) => s.on('change', fn) },
    links() { return this.shown; },
    link(id) { return this.shown.find((x) => x.id === id) ?? null; },
    shows(id) { return this.shown.some((x) => x.id === id); },
    // Shows a machine, open, as when its channel is up and subscribed.
    view(link) {
      const store = link.store ?? new SessionsStore();
      store.onChange((c) => s.emit('change', c));
      this.shown.push({ phase: 'open', store, ...link });
      this.change();
      return this.shown.at(-1);
    },
  };
}

function fleetWith(hostsById, { now = () => 0 } = {}) {
  const connection = fakeConnection(hostsById);
  const hosts = fakeHosts();
  const book = new UsageBook();
  // Looked at every minute, as the app did before #610: what these tests count is the looking.
  const fleet = new FleetStatus({ connection, hosts, book, me: 'me', now, doc: null, probeEveryMs: 60000, makeClient: fakeClient(connection) });
  return { connection, hosts, book, fleet };
}

test('every other online machine is asked once, one at a time, for its status and usage', async () => {
  const { connection, book, fleet } = fleetWith({
    a: { machine: { hostVersion: '0.1.0', dev: true, sessions: 3 }, capabilities: ['sessions.read', 'usage'], usage: usage(40) },
    b: { machine: { hostVersion: '0.1.0', sessions: 1 }, capabilities: ['sessions.read'] },
  });

  fleet.probe();
  fleet.probe();
  await fleet.idle();

  assert.deepEqual(connection.opened, ['a', 'b']);
  assert.equal(connection.mostAtOnce, 1);
  assert.equal(fleet.status('a'), '3 sessions \u00b7 0.1.0 (dev)');
  assert.equal(fleet.status('b'), '1 session \u00b7 0.1.0');
  assert.equal(book.size, 1);
  assert.equal(book.entries()[0].windows[0].percent, 40);
});

test('a machine that keeps other machines\' readings is asked for them, and its own are marked as read there', async () => {
  const vm = 'a'.repeat(32);
  const { connection, book, fleet } = fleetWith({
    desk: { machine: { name: 'Desk', hostVersion: '0.1.0' }, capabilities: ['usage', 'usage.shared'], usage: { agents: [...usage(40).agents, { agent: 'claude', label: 'Claude Code', accountKey: '3f9a2c71b0de', source: 'api', measuredAt: '2026-10-28T19:00:00.000Z', windows: [{ key: 'weekly_all', label: 'Weekly', percent: 12 }], readBy: { id: vm, name: 'Rehearsal VM' } }] } },
    old: { machine: { name: 'Old', hostVersion: '0.0.9' }, capabilities: ['usage'], usage: { agents: [] } },
  });
  const asked = [];
  const makeClient = fleet.makeClient;
  fleet.makeClient = (ch) => ({ ...makeClient(ch), async usage(o) { asked.push([ch.id, o?.shared === true]); return connection.hosts[ch.id].usage; } });

  fleet.probe();
  await fleet.idle();

  assert.deepEqual(asked, [['desk', true], ['old', false]]);
  assert.deepEqual(book.entries().map((e) => [e.agent, e.readBy.name]), [['copilot', 'Desk'], ['claude', 'Rehearsal VM']]);
});

test('a machine that stops offering usage has its last report dropped, and one that cannot be reached keeps it', async () => {
  let now = 0;
  const { connection, book, fleet } = fleetWith({
    a: { machine: { hostVersion: '0.1.0' }, capabilities: ['usage'], usage: usage(40) },
    b: { machine: { hostVersion: '0.1.0' }, capabilities: ['usage'], usage: usage(20) },
  }, { now: () => now });
  fleet.probe();
  await fleet.idle();
  assert.equal(book.size, 2);

  // a restarted with usage.publish off; b went away.
  connection.hosts.a.capabilities = ['sessions.read'];
  connection.hosts.b.fail = true;
  now = 60000;
  fleet.probe();
  await fleet.idle();

  assert.equal(book.size, 1);
  assert.equal(book.entries()[0].windows[0].percent, 20);
});

test('a machine is not asked again within the minute, and is afterwards', async () => {
  let now = 0;
  const { connection, fleet } = fleetWith({ a: { machine: { hostVersion: '0.1.0' }, capabilities: [] } }, { now: () => now });
  fleet.probe();
  await fleet.idle();
  now = 59000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a']);
  now = 60000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);
});

test('a machine that does not answer is not asked again in a hot loop, and its channel is closed', async () => {
  const { connection, fleet } = fleetWith({ a: { fail: true } });
  fleet.probe();
  await fleet.idle();
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a']);
  assert.equal(fleet.status('a'), '');
});

test('the machine being viewed is never probed; its usage comes on its own channel and its count is live', async () => {
  const { connection, hosts, book, fleet } = fleetWith({ v: { machine: {}, capabilities: [] } });
  let onUsage = null;
  const client = { synced: true, on: (type, fn) => { if (type === 'usage') { onUsage = fn; } }, subscribeUsage: async () => usage(10) };
  const { store } = hosts.view({ id: 'v', client, machine: { hostVersion: '0.1.0', dev: true, sessions: 0 }, capabilities: ['sessions.read', 'usage'] });
  await flush();

  assert.deepEqual(connection.opened, []);
  assert.equal(book.entries()[0].windows[0].percent, 10);
  onUsage(usage(12));
  assert.equal(book.entries()[0].windows[0].percent, 12);
  store.upsert({ id: 's1', agent: 'copilot', status: 'idle', updatedAt: '2026-10-28T20:00:00.000Z', activity: {} });
  assert.equal(fleet.status('v'), '1 session \u00b7 0.1.0 (dev)');

  fleet.clear();
  assert.equal(book.size, 0);
  assert.equal(fleet.status('v'), '');
});

test('a machine left alone is looked at again every minute while the app is in front, and not while it is hidden', async (t) => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  let now = 0;
  const doc = { visibilityState: 'visible', listeners: [], addEventListener(type, fn) { this.listeners.push(fn); } };
  const connection = fakeConnection({ a: { machine: { hostVersion: '0.1.0', sessions: 1 }, capabilities: [] } });
  const fleet = new FleetStatus({ connection, hosts: fakeHosts(), book: new UsageBook(), me: 'me', now: () => now, doc, probeEveryMs: 60000, makeClient: fakeClient(connection) });
  fleet.start();
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a']);

  now = 60000;
  t.mock.timers.tick(60000);
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);

  doc.visibilityState = 'hidden';
  for (const fn of doc.listeners) { fn(); }
  now = 180000;
  t.mock.timers.tick(120000);
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);

  doc.visibilityState = 'visible';
  for (const fn of doc.listeners) { fn(); }
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a', 'a']);
  fleet.clear();
});
test("a look still under way when its machine is chosen does not overwrite what the machine's own channel says", async () => {
  let release;
  const held = new Promise((r) => { release = r; });
  const { connection, hosts, book, fleet } = fleetWith({ a: { machine: { hostVersion: '0.1.0' }, capabilities: ['usage'], usage: usage(40) } });
  const makeClient = fakeClient(connection);
  fleet.makeClient = (ch) => ({ ...makeClient(ch), async usage() { await held; return usage(40); } });
  fleet.probe();
  await flush();

  const client = { synced: true, on: () => {}, subscribeUsage: async () => usage(55) };
  hosts.view({ id: 'a', client, machine: { hostVersion: '0.1.0' }, capabilities: ['sessions.read', 'usage'] });
  await flush();
  release();
  await fleet.idle();

  assert.equal(book.entries()[0].windows[0].percent, 55);
});

test('the machine being viewed is asked again on its own channel every minute, and its status says when it is read-only', async () => {
  let now = 0;
  const { connection, hosts, fleet } = fleetWith({ v: { machine: {}, capabilities: [] } }, { now: () => now });
  let refreshed = 0;
  const client = { synced: false, on() {}, subscribeUsage: async () => usage(10) };
  hosts.refresh = async (id) => {
    refreshed++;
    hosts.link(id).machine = { hostVersion: '0.1.0', readOnly: 'agent-ha-bridge is running for this user' };
    hosts.change();
  };
  hosts.view({ id: 'v', client, machine: { hostVersion: '0.1.0' }, capabilities: ['sessions.read'] });
  await flush();
  assert.equal(refreshed, 0);

  now = 30000;
  fleet.probe();
  assert.equal(refreshed, 0);
  now = 60000;
  fleet.probe();
  await flush();
  assert.equal(refreshed, 1);
  assert.deepEqual(connection.opened, []);
  assert.equal(fleet.status('v'), '0.1.0 \u00b7 read-only: agent-ha-bridge is running for this user');
});
test('a machine forgotten while it is being looked at keeps nothing from that look', async () => {
  let release;
  const held = new Promise((r) => { release = r; });
  const { connection, book, fleet } = fleetWith({
    a: { machine: { hostVersion: '0.1.0', sessions: 3 }, capabilities: ['sessions.read', 'usage'], usage: usage(40) },
  });
  const makeClient = fakeClient(connection);
  fleet.makeClient = (channel) => ({ ...makeClient(channel), async usage() { await held; return connection.hosts.a.usage; } });

  fleet.probe();
  await flush();
  fleet.forget('a');
  release();
  await fleet.idle();

  assert.equal(book.size, 0);
  assert.equal(fleet.status('a'), '');
});

test('a look still under way at sign-out puts nothing back in the book', async () => {
  let release;
  const held = new Promise((r) => { release = r; });
  const { connection, book, fleet } = fleetWith({
    a: { machine: { hostVersion: '0.1.0', sessions: 3 }, capabilities: ['sessions.read', 'usage'], usage: usage(40) },
  });
  const makeClient = fakeClient(connection);
  fleet.makeClient = (channel) => ({ ...makeClient(channel), async usage() { await held; return connection.hosts.a.usage; } });

  fleet.probe();
  await flush();
  fleet.clear();
  release();
  await fleet.idle();

  assert.equal(book.size, 0);
});

test('a forgotten machine whose look then fails is not remembered as looked at', async () => {
  const { connection, fleet } = fleetWith({ a: { fail: true } });
  connection.openChannel = async (id) => { connection.opened.push(id); fleet.forget(id); throw new Error('gone'); };

  fleet.probe();
  await fleet.idle();
  fleet.probe();
  await fleet.idle();

  // Not held off for a minute as a machine that failed would be: nothing about it is kept.
  assert.deepEqual(connection.opened, ['a', 'a']);
});

test('with every machine shown none is probed: each one\'s usage and live count come on the channel already open to it', async () => {
  const { connection, hosts, book, fleet } = fleetWith({ a: { machine: {}, capabilities: [] }, b: { machine: {}, capabilities: [] } });
  const client = (percent) => ({ synced: true, on() {}, subscribeUsage: async () => usage(percent) });
  hosts.view({ id: 'a', client: client(10), machine: { hostVersion: '0.1.0' }, capabilities: ['sessions.read', 'usage'] });
  const b = hosts.view({ id: 'b', client: client(30), machine: { hostVersion: '0.2.0' }, capabilities: ['sessions.read', 'usage'] });
  fleet.probe();
  await fleet.idle();
  await flush();

  assert.deepEqual(connection.opened, []);
  assert.equal(book.size, 2);
  b.store.upsert({ id: 's1', agent: 'copilot', status: 'idle', updatedAt: '2026-10-28T20:00:00.000Z', activity: {} });
  assert.equal(fleet.status('a'), '0 sessions \u00b7 0.1.0');
  assert.equal(fleet.status('b'), '1 session \u00b7 0.2.0');
});

test('a machine shown that cannot show sessions is still looked at for its status and usage', async () => {
  const { connection, hosts, book, fleet } = fleetWith({ old: { machine: { hostVersion: '0.0.9' }, capabilities: ['usage'], usage: usage(25) } });
  hosts.view({ id: 'old', phase: 'unsupported', client: null, machine: null, capabilities: [] });
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['old']);
  assert.equal(fleet.status('old'), '0.0.9');
  assert.equal(book.entries()[0].windows[0].percent, 25);
});

// Updates (#51): read with the look at each machine, followed on a machine shown, and looked at
// every few seconds instead of every minute while one is under way.
const found = { current: '0.4.0', installer: true, available: '0.5.0', phase: 'idle' };
const subscribeUpdate = async (onState) => {
  const state = readUpdateState(found);
  onState?.(state);
  return state;
};

test("each machine's update state is read with its look, and dropped when it stops offering updates", async () => {
  let now = 0;
  const { connection, fleet } = fleetWith({ a: { machine: { hostVersion: '0.4.0' }, capabilities: ['update'], update: found } }, { now: () => now });
  fleet.probe();
  await fleet.idle();
  assert.equal(fleet.update('a').available, '0.5.0');

  // agent-ha-bridge started there: read-only, it offers none.
  connection.hosts.a.capabilities = ['sessions.read'];
  now = 60000;
  fleet.probe();
  await fleet.idle();
  assert.equal(fleet.update('a'), null);
});

test('a machine whose update is under way is looked at every few seconds, and every minute once it is done', async () => {
  let now = 0;
  const { connection, fleet } = fleetWith({ a: { machine: { hostVersion: '0.4.0' }, capabilities: ['update'], update: { ...found, phase: 'downloading', progress: 10 } } }, { now: () => now });
  fleet.probe();
  await fleet.idle();
  now = 10000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);

  connection.hosts.a.update = { ...found, phase: 'idle', available: null, current: '0.5.0', last: { outcome: 'updated', from: '0.4.0', to: '0.5.0', at: '2026-11-02T18:00:00.000Z' } };
  now = 20000;
  fleet.probe();
  await fleet.idle();
  now = 30000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a', 'a']);
  assert.equal(fleet.update('a').last.outcome, 'updated');
});

// #9105 review: a load.get that gets no answer must not keep an update under way from being looked at every few seconds.
test('a machine whose update is under way is looked at every few seconds even when its load read gets no answer', async (t) => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  let now = 0;
  const connection = fakeConnection({ a: { machine: { hostVersion: '0.4.0' }, capabilities: ['update', 'load'], update: { ...found, phase: 'downloading', progress: 10 },
    answer: (op) => { if (op === 'load.get') { throw new HostError('load.get', 'timed out'); } return null; } } });
  const doc = { visibilityState: 'visible', addEventListener() {} };
  const fleet = new FleetStatus({ connection, hosts: fakeHosts(), book: new UsageBook(), me: 'me', now: () => now, doc, probeEveryMs: 60000, makeClient: fakeClient(connection) });
  fleet.start();
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a']);

  now = 10000;
  t.mock.timers.tick(10000);
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);
  fleet.clear();
});

test("a machine shown is followed on its own channel, and a press goes on that channel; another machine's on a short one", async () => {
  const { connection, hosts, fleet } = fleetWith({ b: { machine: {}, capabilities: ['update'], update: found, answer: () => ({ outcome: 'accepted' }) } });
  let onUpdate = null;
  const sent = [];
  const client = {
    synced: true,
    on: (type, fn) => { if (type === 'update') { onUpdate = fn; } },
    subscribeUpdate,
    request: async (op, data) => { sent.push({ op, data }); return { outcome: 'accepted' }; },
  };
  hosts.view({ id: 'v', client, machine: {}, capabilities: ['sessions.read', 'update'] });
  await flush();
  await fleet.idle();
  // Only the machine not shown was looked at.
  assert.deepEqual(connection.opened, ['b']);
  assert.equal(fleet.update('v').available, '0.5.0');
  onUpdate(readUpdateState({ ...found, phase: 'installing' }));
  assert.equal(fleet.update('v').phase, 'installing');

  await fleet.call('v', 'update.install', { request: 'r1' });
  assert.deepEqual(sent, [{ op: 'update.install', data: { request: 'r1' } }]);
  assert.deepEqual(connection.opened, ['b']);

  await fleet.call('b', 'update.check', { request: 'r2' });
  assert.deepEqual(connection.hosts.b.requests, [{ op: 'update.check', data: { request: 'r2' } }]);
  assert.deepEqual(connection.opened, ['b', 'b']);
  fleet.clear();
  assert.equal(fleet.update('v'), null);
});

test("a press signed for a machine is made with the key that machine's channel proved, on its own channel or a short one", async () => {
  const { connection, hosts, fleet } = fleetWith({ b: { machine: {}, capabilities: ['update'], update: found } });
  const sent = [];
  const client = { synced: true, on: () => {}, subscribeUpdate, request: async (op, data) => { sent.push({ op, data }); return {}; } };
  hosts.view({ id: 'v', client, channel: { hs: { remoteStatic: new Uint8Array([1, 2]) } }, machine: {}, capabilities: ['sessions.read', 'update'] });
  await flush();
  await fleet.idle();
  const keys = [];
  const make = (key) => { keys.push(key && [...key]); return { now: 'signed' }; };
  await fleet.call('v', 'update.install', make);
  assert.deepEqual(sent, [{ op: 'update.install', data: { now: 'signed' } }]);
  // A short channel with no handshake to read: no key, and the press is made all the same.
  await fleet.call('b', 'update.install', make);
  assert.deepEqual(connection.hosts.b.requests, [{ op: 'update.install', data: { now: 'signed' } }]);
  assert.deepEqual(keys, [[1, 2], null]);
  fleet.clear();
});

for (const state of [readUpdateState({ ...found, last: {
  outcome: 'failed', reason: 'release check failed', at: '2026-11-10T17:40:00Z',
} }), readUpdateState({ ...found, current: '0.5.0', available: null })]) {
  for (const eventFirst of [false, true]) {
    test(`update frames keep ${state.last ? 'a failed check' : 'a completed update'} in wire order when the event arrives ${eventFirst ? 'before' : 'after'} the snapshot`, async () => {
      const { hosts, fleet } = fleetWith({});
      const sent = [];
      const transport = { send: (message) => { sent.push(message); }, close() {} };
      const client = new HostClient(transport);
      hosts.view({ id: 'v', client, machine: {}, capabilities: ['sessions.read', 'update'] });
      await flush();
      const request = sent.find((message) => message.op === 'update.subscribe');

      const snapshot = { re: request.id, ok: true, result: found };
      const event = { ev: 'update.state', seq: 1, data: state };
      for (const frame of eventFirst ? [event, snapshot] : [snapshot, event]) { transport.onmessage(frame); }
      await flush();

      assert.deepEqual(fleet.update('v'), eventFirst ? readUpdateState(found) : state);
      fleet.clear();
      client.close();
    });
  }
}

test('gap recovery applies an update snapshot before a later event in the same task', async () => {
  const { hosts, fleet } = fleetWith({});
  const sent = [];
  const transport = { send: (message) => { sent.push(message); }, close() {} };
  const client = new HostClient(transport);
  try {
    hosts.view({ id: 'v', client, machine: {}, capabilities: ['sessions.read', 'update'] });
    await flush();
    transport.onmessage({ re: sent.find((m) => m.op === 'update.subscribe').id, ok: true, result: found });
    await flush();
    transport.onmessage({ ev: 'unknown', seq: 2, data: {} });
    await flush();
    const requests = sent.filter((m) => m.op === 'update.subscribe');
    assert.equal(requests.length, 2);
    const newer = readUpdateState({ ...found, current: '0.5.0', available: null });
    transport.onmessage({ re: requests[1].id, ok: true, result: found });
    transport.onmessage({ ev: 'update.state', seq: 3, data: newer });
    await flush();
    assert.deepEqual(fleet.update('v'), newer);
  } finally { fleet.clear(); client.close(); }
});

test('a machine shown that starts offering updates on a refreshed hello is followed from then, on the same channel', async () => {
  const { hosts, fleet } = fleetWith({});
  let subscribed = 0;
  const listeners = [];
  const client = {
    synced: true,
    on: (type, fn) => { if (type === 'update') { listeners.push(fn); } },
    subscribeUpdate: (onState) => { subscribed++; return subscribeUpdate(onState); },
  };
  // Read-only at first (agent-ha-bridge running there): no updates offered.
  const link = hosts.view({ id: 'v', client, machine: {}, capabilities: ['sessions.read'] });
  await flush();
  assert.equal(fleet.update('v'), null);

  // agent-ha-bridge stopped: the refreshed hello offers them.
  link.capabilities = ['sessions.read', 'update'];
  hosts.change();
  await flush();
  assert.equal(fleet.update('v').available, '0.5.0');

  // And read-only again, then not: followed again, heard once.
  link.capabilities = ['sessions.read'];
  hosts.change();
  assert.equal(fleet.update('v'), null);
  link.capabilities = ['sessions.read', 'update'];
  hosts.change();
  await flush();
  assert.equal(subscribed, 2);
  assert.equal(listeners.length, 1);
  fleet.clear();
});

test('a machine a press was accepted on is looked at every few seconds for a while, though its state still says idle', async () => {
  let now = 0;
  const { connection, fleet } = fleetWith({ a: { machine: { hostVersion: '0.4.0' }, capabilities: ['update'], update: found } }, { now: () => now });
  fleet.probe();
  await fleet.idle();
  fleet.watch('a', 30000);
  now = 10000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);
  // The watch ran out, and the state never left idle: back to once a minute.
  now = 40000;
  fleet.probe();
  await fleet.idle();
  now = 50000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);
  now = 70000;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a', 'a']);
});

test('a look that finds no updates, ending after its machine is shown, leaves what its own channel says', async () => {
  let release;
  const held = new Promise((r) => { release = r; });
  const { connection, hosts, fleet } = fleetWith({ a: { machine: {}, capabilities: ['usage'], usage: usage(40) } });
  const makeClient = fakeClient(connection);
  let asked = false;
  fleet.makeClient = (ch) => ({ ...makeClient(ch), async usage() { asked = true; await held; return usage(40); } });
  fleet.probe();
  while (!asked) { await flush(); }
  // Chosen while the look waits on its usage; agent-ha-bridge stopped there meanwhile.
  const client = { synced: true, on() {}, subscribeUsage: async () => usage(10), subscribeUpdate };
  hosts.view({ id: 'a', client, machine: {}, capabilities: ['usage', 'update'] });
  await flush();
  assert.equal(fleet.update('a').available, '0.5.0');

  release();
  await fleet.idle();
  assert.equal(fleet.update('a').available, '0.5.0');
  fleet.clear();
});

test("a machine shown whose update subscription failed is subscribed again at its next minute's look", async () => {
  let now = 0;
  const { hosts, fleet } = fleetWith({}, { now: () => now });
  let tries = 0;
  const client = {
    synced: true,
    on() {},
    subscribeUpdate: async (onState) => { tries++; if (tries === 1) { throw new Error('timed out'); } return subscribeUpdate(onState); },
  };
  hosts.view({ id: 'v', client, machine: {}, capabilities: ['sessions.read', 'update'] });
  await flush();
  assert.equal(fleet.update('v'), null);

  now = 60000;
  fleet.probe();
  await flush();
  assert.equal(tries, 2);
  assert.equal(fleet.update('v').available, '0.5.0');
  fleet.clear();
});

test('by default a machine not shown is looked at every five minutes, not every minute', async () => {
  let now = 0;
  const connection = fakeConnection({ a: { machine: { hostVersion: '0.1.0' }, capabilities: [] } });
  const fleet = new FleetStatus({ connection, hosts: fakeHosts(), book: new UsageBook(), me: 'me', now: () => now, doc: null, makeClient: fakeClient(connection) });
  fleet.probe();
  await fleet.idle();
  for (now = 60000; now < PROBE_EVERY_MS; now += 60000) {
    fleet.probe();
    await fleet.idle();
  }
  assert.deepEqual(connection.opened, ['a']);
  now = PROBE_EVERY_MS;
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.opened, ['a', 'a']);
  assert.equal(PROBE_EVERY_MS, 5 * 60 * 1000);
});

test('a machine shown that says when its hello changes is asked for it only every five minutes; one that does not, every minute', async () => {
  let now = 0;
  const connection = fakeConnection({});
  const hosts = fakeHosts();
  const fleet = new FleetStatus({ connection, hosts, book: new UsageBook(), me: 'me', now: () => now, doc: null, makeClient: fakeClient(connection) });
  const refreshed = [];
  hosts.refresh = async (id) => { refreshed.push(id); };
  const client = { synced: true, on() {} };
  hosts.view({ id: 'tells', client, machine: {}, capabilities: ['sessions.read', 'hello.changed'] });
  hosts.view({ id: 'quiet', client: { ...client }, machine: {}, capabilities: ['sessions.read'] });
  await flush();
  refreshed.length = 0;
  for (now = 60000; now < PROBE_EVERY_MS; now += 60000) { fleet.probe(); }
  assert.deepEqual([...new Set(refreshed)], ['quiet']);
  assert.equal(refreshed.length, 4);
  now = PROBE_EVERY_MS;
  fleet.probe();
  assert.deepEqual(refreshed.slice(4).sort(), ['quiet', 'tells']);
  fleet.clear();
});

test('a press on a machine not shown keeps the app busy from opening its channel until the response, so the connection never rests under it', async () => {
  let answer;
  const { fleet } = fleetWith({ b: { machine: {}, capabilities: ['update'], answer: () => new Promise((r) => { answer = r; }) } });
  assert.equal(fleet.busy, false);
  const call = fleet.call('b', 'update.check', { request: 'r1' });
  assert.equal(fleet.busy, true, 'while its channel opens');
  for (let i = 0; i < 5 && !answer; i++) { await flush(); }
  assert.ok(answer, 'the request reached the machine');
  assert.equal(fleet.busy, true, 'while its response is on its way');
  answer({ outcome: 'accepted' });
  assert.deepEqual(await call, { outcome: 'accepted' });
  assert.equal(fleet.busy, false);
});

// #972 slice 2: who can sign Copilot in, read only where a machine offers it (its switch on), on
// the channel of a machine shown and with the look at one that isn't; dropped when it stops.
test('who can sign Copilot in is read from each machine that offers it, and dropped when it stops offering it', async () => {
  const listed = { state: 'ready', devices: [{ name: 'iPhone', kind: 'phone', platform: 'iOS', thisDevice: true }] };
  const { connection, hosts, fleet } = fleetWith({
    b: { machine: {}, capabilities: ['sessions.read', 'signin.devices'], answer: (op) => (op === 'signin.devices' ? listed : null) },
    c: { machine: {}, capabilities: ['sessions.read'] },
  });
  const asked = [];
  const client = { synced: true, on: () => {}, request: async (op) => { asked.push(op); return { state: 'none', devices: [] }; } };
  const link = hosts.view({ id: 'v', client, machine: {}, capabilities: ['sessions.read', 'signin.devices'] });
  await flush();
  await fleet.idle();

  assert.deepEqual(fleet.signIns('b'), { state: 'ready', devices: [{ name: 'iPhone', kind: 'phone', platform: 'iOS', thisDevice: true }] });
  assert.deepEqual(connection.hosts.b.requests, [{ op: 'signin.devices', data: undefined }]);
  assert.equal(fleet.signIns('c'), null);
  assert.equal(connection.hosts.c.requests, undefined);
  assert.deepEqual(asked, ['signin.devices']);
  assert.deepEqual(fleet.signIns('v'), { state: 'none', devices: [] });

  link.capabilities = ['sessions.read'];
  hosts.change();
  assert.equal(fleet.signIns('v'), null);
  fleet.clear();
  assert.equal(fleet.signIns('b'), null);
});
// #8940: a machine not shown has no load channel, so its five-minute look reads load.get once; the
// reading keeps the time it was read, to be drawn by its age, never as a live figure.
test('a machine not shown has its load read once with the look, kept with when it was read, and dropped when it stops offering it', async () => {
  let now = 1000;
  const record = { state: 'fresh', ageMs: 2000, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 } };
  const { connection, fleet } = fleetWith({
    a: { machine: {}, capabilities: ['sessions.read', 'load'], answer: (op) => (op === 'load.get' ? record : null) },
    b: { machine: {}, capabilities: ['sessions.read'] },
  }, { now: () => now });
  fleet.probe();
  await fleet.idle();

  assert.deepEqual(connection.hosts.a.requests.map((r) => r.op), ['load.get']);
  assert.deepEqual(fleet.probedLoad('a'), { state: 'fresh', ageMs: 2000, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 }, readAt: 1000 });
  assert.equal(fleet.probedLoad('b'), null);
  assert.equal(connection.hosts.b.requests, undefined);

  connection.hosts.a.capabilities = ['sessions.read'];
  now += 60000;
  fleet.probe();
  await fleet.idle();
  assert.equal(fleet.probedLoad('a'), null);

  connection.hosts.a.capabilities = ['sessions.read', 'load'];
  now += 60000;
  fleet.probe();
  await fleet.idle();
  assert.notEqual(fleet.probedLoad('a'), null);
  fleet.forget('a');
  assert.equal(fleet.probedLoad('a'), null);
});
// #9105 review: a machine that refuses load.get loses its bars; one that cannot be reached keeps them.
test('a machine not shown that refuses load.get has its probed load dropped, but one whose load.get gets no answer keeps it', async () => {
  let now = 1000;
  let answer = () => ({ state: 'fresh', ageMs: 0, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 } });
  const { fleet } = fleetWith({ a: { machine: {}, capabilities: ['sessions.read', 'load'], answer: (op) => (op === 'load.get' ? answer() : null) } }, { now: () => now });
  fleet.probe();
  await fleet.idle();
  assert.notEqual(fleet.probedLoad('a'), null);

  answer = () => { throw new HostError('load.get', 'timed out'); };
  now += 60000;
  fleet.probe();
  await fleet.idle();
  assert.notEqual(fleet.probedLoad('a'), null);

  answer = () => { throw new HostError('load.get', 'not available', { fromHost: true }); };
  now += 60000;
  fleet.probe();
  await fleet.idle();
  assert.equal(fleet.probedLoad('a'), null);
});
test('a machine shown whose hello no longer offers load has its probed load dropped', async () => {
  const { hosts, fleet } = fleetWith({ a: { machine: {}, capabilities: ['sessions.read', 'load'], answer: (op) => (op === 'load.get' ? { state: 'fresh', ageMs: 0, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 } } : null) } });
  fleet.probe();
  await fleet.idle();
  assert.notEqual(fleet.probedLoad('a'), null);

  hosts.view({ id: 'a', client: { synced: true, on() {} }, machine: {}, capabilities: ['sessions.read'] });
  assert.equal(fleet.probedLoad('a'), null);
  fleet.clear();
});
test('a machine shown that still offers load has its probed load dropped: its own feed is the only figure', async () => {
  const { hosts, fleet } = fleetWith({ a: { machine: {}, capabilities: ['sessions.read', 'load'], answer: (op) => (op === 'load.get' ? { state: 'fresh', ageMs: 0, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 } } : null) } });
  fleet.probe();
  await fleet.idle();
  assert.notEqual(fleet.probedLoad('a'), null);

  hosts.view({ id: 'a', client: { synced: true, on() {} }, machine: {}, capabilities: ['sessions.read', 'load'] });
  assert.equal(fleet.probedLoad('a'), null);
  fleet.clear();
});
test('a refused or failed sign-in devices read does not keep a machine not shown from having its load read', async () => {
  const { connection, fleet } = fleetWith({ a: { machine: {}, capabilities: ['sessions.read', 'signin.devices', 'load'], answer: (op) => {
    if (op === 'signin.devices') { throw new HostError('signin.devices', 'not available', { fromHost: true }); }
    return op === 'load.get' ? { state: 'fresh', ageMs: 0, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 } } : null;
  } } });
  fleet.probe();
  await fleet.idle();
  assert.deepEqual(connection.hosts.a.requests.map((r) => r.op), ['signin.devices', 'load.get']);
  assert.notEqual(fleet.probedLoad('a'), null);
});
// #9105 review HmN6q: a failed usage or update-state read must not keep the load from being read, nor
// keep a machine that stopped offering load from losing its bars.
for (const failing of ['usage', 'update']) {
  test(`a failed ${failing} read does not keep a machine not shown from having its load read, or dropped once not offered`, async () => {
    let now = 1000;
    const { connection, fleet } = fleetWith({ a: { machine: {}, capabilities: ['sessions.read', 'usage', 'update', 'load'], usage: usage(40), update: null,
      answer: (op) => (op === 'load.get' ? { state: 'fresh', ageMs: 0, staleAfterMs: 15000, cpu: { percent: 40 }, memory: { totalBytes: 1000, availableBytes: 250 } } : null) } },
    { now: () => now });
    const makeClient = fleet.makeClient;
    fleet.makeClient = (ch) => ({ ...makeClient(ch), [failing === 'usage' ? 'usage' : 'updateState']: async () => { throw new HostError(failing, 'not available', { fromHost: true }); } });
    fleet.probe();
    await fleet.idle();
    assert.ok(connection.hosts.a.requests.some((r) => r.op === 'load.get'));
    assert.notEqual(fleet.probedLoad('a'), null);

    connection.hosts.a.capabilities = ['sessions.read', 'usage', 'update'];
    now += 60000;
    fleet.probe();
    await fleet.idle();
    assert.equal(fleet.probedLoad('a'), null);
  });
}
