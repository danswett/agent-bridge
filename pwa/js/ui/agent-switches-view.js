// "Agents on every host" on the Fleet page (agent-switches.js): the switches, the Chief's role and one
// button that sets them on every online machine, then each machine's own answer. The form remembers
// what was last set on this device, so the next tap sends the same unless the person changes it.
import { h } from './dom.js';
import { MAX_ROLES, switchLine } from '../agent-switches.js';

// -2 (Dec 16): a form saved before the idle end defaulted on holds endWhenIdle false, which every later press would state on each
// host. It is read once from the old key with only that choice dropped; every other saved choice is kept.
const KEY = 'agent-switches-2';
const OLD_KEY = 'agent-switches';
const SWITCHES = [
  ['enabled', 'Agents on', 'agents.enabled'],
  ['launch', 'Agents may launch sessions', 'agents.launch.enabled'],
  ['allowAllLaunch', 'Allow-all launches', 'the allowAllLaunch opt-in'],
  ['endWhenIdle', 'End launched sessions when idle', 'agents.endWhenIdle.enabled'],
];
const DEFAULTS = { enabled: true, launch: true, allowAllLaunch: true, endWhenIdle: true, chiefRole: 'chief', roles: '' };

function read(storage, key) {
  try {
    const saved = JSON.parse(storage?.getItem(key) ?? 'null');
    return saved && typeof saved === 'object' && !Array.isArray(saved) ? saved : null;
  } catch { return null; }
}

export function remembered(storage) {
  const saved = read(storage, KEY);
  if (saved) { return { ...DEFAULTS, ...saved }; }
  const { endWhenIdle: _dropped, ...old } = read(storage, OLD_KEY) ?? {};
  return { ...DEFAULTS, ...old };
}

export function mountAgentSwitches(root, control, { storage = globalThis.localStorage, onPresence = null } = {}) {
  if (!root) { return () => {}; }
  const values = remembered(storage);
  const boxes = SWITCHES.map(([name, label, key]) => {
    const box = h('input', { type: 'checkbox', id: `agent-switch-${name}`, checked: values[name] === true });
    return { name, box, el: h('label', { class: 'agent-switch', for: `agent-switch-${name}`, title: key }, box, ' ', label) };
  });
  const role = h('input', { type: 'text', id: 'agent-switch-chief', class: 'agent-switch-role', value: values.chiefRole ?? '', maxlength: 64, autocomplete: 'off', spellcheck: 'false' });
  // The whole fleet.roles catalog as JSON; empty leaves each host's as it is.
  const roles = h('textarea', { id: 'agent-switch-roles', class: 'agent-switch-roles', rows: 6, maxlength: MAX_ROLES, autocomplete: 'off', spellcheck: 'false' }, values.roles ?? '');
  const error = h('p', { class: 'agent-switches-error', role: 'alert', hidden: true });
  const button = h('button', { type: 'submit', class: 'button primary small agent-switches-set' }, 'Set on every host');
  const results = h('ul', { class: 'agent-switches-results', 'aria-live': 'polite' });
  const form = h('form', { class: 'agent-switches-form' },
    h('div', { class: 'agent-switches-boxes' }, boxes.map((b) => b.el)),
    h('label', { class: 'agent-switch-role-label', for: 'agent-switch-chief' }, 'Chief role (empty: none)'), role,
    h('label', { class: 'agent-switch-role-label', for: 'agent-switch-roles' }, 'Role catalog, JSON (empty: leave it as it is on each host)'), roles,
    button, error);
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    const next = { ...Object.fromEntries(boxes.map((b) => [b.name, b.box.checked])), chiefRole: role.value.trim(), roles: roles.value.trim() };
    error.hidden = true;
    void control.setEverywhere(next).then(() => {
      try { storage?.setItem(KEY, JSON.stringify(next)); } catch { /* not kept: the form still says it */ }
    }).catch((err) => { error.textContent = err?.message ?? String(err); error.hidden = false; });
  });
  root.replaceChildren(
    h('h3', { id: 'agent-switches-h', class: 'agent-switches-title' }, 'Agents on every host'),
    h('p', { class: 'note' }, 'Sets these on every machine online now. A machine with agents.restrictions on keeps its own.'),
    form, results);
  const draw = () => {
    const online = control.targets().length;
    button.disabled = control.pressing || online === 0;
    button.textContent = control.pressing ? 'Setting\u2026' : online === 0 ? 'No machine online' : `Set on every host (${online})`;
    results.replaceChildren(...control.rows().map((r) => h('li', { class: 'agent-switches-row', dataset: { outcome: r.error ? 'failed' : r.result?.outcome ?? 'sending' } },
      h('strong', null, r.name), ' ', switchLine(r))));
  };
  draw();
  root.hidden = false;
  onPresence?.(draw);
  return control.onChange(draw);
}
