// The order of the sessions list, kept on this device: the person's, not the host's (ui.md §1
// principle 2, §6.1; #164). Sorting by the last update moved a card on every tool call, every
// reasoning line and every background-count change; with several sessions running the list
// reshuffled every few seconds, you lost your place, and a tap could land on the wrong card.
//
//   * Your order (the default): a session never placed before goes to the top of the unpinned
//     rows once, newest first when several arrive together, and then stays where it is. Nothing
//     the host sends moves a row. Only a move (Alt+Up/Down, a drag, the row menu) does.
//   * Pinned rows sit above the rest, in the order they were pinned or moved to.
//   * Most recent: latest activity first (a prompt, a finished turn, a question or an answer, a status change; #628). Machine: by machine name, then your order.
//   * A session the host removed is kept in memory as ended, for the Ended group, until the page
//     goes; only its key is kept beyond that, so a synced record does not draw its row back.
//   * Unread: a new main-agent response turn since the row was last open on screen. A
//     session seen for the first time is not news: what it did before then was never shown.
//
// It knows nothing of the DOM: the list's markup is rewritten by #179, and this stays.
// Storage that can't be read or written (a blocked or full localStorage) falls back to Most
// recent, as the issue asks: an order that can't be kept would be lost at the next reload.
import { byActivity } from './sessions-store.js';
import { compareRegisters, groupOf, mergeOrder, nextCounter } from './order-merge.js';
import { sessionStatus } from './status.js';
import { roamableGroupName, validateGroupName } from './groups.js';
import { ROLE_HOST, roleKey } from './role-seats.js';
import { arrangeRows, keyBetween, spread } from './order-rows.js';
import { OrderRecordError, parseOrder, toMergeForm } from './order-record.js';
import { fitOrder } from './order-writer.js';

const KEY = 'agent-bridge.app.order';
// Which adoption of the bare order won: the first account's to claim it.
const CLAIM = `${KEY}.claimed`;
export const SORTS = Object.freeze(['yours', 'recent', 'machine']);
export const SORT_LABELS = Object.freeze({ yours: 'Your order', recent: 'Most recent', machine: 'Machine' });
// Group 1 of the Sort menu before sync exists (session-order-roaming.md §2 rule 1): only this, named for what it is. The option's visible words stay short; its accessible name says where.
export const YOUR_ORDER_NAME = 'Your order, on this device';
// Rows remembered whose sessions aren't shown now (another machine's, one offline): enough for
// every session of a few busy machines, and bounded so the record never grows without end.
const MAX_KEYS = 300;
// Vacant roles' rows, kept apart from that trim for their successors, are bounded on their own.
const MAX_ROLES = 100;
const MAX_ENDED = 20;
const GROUP_RETENTION = 30 * 86400000;

export const orderKey = (hostId, id) => `${hostId ?? ''}\n${id}`;
const keyOf = (e) => orderKey(e.hostId, e.session.id);
// Whether a list or register entry is a session's order key. An empty or omitted host still makes one.
const isOrderKey = (k) => typeof k === 'string' && k.includes('\n');
// The same write: two copies of one device can spend one counter on different values (#9562 review).
const sameRegister = (a, b) => (a && b ? compareRegisters(a, b) === 0 : a === b);

const newer = byActivity;

const strings = (v) => (Array.isArray(v) ? v.filter((k) => typeof k === 'string') : []);

function read(raw) {
  let v = null;
  try { v = JSON.parse(raw ?? 'null'); } catch { v = null; }
  const seenTurns = {};
  if (v?.seenTurns && typeof v.seenTurns === 'object') {
    for (const [k, t] of Object.entries(v.seenTurns)) { if (t === null || typeof t === 'string') { seenTurns[k] = t; } }
  }
  const pinned = [...new Set(strings(v?.pinned))];
  const pins = new Set(pinned);
  const groupRecords = mergeOrder(v?.groupRecords);
  for (const [id, r] of Object.entries(groupRecords.groups)) {
    if (!r.tombstone && (typeof r.value !== 'string' || !r.value.trim() || [...r.value].length > 40)) {
      delete groupRecords.groups[id];
    }
  }
  return {
    sort: SORTS.includes(v?.sort) ? v.sort : 'yours',
    pinned,
    order: [...new Set(strings(v?.order))].filter((k) => !pins.has(k)),
    seenTurns,
    groupRecords,
    groupListed: Object.assign(Object.create(null), v?.groupListed),
    groupDeviceTag: typeof v?.groupDeviceTag === 'string' && /^[0-9a-f]{32}$/.test(v.groupDeviceTag) ? v.groupDeviceTag : null,
    collapsedGroups: strings(v?.collapsedGroups).filter((id) => groupRecords.groups[id] && !groupRecords.groups[id].tombstone),
    adopted: adoptedFrom(v?.adopted),
    // A synced record written but not yet drawn (order-sync.js write, before releaseBatch).
    staged: v?.staged && typeof v.staged === 'object' ? mergeOrder(v.staged) : null,
    // Stored by a build without row seeding (main's state has groupRecords but no row registers):
    // its pins and order are keyed once when roaming starts. This build always writes the flag.
    seedRows: v?.seedRows === true || (!!v && typeof v === 'object' && !('seedRows' in v)),
    // Rows this device saw end: their registers stay shared, but a batch does not list them again.
    endedRows: [...new Set(strings(v?.endedRows))],
    // An adoption of the bare order not yet claimed (SessionOrder's constructor).
    bareClaim: typeof v?.bareClaim === 'string' ? v.bareClaim : null,
  };
}

// What adoption took from a session's own row: given back if the row is its own again (#8188). The load keeps
// every backup; #place bounds them, never dropping a live holder's.
function adoptedFrom(v) {
  const out = Object.create(null);
  if (!v || typeof v !== 'object') { return out; }
  for (const [k, r] of Object.entries(v)) {
    if (r && typeof r.role === 'string') {
      out[k] = { role: r.role, pinned: r.pinned === true, listed: r.listed === true, group: typeof r.group === 'string' ? r.group : null };
    }
  }
  return out;
}

export class SessionOrder {
  #state;
  #usable = true;
  #pinListeners = new Set();
  #changeListeners = new Set();
  #told;
  #ended = [];
  // What the last arrange() showed, by group: moves are among the rows on screen, not among
  // rows remembered for sessions that aren't shown.
  #shown = { pinned: [], sessions: [], pending: new Set() };
  // Role continuity (#4977 R9, role-seats.js): which session holds which role now, and the row of
  // each role held by a session shown. A held role's row is the role's, so its successor inherits
  // its place, pin and group. Every method here takes a row's own key (host, line feed, session).
  #holders = new Map();
  #staged = null;
  #holding = new Map();
  // Session ids the last arrange() showed on two or more machines: two sessions (host-session.js),
  // and a seat names a session, not its machine, so neither row is the role's.
  #twice = new Set();

  // account: whose order this is. Each account keeps its own (session-order-roaming.md §7), so
  // another account signed in here never draws or roams it. The order kept before that, under
  // the bare key, is adopted once by the first account to sign in, then removed. Two windows
  // signing in to two accounts can both read it before either removes it, so each adoption is
  // tagged and only the first to claim it keeps it (#8195 review): `adoption` settles to whether
  // this order kept what it adopted, and nothing roams before it settles.
  constructor({ storage = globalThis.localStorage, now = () => Date.now(), account = null } = {}) {
    this.storage = storage;
    this.now = now;
    this.account = account || null;
    this.key = this.account ? `account:${JSON.stringify(this.account)}:${KEY}` : KEY;
    let raw = null, adopted = false;
    try {
      if (!storage) { throw new Error('no storage'); }
      raw = storage.getItem(this.key);
      adopted = raw === null && this.key !== KEY && (raw = storage.getItem(KEY)) !== null;
    } catch { this.#usable = false; }
    this.#state = read(raw);
    // A record staged before a reload stays staged: the next sync engine sees staged() and draws
    // it once the list is quiet (#8195 review), so a reload never moves rows under the reader.
    if (adopted) {
      this.#state.bareClaim = globalThis.crypto.randomUUID();
      try { if (this.#write()) { storage.removeItem(KEY); } } catch { /* removed by the next adoption */ }
    }
    this.#told = JSON.stringify(this.pinnedKeys);
    this.adoption = this.#state.bareClaim ? this.#claimBare().catch(() => false) : Promise.resolve(true);
  }

  async #claimBare() {
    const claim = () => {
      const mine = this.#state.bareClaim;
      if (!mine) { return true; }
      let held;
      try {
        try { held = JSON.parse(this.storage.getItem(CLAIM)); } catch { held = null; }
        if (typeof held?.nonce !== 'string') {
          held = { account: this.account, nonce: mine };
          this.storage.setItem(CLAIM, JSON.stringify(held));
        }
      } catch { return false; }
      if (held.nonce === mine) {
        this.#state.bareClaim = null;
      } else if (held.account === this.account) {
        // Another window of this account won: the copy kept is the same order, perhaps edited since.
        let stored = null;
        try { stored = this.storage.getItem(this.key); } catch { /* keep this window's */ }
        this.#state = { ...(stored === null ? this.#state : read(stored)), bareClaim: null };
      } else {
        this.#state = { ...read(null), groupDeviceTag: this.#state.groupDeviceTag };
      }
      this.#save(false);
      return held.account === this.account;
    };
    const locks = globalThis.navigator?.locks;
    return locks?.request ? locks.request(CLAIM, claim) : claim();
  }

  // Whether the order can be kept on this device. When it can't, the list is Most recent.
  get usable() { return this.#usable; }

  get sort() { return this.#usable ? this.#state.sort : 'recent'; }

  setSort(sort) {
    if (!SORTS.includes(sort) || this.#state.sort === sort) { return; }
    this.#state.sort = sort;
    this.#save();
  }

  // A row's key as kept: its role's, if its session holds one and is shown on one machine at most.
  #k(key) {
    const at = key.indexOf('\n');
    const id = key.slice(at + 1).toLowerCase();
    const role = at > 0 && key.slice(0, at) !== ROLE_HOST && !this.#twice.has(id) ? this.#holders.get(id) : undefined;
    return role ? roleKey(role) : key;
  }

  #keyOf(e) { return this.#k(keyOf(e)); }

  // holders: Map(sessionId -> roleId), from holdersFrom(seat-read).
  // Copilot review (#9544): a read can land while a grab holds off arrange(), and rows on screen must keep resolving as
  // they were arranged, so the holders wait for the next arrange() to take them with adoption.
  setHolders(holders) {
    this.#staged = holders instanceof Map ? new Map(holders) : new Map();
  }

  isPinned(key) { return this.#state.pinned.includes(this.#k(key)); }

  // The pinned keys now, and a listener for when that set changes (a device's notification filters
  // carry it to the machines, push-filters.js). Returns what removes the listener.
  // A role's pin is told as its holder's row, while one is shown.
  get pinnedKeys() {
    return this.#state.pinned.flatMap((k) => (k.startsWith(`${ROLE_HOST}\n`) ? (this.#holding.has(k) ? [this.#holding.get(k)] : []) : [k]));
  }

  onPinsChange(fn) { this.#pinListeners.add(fn); return () => this.#pinListeners.delete(fn); }

  // A listener for this device's own edits (order roaming pushes them); a merged record
  // written or drawn by syncStore() is not one. Returns what removes the listener.
  onChange(fn) { this.#changeListeners.add(fn); return () => this.#changeListeners.delete(fn); }

  get groups() {
    return Object.entries(this.#state.groupRecords.groups)
      .filter(([, r]) => !r.tombstone)
      .map(([id, r]) => ({ id, name: r.value }));
  }

  groupFor(key) { return groupOf(this.#state.groupRecords, this.#k(key)); }

  isGroupCollapsed(id) { return this.#state.collapsedGroups.includes(id); }

  setGroupCollapsed(id, collapsed) {
    this.#requireGroup(id);
    this.#state.collapsedGroups = this.#state.collapsedGroups.filter((key) => key !== id);
    if (collapsed) { this.#state.collapsedGroups.push(id); }
    this.#save();
  }

  // Only unpinned live entries enter this projection; collapse never changes membership.
  groupRows(entries, { matches = () => true, filtered = false, needsOnly = false, showEmpty = true } = {}) {
    const needs = (e) => sessionStatus(e.session).glyph === 'needs';
    const groups = this.groups.map((group) => {
      const members = entries.filter((e) => this.groupFor(keyOf(e)) === group.id);
      const matching = members.filter((e) => matches(e) && (!needsOnly || needs(e)));
      const expanded = !this.isGroupCollapsed(group.id) || ((filtered || needsOnly) && matching.length > 0);
      return {
        ...group, count: matching.length, expanded,
        needs: matching.filter(needs).length,
        unread: matching.some((e) => this.unread(keyOf(e), e.session.activity?.responseTurn)),
        visible: expanded ? matching : matching.filter(needs),
      };
    }).filter((g) => g.count || (showEmpty && !filtered && !needsOnly));
    return { groups, sessions: entries.filter((e) => this.groupFor(keyOf(e)) === null) };
  }

  #groupName(name, except = null) {
    return validateGroupName(name, this.groups, except);
  }

  #requireGroup(id) {
    if (!this.groups.some((g) => g.id === id)) { throw new RangeError('Group does not exist.'); }
  }

  #writeGroup(map, key, value, tombstone = false) {
    const s = this.#state;
    s.groupDeviceTag ??= globalThis.crypto.randomUUID().replaceAll('-', '');
    s.groupRecords[map][key] = {
      ...(tombstone ? { tombstone: true, day: Math.floor(this.now() / 86400000) } : { value }),
      counter: nextCounter(this.#all()),
      deviceTag: s.groupDeviceTag,
    };
  }

  // Every register this device holds, drawn or staged.
  #all() {
    const s = this.#state;
    return s.staged ? mergeOrder(s.groupRecords, s.staged) : s.groupRecords;
  }

  // A person's move or pin is a row register, so it can roam (§5). The moved row, and any row in
  // its list without one yet, get fractional keys between their neighbours in the drawn order; a
  // list whose keys disagree with that order, or have no room left, is re-keyed whole.
  #project(key) {
    const s = this.#state;
    const all = this.#all();
    const pinned = s.pinned.includes(key);
    // #9562 review: a row a staged register moves to the other list is the batch's to draw there;
    // keying it here would rewrite that register with this list's pin.
    const elsewhere = (k) => {
      const r = all.rows[k];
      return k !== key && r && !r.tombstone && (r.value?.pinned === true) !== pinned && !sameRegister(r, s.groupRecords.rows[k]);
    };
    const list = (pinned ? s.pinned : s.order).filter((k) => isOrderKey(k) && !elsewhere(k));
    if (!list.includes(key)) { return; }
    // The person placed it again, so it is theirs to draw, not a row this device saw end.
    s.endedRows = s.endedRows.filter((k) => k !== key);
    const keys = list.map((k) => {
      const r = all.rows[k];
      return k !== key && r && !r.tombstone && (r.value?.pinned === true) === pinned ? String(r.value?.key) : null;
    });
    const write = (k, f) => this.#writeGroup('rows', k, { key: f, pinned });
    const fresh = [];
    let lo = '';
    for (let i = 0; i < list.length; i += 1) {
      if (keys[i] !== null) {
        if (keys[i] <= lo) { fresh.length = 0; break; }
        lo = keys[i];
        continue;
      }
      const f = keyBetween(lo, keys.slice(i + 1).find((x) => x !== null) ?? null);
      if (f === null) { fresh.length = 0; break; }
      fresh.push([list[i], f]);
      lo = f;
    }
    if (fresh.length) { for (const [k, f] of fresh) { write(k, f); } return; }
    spread(list.length).forEach((f, i) => write(list[i], f));
  }

  createGroup(name) {
    const clean = this.#groupName(name);
    if (this.groups.length >= 32) { throw new RangeError('At most 32 groups can be kept.'); }
    const id = globalThis.crypto.randomUUID();
    this.#writeGroup('groups', id, clean);
    this.#save();
    return id;
  }

  renameGroup(id, name) {
    this.#requireGroup(id);
    this.#writeGroup('groups', id, this.#groupName(name, id));
    this.#save();
  }

  setGroup(key, id) {
    if (typeof key !== 'string' || !key) { throw new RangeError('A session key is required.'); }
    if (id !== null) { this.#requireGroup(id); }
    key = this.#k(key);
    if (this.#isIn(key, id)) { return; }
    this.#writeGroup('membership', key, id);
    if (id === null) { delete this.#state.groupListed[key]; }
    else { this.#state.groupListed[key] = this.now(); }
    if (!this.isPinned(key)) { this.#drop(key); this.#state.order.unshift(key); this.#project(key); }
    this.#save();
  }

  deleteGroup(id) {
    this.#requireGroup(id);
    const s = this.#state;
    const members = new Set(Object.keys(s.groupRecords.membership).filter((k) => groupOf(s.groupRecords, k) === id));
    const moved = s.order.filter((k) => members.has(k));
    s.order = [...moved, ...s.order.filter((k) => !members.has(k))];
    for (const k of members) {
      this.#writeGroup('membership', k, null);
      delete s.groupListed[k];
    }
    // The lift is a placement too, so a later batch draws it rather than undoing it.
    for (const k of moved) { this.#project(k); }
    this.#writeGroup('groups', id, null, true);
    s.collapsedGroups = s.collapsedGroups.filter((key) => key !== id);
    this.#save();
  }

  #rememberGroups(entries) {
    const s = this.#state;
    const live = new Set(entries.map((e) => this.#keyOf(e)));
    const now = this.now();
    let changed = false;
    const all = this.#all().membership;
    for (const k of Object.keys(s.groupRecords.membership)) {
      if (groupOf(s.groupRecords, k) === null) { continue; }
      // A staged membership newer than the drawn one is not this listing's to expire: the batch draws it.
      const drawn = s.groupRecords.membership[k];
      const newer = all[k] && !sameRegister(all[k], drawn);
      // A role's group is a stable preference: it outlasts a vacancy (session-order-roaming.md §13).
      if (!newer && !k.startsWith(`${ROLE_HOST}\n`) && Number.isFinite(s.groupListed[k]) && now - s.groupListed[k] > GROUP_RETENTION) {
        this.#writeGroup('membership', k, null);
        delete s.groupListed[k];
        changed = true;
      } else if (live.has(k)) {
        if (s.groupListed[k] !== now) { s.groupListed[k] = now; changed = true; }
      }
    }
    return changed;
  }

  // entries: [{ hostId, session }], every live session shown. nameOf(hostId): a machine's name,
  // for the Machine sort. shows(hostId): whether a machine is shown, for the Ended group.
  // settled(hostId): whether a machine has sent its whole list (sessions.synced). Its sessions
  // are placed only then, all together, newest first: a snapshot arrives one session at a time,
  // and placing each as it came would put them in reverse, depending on how the frames batched.
  // Until then they show at the top, newest first.
  // Returns { pinned, sessions, ended }: the first two are entries, in order; ended is
  // [{ hostId, session, endedAt }], the most recently ended first.
  arrange(entries, { nameOf = () => '', shows = () => true, settled = () => true } = {}) {
    if (this.#staged) { this.#holders = this.#staged; this.#staged = null; this.#tellPins(); }
    const hostOf = new Map();
    this.#twice = new Set();
    for (const e of entries) {
      const id = String(e.session?.id ?? '').toLowerCase();
      if (!hostOf.has(id)) { hostOf.set(id, e.hostId); } else if (hostOf.get(id) !== e.hostId) { this.#twice.add(id); }
    }
    this.#place(entries.filter((e) => settled(e.hostId)), entries);
    const s = this.#state;
    const placed = new Set([...s.pinned, ...s.order]);
    const waiting = entries.filter((e) => !placed.has(this.#keyOf(e))).sort(newer);
    const rank = new Map([...waiting.map((e) => this.#keyOf(e)), ...s.pinned, ...s.order].map((k, i) => [k, i]));
    const yours = (a, b) => rank.get(this.#keyOf(a)) - rank.get(this.#keyOf(b));
    const by = {
      yours,
      recent: newer,
      machine: (a, b) => (nameOf(a.hostId) ?? '').localeCompare(nameOf(b.hostId) ?? '') || (a.hostId < b.hostId ? -1 : a.hostId > b.hostId ? 1 : 0) || yours(a, b),
    }[this.sort];
    const pins = new Set(s.pinned);
    const pinned = entries.filter((e) => pins.has(this.#keyOf(e))).sort(by);
    const sessions = entries.filter((e) => !pins.has(this.#keyOf(e))).sort(by);
    this.#shown = { pinned: pinned.map(keyOf), sessions: sessions.map(keyOf), pending: new Set(waiting.map(keyOf)) };
    this.#holding = new Map(entries.filter((e) => this.#keyOf(e) !== keyOf(e)).map((e) => [this.#keyOf(e), keyOf(e)]));
    this.#tellPins();
    const live = new Set(entries.map(keyOf));
    const ended = this.#ended.filter((e) => shows(e.hostId) && !live.has(keyOf(e)));
    return { pinned, sessions, ended };
  }

  // Sessions never placed go to the top of the unpinned rows, once; a session seen for the
  // first time starts read. all: every session shown, which the trim never forgets.
  #place(entries, all) {
    const s = this.#state;
    let changed = false;
    for (const e of entries) {
      const own = keyOf(e);
      if (this.#keyOf(e) !== own) { changed = this.#adopt(own, this.#keyOf(e)) || changed; } else if (s.adopted[own]) { this.#unadopt(own); changed = true; }
    }
    const placed = new Set([...s.pinned, ...s.order]);
    const fresh = [...new Set(entries.filter((e) => !placed.has(this.#keyOf(e))).sort(newer).map((e) => this.#keyOf(e)))];
    changed = this.#rememberGroups(all) || fresh.length > 0 || changed;
    if (fresh.length) { s.order.unshift(...fresh); }
    for (const e of all) {
      const k = keyOf(e);
      if (s.seenTurns[k] === undefined) { s.seenTurns[k] = e.session.activity?.responseTurn ?? null; changed = true; }
    }
    const live = new Set(all.map((e) => this.#keyOf(e)));
    if (s.order.length + s.pinned.length > MAX_KEYS) {
      for (let i = s.order.length - 1; i >= 0 && s.order.length + s.pinned.length > MAX_KEYS; i--) {
        // A role's row outlasts that trim, for its successor (session-order-roaming.md §13); MAX_ROLES bounds those below.
        if (!live.has(s.order[i]) && !s.order[i].startsWith(`${ROLE_HOST}\n`)) { delete s.seenTurns[s.order[i]]; s.order.splice(i, 1); }
      }
    }
    // Past MAX_ROLES roles' rows, the vacant ones placed lowest go: a role new to the list is placed at the top.
    let roles = s.order.filter((k) => k.startsWith(`${ROLE_HOST}\n`)).length;
    for (let i = s.order.length - 1; i >= 0 && roles > MAX_ROLES; i--) {
      if (!s.order[i].startsWith(`${ROLE_HOST}\n`) || live.has(s.order[i])) { continue; }
      // Its group goes with it, as an aged-out session's does, so group records stay bounded too.
      if (groupOf(s.groupRecords, s.order[i]) !== null) { this.#writeGroup('membership', s.order[i], null); }
      delete s.groupListed[s.order[i]];
      delete s.seenTurns[s.order[i]];
      s.order.splice(i, 1); roles--; changed = true;
    }
    // The oldest backups go past the cap, never one of a session shown: its row may yet be its own.
    const backups = Object.keys(s.adopted);
    if (backups.length > MAX_KEYS) {
      const live = new Set(all.map(keyOf));
      let over = backups.length - MAX_KEYS;
      for (const k of backups) {
        if (over <= 0) { break; }
        if (!live.has(k)) { delete s.adopted[k]; over--; changed = true; }
      }
    }
    if (changed) { this.#save(); }
  }

  // A session seen holding a role: the row it had becomes the role's, once, if the role has none
  // (its first holder seen here). A role that has a row keeps it, and the session's own goes.
  #adopt(own, role) {
    const s = this.#state;
    const had = s.pinned.includes(role) || s.order.includes(role);
    let changed = false;
    const i = s.pinned.indexOf(own);
    const j = s.order.indexOf(own);
    const group = groupOf(s.groupRecords, own);
    if ((i >= 0 || j >= 0 || group !== null) && !s.adopted[own]) {
      s.adopted[own] = { role, pinned: i >= 0, listed: i >= 0 || j >= 0, group };
    }
    if (i >= 0 || j >= 0) {
      if (had) { this.#drop(own); } else if (i >= 0) { s.pinned[i] = role; } else { s.order[j] = role; }
      // The row register moves with the row: the role's, if it has none, and the session's own ends.
      const rows = this.#all().rows;
      if (rows[own] && !rows[own].tombstone) {
        if (!had && !(rows[role] && !rows[role].tombstone)) { this.#writeGroup('rows', role, rows[own].value); }
        this.#writeGroup('rows', own, null, true);
      }
      changed = true;
    }
    if (group !== null) {
      if (!had && groupOf(s.groupRecords, role) === null) {
        this.#writeGroup('membership', role, group);
        s.groupListed[role] = s.groupListed[own] ?? this.now();
      }
      this.#writeGroup('membership', own, null);
      delete s.groupListed[own];
      changed = true;
    }
    return changed;
  }

  // A row adopted that is its own again (its session id now on two machines, or holding no role):
  // its pin, place beside the role's row, and group come back. The role's row keeps its own.
  #unadopt(own) {
    const s = this.#state;
    const r = s.adopted[own];
    delete s.adopted[own];
    if (r.listed && !s.pinned.includes(own) && !s.order.includes(own)) {
      const list = r.pinned ? s.pinned : s.order;
      const at = list.indexOf(r.role);
      if (at >= 0) { list.splice(at, 0, own); } else { list.unshift(own); }
      // Adoption ended its register; the place it has back roams again.
      if (this.#all().rows[own]?.tombstone) { this.#project(own); }
    }
    const g = r.group !== null ? s.groupRecords.groups[r.group] : null;
    if (g && !g.tombstone && groupOf(s.groupRecords, own) === null) {
      this.#writeGroup('membership', own, r.group);
      s.groupListed[own] = this.now();
    }
  }

  #group(key) {
    return this.#shown.pinned.includes(key) ? 'pinned' : this.#shown.sessions.includes(key) ? 'sessions' : null;
  }

  isPending(key) { return this.#shown.pending.has(key); }

  // Whether a row on screen can move by one (delta -1 up, 1 down) within its group. Not past a row,
  // nor a row itself, its machine hasn't finished sending: it has no place yet to move relative to.
  canMove(key, delta) {
    const g = this.#group(key);
    if (this.sort !== 'yours' || !g || this.isPending(key)) { return false; }
    const i = this.#shown[g].indexOf(key) + delta;
    return i >= 0 && i < this.#shown[g].length && !this.isPending(this.#shown[g][i]);
  }

  // Where a row on screen stands in its group (1-based), for what a grab says; null if not shown.
  position(key) {
    const g = this.#group(key);
    return g ? { group: g === 'pinned' ? 'Pinned' : 'Sessions', at: this.#shown[g].indexOf(key) + 1, of: this.#shown[g].length } : null;
  }

  // The rows either side of a shown one in its group, so a cancelled move can put it back.
  neighbours(key) {
    const g = this.#group(key);
    if (!g) { return null; }
    const i = this.#shown[g].indexOf(key);
    return { prev: this.#shown[g][i - 1] ?? null, next: this.#shown[g][i + 1] ?? null };
  }

  // Moves a row past its neighbour on screen. Rows remembered for sessions not shown keep
  // their places relative to each other.
  move(key, delta) {
    if (!this.canMove(key, delta)) { return false; }
    const g = this.#group(key);
    const shown = this.#shown[g];
    const neighbour = shown[shown.indexOf(key) + delta];
    this.#insert(this.#k(key), this.#k(neighbour), delta > 0);
    return true;
  }

  // The unpinned sections on screen, top to bottom: each expanded group, then Sessions. A collapsed
  // group is passed over; an empty expanded one can be entered (ui.md §6.1, #1861).
  #sections() {
    const shown = this.#shown.sessions;
    return [
      ...this.groups.filter((g) => !this.isGroupCollapsed(g.id)).map((g) => ({ id: g.id, keys: shown.filter((k) => this.groupFor(k) === g.id) })),
      { id: null, keys: shown.filter((k) => this.groupFor(k) === null) },
    ];
  }

  // One keyboard step for an unpinned row: past its displayed neighbour in its section, or over
  // the section's edge to the foot of the one above or the top of the one below. Never into
  // Pinned: nothing sits above the first group, and nothing below Sessions.
  #across(key, delta) {
    if (this.sort !== 'yours' || this.isPending(key) || !this.#shown.sessions.includes(key)) { return null; }
    const sections = this.#sections();
    const at = sections.findIndex((s) => s.keys.includes(key));
    if (at < 0) { return null; }
    const { keys } = sections[at];
    const i = keys.indexOf(key) + delta;
    const into = i >= 0 && i < keys.length ? null : sections[at + delta];
    if (into === undefined) { return null; }
    const target = into ? (delta > 0 ? into.keys[0] : into.keys.at(-1)) ?? null : keys[i];
    if (target !== null && this.isPending(target)) { return null; }
    return { group: into ? into.id : sections[at].id, target, after: into ? delta < 0 : delta > 0 };
  }

  canMoveAcross(key, delta) { return this.isPinned(key) ? this.canMove(key, delta) : this.#across(key, delta) !== null; }

  // Alt+Up/Down and the row menu's Move up/down: a pinned row moves within Pinned; an unpinned
  // one crosses group edges, its membership changing with its place.
  moveAcrossGroups(key, delta) {
    if (this.isPinned(key)) { return this.move(key, delta); }
    const step = this.#across(key, delta);
    if (!step) { return false; }
    this.#join(key, step.group);
    if (step.target === null) { this.#save(); } else { this.#insert(this.#k(key), this.#k(step.target), step.after); }
    return true;
  }

  // In the group both as drawn and as staged: a staged move would otherwise land over this placement.
  #isIn(key, id) { return this.groupFor(key) === id && groupOf(this.#all(), key) === id; }

  #join(key, id) {
    key = this.#k(key);
    if (this.#isIn(key, id)) { return; }
    this.#writeGroup('membership', key, id);
    if (id === null) { delete this.#state.groupListed[key]; } else { this.#state.groupListed[key] = this.now(); }
  }

  // A drag: the row goes before (or after) the target row, and into the target's section, so a
  // row dragged among the pinned ones is pinned, and one dropped beside an unpinned row joins
  // that row's group (or leaves its own, beside an ungrouped one). A pinned row keeps its group.
  // join: false only puts a row back where it was, as a cancelled grab does.
  place(key, target, after = false, { join = true } = {}) {
    const { pending } = this.#shown;
    if (this.sort !== 'yours' || key === target || !this.#group(key) || !this.#group(target) || pending.has(key) || pending.has(target)) { return false; }
    if (join && this.#group(target) === 'sessions') { this.#join(key, this.groupFor(target)); }
    this.#insert(this.#k(key), this.#k(target), after);
    return true;
  }

  #insert(key, target, after) {
    const s = this.#state;
    this.#drop(key);
    const list = s.pinned.includes(target) ? s.pinned : s.order;
    const at = list.indexOf(target);
    list.splice(at < 0 ? list.length : after ? at + 1 : at, 0, key);
    this.#project(key);
    this.#save();
  }

  #drop(key) {
    const s = this.#state;
    s.pinned = s.pinned.filter((k) => k !== key);
    s.order = s.order.filter((k) => k !== key);
  }

  // A pinned row goes to the foot of the pinned ones, nearest where it was; an unpinned one to
  // the top of the rest.
  setPinned(key, pinned) {
    if (this.isPinned(key) === pinned) { return; }
    key = this.#k(key);
    this.#drop(key);
    if (pinned) { this.#state.pinned.push(key); } else { this.#state.order.unshift(key); }
    this.#project(key);
    this.#save();
  }

  unread(key, responseTurn) {
    const seen = this.#state.seenTurns[key];
    return seen !== undefined && typeof responseTurn === 'string' && responseTurn.length > 0 && responseTurn !== seen;
  }

  // The row is open on screen: what it shows now has been seen.
  markSeen(key, responseTurn) {
    const seen = this.#state.seenTurns[key];
    if (typeof responseTurn !== 'string' || !responseTurn || seen === responseTurn) { return; }
    this.#state.seenTurns[key] = responseTurn;
    this.#save();
  }

  // What the store says changed ({ type, hostId, session?, removed? }, sessions-store.js): a
  // session the host removed has ended. One that only went from view (its machine went offline,
  // or another is shown) has not, and keeps its place.
  observe(change) {
    if (change?.type === 'remove' && change.session) { this.#ended1(change.hostId, change.session); }
    if (change?.type === 'synced') { for (const s of change.removed ?? []) { this.#ended1(change.hostId, s); } }
  }

  // A machine's complete list: rows remembered for its sessions that aren't in it ended while
  // nobody here was looking, and are forgotten.
  synced(hostId, liveIds) {
    const s = this.#state;
    const prefix = orderKey(hostId, '');
    const gone = (k) => k.startsWith(prefix) && !liveIds.has(k.slice(prefix.length));
    const before = s.order.length + s.pinned.length;
    // A row with no register yet ended too: another device's register for it must not draw it back.
    const removed = [...s.order, ...s.pinned].filter(gone);
    s.order = s.order.filter((k) => !gone(k));
    s.pinned = s.pinned.filter((k) => !gone(k));
    let changed = s.order.length + s.pinned.length !== before;
    for (const k of Object.keys(s.seenTurns)) { if (gone(k)) { delete s.seenTurns[k]; changed = true; } }
    // An ended session's row is never its own again: what adoption took from it goes too.
    for (const k of Object.keys(s.adopted)) { if (gone(k)) { delete s.adopted[k]; changed = true; } }
    for (const k of new Set([...removed, ...Object.keys(this.#all().rows)])) { if (gone(k) && !s.endedRows.includes(k)) { this.#endRow(k); changed = true; } }
    if (changed) { this.#save(); }
  }

  #ended1(hostId, session) {
    const key = orderKey(hostId, session.id);
    this.#drop(key);
    delete this.#state.seenTurns[key];
    delete this.#state.adopted[key];
    this.#endRow(key);
    this.#save();
    this.#ended = [{ hostId, session, endedAt: new Date(this.now()).toISOString() }, ...this.#ended.filter((e) => keyOf(e) !== key)].slice(0, MAX_ENDED);
  }

  // Not capped: a shared register for an ended row can arrive for as long as it is kept
  // anywhere, and only a signed end from its machine removes it (session-order-roaming.md §4).
  #endRow(key) {
    const s = this.#state;
    s.endedRows = [...s.endedRows.filter((k) => k !== key), key];
  }

  // The account went: its ended sessions go with it.
  clearEnded() { this.#ended = []; }

  // The order store order-sync.js reconciles (session-order-roaming.md §7). read() is this
  // device's registers, drawn and staged, as a canonical S2 record; write() stages a merged
  // record without changing the list; applyBatch() draws it. Registers only grow by merge, so
  // a local edit made while a record is staged survives the batch. staged() says one waits to draw.
  syncStore({ nowDay = () => Math.floor(this.now() / 86400000) } = {}) {
    const s = this.#state;
    // #8195 review: an order adopted from before accounts whose claim was never kept (its marker
    // or its lock failed) is not known to be this account's, so it does not roam until a reload claims it.
    if (s.bareClaim) { throw new OrderRecordError('unavailable'); }
    // #8195 review: pins and an order kept from before row registers are only in these lists, so
    // such a state's lists with no register yet are keyed once, at counter 0: any register a
    // device wrote wins. A state stored since never is: its placements stay local.
    if (s.seedRows) {
      for (const [pinned, list] of [[true, s.pinned], [false, s.order]]) {
        const rows = list.filter(isOrderKey);
        if (!rows.length || rows.some((k) => this.#all().rows[k])) { continue; }
        s.groupDeviceTag ??= globalThis.crypto.randomUUID().replaceAll('-', '');
        spread(rows.length).forEach((key, i) => { s.groupRecords.rows[rows[i]] = { value: { key, pinned }, counter: 0, deviceTag: s.groupDeviceTag }; });
      }
      s.seedRows = false;
      this.#save(false);
    }
    const kept = () => { if (!this.#usable) { throw new OrderRecordError('unavailable'); } };
    return Object.freeze({
      read: () => {
        kept();
        const all = this.#all();
        const pick = (map) => Object.fromEntries(Object.entries(map).filter(([k]) => isOrderKey(k)));
        // A name kept before names were checked for what a record refuses stays on this device until renamed.
        const groups = Object.fromEntries(Object.entries(all.groups).filter(([, g]) => g.tombstone || roamableGroupName(g.value)));
        const fit = fitOrder({ rows: pick(all.rows), membership: pick(all.membership), groups }, { nowDay: nowDay() });
        if (fit.text === null) { throw new OrderRecordError(fit.reason); }
        // A record that left registered rows out is not this device's whole order: not synced.
        if (!fit.fullySynced) { throw new OrderRecordError('limit'); }
        return fit.text;
      },
      // A staged record a reload kept: its batch is still owed.
      pending: () => { kept(); return s.staged != null; },
      write: (text) => {
        kept();
        s.staged = mergeOrder(s.staged, toMergeForm(parseOrder(text)));
        this.#save(false);
        kept();
      },
      staged: () => s.staged !== null,
      applyBatch: (text) => {
        kept();
        const remote = toMergeForm(parseOrder(text));
        const was = {
          groupRecords: s.groupRecords, groupListed: Object.assign(Object.create(null), s.groupListed),
          staged: s.staged, pinned: s.pinned, order: s.order, collapsedGroups: s.collapsedGroups,
        };
        const before = s.groupRecords.membership;
        this.#draw(remote);
        // A membership another device wrote is kept from now, not from when the one it replaced was listed.
        for (const [k, r] of Object.entries(s.groupRecords.membership)) {
          if (sameRegister(before[k], r)) { continue; }
          if (this.groupFor(k) === null) { delete s.groupListed[k]; } else { s.groupListed[k] = this.now(); }
        }
        // A batch a reload would lose is not drawn: the list stays as it was, staged included.
        if (!this.#write()) { Object.assign(s, was); }
        this.#tellPins();
        kept();
      },
    });
  }

  // Draws the staged registers, and remote ones if given, into the list.
  #draw(remote = null) {
    const s = this.#state;
    s.groupRecords = mergeOrder(mergeOrder(s.groupRecords, s.staged), remote);
    s.staged = null;
    const lists = arrangeRows(s.groupRecords, { pinned: s.pinned, order: s.order });
    const shown = (k) => !s.endedRows.includes(k);
    s.pinned = lists.pinned.filter(shown);
    s.order = lists.order.filter(shown);
    const live = (id) => s.groupRecords.groups[id] && !s.groupRecords.groups[id].tombstone;
    s.collapsedGroups = s.collapsedGroups.filter(live);
  }

  #tellPins() {
    const now = JSON.stringify(this.pinnedKeys);
    if (now === this.#told) { return; }
    this.#told = now;
    for (const fn of this.#pinListeners) {
      try { fn(this.pinnedKeys); } catch (e) { console.error(e); }
    }
  }

  #save(own = true) {
    this.#tellPins();
    if (own) {
      for (const fn of this.#changeListeners) {
        try { fn(); } catch (e) { console.error(e); }
      }
    }
    this.#write();
  }

  #write() {
    if (!this.#usable) { return false; }
    try {
      this.storage.setItem(this.key, JSON.stringify(this.#state));
    } catch {
      // Full or blocked: an order that can't be kept would be lost at the next reload, so the
      // list says Most recent rather than pretend.
      this.#usable = false;
    }
    return this.#usable;
  }
}
