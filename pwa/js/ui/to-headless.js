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

// A conversion outlives its card: ending the console can drop the session from discovery, disposing the card before the machine
// answers. Its pending state and last outcome are kept per machine and session (key), and shown by whichever card holds that key now.
const MAX_KEPT = 50;
const outcomes = new Map(); // key -> { text, tone }
const converting = new Set(); // keys with a conversion awaiting the machine
const shown = new Map(); // key -> the live ToHeadless showing it

export class ToHeadless {
  #pending = false;
  #offered = false;
  #held = null;
  #key = null;
  #gone = new AbortController();
  // convert(): the machine's ToHeadlessResult. confirm(signal): whether the person said yes. key(): the machine and session, or null.
  constructor({ convert, confirm, machineName, key = () => null }) {
    this.convert = convert;
    this.confirm = confirm;
    this.key = key;
    this.machineName = machineName ?? 'the machine';
    this.button = h('button', { type: 'button', class: 'button secondary', onclick: () => this.press() }, 'Convert to headless');
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', { hidden: true }, this.button, this.status);
  }
  update({ offered, held }) {
    this.#bind();
    this.#offered = !!offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.#draw();
  }
  get pressable() {
    return this.#offered && !this.#gone.signal.aborted && !this.#pending && !(this.#key !== null && converting.has(this.#key))
      && !this.#held?.text && !this.#held?.updating && !this.#held?.offline;
  }
  destroy() {
    this.#gone.abort();
    if (this.#key !== null && shown.get(this.#key) === this) { shown.delete(this.#key); }
    this.#draw();
  }
  #bind() {
    const key = this.key() ?? null;
    if (key === null || key === this.#key || this.#gone.signal.aborted) { return; }
    if (this.#key !== null && shown.get(this.#key) === this) { shown.delete(this.#key); }
    this.#key = key;
    shown.set(key, this);
    const kept = outcomes.get(key);
    // A session with nothing said shows nothing: never what was said for the one the card showed before.
    if (kept) { this.#show(kept.text, kept.tone); } else { delete this.status.dataset.tone; this.status.textContent = ''; }
  }
  #draw() { this.button.disabled = !this.pressable; }
  #show(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  // Said under the key the press was for: the card may have been rebound to another session meanwhile.
  #say(text, tone, key = this.#key) {
    if (key === null) { this.#show(text, tone); return; }
    outcomes.delete(key);
    outcomes.set(key, { text, tone });
    if (outcomes.size > MAX_KEPT) { outcomes.delete(outcomes.keys().next().value); }
    const view = shown.get(key);
    (view ?? (key === this.#key ? this : null))?.#show(text, tone);
    if (view && view !== this) { view.#draw(); }
  }
  async press() {
    this.#bind();
    if (!this.pressable) { return; }
    const key = this.#key;
    this.#pending = true;
    if (key !== null) { converting.add(key); }
    this.#draw();
    try {
      if (!await this.confirm(this.#gone.signal) || this.#gone.signal.aborted) { this.#say('Not converted.', 'ok', key); return; }
      // The sheet named one session; convert() acts on whichever the card holds now, so refuse if that changed.
      if ((this.key() ?? null) !== key || this.#key !== key) { this.#say('Not converted: the card moved to another session; open it again.', 'warn', key); return; }
      this.#say(`Converting on ${this.machineName}...`, 'progress', key);
      const result = await this.convert();
      const reason = typeof result?.reason === 'string' ? headlessReason(result.reason) : null;
      if (result?.outcome === 'converted') { this.#say(`Converted to headless on ${this.machineName}.`, 'ok', key); }
      else { this.#say(`Not converted: ${reason ?? 'the machine refused'}.`, 'warn', key); }
    } catch (error) {
      const why = error?.reason ?? error?.message ?? 'the connection failed';
      const lost = error?.fromHost === false; // no answer came back, so the console may have gone
      this.#say(lost ? `Not confirmed: ${why}; look at the session on ${this.machineName}.` : `Not converted: ${why}.`, lost ? 'warn' : 'bad', key);
    } finally {
      this.#pending = false;
      if (key !== null) { converting.delete(key); shown.get(key)?.#draw(); }
      this.#draw();
    }
  }
}
