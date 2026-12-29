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

export class MakeChief {
  #pending = false;
  #offered = false;
  #held = null;
  #gone = new AbortController();
  // make(): the machine's ManageResult for the signed press. confirm(signal): whether the person said yes.
  constructor({ make, confirm = confirmChief, machineName }) {
    Object.assign(this, { make, confirm, machineName: machineName ?? 'the machine' });
    this.button = h('button', { type: 'button', class: 'button secondary', onclick: () => this.press() }, 'Make Chief');
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', { hidden: true }, this.button, this.status);
  }
  update({ offered, held }) {
    this.#offered = !!offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.button.disabled = !this.pressable;
  }
  get pressable() { return this.#offered && !this.#pending && !this.#gone.signal.aborted && !this.#held?.text && !this.#held?.updating && !this.#held?.offline; }
  destroy() { this.#gone.abort(); }
  #say(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  async press() {
    if (!this.pressable) { return; }
    this.#pending = true;
    this.button.disabled = true;
    try {
      if (!await this.confirm(this.#gone.signal) || this.#gone.signal.aborted) { this.#say('Not made Chief.', 'ok'); return; }
      this.#say(`Making Chief on ${this.machineName}...`, 'progress');
      const r = await this.make();
      if (r?.outcome === 'done' || r?.outcome === 'unchanged') { this.#say(`Chief on ${this.machineName}.`, 'ok'); }
      else { this.#say(`Not made Chief on ${this.machineName}: ${r?.detail ?? r?.reason ?? 'the machine refused'}.`, 'warn'); }
    } catch (error) {
      this.#say(`Not made Chief on ${this.machineName}: ${error?.message ?? 'the connection failed'}.`, 'bad');
    } finally {
      this.#pending = false;
      this.button.disabled = !this.pressable;
    }
  }
}
