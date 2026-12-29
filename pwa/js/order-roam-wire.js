// Your order roams, wired (#759 S6p, session-order-roaming.md §§6-7): the one Settings switch,
// off until a person turns it on, that pulls this account's order record on connect and while
// the page is visible, pushes this device's own edits, and draws a roamed record only while the
// list is quiet. Phase 1 trusts the relay's same-account admission (account-key.md §6); Phase 2
// adds roster admission inside startOrderRoam, not here.
import { startOrderRoam, stopOrderRoam } from './order-roam.js';

export const PUSH_DELAY = 1000;
export const PULL_EVERY = 30000;

const LINES = { waiting: 'Waiting for another of your devices', 'not-fully-synced': 'Not fully synced', unavailable: 'Not fully synced' };

// kv is { get(key), put(key, value), delete(key) } (identity.js). Every key is per account, so a
// device signed in to another account never reads this one's key or floors.
export function roamStores(kv, account) {
  const store = (name) => {
    const key = `order-roam.${name}.${account}`;
    return { get: () => kv.get(key), put: (value) => kv.put(key, value), delete: () => kv.delete(key) };
  };
  return { account, kept: store('keyring'), floors: store('floors') };
}

export class OrderRoaming {
  #on;
  #run = 0;
  #sync = null;
  #where = null;
  #state = 'off';
  #push = null;
  #starting = false;
  #last = null;
  #serve = null;
  #pref;
  #seen;
  #gone = false;
  #relayless = false;
  #owner;
  #foreign = false;
  #events;
  #onStorage;

  // order: SessionOrder. quiet(): whether rows may move. redraw(): draw the list.
  // onStatus(line): the switch's second line, '' when there is nothing to say.
  // onEnabled(on): the switch was turned on or off in another window of this browser.
  // account: whose connection this is (replyAccount of the account it signed in with). Another
  // window may sign in to another account meanwhile: an order, or a relay, not this account's
  // never roams here, so one account's order is never sealed into another's record (#8195 review).
  constructor({ order, kv, account, storage = globalThis.localStorage, quiet = () => true, redraw = () => {}, onStatus = () => {},
    clock = { now: () => globalThis.performance.now() }, timers = globalThis, start = startOrderRoam, stop = stopOrderRoam,
    events = globalThis, onEnabled = () => {} }) {
    Object.assign(this, { order, kv, storage, quiet, redraw, onStatus, clock, timers, start, stop, onEnabled });
    this.#owner = account === undefined ? undefined : String(account ?? '');
    // Per account, as the order is: an order kept under no account (from before) never roams.
    this.#pref = order.account ? `agent-bridge.order-roam:${JSON.stringify(order.account)}` : null;
    try { this.#on = !!this.#pref && storage?.getItem(this.#pref) === 'on'; } catch { this.#on = false; }
    // The relay account this local one last connected as, so a reload offline still knows whose
    // key and floors to forget.
    this.#seen = order.account ? `agent-bridge.order-roam-relay:${JSON.stringify(order.account)}` : null;
    try { this.#last = (this.#seen && storage?.getItem(this.#seen)) || null; } catch { this.#last = null; }
    order.onChange(() => this.#edited());
    // The setting is shared by this browser's windows, and a browser tells the others it changed:
    // one turned off elsewhere stops and forgets here too, so no window keeps roaming (#8195 review).
    // Signing out unhooks it: another account signed in here without a reload has its own switch.
    this.#events = events;
    this.#onStorage = (e) => {
      if (!this.#pref || e.key !== this.#pref || (e.newValue === 'on') === this.#on) { return; }
      this.#on = e.newValue === 'on';
      this.onEnabled(this.#on);
      void this.#apply(this.#on).catch(() => {});
    };
    events?.addEventListener?.('storage', this.#onStorage);
  }

  get enabled() { return this.#on; }

  get state() { return this.#state; }

  get line() { return LINES[this.#state] ?? ''; }

  // Turning it on starts at once when connected; turning it off forgets this device's key and
  // floors for the account. The record stays for the other devices.
  async setEnabled(on) {
    if (on === this.#on || !this.#pref) { return; }
    this.#on = on;
    try { this.storage?.setItem(this.#pref, on ? 'on' : 'off'); } catch { /* kept for this page only */ }
    await this.#apply(on);
  }

  async #apply(on) {
    if (on) {
      if (this.#where) { await this.#begin(); } else if (this.#foreign) { this.#report('not-fully-synced'); } else if (this.#relayless) { this.#report('unavailable'); }
      return;
    }
    const account = this.#where?.account ?? this.#last;
    this.#end();
    this.#report('off');
    if (account) { await this.stop(roamStores(this.kv, account)); }
  }

  // records: { get(kind, id), put(kind, id, expectedVersion, bytes) } on the relay.
  async connected({ records, identity, account }) {
    // main.js awaits signedOut() before it stops the connection: a reconnect meanwhile keeps nothing (#8195 review).
    if (this.#gone) { return; }
    this.#end();
    // Refused before anything is read, kept or sealed: an order of another account than this
    // connection's, or a relay that says it is another (an id is only compared with an id).
    this.#foreign = !!account && this.#owner !== undefined && (this.order.account !== this.#owner
      || (/^[0-9]{1,20}$/.test(this.#owner) && account !== this.#owner));
    this.#where = account && !this.#foreign ? { records, identity, account } : null;
    this.#relayless = !account;
    if (this.#foreign) { this.#report(this.#on ? 'not-fully-synced' : 'off'); return; }
    if (account) {
      this.#last = account;
      try { if (this.#seen) { this.storage?.setItem(this.#seen, account); } } catch { /* kept for this page only */ }
    }
    if (!this.#where) { this.#report(this.#on ? 'unavailable' : 'off'); return; }
    if (this.#on) { await this.#begin(); }
  }

  disconnected() { this.#end(); this.#where = null; this.#relayless = false; this.#foreign = false; }

  // Signing out takes the account's order key and floors off this device, as turning it off does.
  async signedOut() {
    const account = this.#where?.account ?? this.#last;
    this.#events?.removeEventListener?.('storage', this.#onStorage);
    this.#gone = true;
    this.#on = false;
    this.#pref = null;
    this.#end();
    this.#where = null;
    this.#last = null;
    try { if (this.#seen) { this.storage?.removeItem(this.#seen); } } catch { /* gone with the page */ }
    if (account) { await this.stop(roamStores(this.kv, account)); }
  }

  // While visible, now and then: another device's change arrives without a push from the relay.
  async tick() {
    // A holder's pass also wraps the key to devices that asked since (account-key.md §6 Flow 3).
    if (this.#sync) { await Promise.all([this.#settle(this.#sync.pull()), this.#serve?.().catch(() => null)]); } else if (this.#on && this.#where && !this.#starting) { await this.#begin(); }
  }

  // The list went quiet: a staged roamed record is drawn as one batch, focus left where it was.
  release() {
    if (!this.#sync || !this.quiet()) { return false; }
    let drew = false;
    try { drew = this.#sync.releaseBatch(); } catch { this.#report('not-fully-synced'); return false; }
    if (drew) { this.redraw(); }
    return drew;
  }

  async #begin() {
    const run = ++this.#run;
    const { identity, account } = this.#where;
    // Every relay and storage step checks it is still this start's: one turned off or signed out
    // meanwhile publishes nothing and keeps no key or floors. Once a first create's manifest is
    // sent it may commit, so from then until the start returns the start's own fence decides: it
    // keeps the key and writes its own wrap, and the stop waits for it (#8195 review).
    let creating = false;
    const guard = (o) => Object.fromEntries(Object.entries(o).map(([k, f]) => [k, (...a) => { if (run !== this.#run && !creating) { throw new Error('stale'); } return f(...a); }]));
    const records = guard(this.#where.records);
    const put = records.put;
    records.put = (kind, id, version, ...rest) => {
      const op = put(kind, id, version, ...rest);
      if (kind !== 'manifest' || version !== 0) { return op; }
      creating = true;
      return Promise.resolve(op).then((r) => { if (r?.error === 'conflict') { creating = false; } return r; });
    };
    const { kept, floors } = roamStores(this.kv, account);
    let got;
    this.#starting = true;
    try {
      // An order adopted from before accounts roams only once this account's claim on it is settled.
      await this.order.adoption;
      if (run !== this.#run) { throw new Error('stale'); }
      got = await this.start({ records, identity, account, kept: guard(kept), floors: guard(floors), order: this.order.syncStore(), clock: this.clock });
    } catch { got = { state: 'unavailable', sync: null }; } finally { creating = false; if (run === this.#run) { this.#starting = false; } }
    if (run !== this.#run) { return; }
    if (got.state !== 'ready') { this.#report(got.state === 'waiting' ? 'waiting' : 'unavailable'); return; }
    this.#sync = got.sync;
    this.#serve = got.serve ?? null;
    await this.#settle(this.#sync.pull());
  }

  async #settle(cycle) {
    const run = this.#run;
    const result = await cycle;
    if (run !== this.#run) { return; }
    this.#report(result.state);
    this.release();
  }

  #edited() {
    if (!this.#sync) { return; }
    this.timers.clearTimeout(this.#push);
    this.#push = this.timers.setTimeout(() => { this.#push = null; if (this.#sync) { void this.#settle(this.#sync.push()); } }, PUSH_DELAY);
  }

  #end() {
    this.#run += 1;
    this.#starting = false;
    this.#sync = null;
    this.#serve = null;
    this.timers.clearTimeout(this.#push);
    this.#push = null;
  }

  #report(state) {
    const before = this.line;
    this.#state = state;
    if (this.line !== before) { this.onStatus(this.line); }
  }
}
