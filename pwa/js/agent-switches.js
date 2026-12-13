// The person's agent switches on every host in one tap (Phase 1, #6382; docs/protocol/v1-sessions.md,
// "Agent switches"): agents on, agent launch, the allow-all launch opt-in, end when idle and the Chief's
// role. Each online machine gets its own manage.agents.set, a press this device signs for that machine
// (its key as the channel's handshake proved it), and says what it did: done, unchanged or refused, with
// why. Nothing is inferred from sending: a machine that did not answer says so.
export const AGENT_SWITCHES = Object.freeze({ op: 'manage.agents.set', capability: 'manage.agents' });

const ROLE = /^[A-Za-z0-9-]{1,64}$/;

// What the form holds, as the press's signed args: every switch named, the role removed when empty.
export function switchArgs({ enabled, launch, allowAllLaunch, endWhenIdle, chiefRole }) {
  const role = typeof chiefRole === 'string' ? chiefRole.trim() : '';
  if (role && !ROLE.test(role)) { throw new Error('a role is letters, digits and hyphens, up to 64'); }
  return { enabled: enabled === true, launch: launch === true, allowAllLaunch: allowAllLaunch === true, endWhenIdle: endWhenIdle === true, chiefRole: role || null };
}

const OUTCOMES = new Set(['accepted', 'done', 'unchanged', 'refused', 'failed']);

// A ManageResult as this device shows it; anything it cannot read is a failure, never done.
export function readSwitchResult(r) {
  const outcome = typeof r?.outcome === 'string' && OUTCOMES.has(r.outcome) ? r.outcome : 'failed';
  const text = (v) => (typeof v === 'string' && v.length > 0 ? v.slice(0, 512) : null);
  return { outcome, reason: text(r?.reason), detail: text(r?.detail) };
}

// One line for a machine's row.
export function switchLine(row) {
  if (row.phase === 'sending') { return 'Setting\u2026'; }
  if (row.error) { return `Not set: ${row.error}`; }
  const { outcome, reason, detail } = row.result;
  if (outcome === 'done') { return detail ? `Set: ${detail}` : 'Set'; }
  if (outcome === 'unchanged') { return 'Already set'; }
  const why = detail ?? reason;
  return `Not set${why ? `: ${why}` : ''}`;
}

export class AgentSwitchesControl {
  #listeners = new Set();
  #rows = new Map();
  #pressing = false;

  // connection: presence (the account's devices now). fleet: call(id, op, data) (fleet.js), data a function
  // of the machine's key. sign(machineKey, args): the signed command for that machine. me: this device.
  constructor({ connection, fleet, sign, me, nameOf = () => null }) {
    Object.assign(this, { connection, fleet, sign, me, nameOf });
  }

  // The machines a press goes to: every host online now but this device.
  targets() { return this.connection.presence.filter((d) => d.kind === 'host' && d.id !== this.me).map((d) => ({ id: d.id, name: this.nameOf(d.id) ?? d.name ?? d.id.slice(0, 8) })); }

  get pressing() { return this.#pressing; }

  rows() { return [...this.#rows.values()]; }

  // One press per machine, all at once; each machine's row says how it went as its answer comes.
  async setEverywhere(values) {
    if (this.#pressing) { return this.rows(); }
    const args = switchArgs(values);
    const targets = this.targets();
    this.#pressing = true;
    this.#rows = new Map(targets.map((t) => [t.id, { ...t, phase: 'sending', result: null, error: null }]));
    this.#emit();
    try {
      await Promise.all(targets.map(async (t) => {
        let row;
        try {
          const answer = await this.fleet.call(t.id, AGENT_SWITCHES.op, async (machineKey) => {
            if (!machineKey) { throw new Error('not connected to that machine'); }
            return { command: await this.sign(machineKey, args) };
          });
          row = { ...t, phase: 'answered', result: readSwitchResult(answer), error: null };
        } catch (e) {
          row = { ...t, phase: 'answered', result: null, error: e?.message || 'no answer' };
        }
        this.#rows.set(t.id, row);
        this.#emit();
      }));
    } finally {
      this.#pressing = false;
      this.#emit();
    }
    return this.rows();
  }

  clear() { this.#rows.clear(); this.#emit(); }

  onChange(fn) { this.#listeners.add(fn); return () => this.#listeners.delete(fn); }

  #emit() { for (const fn of this.#listeners) { try { fn(); } catch (e) { console.error(e); } } }
}
