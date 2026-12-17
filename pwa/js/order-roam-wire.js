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
  return { kept: store('keyring'), floors: store('floors') };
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

  // order: SessionOrder. quiet(): whether rows may move. redraw(): draw the list.
  // onStatus(line): the switch's second line, '' when there is nothing to say.
  constructor({ order, kv, storage = globalThis.localStorage, quiet = () => true, redraw = () => {}, onStatus = () => {},
    clock = { now: () => globalThis.performance.now() }, timers = globalThis, start = startOrderRoam, stop = stopOrderRoam }) {
    Object.assign(this, { order, kv, storage, quiet, redraw, onStatus, clock, timers, start, stop });
    try { this.#on = storage?.getItem('agent-bridge.order-roam') === 'on'; } catch { this.#on = false; }
    order.onChange(() => this.#edited());
  }

  get enabled() { return this.#on; }

  get state() { return this.#state; }

  get line() { return LINES[this.#state] ?? ''; }

  // Turning it on starts at once when connected; turning it off forgets this device's key and
  // floors for the account. The record stays for the other devices.
  async setEnabled(on) {
    if (on === this.#on) { return; }
    this.#on = on;
    try { this.storage?.setItem('agent-bridge.order-roam', on ? 'on' : 'off'); } catch { /* kept for this page only */ }
    if (on) { if (this.#where) { await this.#begin(); } return; }
    const account = this.#where?.account ?? this.#last;
    this.#end();
    this.#report('off');
    if (account) { await this.stop(roamStores(this.kv, account)); }
  }

  // records: { get(kind, id), put(kind, id, expectedVersion, bytes) } on the relay.
  async connected({ records, identity, account }) {
    this.#end();
    this.#where = account ? { records, identity, account } : null;
    if (account) { this.#last = account; }
    if (!this.#where) { this.#report(this.#on ? 'unavailable' : 'off'); return; }
    if (this.#on) { await this.#begin(); }
  }

  disconnected() { this.#end(); this.#where = null; }

  // Signing out takes the account's order key and floors off this device, as turning it off does.
  async signedOut() {
    const account = this.#where?.account ?? this.#last;
    this.#end();
    this.#where = null;
    this.#last = null;
    if (account) { await this.stop(roamStores(this.kv, account)); }
  }

  // While visible, now and then: another device's change arrives without a push from the relay.
  async tick() {
    if (this.#sync) { await this.#settle(this.#sync.pull()); } else if (this.#on && this.#where && !this.#starting) { await this.#begin(); }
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
    const { records, identity, account } = this.#where;
    const { kept, floors } = roamStores(this.kv, account);
    let got;
    this.#starting = true;
    try {
      got = await this.start({ records, identity, account, kept, floors, order: this.order.syncStore(), clock: this.clock });
    } catch { got = { state: 'unavailable', sync: null }; } finally { if (run === this.#run) { this.#starting = false; } }
    if (run !== this.#run) { return; }
    if (got.state !== 'ready') { this.#report(got.state === 'waiting' ? 'waiting' : 'unavailable'); return; }
    this.#sync = got.sync;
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
    this.timers.clearTimeout(this.#push);
    this.#push = null;
  }

  #report(state) {
    const before = this.line;
    this.#state = state;
    if (this.line !== before) { this.onStatus(this.line); }
  }
}
