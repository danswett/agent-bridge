// Convert to headless, in a Copilot session's Details (inbox-contract section 7.6): after the person confirms, the machine ends the
// session's console between turns and resumes it in a keeper, with no window; what arrives meanwhile waits in its inbox.
import { h } from './dom.js';
import { holdOf } from './hold.js';
import { openSheet } from './sheet.js';

// The machine's refusal codes in the person's words; any other reason is shown as the machine gave it.
const WORDS = {
  'in-turn': 'it is in a turn; try again once it is between turns',
  asking: 'it is asking a question; answer it first',
  'already-headless': 'it is already headless',
  'headless-unavailable': 'headless sessions are off on that machine',
  'kill-switch': 'launching is turned off on that machine',
  'reply-path-not-ready': "Home Assistant's reply path is not set up on that machine",
  'not-ready': 'it is not ready for typing yet',
  busy: 'something else is typing into it; try again shortly',
  'composer-busy': 'its input box is not empty',
  'folder-unknown': 'its folder is not known',
  'session-ended': 'it has ended',
  'other-holder': 'another Copilot on that machine has it open too; close that one first',
  'holders-unknown': "that machine could not tell whether another Copilot has it open; try again, or convert it at the machine",
};
export const headlessReason = (reason) => WORDS[reason] ?? reason;

// Resolves true when the person confirms in an alert, false when they cancel or signal aborts (the session went).
export function confirmHeadless(machineName, signal) {
  if (signal?.aborted) { return Promise.resolve(false); }
  return new Promise((resolve) => {
    let yes = false;
    const go = h('button', { type: 'button', class: 'button primary', onclick: () => { yes = true; sheet.close(); } }, 'Convert');
    const quit = () => sheet.close();
    const words = `The session's console on ${machineName} closes between turns, and the session goes on there with no window. Messages for it go to its inbox.`;
    const sheet = openSheet({ title: 'Convert to headless?', kind: 'alert', content: h('p', null, words), footer: go,
      onClose: () => { signal?.removeEventListener('abort', quit); resolve(yes); } });
    signal?.addEventListener('abort', quit, { once: true });
  });
}

export class ToHeadless {
  #pending = false;
  #converted = false;
  #offered = false;
  #held = null;
  #gone = new AbortController();
  // convert(): the machine's ToHeadlessResult. confirm(signal): whether the person said yes.
  // report(text, tone, speak): the page's notice, which outlives this card: a conversion ends the session's console, and its
  // card goes with it, so the outcome is said there too, and spoken there (speak) only once this card has gone.
  constructor({ convert, confirm, machineName, report = null }) {
    this.convert = convert;
    this.confirm = confirm;
    this.report = report;
    this.machineName = machineName ?? 'the machine';
    this.button = h('button', { type: 'button', class: 'button secondary', onclick: () => this.press() }, 'Convert to headless');
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', { hidden: true }, this.button, this.status);
  }
  update({ offered, held }) {
    this.#offered = !!offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.#draw();
  }
  get pressable() { return this.#offered && !this.#gone.signal.aborted && !this.#pending && !this.#converted && !this.#held?.text && !this.#held?.updating && !this.#held?.offline; }
  destroy() { this.#gone.abort(); this.#draw(); }
  // In flight or converted, the button keeps focus (ui.md A4): aria-disabled, never disabled, so the confirmation sheet can
  // give focus back to it. A press does nothing meanwhile.
  #draw() {
    const kept = this.#pending || this.#converted;
    this.button.disabled = !kept && !this.pressable;
    if (kept) { this.button.setAttribute('aria-disabled', 'true'); } else { this.button.removeAttribute('aria-disabled'); }
    this.button.setAttribute('aria-busy', String(this.#pending));
  }
  #say(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  #end(text, tone) {
    const gone = this.#gone.signal.aborted;
    this.#say(gone ? '' : text, tone);
    this.report?.(text, tone, gone);
  }
  async press() {
    if (!this.pressable) { return; }
    this.#pending = true;
    this.#draw();
    try {
      if (!await this.confirm(this.#gone.signal) || this.#gone.signal.aborted) { this.#say('Not converted.', 'ok'); return; }
      this.#say(`Converting on ${this.machineName}...`, 'progress');
      const result = await this.convert();
      const reason = typeof result?.reason === 'string' ? headlessReason(result.reason) : null;
      this.#converted = result?.outcome === 'converted';
      if (this.#converted) { this.#end(`Converted to headless on ${this.machineName}.`, 'ok'); }
      else { this.#end(`Not converted on ${this.machineName}: ${reason ?? 'the machine refused'}.`, 'warn'); }
    } catch (error) {
      const why = error?.reason ?? error?.message ?? 'the connection failed';
      const lost = error?.fromHost === false; // no answer came back, so the console may have gone
      this.#end(lost ? `Not confirmed: ${why}; look at the session on ${this.machineName}.` : `Not converted on ${this.machineName}: ${why}.`, lost ? 'warn' : 'bad');
    } finally { this.#pending = false; this.#draw(); }
  }
}
