// What each machine last said it can launch (launch.options), kept so the Start a session page
// shows a form at once instead of waiting on the machine (#1527). It is a copy for display
// only: the host checks every launch against its own current options, so a stale form can at
// worst be refused, never act on something the machine does not offer.
//
// Nothing here reads a clock to decide to ask: a machine is asked on a data event (the page
// learning of it, its channel opening again, a launch outcome from it, a person's Reload), never
// on a timer (#1511). The age is only computed when a draw asks for it. Memory only: a page
// reload starts empty and fills again from the background asks.
//
// A machine whose host offers launch.options.notice (#7698) says when its answer changes, so its
// answer is current (current()) until a notice names another version, its channel opens again,
// or its events had a gap (stale()); until then the page opening asks only whether it changed, naming its
// version, which an unchanged answer keeps (#7707, #7697 H2).

export class LaunchOptionsCache {
  #entries = new Map();
  #queue = Promise.resolve();
  #now;
  #watchers = new Set();

  constructor({ now = () => Date.now() } = {}) { this.#now = now; }

  // { options, at, error, asking } for a machine, or null when it was never asked. options and
  // at are the last good answer and stay through a later failure; error is the last ask's
  // failure (null after an answer), asking whether an ask is on its way.
  get(hostId) {
    const e = this.#entries.get(hostId);
    return e ? { options: e.options, at: e.at, error: e.error, asking: !!e.pending } : null;
  }

  // fn(hostId) after an ask of a machine settles, whichever way.
  watch(fn) { this.#watchers.add(fn); return () => this.#watchers.delete(fn); }

  // Asks the machine now, or joins the ask already on its way. load(ifVersion) is launch.options, naming the version of the answer
  // kept from the channel open now, if any (#7697 H2): an unchanged answer keeps that answer.
  // fresh: the caller needs an answer to a question put after something happened (a launch
  // outcome, a reconnect), so an ask sent before it is not joined; it is superseded, and its
  // late answer is dropped rather than stored over the newer one.
  ask(hostId, load, { fresh = false } = {}) {
    const e = this.#entry(hostId);
    if (e.pending && !fresh && !e.fenced) { return e.pending; }
    e.fenced = false;
    const gen = ++e.gen;
    const held = e.options && e.answered > e.dropped && Number.isSafeInteger(e.options.version) ? e.options : null;
    const pending = e.pending = Promise.resolve().then(() => load(held?.version ?? null)).then((got) => {
      if (got?.unchanged !== true) { return got; }
      if (got.version !== held?.version) { throw new Error('the machine answered unchanged for a version it was not asked about'); }
      return held;
    }).then((options) => {
      if (gen === e.gen) {
        e.options = options;
        e.answered = gen;
        e.at = this.#now();
        e.error = null;
      }
      return options;
    }, (err) => {
      if (gen === e.gen) { e.error = err?.reason ?? err?.message ?? String(err); }
      throw err;
    }).finally(() => {
      if (e.pending === pending) { e.pending = null; }
      if (gen === e.gen) { for (const fn of this.#watchers) { fn(hostId); } }
    });
    // Nobody has to be waiting on a background ask for its failure to be handled.
    pending.catch(() => {});
    return pending;
  }

  // Whether the answer kept is what the machine offers now, as far as it has said: its host
  // announces changes, the answer came on the channel open now and names the version its last
  // notice did (or none came since), and the last ask did not fail. False for a host without
  // the notice, which is asked each time the page opens, as before.
  current(hostId) {
    const e = this.#entries.get(hostId);
    if (!e?.notice || !e.options || e.answered <= e.dropped || e.away || e.error !== null || !Number.isSafeInteger(e.options.version)) { return false; }
    return e.announced === null || e.announced === e.options.version;
  }

  // launch.options.changed from the machine: true when the answer kept is now out of date. Any
  // version but the answer's is a change (a host restart may start again).
  changed(hostId, version) {
    const e = this.#entry(hostId);
    if (!Number.isSafeInteger(version)) { return false; }
    e.announced = version;
    if (e.options?.version === version) { return false; }
    // An ask still on its way may answer from before the change: the next one is not joined to it.
    if (e.pending) { e.fenced = true; }
    return true;
  }

  // The machines that launch, as handed in on every draw: [{ hostId, load, notice }] for those open now.
  // One never asked is asked in the background, one machine at a time so a loaded host or
  // relay is not hit by every machine's scan together; one that came back after a gap
  // (away(), then here again) is asked again. Machines not listed are marked away.
  sync(open) {
    const here = new Set(open.map((m) => m.hostId));
    for (const [id, e] of this.#entries) { if (!here.has(id)) { e.away = true; } }
    for (const { hostId, load, notice = false } of open) {
      const e = this.#entry(hostId);
      e.notice = notice;
      if ((e.pending && !e.fenced) || e.queued) { continue; }
      if (e.asked && !e.away) { continue; }
      e.asked = true;
      e.away = false;
      e.queued = true;
      this.#queue = this.#queue.then(() => { e.queued = false; return this.ask(hostId, load).catch(() => {}); });
    }
  }

  // Its channel opened again, its events had a gap, or something it said makes its choices suspect:
  // the next sync asks, an ask still on its way (on the old channel) is not joined by the next one,
  // and neither the answer kept nor a notice heard before says what the machine offers now.
  stale(hostId) { const e = this.#entry(hostId); e.away = true; e.fenced = true; e.announced = null; e.dropped = e.gen; }

  #entry(hostId) {
    let e = this.#entries.get(hostId);
    if (!e) { this.#entries.set(hostId, e = { options: null, at: 0, error: null, pending: null, asked: false, away: false, queued: false, fenced: false, gen: 0, notice: false, announced: null, answered: 0, dropped: 0 }); }
    return e;
  }
}
