import { h } from './dom.js';
import { holdOf } from './hold.js';

export class SessionWindow {
  #pending = false;
  #offered = false;
  #held = null;
  #disposed = false;
  constructor({ show, machineName }) {
    this.show = show;
    this.machineName = machineName ?? 'the host machine';
    this.button = h('button', { type: 'button', class: 'button secondary', onclick: () => this.press() }, 'Show window');
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', null, this.button, this.status);
  }
  update({ offered, held }) {
    this.#offered = offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.#draw();
  }
  get pressable() { return !this.#disposed && this.#offered && !this.#pending && !this.#held?.text && !this.#held?.updating && !this.#held?.offline; }
  #draw() { this.button.disabled = !this.pressable; }
  async press() {
    if (this.#pending) { return; }
    if (!this.pressable) { this.status.textContent = this.#held?.text ?? 'Window not shown: the session is not current.'; return; }
    this.#pending = true;
    this.#draw();
    this.status.dataset.tone = 'progress';
    this.status.textContent = `Showing the window on ${this.machineName}...`;
    try {
      const result = await this.show();
      const reason = typeof result?.reason === 'string' ? result.reason : null;
      this.status.dataset.tone = result?.outcome === 'shown' ? reason ? 'warn' : 'ok' : 'bad';
      this.status.textContent = result?.outcome === 'shown' ? reason ?? `Window shown on ${this.machineName}.`
        : `Window not shown: ${reason ?? 'the machine returned no recognised outcome'}.`;
    } catch (error) {
      this.status.dataset.tone = 'bad';
      this.status.textContent = `Window not shown: ${error.message ?? 'the connection failed'}`;
    } finally { this.#pending = false; this.#draw(); }
  }
  destroy() { this.#disposed = true; this.#draw(); }
}
