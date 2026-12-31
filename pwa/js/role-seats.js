// Which live session holds which role, from the relay's seat-read (role-ids.md, #4977 R9). A
// successor that takes a role's seat takes its predecessor's place in the list: its row key is the
// role's, not the session's (session-order.js). Phase 1 trusts the relay's seat store, where only
// the machine hosting a session can claim a seat for it, and a claim is fenced by epoch; Phase 2
// adds the person's signed succession.
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const ACCOUNT = /^[^/\s\u0000-\u001f\u007f]{1,64}$/u;

// The row key of a role: a reserved host, a line feed and the account's role (`account/roleId`).
// The order record's row key is a host and a session (order-records.md §3), so a role's row roams
// with no change to it. A role id is the same in every account (RoleSeatId.For hashes the role's
// name), and the order is kept per device, so the account keeps one account's role row from
// another's: each of the account's devices makes the same key.
export const ROLE_HOST = 'role';
export const roleKey = (accountRole) => `${ROLE_HOST}\n${accountRole}`;

// seats: the seat-result's seats; account: whose they are (replyAccount). Returns
// Map(sessionId -> `account/roleId`) of the seats held now. A seat that is malformed, a session
// said to hold two roles, or a role said to be held by two sessions counts for nothing: each such
// session keeps its own row. With no account, none do.
export function holdersFrom(seats, account) {
  const held = new Map();
  if (typeof account !== 'string' || !ACCOUNT.test(account)) { return held; }
  const twice = new Set();
  const holderOf = new Map();
  for (const s of Array.isArray(seats) ? seats : []) {
    const b = s?.binding;
    if (typeof s?.roleId !== 'string' || !UUID.test(s.roleId) || b?.state !== 'active') { continue; }
    if (typeof b.holderSessionId !== 'string' || !UUID.test(b.holderSessionId.toLowerCase())) { continue; }
    const id = b.holderSessionId.toLowerCase();
    const role = `${account}/${s.roleId}`;
    if (held.has(id) && held.get(id) !== role) { twice.add(id); }
    if (holderOf.has(role) && holderOf.get(role) !== id) { twice.add(id); twice.add(holderOf.get(role)); }
    held.set(id, role);
    holderOf.set(role, id);
  }
  for (const id of twice) { held.delete(id); }
  return held;
}

// When to read the seats again (#4977 R9). Nothing tells the page a seat changed, so it reads them
// soon() after something that can change who holds one (a session new to it, one ending, a
// reconnect), and later() when a session it has seen changes: a claim made after the last read,
// which brings only that session's own updates, is then seen within gapMs, and a list that changes
// all the time reads the seats once a gap. A read that a newer one has overtaken is dropped, so an
// older answer never replaces a newer one.
export class SeatReader {
  #read;
  #apply;
  #fail;
  #settleMs;
  #gapMs;
  #timers;
  #now;
  #timer = null;
  #last = -Infinity;
  #generation = 0;
  #stopped = false;

  constructor({ read, apply, fail = () => {}, settleMs = 1000, gapMs = 30_000, timers = globalThis, now = () => Date.now() }) {
    this.#read = read;
    this.#apply = apply;
    this.#fail = fail;
    this.#settleMs = settleMs;
    this.#gapMs = gapMs;
    this.#timers = timers;
    this.#now = now;
  }

  soon() { this.#at(this.#settleMs, true); }

  later() { this.#at(Math.max(this.#settleMs, this.#last + this.#gapMs - this.#now()), false); }

  // Signed out (#8195 review): the relay stays up for roaming, so nothing is read or applied after this.
  stop() {
    this.#stopped = true;
    this.#generation++;
    this.#timers.clearTimeout(this.#timer);
    this.#timer = null;
  }

  // replace: whether this read takes the place of one due already (soon() settles a burst of
  // changes); later() never puts off a read that is due.
  #at(ms, replace) {
    if (this.#stopped || (this.#timer !== null && !replace)) { return; }
    this.#timers.clearTimeout(this.#timer);
    this.#timer = this.#timers.setTimeout(() => { this.#timer = null; this.#run(); }, ms);
  }

  async #run() {
    const generation = ++this.#generation;
    this.#last = this.#now();
    let seats;
    try {
      seats = await this.#read();
    } catch {
      if (generation === this.#generation) { this.#fail(); }
      return;
    }
    if (generation !== this.#generation || seats === null || seats === undefined) { return; }
    this.#apply(seats);
  }
}
