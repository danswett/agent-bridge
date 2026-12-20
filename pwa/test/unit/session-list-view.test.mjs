import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { SessionOrder, orderKey } from '../../js/session-order.js';
import { RecentOrder } from '../../js/recent-order.js';
import { ReadDwell, DWELL_MS } from '../../js/read-dwell.js';
import { SessionsStore } from '../../js/sessions-store.js';
import { matchesSessionId } from '../../js/session-id-search.js';
import { displayName } from '../../js/protocol.js';
import { sessionStatus } from '../../js/status.js';

const document = { activeElement: null, addEventListener() {} };

class Element {
  children = [];
  dataset = {};
  get ownerDocument() { return document; }
  get firstChild() { return this.children[0] ?? null; }
  get nextSibling() { return this.parent?.children[this.parent.children.indexOf(this) + 1] ?? null; }
  append(child) { this.insertBefore(child, null); }
  insertBefore(child, next) {
    child.remove();
    this.children.splice(next ? this.children.indexOf(next) : this.children.length, 0, child);
    child.parent = this;
  }
  remove() {
    if (this.parent) { this.parent.children.splice(this.parent.children.indexOf(this), 1); this.parent = null; }
  }
  contains() { return false; }
  closest() { return null; }
  querySelectorAll() { return this.children; }
  getClientRects() { return []; }
  after() {}
  addEventListener() {}
  setAttribute() {}
}

class Card {
  element = new Element();
  view = new Element();
  els = { open: new Element() };
  constructor(session) { this.session = session; }
  update(session) { this.session = session; }
  setSelected(value) { this.selected = value; }
  setUnread(value) { this.unread = value; }
  setPinned() {}
  setStale() {}
}

// Execute the real view with inert rendering dependencies, without a browser or a copied draw loop.
const source = readFileSync(new URL('../../js/ui/views.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const SessionListView = vm.runInNewContext(`${source}\nSessionListView`, {
  h: () => new Element(), SessionCard: Card, RowMenu: class {}, SessionOrder, RecentOrder, ReadDwell, matchesSessionId, displayName,
  whileVisible() {}, document, queueMicrotask, AbortController,
  flip: (_container, mutate) => mutate(), ease() {}, isPageHidden: () => false,
  setTimeout: (...args) => globalThis.setTimeout(...args),
  clearTimeout: (handle) => globalThis.clearTimeout(handle),
}, { filename: 'views.js' });

const tile = vm.runInNewContext(`${source}\nmachineTile`, {
  h: (tag, props, ...children) => ({ tag, props, children: children.flat(Infinity).filter((c) => c != null), style: {} }),
  icon: () => null,
  displayName, sessionStatus,
}, { filename: 'views.js' });
const elements = (node, tag) => typeof node !== 'object' || node === null ? []
  : [...(node.tag === tag ? [node] : []), ...(node.children ?? []).flatMap((child) => elements(child, tag))];
const byClass = (node, cls) => typeof node !== 'object' || node === null ? []
  : [...(node.props?.class?.split(' ').includes(cls) ? [node] : []), ...(node.children ?? []).flatMap((child) => byClass(child, cls))];
const text = (node) => typeof node === 'object' && node !== null ? (node.children ?? []).map(text).join('') : String(node);
const runningTile = (sessions, more = {}) => tile({ name: 'Test machine', raw: { sessions: '3 sessions' }, sessions, more: [], expanded: true, ...more });
const held = (status, more = {}) => ({ id: `${status}-${Math.random()}`, title: status, agent: 'copilot', status, activity: {}, ...more });

test('the Fleet Running disclosure lists the existing session titles without interpreting them', () => {
  const titles = ['Build service', '<ready> & tests', ''];
  const rows = byClass(runningTile(titles.map((title, i) => ({ id: `running-${i}`, title, displayTitle: i === 0 ? 'Shared build' : null }))), 'tile-running-title');
  assert.deepEqual(rows.map(text), ['Shared build', '<ready> & tests', 'Untitled session']);
});

test('the Fleet tile holds its Header first, inside the region named by the machine', () => {
  const header = { tag: 'div', props: { class: 'machine-block' }, children: [] };
  const drawn = runningTile([], { header });
  assert.equal(drawn.tag, 'section');
  assert.equal(drawn.props['aria-label'], 'Test machine');
  assert.equal(drawn.children[0], header);
});

test('the Fleet Running line counts held sessions by state, leaving zero counts out', () => {
  const drawn = runningTile([held('working'), held('idle'), held('idle'), held('waiting'), held('working')]);
  const [toggle] = byClass(drawn, 'tile-running-toggle');
  assert.equal(text(toggle), 'Running, 2 working \u00b7 2 idle \u00b7 1 needs you');
  assert.equal(toggle.props['aria-label'], 'Running, 2 working \u00b7 2 idle \u00b7 1 needs you on Test machine');
  assert.equal(text(byClass(runningTile([held('idle')]), 'tile-running-toggle')[0]), 'Running, 1 idle');
});

test('a Fleet Running row says its state and model · effort · context, and no empty line', () => {
  const rows = byClass(runningTile([
    held('working', { model: 'model-a', effort: 'high', context: 'long' }),
    held('waiting', { model: 'model-b' }),
    held('idle'),
  ]), 'tile-running-row');
  assert.deepEqual(rows.map((row) => text(byClass(row, 'tile-running-state')[0])), ['Working', 'Needs you', 'Idle']);
  assert.deepEqual(rows.map((row) => byClass(row, 'tile-running-detail').map(text)), [['model-a \u00b7 high \u00b7 long'], ['model-b'], []]);
});

test('a Fleet Running list shows the first five, then Show all N, and all once asked', () => {
  const sessions = Array.from({ length: 7 }, (_, i) => held('idle', { id: `s${i}` }));
  const folded = runningTile(sessions);
  assert.deepEqual(byClass(folded, 'tile-running-row').map((row) => !!row.props.hidden), [false, false, false, false, false, true, true]);
  const [all] = byClass(folded, 'tile-running-all');
  assert.equal(text(all), 'Show all 7');
  assert.equal(all.props['aria-label'], 'Show all 7 running sessions on Test machine');
  const shown = runningTile(sessions, { showAll: true });
  assert.ok(byClass(shown, 'tile-running-row').every((row) => !row.props.hidden));
  assert.equal(byClass(shown, 'tile-running-all').length, 0);
  assert.equal(byClass(runningTile(sessions.slice(0, 5)), 'tile-running-all').length, 0);
});

for (const [name, sessions] of [['missing', undefined], ['empty', []]]) {
  test(`the Fleet Running disclosure invents no list or rows when session data is ${name}`, () => {
    const drawn = runningTile(sessions);
    assert.equal(elements(drawn, 'ul').length, 0);
    assert.equal(elements(drawn, 'li').length, 0);
  });
}

test('the Fleet Health line reads its band and how old it is, never a figure', () => {
  const now = Date.parse('2026-12-16T12:00:00Z');
  const said = (health) => [text(byClass(runningTile([], { health, now }), 'tile-health-word')[0]), text(byClass(runningTile([], { health, now }), 'tile-measured')[0])];
  assert.deepEqual(said({ word: 'tight', state: 'fresh', measuredAt: now - 12000 }), ['Tight', 'Updated 12 s ago']);
  assert.deepEqual(said({ word: 'healthy', state: 'stale', measuredAt: now - 240000 }), ['Healthy', 'Last measured 4 min ago']);
  assert.deepEqual(said({ word: 'not-measured', state: null, measuredAt: null }), ['Not measured yet', '']);
  assert.deepEqual(said(null), ['Not measured yet', '']);
});

test('the Fleet card draws CPU and Memory from the bridge load record, and none without one', () => {
  const bars = { state: 'fresh', word: 'Fresh', icon: '\u25cf', ageMs: 2000,
    cpu: { label: 'CPU (whole machine)', percent: 37.5, text: '37.5%' }, memory: { label: 'Memory used', percent: 62.5, text: '62.5%', free: '6 GB free' } };
  const drawn = runningTile([], { bars });
  const meters = byClass(drawn, 'machine-load-track');
  assert.deepEqual(meters.map((m) => [m.props.role, m.props['aria-label'], m.props['aria-valuenow']]), [['meter', 'CPU', 37.5], ['meter', 'Memory', 62.5]]);
  assert.deepEqual(byClass(drawn, 'machine-load-value').map(text), ['38%', '63%']);
  assert.match(text(byClass(drawn, 'machine-load-note')[1]), /Fresh.*6 GB free/);
  const none = { ...bars, state: 'stale', word: 'Stale', cpu: { ...bars.cpu, percent: null }, memory: { ...bars.memory, percent: null, free: null } };
  assert.deepEqual(byClass(runningTile([], { bars: none }), 'machine-load-value').map(text), ['No figure', 'No figure']);
  assert.equal(byClass(runningTile([], { bars: none }), 'machine-load-track').filter((m) => m.props.role === 'meter').length, 0);
  assert.equal(byClass(runningTile([]), 'machine-load').length, 0, 'no load record, no bars');
});

test('Fleet Health reads each machine\'s band from its live roster record, and nothing else (#8913)', () => {
  const pageSource = readFileSync(new URL('../../js/ui/sessions-page.js', import.meta.url), 'utf8')
    .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
  const rosterHealth = vm.runInNewContext(`${source}\nrosterHealth`, {}, { filename: 'views.js' });
  let options;
  const draw = vm.runInNewContext(`${pageSource}\nSessionsPage.prototype.drawMachines`, {
    renderMachines: (_list, o) => { options = o; return 1; }, renderMachineTabs() {}, rosterHealth,
  }, { filename: 'sessions-page.js' });
  const sampled = '2026-12-19T23:00:00Z';
  const entry = (id, load, live = true) => ({ id, live, record: { machine: id, ...(load ? { health: { load } } : {}) } });
  const snapshot = [
    entry('tight', { value: 'tight', state: 'fresh', measuredAt: sampled, observedAt: sampled }),
    entry('stale', { value: 'not-measured', state: 'stale', measuredAt: sampled, observedAt: sampled }),
    entry('bogus', { value: '93%', state: 'odd', observedAt: sampled }),
    entry('none', null),
    entry('old', { value: 'full', state: 'fresh', measuredAt: sampled, observedAt: sampled }, false),
  ];
  const page = (registry) => ({ hosts: { staleOf: () => null, link: () => null, away: () => [] }, connection: { presence: [], registry }, $: () => ({}) });
  const band = (id) => { const v = options.health(id); return v && { ...v }; };
  draw.call(page({ snapshot: () => snapshot }));
  assert.deepEqual(band('tight'), { word: 'tight', state: 'fresh', measuredAt: Date.parse(sampled) });
  assert.deepEqual(band('stale'), { word: 'not-measured', state: 'stale', measuredAt: Date.parse(sampled) });
  assert.deepEqual(band('bogus'), { word: 'not-measured', state: null, measuredAt: null }, 'never a figure');
  assert.equal(options.health('none'), null, 'no band: not measured');
  assert.equal(options.health('old'), null, 'a stale roster copy is not this machine\'s health now');
  assert.equal(options.health('missing'), null);
  draw.call(page(undefined));
  assert.equal(options.health('tight'), null, 'no registry, no health');
});

test('Fleet draws again when a live roster band goes stale with no frame to say so (#8913)', () => {
  const pageSource = readFileSync(new URL('../../js/ui/sessions-page.js', import.meta.url), 'utf8')
    .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
  const timers = [];
  const draw = vm.runInNewContext(`${pageSource}\nSessionsPage.prototype.drawMachines`, {
    renderMachines: () => 1, renderMachineTabs() {}, rosterHealth: () => null,
    setTimeout: (fn, ms) => { const t = { fn, ms, cleared: false }; timers.push(t); return t; },
    clearTimeout: (t) => { if (t) { t.cleared = true; } },
  }, { filename: 'sessions-page.js' });
  let expiry = 30_000, draws = 0;
  const page = {
    hosts: { staleOf: () => null, link: () => null, away: () => [] }, $: () => ({}),
    connection: { presence: [], registry: { snapshot: () => [], nextExpiry: () => expiry } },
  };
  page.drawMachines = () => { draws++; draw.call(page); };
  draw.call(page);
  assert.deepEqual(timers.map((t) => [t.ms, t.cleared]), [[30_000, false]]);
  expiry = 12_000;
  timers[0].fn();
  assert.equal(draws, 1, 'the band is read again when it would read differently');
  assert.deepEqual(timers.map((t) => [t.ms, t.cleared]), [[30_000, true], [12_000, false]]);
  expiry = Infinity;
  draw.call(page);
  assert.deepEqual(timers.map((t) => t.cleared), [true, true], 'nothing to expire, no timer');
  assert.equal(timers.length, 2);
});

test('Fleet keeps reported names during reconnect grace, then clears stale or unheld lists', () => {
  const pageSource = readFileSync(new URL('../../js/ui/sessions-page.js', import.meta.url), 'utf8')
    .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
  let shown, stale = null, linked = true;
  const sessions = [{ id: 'existing', title: 'Existing session' }];
  const draw = vm.runInNewContext(`${pageSource}\nSessionsPage.prototype.drawMachines`, {
    renderMachines: (_list, options) => { shown = options.sessions('held-host'); return 1; },
    renderMachineTabs() {},
  }, { filename: 'sessions-page.js' });
  const page = {
    hosts: { staleOf: () => stale, link: () => linked ? { store: { list: () => sessions } } : null, away: () => [] },
    connection: { presence: [] }, $: () => ({}),
  };
  draw.call(page);
  assert.deepEqual(shown, sessions);
  for (const drawn of [false, true]) {
    stale = { reason: 'confirming', grace: true, drawn };
    draw.call(page);
    assert.deepEqual(shown, sessions, 'the last reported names stay throughout reconnect grace');
  }
  stale = { reason: 'confirming' };
  draw.call(page);
  assert.equal(shown.length, 0);
  stale = null;
  linked = false;
  draw.call(page);
  assert.equal(shown.length, 0, 'unheld machines do not invent session names');
});

test('Fleet keeps its controls when activity reorders otherwise unchanged sessions', () => {
  const render = vm.runInNewContext(`${source}\nrenderMachines`, {
    h: (tag, props, ...children) => ({
      tag, props, children: children.flat(Infinity).filter((c) => c != null), style: {}, querySelectorAll: () => [],
    }),
    icon: () => null, signInDevicesLines: () => null, ALL: 'all', displayName, sessionStatus,
  }, { filename: 'views.js' });
  const store = new SessionsStore();
  for (const [id, updatedAt] of [['a', '2026-11-12T20:00:00Z'], ['b', '2026-11-12T20:00:01Z']]) {
    store.upsert({ id, title: id, agent: 'copilot', status: 'idle', updatedAt, activity: {} });
  }
  const list = { querySelectorAll: () => [], replaceChildren(...rows) { this.children = rows; } };
  const draw = () => render(list, {
    presence: [{ id: 'host', name: 'Test machine', kind: 'host' }], current: 'host',
    sessions: () => store.list(), onSelect() {},
  });
  draw();
  const controls = elements(list.children[0], 'button');
  const before = store.list().map((s) => s.id);
  store.upsert({ ...store.get('a'), updatedAt: '2026-11-12T20:00:02Z', activity: { turnCount: 1 } });
  assert.notDeepEqual(store.list().map((s) => s.id), before, 'real activity must reorder the store');
  draw();
  const after = elements(list.children[0], 'button');
  controls.forEach((button, i) => assert.equal(after[i], button, 'activity alone must not replace a control'));
});

for (const pinned of [false, true]) {
  test(`same-turn redraws do not restart the selected ${pinned ? 'pinned' : 'unpinned'} row's read dwell`, async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const order = new SessionOrder({ storage: { getItem: () => null, setItem() {} } });
    const key = orderKey('h', 's');
    let session = { id: 's', title: 'Session', updatedAt: '2026-11-10T00:00:00Z', activity: { responseTurn: 'seen' } };
    let changed;
    const sessions = { list: () => [{ hostId: 'h', session }], onChange: (fn) => { changed = fn; } };
    const view = new SessionListView(new Element(), sessions, { order, awake: () => true, timers: globalThis });
    if (pinned) { order.setPinned(key, true); }
    view.render();
    const card = view.select(key);
    await Promise.resolve();
    const upsert = async (change) => {
      session = { ...session, ...change, activity: { ...session.activity, ...change.activity } };
      changed({ type: 'upsert', hostId: 'h', id: 's' });
      await Promise.resolve();
    };
    await upsert({ activity: { responseTurn: 'new-reply' } });
    t.mock.timers.tick(DWELL_MS / 2);
    await upsert({ updatedAt: '2026-11-10T00:00:01Z', status: 'working', activity: { currentTool: { name: 'test' } } });
    t.mock.timers.tick(DWELL_MS / 2 - 1);
    assert.equal(card.unread, true);
    t.mock.timers.tick(1);
    assert.equal(card.unread, false, 'the original one-second dwell must finish despite the same-turn redraw');
    assert.equal(order.unread(key, 'new-reply'), false);

    await upsert({ activity: { responseTurn: 'unseen-reply' } });
    t.mock.timers.tick(DWELL_MS / 2);
    view.select(null);
    await Promise.resolve();
    t.mock.timers.tick(DWELL_MS);
    assert.equal(order.unread(key, 'unseen-reply'), true, 'leaving the selected session still cancels its dwell');
  });
}

test('the sessions search keeps a session whose id the query names even when its name does not match, and the name still matches as before (owner request 09:33 PT Nov 24)', () => {
  const order = new SessionOrder({ storage: { getItem: () => null, setItem() {} } });
  const id = '0287fdf0-1a2b-4c3d-8e9f-0123456789ab';
  const session = { id, title: 'Zebra planning', repository: 'acme/orchard', updatedAt: '2026-11-10T00:00:00Z' };
  const view = new SessionListView(new Element(), { list: () => [{ hostId: 'h', session }], onChange() {} }, { order, awake: () => true, timers: globalThis, machine: () => ({ name: 'Machine One' }) });
  view.render();
  for (const [query, shown] of [['zebra', true], ['0287fdf0', true], ['0287-FdF0', true], [id, true], [id.replaceAll('-', ''), true], ['ORCHARD', true], ['machine one', true], ['giraffe', false], ['028', false], ['0287fdf1', false], ['', true]]) {
    view.setFilter(query);
    assert.equal(view.matches('h', session), shown, query);
  }
});
