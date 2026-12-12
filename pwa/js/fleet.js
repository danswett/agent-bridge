// What each machine is to the app beside its name, and every machine's agent usage
// (docs/protocol/v1-usage.md):
//   * each machine shown (the one chosen, or every one with All): its hello, its live session
//     count, and a usage subscription on the channel already open to it;
//   * every other online machine: a short channel (hello, usage.get, close) every five minutes
//     each while the app is in front, and never more often, so the list says
//     "3 sessions · 0.1.0 (dev)" for each and usage is merged across machines as
//     agent-ha-bridge's card merged them. With every machine shown there are none of these:
//     one channel per machine is all it takes.
// And each machine's updates (#51, docs/protocol/v1-update.md), the same ways: followed on the
// channel of a machine shown, and read with the look at the others every five minutes, which
// comes every few seconds instead while an update there is under way.
//
// Five minutes, not one (#610): each look opened a channel and a handshake to every other
// machine, and asked each for a hello it answers with a check of its own, every minute the app
// was open; a phone's radio was never let rest. What changes there in between is a session
// count and a usage figure. A machine shown is asked for its hello again on its own channel as
// often, if it says when that changes (hello.changed); one that doesn't is asked every minute,
// as before, so its turning read-only (agent-ha-bridge starting there) still shows within one.
import { HostClient } from './host-client.js';
import { Capabilities, Ops } from './protocol.js';
import { USAGE, machineFacts, machineStatus } from './usage.js';
import { UPDATE, underWay } from './update.js';
import { SIGN_IN_DEVICES, readSignInDevices } from './signin-devices.js';
import { DIAGNOSTICS } from './diagnostics.js';
import { isPageHidden, watchPageVisibility } from './ui/ticker.js';

export const PROBE_EVERY_MS = 5 * 60 * 1000;
export const REFRESH_EVERY_MS = 60 * 1000;
// How long a discovery hold must last before its machine's row says so (#1064).
export const HELD_ROW_MS = 2 * 60 * 1000;

export class FleetStatus {
  #listeners = new Set();
  #machines = new Map();
  // Bumped when a machine is forgotten, so a look at it already on its way changes nothing.
  #epochs = new Map();
  // Advanced by clear(): one sign-in's looks from another's.
  #generation = 0;
  #queue = Promise.resolve();
  #queued = new Set();
  // Each machine shown: the client its usage is followed on, and when it was last asked for its
  // hello again.
  #viewed = new Map();
  #viewedAt = new Map();
  #timer = null;
  #fastTimer = null;
  #started = false;
  // What each machine's updater is doing, for the machines that offer update.*.
  #updates = new Map();
  // Each machine shown whose updates are followed, by the client following them; and the clients
  // listening for update.state, so one that stops and starts offering updates is not heard twice.
  #updateFollowed = new Map();
  #updateHeard = new WeakSet();
  // A press accepted on a machine: looked at every fastMs until then, even before its state says
  // anything is under way (the answer is the state from before the app took the press).
  #watchUntil = new Map();
  // Ops from call() on their way (busy).
  #calls = 0;
  // Who can sign Copilot in on each machine that has it on (#972), and the client it was last read
  // on for a machine shown.
  #signIns = new Map();
  #signInsRead = new Map();
  // When each machine's current discovery hold began as this client saw it, and the timer that
  // draws its row once the hold has lasted HELD_ROW_MS.
  #heldAt = new Map();
  #heldTimers = new Map();
  #registryTimer = null;
  #registryUnwatch = null;
  // hosts: a HostSession (host-session.js): links() for the machines shown, link(id), shows(id)
  // and refresh(id).
  // probeEveryMs: how often each machine is looked at. refreshEveryMs: how often a machine shown
  // that doesn't say when its hello changes is asked for it again.
  constructor({
    connection, hosts, book, me, probeEveryMs = PROBE_EVERY_MS, refreshEveryMs = REFRESH_EVERY_MS, fastMs = 10000,
    now = () => Date.now(), doc = globalThis.document, makeClient = (ch) => new HostClient(ch),
  }) {
    Object.assign(this, { connection, hosts, book, me, probeEveryMs, refreshEveryMs, fastMs, now, doc, makeClient });
    connection.on('presence', () => { this.probe(); this.#retime(); });
    connection.on('ready', () => this.probe());
    connection.on('registry', () => { this.#emit(); this.#registryExpiry(); });
    hosts.onChange(() => this.#onHosts());
    hosts.sessions.onChange(() => { this.#watchHeld(); this.#emit(); });
    doc?.addEventListener?.('visibilitychange', () => {
      if (doc.visibilityState === 'hidden') { this.#stopTimer(); return; }
      this.probe();
      this.#startTimer();
      this.#retime();
    });
  }

  // Looks again while the app is in front, at whatever is due (probeEveryMs, refreshEveryMs):
  // presence changes only when a device comes or goes, so a machine left alone would otherwise
  // never be looked at again.
  start() {
    this.#started = true;
    this.#startTimer();
    this.#registryUnwatch ??= watchPageVisibility(() => {
      if (!isPageHidden(this.doc)) { this.#emit(); }
      this.#registryExpiry();
    }, this.doc);
    this.#registryExpiry();
  }

  #registryExpiry() {
    clearTimeout(this.#registryTimer);
    this.#registryTimer = null;
    if (!this.#started || isPageHidden(this.doc)) { return; }
    const delay = this.connection.registry?.nextExpiry();
    if (Number.isFinite(delay)) {
      this.#registryTimer = setTimeout(() => { this.#emit(); this.#registryExpiry(); }, Math.max(1, delay));
    }
  }

  #startTimer() {
    if (!this.#started || this.#timer || this.doc?.visibilityState === 'hidden') { return; }
    this.#timer = setInterval(() => this.probe(), Math.min(this.probeEveryMs, this.refreshEveryMs));
  }

  #stopTimer() {
    clearInterval(this.#timer);
    this.#timer = null;
    clearInterval(this.#fastTimer);
    this.#fastTimer = null;
  }

  // Looks every fastMs while an update is under way on a machine not shown (one shown is
  // followed on its own channel), so its progress and outcome come in time.
  #retime() {
    const fast = this.#started && this.doc?.visibilityState !== 'hidden'
      && [...new Set([...this.#updates.keys(), ...this.#watchUntil.keys()])].some((id) => this.#busy(id) && !this.#followed(id) && this.connection.presence.some((d) => d.id === id));
    if (fast && !this.#fastTimer) { this.#fastTimer = setInterval(() => this.probe(), this.fastMs); }
    if (!fast && this.#fastTimer) { clearInterval(this.#fastTimer); this.#fastTimer = null; }
  }

  // An update under way there, or a press just accepted that may start one.
  #busy(id) {
    const until = this.#watchUntil.get(id);
    if (until !== undefined && this.now() >= until) { this.#watchUntil.delete(id); }
    return underWay(this.#updates.get(id)) || this.#watchUntil.has(id);
  }

  // A press was accepted on a machine: looked at closely for a while (forMs), so its app's
  // progress and outcome come in time even before its state changes.
  watch(id, forMs = 120000) {
    this.#watchUntil.set(id, this.now() + forMs);
    this.#retime();
  }

  // Whether a machine offers this device its diagnostics (#802): true or false as its last hello
  // said, null while none has been heard.
  diagnosable(id) { return this.#machines.get(id)?.diagnostics ?? null; }

  diagnosticsReason(id) { return this.#machines.get(id)?.diagnosticsReason ?? null; }

  // What a machine's updater is doing, or null when it offers no updates (or none is known yet).
  update(id) { return this.#updates.get(id) ?? null; }

  // Who can sign Copilot in on a machine ({ state, devices }), or null where it is off or unknown.
  signIns(id) { return this.#signIns.get(id) ?? null; }

  // A machine shown: read again on its channel when that is new and at each later look, and
  // dropped once its hello stops offering it (the switch turned off and the host restarted).
  #readSignIns(link, again = false) {
    const { id, client } = link;
    if (!link.capabilities?.includes(SIGN_IN_DEVICES.capability)) {
      this.#signInsRead.delete(id);
      if (this.#signIns.delete(id)) { this.#emit(); }
      return;
    }
    if (!again && this.#signInsRead.get(id) === client) { return; }
    this.#signInsRead.set(id, client);
    const mine = () => this.#signInsRead.get(id) === client;
    client.request(SIGN_IN_DEVICES.op).then((r) => {
      if (!mine()) { return; }
      const read = readSignInDevices(r);
      if (read) { this.#signIns.set(id, read); } else { this.#signIns.delete(id); }
      this.#emit();
    }, () => {});
  }

  // A machine's update state as a press's answer said it.
  noteUpdate(id, state) { this.#setUpdate(id, state); }

  #setUpdate(id, state) {
    if (state) { this.#updates.set(id, state); } else if (!this.#updates.delete(id)) { return; }
    this.#retime();
    this.#emit();
  }

  // An op on a machine: on the channel of a machine shown, else on a short one of its own.
  // Counted from the channel's opening to the response, so the connection doesn't rest under a
  // press (Check, Install) still on its way to a machine not shown (busy). data may be a function
  // of the machine's static key, as that channel's handshake proved it (null where it has none),
  // for a press signed for that machine (Update now): made once the channel is open.
  async call(id, op, data) {
    this.#calls += 1;
    const made = async (channel) => (typeof data === 'function' ? data(channel?.hs?.remoteStatic ? new Uint8Array(channel.hs.remoteStatic) : null) : data);
    try {
      const link = this.#followed(id) ? this.hosts.link(id) : null;
      if (link?.phase === 'open' && link.client) { return await link.client.request(op, await made(link.channel)); }
      const channel = await this.connection.openChannel(id, { timeoutMs: 10000 });
      const client = this.makeClient(channel);
      try { return await client.request(op, await made(channel)); } finally { client.close(); }
    } finally {
      this.#calls -= 1;
    }
  }

  // An op from call() still on its way.
  get busy() { return this.#calls > 0; }

  onChange(fn) { this.#listeners.add(fn); return () => this.#listeners.delete(fn); }

  #emit() { for (const fn of this.#listeners) { try { fn(); } catch (e) { console.error(e); } } }

  // "3 sessions · 0.1.0 (dev)" for a machine, or '' while nothing is known about it.
  status(id) {
    const m = this.#known(id);
    return m ? machineStatus(m) : '';
  }

  // The same as facts for its row (usage.js machineFacts), or null while nothing is known.
  facts(id) {
    const m = this.#known(id);
    return m ? machineFacts(m) : null;
  }

  #known(id) {
    // A machine shown has its count live once its snapshot is in.
    const link = this.hosts.shows(id) ? this.hosts.link(id) : null;
    const live = link?.phase === 'open' && link.client?.synced;
    // A machine shown has its channel's count; else a live registry copy (fresher than a probe); else the probe's; a stale copy last.
    const reg = this.connection.registry?.snapshot().find((x) => x.id === id && x.record
      && (!x.record.truncated || Number.isInteger(x.record.total)));
    const m = this.#machines.get(id) ?? (reg ? { hostVersion: null, dev: false, sessions: null } : null);
    if (!m) { return null; }
    const offline = !this.connection.presence.some((d) => d.id === id) && this.connection.known?.some((d) => d.id === id);
    const count = reg?.record.truncated && Number.isInteger(reg.record.total) ? reg.record.total : reg?.record.sessions.length;
    if (offline) { return reg ? { sessions: count, registry: 'stale' } : null; }
    const registryLive = this.connection.ready && reg?.live;
    const from = !live && reg && (registryLive || m.sessions === null) ? (registryLive ? 'live' : 'stale') : null;
    return { ...m, sessions: live ? link.store.size : from ? count : m.sessions, registry: from, held: live && this.#heldLong(id) ? link.store.held?.reason : null };
  }

  // Whether a machine's discovery hold has lasted HELD_ROW_MS (ui.md §6.6, #1064): a hold shorter
  // than that is routine (a start or an end of discovery) and changes nothing on screen.
  #heldLong(id) {
    const at = this.#heldAt.get(id);
    return at !== undefined && this.now() - at >= HELD_ROW_MS;
  }

  // Starts each hold's clock when a machine's list first says it is held, and ends it when it
  // is not (or the machine is not live): a hold that returns counts from its own start. The row
  // is drawn again when the clock runs out.
  #watchHeld() {
    const holding = new Set();
    for (const link of this.hosts.links()) {
      if (link.phase === 'open' && link.client?.synced && link.store.held) { holding.add(link.id); }
    }
    for (const id of [...this.#heldAt.keys()]) {
      if (holding.has(id)) { continue; }
      this.#heldAt.delete(id);
      clearTimeout(this.#heldTimers.get(id));
      this.#heldTimers.delete(id);
    }
    for (const id of holding) {
      if (this.#heldAt.has(id)) { continue; }
      this.#heldAt.set(id, this.now());
      this.#heldTimers.set(id, setTimeout(() => { this.#heldTimers.delete(id); this.#emit(); }, HELD_ROW_MS));
    }
  }

  // Whether a machine's figures come on a channel of its own: shown, and not found unable to
  // show sessions (an older host still has a status and may have usage, looked at as any other).
  #followed(id) { return this.hosts.shows(id) && this.hosts.link(id)?.phase !== 'unsupported'; }

  // Settles when every look asked for so far is done.
  idle() { return this.#queue; }

  // A machine forgotten (forget.js): what was learnt about it, and its usage, go, and a look
  // at it still on its way changes nothing when it ends.
  forget(id) {
    this.#epochs.set(id, (this.#epochs.get(id) ?? 0) + 1);
    this.#machines.delete(id);
    this.#updates.delete(id);
    this.#updateFollowed.delete(id);
    this.#signIns.delete(id);
    this.#signInsRead.delete(id);
    this.#watchUntil.delete(id);
    clearTimeout(this.#heldTimers.get(id));
    this.#heldTimers.delete(id);
    this.#heldAt.delete(id);
    this.book.delete(id, { forget: true });
    this.#retime();
    this.#emit();
  }

  // Everything tied to the signed-in account goes with it.
  clear() {
    this.#generation++;
    this.#started = false;
    this.#stopTimer();
    clearTimeout(this.#registryTimer);
    this.#registryTimer = null;
    this.#registryUnwatch?.();
    this.#registryUnwatch = null;
    this.#machines.clear();
    this.#queued.clear();
    this.#viewed.clear();
    this.#viewedAt.clear();
    this.#updates.clear();
    this.#updateFollowed.clear();
    this.#signIns.clear();
    this.#signInsRead.clear();
    this.#watchUntil.clear();
    for (const t of this.#heldTimers.values()) { clearTimeout(t); }
    this.#heldTimers.clear();
    this.#heldAt.clear();
    this.connection.registry?.applyGet([]);
    this.book.clear();
    this.#emit();
  }

  #onHosts() {
    const shown = new Set();
    for (const link of this.hosts.links()) {
      const { id, client } = link;
      shown.add(id);
      if (link.phase !== 'open' || !client) { continue; }
      // What the machine says now, refreshed hellos included (read-only, say).
      this.#note(id, link.machine, link.capabilities);
      this.#followUpdates(link);
      this.#readSignIns(link);
      if (this.#viewed.get(id) === client) { continue; }
      this.#viewed.set(id, client);
      this.#viewedAt.set(id, this.now());
      const mine = () => this.#viewed.get(id) === client;
      if (link.capabilities.includes(USAGE.capability)) {
        // The account's other machines' readings too, where this one keeps them (#172).
        const shared = link.capabilities.includes(USAGE.shared);
        const name = () => link.machine?.name ?? this.hosts.nameOf?.(id) ?? null;
        client.on('usage', (r) => { if (mine()) { this.book.set(id, r, name()); } });
        client.subscribeUsage({ shared }).then((r) => { if (mine()) { this.book.set(id, r, name()); } }, () => {});
      } else { this.book.delete(id); }
    }
    // A machine no longer shown is looked at as the others are; its last report stays until then.
    for (const id of [...this.#viewed.keys()]) {
      if (!shown.has(id)) { this.#viewed.delete(id); this.#viewedAt.delete(id); this.#updateFollowed.delete(id); this.#signInsRead.delete(id); }
    }
    this.#watchHeld();
    this.#retime();
    this.#emit();
    this.probe();
  }

  // A machine shown: its updates followed on its channel whenever its hello offers them, a
  // refreshed one included (agent-ha-bridge stopped there), and dropped when it stops offering
  // them (it became read-only). Not on the channel's first hello alone: that left a machine that
  // became writable with no updates until its channel was opened again.
  #followUpdates(link) {
    const { id, client } = link;
    if (!link.capabilities.includes(UPDATE.capability)) {
      this.#updateFollowed.delete(id);
      this.#updates.delete(id);
      return;
    }
    if (this.#updateFollowed.get(id) === client) { return; }
    this.#updateFollowed.set(id, client);
    const mine = () => this.#updateFollowed.get(id) === client;
    const apply = (s) => { if (mine()) { this.#setUpdate(id, s); } };
    if (!this.#updateHeard.has(client)) {
      this.#updateHeard.add(client);
      client.on('update', apply);
    }
    // One that failed (timed out, say) is tried again at the machine's next minute's look.
    client.subscribeUpdate(apply).catch(() => { if (mine()) { this.#updateFollowed.delete(id); } });
  }

  #note(id, machine, capabilities) {
    if (!id || !machine) { return; }
    // diagnostics: whether its hello offers diagnostics.get (#802); an older host does not.
    this.#machines.set(id, { hostVersion: machine.hostVersion ?? null, dev: machine.dev === true, sessions: machine.sessions ?? null, readOnly: machine.readOnly ?? null, diagnosticsReason: machine.diagnosticsReason ?? null, diagnostics: Array.isArray(capabilities) && capabilities.includes(DIAGNOSTICS.capability), at: this.now() });
  }

  // Looks at every online machine not shown that has not been looked at for a minute. One at
  // a time: a phone opening the app should not start a handshake with every machine at once.
  probe() {
    if (!this.connection.ready || this.doc?.visibilityState === 'hidden') { return; }
    // Each machine shown is asked again on its own channel: it may have become read-only, or
    // stopped being. One that says when (hello.changed) is asked only now and then, in case it
    // was missed; one that doesn't, every refreshEveryMs.
    for (const link of this.hosts.links()) {
      const every = link.capabilities?.includes(Capabilities.helloChanged) ? this.probeEveryMs : Math.min(this.probeEveryMs, this.refreshEveryMs);
      if (link.phase !== 'open' || !link.client || this.now() - (this.#viewedAt.get(link.id) ?? 0) < every) { continue; }
      this.#viewedAt.set(link.id, this.now());
      this.hosts.refresh?.(link.id)?.catch(() => {});
      this.#followUpdates(link);
      this.#readSignIns(link, true);
    }
    for (const d of this.connection.presence) {
      if (d.kind !== 'host' || d.id === this.me || this.#followed(d.id) || this.#queued.has(d.id)) { continue; }
      const seen = this.#machines.get(d.id);
      const every = this.#busy(d.id) ? Math.min(this.fastMs, this.probeEveryMs) : this.probeEveryMs;
      if (seen && this.now() - seen.at < every) { continue; }
      this.#queued.add(d.id);
      this.#queue = this.#queue.then(() => this.#probeOne(d.id)).finally(() => this.#queued.delete(d.id));
    }
    // A watch that has run out stops the looks every few seconds.
    this.#retime();
  }

  async #probeOne(id) {
    if (!this.connection.ready || this.#followed(id) || !this.connection.presence.some((d) => d.id === id)) { return; }
    let channel = null;
    let client = null;
    const epoch = this.#epochs.get(id) ?? 0;
    const generation = this.#generation;
    // Forgotten, or everything forgotten (signed out): an answer still on its way then would put a
    // last account's readings back, to be kept for the next one.
    const forgotten = () => (this.#epochs.get(id) ?? 0) !== epoch || this.#generation !== generation;
    try {
      // hello goes first: a host that takes it early answers it in the handshake (#603).
      channel = await this.connection.openChannel(id, { timeoutMs: 10000, early: { op: Ops.hello, data: {} } });
      client = this.makeClient(channel);
      // Each answer is dropped if the machine has been shown meanwhile: its own channel then
      // has newer figures, and the book keeps one report per machine. And if it has been
      // forgotten meanwhile: nothing about it is kept.
      const viewed = () => this.#followed(id);
      const hello = await client.hello();
      if (viewed() || forgotten()) { return; }
      this.#note(id, hello.machine, hello.capabilities);
      if (hello.capabilities.includes(USAGE.capability)) {
        const report = await client.usage({ shared: hello.capabilities.includes(USAGE.shared) });
        if (!viewed() && !forgotten()) { this.book.set(id, report, hello.machine?.name); }
      } else {
        // Said by the machine itself, so its last report goes; one that cannot be reached keeps it.
        this.book.delete(id);
      }
      if (hello.capabilities.includes(UPDATE.capability)) {
        const state = await client.updateState();
        if (!viewed() && !forgotten()) { this.#updates.set(id, state); }
      } else if (!viewed() && !forgotten()) { this.#updates.delete(id); }
      if (hello.capabilities.includes(SIGN_IN_DEVICES.capability)) {
        const read = readSignInDevices(await client.request(SIGN_IN_DEVICES.op));
        if (!viewed() && !forgotten()) { if (read) { this.#signIns.set(id, read); } else { this.#signIns.delete(id); } }
      } else if (!viewed() && !forgotten()) { this.#signIns.delete(id); }
      this.#retime();
    } catch {
      if (forgotten()) { return; }
      // Not retried before its next look is due, whatever went wrong.
      const old = this.#machines.get(id);
      this.#machines.set(id, { ...(old ?? { hostVersion: null, dev: false, sessions: null }), at: this.now() });
    } finally {
      if (client) { client.close(); } else { channel?.close(); }
      this.#emit();
    }
  }
}