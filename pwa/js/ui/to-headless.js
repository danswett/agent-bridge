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
  #converted = false;
  #offered = false;
  #held = null;
  #key = null;
  #gone = new AbortController();
  // convert(): the machine's ToHeadlessResult. confirm(signal): whether the person said yes. key(): the machine and session, or null.
  // report(text, tone, speak): the page's notice, which outlives this card: a conversion ends the session's console, and its
  // card goes with it, so the outcome is said there too, and spoken there (speak) only when no card for the session shows it.
  constructor({ convert, confirm, machineName, report = null, key = () => null }) {
    this.convert = convert;
    this.confirm = confirm;
    this.report = report;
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
    return this.#offered && !this.#gone.signal.aborted && !this.#pending && !this.#converted && !(this.#key !== null && converting.has(this.#key))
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
    this.#converted = kept?.converted ?? false;
    if (kept) { this.#show(kept.text, kept.tone); }
  }
  // In flight (here or on another card for the session) or converted, the button keeps focus (ui.md A4): aria-disabled, never
  // disabled, so the confirmation sheet can give focus back to it. A press does nothing meanwhile. Once the action itself is
  // unavailable (no longer offered, or the card is gone), the button is natively disabled whatever the conversion state.
  #draw() {
    const busy = this.#pending || (this.#key !== null && converting.has(this.#key));
    const unavailable = !this.#offered || this.#gone.signal.aborted;
    const kept = !unavailable && (busy || this.#converted);
    this.button.disabled = !kept && !this.pressable;
    if (kept) { this.button.setAttribute('aria-disabled', 'true'); } else { this.button.removeAttribute('aria-disabled'); }
    this.button.setAttribute('aria-busy', String(busy));
  }
  #show(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  // Says text under the key the press was for (the card may have been rebound to another session meanwhile), on the live card
  // for that session (this one, or the one that replaced it); returns whether a live card shows it.
  #say(text, tone, key = this.#key, converted = false) {
    if (key !== null) {
      outcomes.delete(key);
      outcomes.set(key, { text, tone, converted });
      if (outcomes.size > MAX_KEPT) { outcomes.delete(outcomes.keys().next().value); }
    }
    const view = (key === null ? null : shown.get(key)) ?? (key === this.#key ? this : null);
    if (!view) { return false; }
    const live = !view.#gone.signal.aborted;
    view.#show(live ? text : '', tone);
    view.#converted = converted;
    if (view !== this) { view.#draw(); }
    return live;
  }
  #end(text, tone, key, converted = false) {
    const live = this.#say(text, tone, key, converted);
    this.report?.(text, tone, !live);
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
      // Kept under the session asked about, not reported: nothing was sent, and the page's notice names the last session converted.
      if ((this.key() ?? null) !== key || this.#key !== key) { this.#say('Not converted: the card moved to another session; open it again.', 'warn', key); return; }
      this.#say(`Converting on ${this.machineName}...`, 'progress', key);
      const result = await this.convert();
      const reason = typeof result?.reason === 'string' ? headlessReason(result.reason) : null;
      if (result?.outcome === 'converted') { this.#end(`Converted to headless on ${this.machineName}.`, 'ok', key, true); }
      else { this.#end(`Not converted on ${this.machineName}: ${reason ?? 'the machine refused'}.`, 'warn', key); }
    } catch (error) {
      const why = error?.reason ?? error?.message ?? 'the connection failed';
      const lost = error?.fromHost === false; // no answer came back, so the console may have gone
      this.#end(lost ? `Not confirmed: ${why}; look at the session on ${this.machineName}.` : `Not converted on ${this.machineName}: ${why}.`, lost ? 'warn' : 'bad', key);
    } finally {
      this.#pending = false;
      if (key !== null) { converting.delete(key); shown.get(key)?.#draw(); }
      this.#draw();
    }
  }
}
