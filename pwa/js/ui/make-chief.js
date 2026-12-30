// Make Chief, in a session's Details (#10503 S2, owner ruling A): after the person confirms, this device signs manage.agents.set
// { chiefSession } for the session's machine, which seats the session as the Chief for that machine's agents.chiefRole. The tap is
// the person's consent; only a press this device signs seats a Chief, so no agent can.
import { h } from './dom.js';
import { holdOf } from './hold.js';
import { openSheet } from './sheet.js';

export const CHIEF_PROMPT = 'This session becomes Chief and can end any session on your account; it hands the role to the Chief it launches. Clearing chiefRole revokes.';

// Resolves true when the person confirms, false when they cancel or signal aborts (the session went).
export function confirmChief(signal) {
  if (signal?.aborted) { return Promise.resolve(false); }
  return new Promise((resolve) => {
    let yes = false;
    const go = h('button', { type: 'button', class: 'button primary', onclick: () => { yes = true; sheet.close(); } }, 'Make Chief');
    const quit = () => sheet.close();
    const sheet = openSheet({ title: 'Make this session Chief?', kind: 'alert', content: h('p', null, CHIEF_PROMPT), footer: go,
      onClose: () => { signal?.removeEventListener('abort', quit); resolve(yes); } });
    signal?.addEventListener('abort', quit, { once: true });
  });
}

// r5081519394: the signed press goes only on the machine's route (hosts.route: open, its session list current), the same client before
// and after the signing await; a list gone stale or a channel replaced meanwhile sends nothing.
export async function sendChief({ route, key, sign, op }) {
  const before = route();
  const machine = before?.client ? key() : null;
  if (!machine) { throw new Error('not connected to that machine with a current session list; nothing was sent'); }
  const command = await sign(new Uint8Array(machine));
  if (route()?.client !== before.client) { throw new Error('the session list changed while the press was signed; nothing was sent'); }
  return before.client.request(op, { command });
}

export class MakeChief {
  #pending = false;
  // The last press got no answer, so its session may be Chief: a retry that sends nothing keeps saying so (r5081910570).
  #unknown = false;
  #offered = false;
  #held = null;
  #gone = new AbortController();
  // make(): the machine's ManageResult for the signed press. confirm(signal): whether the person said yes. key(): the session the card
  // shows now, so a press confirmed for one session is never sent for another.
  constructor({ make, confirm = confirmChief, machineName, key = () => null }) {
    Object.assign(this, { make, confirm, key, machineName: machineName ?? 'the machine' });
    this.button = h('button', { type: 'button', class: 'button secondary', onclick: () => this.press() }, 'Make Chief');
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', { hidden: true }, this.button, this.status);
  }
  update({ offered, held }) {
    this.#offered = !!offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.#draw();
  }
  get #available() { return this.#offered && !this.#gone.signal.aborted && !this.#held?.text && !this.#held?.updating && !this.#held?.offline; }
  get pressable() { return this.#available && !this.#pending; }
  destroy() { this.#gone.abort(); }
  // In flight the button keeps focus (ui.md A4), aria-disabled, never disabled, so the confirmation sheet can give focus back to it;
  // a press does nothing meanwhile. Once Make Chief is unavailable it is natively disabled.
  #draw() {
    const busy = this.#pending && this.#available;
    this.button.disabled = !busy && !this.pressable;
    if (busy) { this.button.setAttribute('aria-disabled', 'true'); } else { this.button.removeAttribute('aria-disabled'); }
    this.button.setAttribute('aria-busy', String(this.#pending));
  }
  #say(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  #unsent(text, tone) { if (!this.#unknown) { this.#say(text, tone); } }
  // r5090210004: a retry refused (a fresh request can be rate-limited before the seat is read) or failed at the host says nothing of
  // an earlier lost press, so only a success clears its warning.
  #refused(why, tone) {
    if (this.#unknown) { this.#say(`Not confirmed: ${why}. The earlier press may have made this session Chief on ${this.machineName}; Make Chief again to check.`, 'warn'); }
    else { this.#say(`Not made Chief on ${this.machineName}: ${why}.`, tone); }
  }
  async press() {
    if (!this.pressable) { return; }
    const key = this.key() ?? null;
    this.#pending = true;
    this.#draw();
    try {
      if (!await this.confirm(this.#gone.signal) || this.#gone.signal.aborted) { this.#unsent('Not made Chief.', 'ok'); return; }
      // The sheet was confirmed for the card as it was: one that went stale, unoffered or onto another session meanwhile sends nothing.
      if ((this.key() ?? null) !== key) { this.#unknown = false; this.#say('Not made Chief: the card moved to another session; nothing was sent.', 'warn'); return; }
      if (!this.#available) { this.#unsent('Not made Chief: the card changed while you confirmed; nothing was sent.', 'warn'); return; }
      this.#say(`Making Chief on ${this.machineName}...`, 'progress');
      const r = await this.make();
      if (r?.outcome === 'done' || r?.outcome === 'unchanged') { this.#unknown = false; this.#say(`Chief on ${this.machineName}.`, 'ok'); }
      else { this.#refused(r?.detail ?? r?.reason ?? 'the machine refused', 'warn'); }
    } catch (error) {
      const why = error?.reason ?? error?.message ?? 'the connection failed';
      // No answer came back (a timeout or a closed channel), so the machine may have seated it: never told as not made. A press
      // again is answered unchanged once it is.
      if (error?.fromHost === false) { this.#unknown = true; this.#say(`Not confirmed: ${why}; this session may now be Chief on ${this.machineName}. Make Chief again to check.`, 'warn'); }
      // A failure before anything was sent (signing, or the route gone stale meanwhile) leaves an earlier lost reply unknown (r5082037511).
      else if (error?.fromHost !== true && this.#unknown) { this.#say(`Not sent: ${why}. The earlier press may have made this session Chief on ${this.machineName}; Make Chief again to check.`, 'warn'); }
      else { this.#refused(why, 'bad'); }
    } finally {
      this.#pending = false;
      this.#draw();
    }
  }
}
