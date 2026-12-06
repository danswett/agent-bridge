// A session's Inbox, in its Details (#5891): the messages queued for it on the machine, each with
// its sender, age and state, read with inbox.person show; and Spill to a file and Purge, the
// person's own actions there (#5868), each sent only after a confirmation. Senders are text.
import { h } from './dom.js';
import { holdOf } from './hold.js';
import { openSheet } from './sheet.js';
import { ago } from './time.js';
import { describeInbox, parseInbox } from '../inbox.js';

const ASK = {
  spill: ['Spill to a file?', (m) => `This session's unread and expired messages are written to a private file on ${m}, up to 8 MiB; the file counts any left out.`, 'Spill'],
  purge: ['Purge this inbox?', (m) => `Messages still queued for this session are deleted on ${m}, never delivered; any being delivered now are skipped.`, 'Purge'],
};

// Resolves true when the person confirms the action in an alert, false when they cancel it or
// signal aborts (the session went).
export function confirmInbox(verb, machineName, signal) {
  const [title, words, action] = ASK[verb];
  return new Promise((resolve) => {
    let yes = false;
    const go = h('button', { type: 'button', class: 'button primary', onclick: () => { yes = true; sheet.close(); } }, action);
    const quit = () => sheet.close();
    const sheet = openSheet({ title, kind: 'alert', content: h('p', null, words(machineName)), footer: go,
      onClose: () => { signal?.removeEventListener('abort', quit); resolve(yes); } });
    signal?.addEventListener('abort', quit, { once: true });
  });
}

export class SessionInbox {
  #pending = false;
  #asking = false;
  #offered = false;
  #held = null;
  #gone = new AbortController();
  // ask(verb): the machine's { text } or { refused }. confirm(verb, signal): whether the person said yes.
  constructor({ ask, confirm, machineName, now = () => Date.now() }) {
    this.ask = ask;
    this.confirm = confirm;
    this.machineName = machineName ?? 'the machine';
    this.now = now;
    const button = (label, onclick) => h('button', { type: 'button', class: 'button secondary', onclick }, label);
    this.buttons = [button('Show inbox', () => this.show()), button('Spill to a file', () => this.act('spill')), button('Purge', () => this.act('purge'))];
    this.list = h('ul', { class: 'inbox-list', 'aria-label': 'Inbox' });
    this.status = h('p', { class: 'answer-status', role: 'status', 'aria-live': 'polite' });
    this.element = h('div', { class: 'session-inbox', hidden: true }, h('div', { class: 'inbox-actions' }, this.buttons), this.list, this.status);
  }
  update({ offered, held }) {
    this.#offered = !!offered;
    this.#held = holdOf(held);
    this.element.hidden = !offered;
    this.#draw();
  }
  get pressable() { return this.#offered && !this.#gone.signal.aborted && !this.#pending && !this.#asking && !this.#held?.text && !this.#held?.updating && !this.#held?.offline; }
  // The session went: an open confirmation closes as a cancel, and nothing more is sent.
  destroy() { this.#gone.abort(); }
  #draw() { for (const b of this.buttons) { b.disabled = !this.pressable; } }
  #say(text, tone) { this.status.dataset.tone = tone; this.status.textContent = text; }
  // fail(why, lost): what to say when the machine gave no usable answer; lost when no answer came
  // back (HostError fromHost false), so what was sent may still have been done.
  async #run(verb, then, fail = (why) => this.#say(`Not done: ${why}.`, 'bad')) {
    if (!this.pressable) { return; }
    this.#pending = true;
    this.#draw();
    this.#say(`Asking ${this.machineName}...`, 'progress');
    try { then(await this.ask(verb), fail); } catch (error) { fail(error?.reason ?? error?.message ?? 'the connection failed', error?.fromHost === false); }
    finally { this.#pending = false; this.#draw(); }
  }
  // after: what a purge just said, kept ahead of the refreshed listing, or of why it was not read.
  show(after = null) {
    const fail = after ? (why) => this.#say(`${after.text} The list was not read again (${why}), so it may be out of date.`, 'warn') : undefined;
        if (after && !this.pressable) { fail(`${this.machineName} could not be asked now`); return Promise.resolve(); }
    return this.#run('show', (reply, failed) => {
      const { messages, truncated, known } = parseInbox(reply?.text);
      if (reply?.refused || !known) { failed(describeInbox('show', reply).text.replace(/^Not done: (.*)\.$/, '$1')); return; }
      this.list.replaceChildren(...messages.map((m) => h('li', { dataset: { state: m.state } },
        h('span', { class: 'inbox-sender' }, m.sender), ` ${m.state} \u00b7 ${m.cls} \u00b7 ${ago(m.at, this.now())}`)));
      const listed = `${messages.length ? `${messages.length} listed on ${this.machineName}.` : 'No messages.'}${truncated ? " The list was cut at the machine's reply cap." : ''}`;
      this.#say(after ? `${after.text} ${listed}` : listed, after?.tone ?? 'ok');
    }, fail);
  }
  async act(verb) {
    if (!this.pressable) { return; }
    // One confirmation at a time: the buttons wait while it is open.
    this.#asking = true;
    this.#draw();
    let yes = false;
    try { yes = await this.confirm(verb, this.#gone.signal); } finally { this.#asking = false; this.#draw(); }
    if (!yes) { return; }
    let said = null;
    const say = (next) => { said = next; this.#say(said.text, said.tone); };
    const maybe = verb === 'purge' ? 'messages may have been purged' : 'a spill file may have been written';
    await this.#run(verb, (reply) => say(describeInbox(verb, reply, this.machineName)),
      (why, lost) => say(lost ? { text: `Not confirmed: ${why}; ${maybe} on ${this.machineName}.`, tone: 'warn' } : { text: `Not done: ${why}.`, tone: 'bad' }));
    // Purge drops only what is still queued and not being delivered, so the list is read again.
    if (verb === 'purge' && said && said.tone !== 'bad') { await this.show(said); }
  }
}
