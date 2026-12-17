// Clear input box, in a Copilot session's Details (owner P0, Dec 14): the person clears a stuck box from afar instead of at the
// machine. The machine clears a parked doorbell at once; any other words come back only as a count and a digest, and are cleared
// after the person confirms, and only if the box still reads as it did. The words themselves never leave the machine.
import { h } from './dom.js';
import { holdOf } from './hold.js';
import { openSheet } from './sheet.js';

// Resolves true when the person confirms in an alert, false when they cancel or signal aborts (the session went).
export function confirmClear(chars, machineName, signal) {
  if (signal?.aborted) { return Promise.resolve(false); }
  return new Promise((resolve) => {
    let yes = false;
    const go = h('button', { type: 'button', class: 'button primary', onclick: () => { yes = true; sheet.close(); } }, 'Clear');
    const quit = () => sheet.close();
    const words = `This session's input box on ${machineName} holds ${chars} character${chars === 1 ? '' : 's'} that may be someone's typing. Clearing deletes them; they can't be recovered.`;
    const sheet = openSheet({ title: 'Clear the input box?', kind: 'alert', content: h('p', null, words), footer: go,
      onClose: () => { signal?.removeEventListener('abort', quit); resolve(yes); } });
    signal?.addEventListener('abort', quit, { once: true });
  });
}

export class ClearInput {
  #pending = false;
  #offered = false;
  #held = null;
  #gone = new AbortController();
  // clear(confirm): the machine's ClearInputResult. confirm(chars, signal): whether the person said yes.
  constructor({ clear, confirm, machineName }) {
    this.clear = clear;
    this.confirm = confirm;
    this.machineName = machineName ?? 'the machine';
    this.button = h('button', { type: 'button', class: 'button secondary', onclick: () => this.press() }, 'Clear input box');
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', { hidden: true }, this.button, this.status);
  }
  update({ offered, held }) {
    this.#offered = !!offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.#draw();
  }
  get pressable() { return this.#offered && !this.#gone.signal.aborted && !this.#pending && !this.#held?.text && !this.#held?.updating && !this.#held?.offline; }
  destroy() { this.#gone.abort(); this.#draw(); }
  #draw() { this.button.disabled = !this.pressable; }
  #say(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  async press() {
    if (!this.pressable) { return; }
    this.#pending = true;
    this.#draw();
    this.#say(`Asking ${this.machineName}...`, 'progress');
    try {
      let result = await this.clear(null);
      if (result?.outcome === 'confirm' && typeof result.confirm === 'string' && Number.isInteger(result.chars)) {
        this.#say('', 'progress');
        if (this.#gone.signal.aborted || !await this.confirm(result.chars, this.#gone.signal) || this.#gone.signal.aborted) { this.#say('Not cleared.', 'ok'); return; }
        this.#say(`Clearing on ${this.machineName}...`, 'progress');
        result = await this.clear(result.confirm);
      }
      const reason = typeof result?.reason === 'string' ? result.reason : null;
      if (result?.outcome === 'cleared') { this.#say(`Input box cleared on ${this.machineName}.`, 'ok'); }
      else if (result?.outcome === 'empty') { this.#say('The input box is already empty.', 'ok'); }
      else if (result?.outcome === 'confirm' || result?.outcome === 'refused') { this.#say(`Not cleared: ${reason ?? 'the machine refused'}.`, 'warn'); }
      // failed, or an outcome this app does not know: the keys may have gone.
      else { this.#say(`Not confirmed: ${reason ?? 'the machine returned no recognised outcome'}; the input box may have been cleared.`, 'bad'); }
    } catch (error) {
      const why = error?.reason ?? error?.message ?? 'the connection failed';
      const lost = error?.fromHost === false; // no answer came back, so the keys may have gone
      this.#say(lost ? `Not confirmed: ${why}; the input box may have been cleared.` : `Not cleared: ${why}.`, lost ? 'warn' : 'bad');
    } finally { this.#pending = false; this.#draw(); }
  }
}
