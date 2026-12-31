// Start a session: agent-ha-bridge's launch card (frontend/agent-bridge-reply-card.js, the
// launch controls), launching or resuming a session on the machine shown (session.launch).
// Shown when the machine says it can (`sessions.launch`). What it offers comes from the
// machine (launch.options), never from here: an agent, workspace or model the machine does not
// list cannot be picked. ../launch-service.js sends each press, and resends it with the same
// request until there is an outcome; once a session has started the panel jumps to its card.
//
// Unlike the card, the prompt has no 255-character limit: it goes whole, up to 16 KiB.
//
// With every machine shown, the panel first asks which one to launch on, as the Windows app's
// launch page does, starting from the one last launched on or picked here.
//
// Where the machine takes sessions from the account's other machines (sessions.transfer), Resume
// also lists the sessions they offer (sessions.transfer.serve), by machine. Picking one brings
// its transcript here as a new session, in the workspace picked here, with a command this device
// signs for the machine it is on (../transfer.js, docs/protocol/v1-transfer.md); the original
// stays where it was.
//
// A launched agent asking whether to trust its folder (launch.trust) is shown here in full: the
// agent, the whole folder path, the repository root it applies to, and the agent's own warning.
// Where the machine allows it, Trust and Quit answer it with a command this device signs for that
// choice (../transfer.js); otherwise it says to answer at the machine, and how to allow it.
import { h } from './dom.js';
import { ago } from './time.js';
import { ASK, ALLOW_ALL, BYPASS, FLEET_NAME, MAX_PROMPT, TRUST, approveRoute, asksBypass, checkLaunch, classifyRefusal, suggestFleetName } from '../launch.js';
import { openSheet } from './sheet.js';
import { LaunchFollow, sameQuestion, samePrompt } from '../launch-follow.js';
import { choiceLabel } from '../launch-machines.js';
import { TUNING, goneNote, recall, remember } from '../launch-memory.js';
import { LINGER_READ_MS, sayAlert } from './receipt.js';

export const RESUMABLE_INCOMPLETE_NOTE = "Some sessions weren't checked in time. Reload choices to try again.";
// Eng R5 (Dec 18): a host that could not read which sessions are running says so; any other reason reads as the deadline note.
export function resumableIncompleteNote(reason) {
  const prefix = 'unreadable: ';
  // Copilot review (#8484): the cause is shown only as a bare type name; one that could carry a path or message is not.
  return typeof reason === 'string' && reason.startsWith(prefix) && /^[A-Za-z_][A-Za-z0-9_]*$/.test(reason.slice(prefix.length))
    ? `Can't check running sessions: ${reason.slice(prefix.length)}. Reload choices to try again.`
    : RESUMABLE_INCOMPLETE_NOTE;
}
const AGENT_DEFAULT = '';

// Whether More options is open: this device's, for every machine (ui.md 6.15 rule 1). Closed the first time.
export const MORE_KEY = 'agent-bridge.app.launchMoreOpen';
const MORE_ROOM = 80;
const storageOrNull = () => { try { return globalThis.localStorage ?? null; } catch { return null; } };

// The choices in More options that differ from the defaults, on one line: too long for it, it ends "· and n more".
export function shortenMore(parts, room = MORE_ROOM) {
  const line = parts.join(' · ');
  if (line.length <= room) { return line; }
  for (let n = parts.length - 1; n >= 1; n--) {
    const cut = `${parts.slice(0, n).join(' · ')} · and ${parts.length - n} more`;
    if (cut.length <= room) { return cut; }
  }
  return `${parts.length} choices differ from the defaults`;
}

// After busy, a launch's line stays this long: the "Try again in a moment" it says is over then (ui.md §7).
export const LAUNCH_BUSY_PAUSE_MS = 2000;

const sentence = (s) => (s && !/[.!?]$/.test(s) ? `${s}.` : s);
const bytes = (s) => new TextEncoder().encode(s).length;

// A launch still on its way: the one thing aria-busy says. A resume refused as held is done, though it
// is drawn in the waiting form (progress), and nothing retries it.
export const launchPending = (entry) => !!entry && (entry.state === 'sending' || entry.state === 'waiting');

const CONSOLE_RETIRED = 'unsupported:console-retired';

// What a launch's progress or outcome says. tone: progress | ok | warn | bad. session: the id of
// the session it started, when known; a start without one has no card to open, so it says where
// to find it.
export function describeLaunch(entry, { machineName, session = entry?.detail?.session, agentLabel, os } = {}) {
  const on = machineName ? ` on ${machineName}` : '';
  const name = machineName || 'The machine';
  switch (entry.state) {
    case 'sending':
      return entry.answer?.transfer
        ? { text: `Bringing the session over and starting it${on}… A long session can take a few minutes.`, tone: 'progress' }
        : { text: `Starting the session${on}… This waits for it to start, up to a minute.`, tone: 'progress' };
    case 'waiting':
      return { text: `Waiting for the connection to the machine${on}. The launch goes as soon as it is back.`, tone: 'progress' };
    case 'failed':
      return { text: `Couldn't send it: ${entry.reason ?? 'the machine said no'}.`, tone: 'bad' };
    default:
      break;
  }
  const d = entry.detail ?? {};
  const how = d.launched?.worktree ? ' in a new worktree' : '';
  switch (entry.outcome) {
    case 'started':
      return { text: d.launched?.transfer ? `Session brought over and started${how}. The original is still on its machine.` : `Session started${how}.${session ? '' : ' Open it from the list.'}`, tone: 'ok' };
    case 'unconfirmed':
      return { text: `Not confirmed whether the session started${how}${entry.reason ? `: ${sentence(entry.reason)}` : '.'} Check ${machineName || 'at the machine'} before launching again.`, tone: 'warn' };
    case 'busy': {
      // A resume the host holds back while its discovery is held (#1064): the waiting form, not a refusal.
      if (entry.answer?.resume && /^Held:/.test(entry.reason ?? '')) { return { text: `${machineName || 'The machine'} is still finding its sessions. Try Launch again in a moment.`, tone: 'progress' }; }
      const reason = entry.reason || 'the machine is busy with another launch';
      const prefix = /^(Busy:|Held:)/.test(reason) ? '' : 'Not launched: ';
      const retry = /try again/i.test(reason) ? '' : ' Try again in a moment.';
      return { text: `${prefix}${sentence(reason)}${retry}`, tone: 'warn' };
    }
    case 'refused': {
      // Chief S54 (Dec 18, owner P1): a resume of a session its keeper still holds, in plain words; a host from before sends the code alone.
      // Copilot review (#8484): a host from before sent the code alone for a stale keeper row or an unreadable store too, so it does not say the session runs.
      if (d.code === CONSOLE_RETIRED || entry.reason === CONSOLE_RETIRED) {
        // Copilot review (#8484): only the reply's own session says it runs, not one the caller passes for the Open button.
        return { text: d.session ? 'This session is still running headless. Open it instead.' : "Couldn't resume this session. If it's still in the session list, open it from there.", tone: 'warn' };
      }
      const r = classifyRefusal(entry.reason, d.code);
      // With the next step, as the form gives it: a refresh that fails after it leaves the old list up.
      const text = r.kind === 'noFolder' ? `Not launched: no approved folder on ${machineName || 'this machine'}. ${sentence(approveRoute(machineName || 'this machine', os).replace(/^./, (c) => c.toUpperCase()))}`
        : r.kind === 'notOffered' ? `Not launched: ${name} doesn't offer ${r.value ?? `that ${r.control}`}.`
        : r.kind === 'off' ? `${name} isn't taking launches: ${sentence(entry.reason || 'launching is off there')}`
        : entry.reason ? `Not launched: ${sentence(entry.reason)}` : `Not launched: ${name} gave no reason. Nothing was started.`;
      return { text, tone: 'bad' };
    }
    default: {
      const agent = agentLabel ?? entry.answer?.agent ?? 'the agent';
      if (d.code === 'executableNotFound') { return { text: `Couldn't start ${agent}: it isn't installed where ${machineName || 'the machine'} looks.`, tone: 'bad' }; }
      return { text: `Couldn't start ${agent}${entry.reason ? `: ${sentence(entry.reason)}` : '. Check at the machine.'}`, tone: 'bad' };
    }
  }
}

// What a folder-trust answer's progress or outcome says. tone: progress | ok | warn | bad.
export function describeTrust(answer, question) {
  const label = question?.label ?? 'The agent';
  switch (answer.state) {
    case 'signing':
    case 'sending':
      return { text: answer.choice === TRUST.trust ? `Trusting the folder and waiting for ${label} to start… This takes up to a minute.` : `Telling ${label} not to trust the folder…`, tone: 'progress' };
    case 'failed':
      return { text: `Couldn't send it: ${sentence(answer.reason ?? 'the machine did not answer')} Nothing was typed if the machine never got it; try again.`, tone: 'bad' };
    default:
      break;
  }
  const r = answer.result ?? {};
  switch (r.outcome) {
    case 'started':
      return { text: `Trusted. ${label} started.`, tone: 'ok' };
    case 'declined':
      return { text: `Not trusted. ${sentence(r.reason ?? `${label} closed; nothing was launched`)}`, tone: 'ok' };
    case 'refused':
      return { text: `Not answered: ${sentence(r.reason ?? 'the machine refused it')}`, tone: 'bad' };
    default:
      return { text: sentence(r.reason ?? 'Not confirmed: answer at the machine.'), tone: 'warn' };
  }
}

// The choices for a model, effort or context: the agent's own default first, then what the
// machine offers, with its configured default among them.
function tuning(values, preferred) {
  const list = [...values];
  if (preferred && !list.includes(preferred)) { list.unshift(preferred); }
  return list;
}

export class LaunchPanel {
  // Which machines shown only for their questions have a folder-trust question waiting, as last
  // seen: the Launch way keeps its dot while any does, whichever machine is picked (#217).
  #asks = new Map();
  // Each such machine not picked whose list was asked for (probe()): when, and a token that a
  // later probe, its being picked or its leaving the picker replaces, so an older answer
  // arriving late never overwrites what was seen since.
  #probes = new Map();
  #probeSeq = 0;
  // Those machines, as last handed in (probeOthers()): [{ hostId, load }]; and the timer that
  // reads them again while the page is in the foreground, as a question can begin or end there
  // with nothing else on this page changing.
  #others = [];
  // Whether the picker offers a machine to pick other than the one shown.
  #reach = false;
  #probeTimer = null;
  #probeVisibility = null;
  #target = null;
  #options = null;
  // Each agent's own Headless tick: Copilot's ticked by default (owner decision, Dec 15: headless by default); Codex's an explicit choice.
  #headlessFor = { copilot: true, codex: false };
  // When #options was read from its machine (ms), for the age shown beside them.
  #optionsAt = 0;
  // Sessions the account's other machines offer: [{ hostId, machineName, key, resumable }].
  #remote = [];
  // The other machines that did not answer for their sessions, [{ hostId, machineName }]: said so under Resume rather than left looking like none.
  #unlisted = [];
  // Each ask of the other machines is numbered: an answer for a machine is used only if no ask of every machine (#remoteAll) or of
  // that machine alone (#remoteOne) was made since, and another machine picked starts them all over.
  #remoteAsks = 0;
  #remoteAll = 0;
  #remoteOne = new Map();
  #loading = null;
  // Waiting for the choices asked for last to be drawn (#settled): told when the newest ask ends,
  // never held up by one it superseded.
  #drawnWaits = [];
  #error = null;
  #unwatch = null;
  #jumped = null;
  #open = false;
  #signing = false;
  // Counts changes of the machine picked, which presence updates for the same one do not.
  #selection = 0;
  // Folder-trust answers pressed here, by machine and then question id: { hostId, question,
  // choice, state, data, result, reason, trust }. Kept across machines picked, so a signed answer
  // whose response was lost can still be resent, and one that may have typed is never offered
  // again. A question answered stays shown, with its outcome, after the machine stops listing it.
  #trustAnswers = new Map();

  // root: the #launch section, on a page of its own (#/launch): open while that page shows.
  // service: a LaunchService. jump(sessionId, hostId): shows a session's card, true once it is
  // on screen. pick(hostId): another machine was picked. launched(hostId): Launch was pressed
  // for that machine. waiting(on): whether a folder-trust question waits on a machine that takes
  // no launches now, the only thing that brings the page to mind while it isn't open.
  // sessions(hostId): the ids of the sessions that machine lists now; session(hostId, id): one of
  // them, or null. Each session registered or changed is handed in (sessionSeen).
  // Fleet name (ui.md 6.15 rule 5): whether the person has typed in the box since it was last suggested, and the names this page
  // launched sessions with, not suggested again though their sessions may not be listed yet.
  #nameEdited = false;
  #launchedNames = new Set();
  // Launches started unnamed on a machine not shown, each handled once (the service reports an entry many times).
  #heldUnnamed = new Set();

  // titles: every machine's listed live sessions' titles (a session launched with a fleet name is listed under it).
  constructor(root, { service, jump = () => false, pick = () => {}, launched = () => {}, waiting = () => {}, sessions = () => [], session = () => null, titles = () => [], storage = storageOrNull() }) {
    Object.assign(this, { root, service, jump, pick, launched, waiting, sessions, session, titles, storage });
    // The busy listed again once it can have ended, and a launch reported unconfirmed followed
    // until its session registers (../launch-follow.js, #896).
    this.#follow = new LaunchFollow({
      showing: (hostId) => this.#open && this.#target?.hostId === hostId,
      relist: () => this.refresh(),
      loads: () => this.#loads,
      started: (hostId, late) => this.#startedLate(hostId, late),
      signal: this.#alive.signal,
    });
    // Every machine's: one launched on and then left is still followed.
    service.onAny?.((entry) => {
      this.#follow.follow(entry?.hostId, entry, (id) => !!this.session(entry?.hostId, id), (id) => this.session(entry?.hostId, id));
      this.#heldName(entry);
    });
    this.#build();
  }

  #follow;
  // Aborted with the account (clear()): the page's listeners the follow added go with it.
  #alive = new AbortController();
  // The jump to a session's card still waiting for it to arrive (#jumpTo).
  #jumpTimer = null;
  #jumpVisibility = null;
  // By machine, the launch shown as started since its unconfirmed outcome: { request, session },
  // its session's id when it is known: the one its outcome named, or a Trust answered here started.
  #lateStarted = new Map();
  // The form's own complaint about what is picked (#press): { text, tone }. It stays until a setting
  // changes, not until the machine's next list redraws the panel (ui.md §7).
  #localLine = null;
  // Copilot review (#8484), as the app's: the session a resume asked for, from the press (Reload choices may drop it before the
  // refusal comes) or as a refusal named it, and whether a list has lost it since. Resume is then left unpicked, not quietly New
  // session with the first message still there, until the person picks again. A resume that started has left the list for that reason.
  #refusedResume = null;
  #resumeGone = false;
  // Each failure said on the alert line, by its launch attempt or its press of Launch: shown again (another machine picked and back,
  // a local error cleared), it is not said again. By machine, the key of its current launch said, kept until that launch is replaced;
  // and the press whose complaint was said last.
  #localSeq = 0;
  #saidLocal = 0;
  #saidLaunch = new Map();
  // The launch request whose "Try again in a moment" has been timed, and the one whose line is over.
  #busyFor = null;
  #busyEnded = null;
  // By machine, the refused request whose "doesn't offer" a pick of another value put away: one
  // machine's correction never brings back another's.
  #dismissed = new Map();
  #busyTimer = null;
  // Folder-trust questions the machine stopped listing, by machine and id: when the neutral line
  // saying so began, which is kept LINGER_READ_MS (#trustQuestions).
  #trustGoneAt = new Map();
  #trustGoneTimer = null;

  // A session registered or changed on a machine shown.
  sessionSeen(hostId, session) { this.#follow.session(hostId, session); }

  // Any machine's listed sessions changed: the typed fleet name may be taken now, or free again.
  rosterChanged() { if (this.#options) { this.#drawNameError(); } }

  // Everything tied to the signed-in account goes with it.
  clear() {
    clearTimeout(this.#busyTimer);
    clearTimeout(this.#trustGoneTimer);
    this.#busyTimer = null;
    this.#busyFor = null;
    this.#busyEnded = null;
    this.#trustGoneTimer = null;
    this.#trustGoneDue = 0;
    this.#trustGoneAt.clear();
    this.#localLine = null;
    this.#follow.clear();
    this.#alive.abort();
    this.#cancelJump();
    this.#stopProbes();
    this.#lateStarted.clear();
  }

  #build() {
    const e = this.els = {};
    e.body = this.root.querySelector('.launch-body');
    // A note at a control is its description, not part of its name (ui.md 6.15 rule 9): the label names the control alone.
    const field = (label, control, hint = null) => {
      control.id = `launch-field-${control.name}`;
      if (hint) {
        hint.id ||= `${control.id}-note`;
        control.setAttribute('aria-describedby', hint.id);
      }
      return h('div', { class: 'launch-field' }, h('label', { class: 'launch-label', for: control.id }, label), control, hint);
    };
    e.machine = h('select', { name: 'machine', class: 'text-input', onchange: () => this.pick(e.machine.value) });
    e.machineField = h('label', { class: 'launch-field launch-machine', hidden: true }, h('span', { class: 'launch-label' }, 'Machine'), e.machine);
    e.resume = h('select', { name: 'resume', onchange: () => this.#draw() });
    e.agent = h('select', { name: 'agent', onchange: () => this.#draw() });
    e.workspace = h('select', { name: 'workspace', onchange: () => { this.#drawHeadless(); this.#suggestName(); } });
    e.profile = h('select', { name: 'profile' });
    e.model = h('select', { name: 'model' });
    e.effort = h('select', { name: 'effort' });
    e.context = h('select', { name: 'context' });
    e.permissions = h('select', { name: 'permissions', onchange: () => this.#drawHeadless() },
      h('option', { value: ASK }, 'Ask permission'),
      h('option', { value: ALLOW_ALL }, 'Allow all'));
    // The Headless tick (session-adoption.md section 4), as the desktop Launch form has it: no console, its input its inbox. It reads the
    // agent picked, each keeping its own (#headlessFor).
    e.headless = h('input', { type: 'checkbox', name: 'headless', onchange: () => { this.#headlessFor[e.agent.value] = e.headless.checked; this.#drawHeadless(); } });
    // Plan mode (owner, Dec 16): an explicit choice for each launch, never a default.
    e.plan = h('input', { type: 'checkbox', name: 'plan' });
    // L1b: beside a ticked Copilot Headless tick while the machine says the person's agents.headless.forms is off.
    e.formsOff = h('p', { class: 'note launch-forms-off', hidden: true }, "Agent forms are off on this machine: a headless session's forms are cancelled.");
    e.prompt = h('textarea', { name: 'prompt', rows: 4, placeholder: 'What should the session do first? (optional)', oninput: () => this.#drawCount() });
    e.count = h('span', { class: 'launch-count note', 'aria-live': 'polite' });
    // The name agents find a new session by (fleet tools, messaging): a headless session has no other. Blank sends none.
    e.fleetName = h('input', { type: 'text', name: 'fleetName', maxlength: 64, autocomplete: 'off', placeholder: 'Optional. The name agents find this session by',
      oninput: () => { this.#nameEdited = true; this.#drawNameError(); } });
    e.nameError = h('span', { class: 'note warn launch-name-error', id: 'launch-fleet-name-error', hidden: true });
    for (const c of [e.resume, e.agent, e.workspace, e.profile, e.model, e.effort, e.context, e.permissions, e.prompt, e.fleetName]) { c.classList.add('text-input'); }
    // A remembered choice no longer offered, said once at its control (ui.md 6.15 rule 4).
    e.gone = Object.fromEntries(['agent', 'workspace', ...TUNING].map((k) => [k, h('span', { class: 'note launch-gone', hidden: true })]));
    e.fields = {
      resume: field('Resume', e.resume),
      agent: field('Agent', e.agent, e.gone.agent),
      workspace: field('Workspace', e.workspace, e.gone.workspace),
      profile: field('Profile', e.profile, e.gone.profile),
      model: field('Model', e.model, e.gone.model),
      effort: field('Effort', e.effort, e.gone.effort),
      context: field('Context', e.context, e.gone.context),
      permissions: field('Permissions', e.permissions),
      headless: h('label', { class: 'check launch-headless', hidden: true }, e.headless, ' Headless (no console: messages go to its inbox)'),
      headlessNeeds: h('p', { class: 'note launch-headless-needs', hidden: true }, 'Headless needs Allow all: a headless session cannot answer permission prompts, so with Ask it starts in a console.'),
      plan: h('label', { class: 'check launch-plan', hidden: true }, e.plan, ' Plan mode (Codex plans before it acts)'),
      prompt: field('First message', e.prompt, e.count),
      fleetName: field('Fleet name', e.fleetName, e.nameError),
    };
    e.note = h('p', { class: 'note launch-note', role: 'status' });
    e.busy = h('p', { class: 'note warn launch-busy', role: 'status', hidden: true });
    // How old the choices shown are, and why they could not be renewed. Not a live region: it is rewritten only when a draw finds its words changed.
    e.age = h('p', { class: 'note launch-age', hidden: true });
    e.trust = h('div', { class: 'launch-trust', hidden: true });
    e.incomplete = h('p', { class: 'note launch-incomplete', hidden: true }, RESUMABLE_INCOMPLETE_NOTE);
    e.unlisted = h('p', { class: 'note launch-unlisted', hidden: true });
    // The short form (ui.md 6.15 rule 1): the rest is in More options, and what in it differs from the defaults is named beside it while
    // it is closed. Resume a session opens it at Resume.
    e.resumeLink = h('button', { type: 'button', class: 'launch-resume-link', onclick: () => this.#resumeASession() }, 'Resume a session');
    e.moreSummary = h('span', { class: 'launch-more-summary note', hidden: true });
    e.moreDescription = h('span', { id: 'launch-more-description', hidden: true });
    e.more = h('details', { class: 'launch-more', ontoggle: () => this.#moreToggled() },
      h('summary', { 'aria-describedby': 'launch-more-description' }, h('span', { class: 'launch-more-title' }, 'More options'), e.moreSummary),
      e.moreDescription,
      h('div', { class: 'launch-more-body' },
        ['resume', 'profile', 'model', 'effort', 'context', 'permissions', 'headless', 'headlessNeeds', 'plan'].flatMap((name) => name === 'resume' ? [e.fields.resume, e.incomplete, e.unlisted] : name === 'headless' ? [e.fields.headless, e.formsOff] : [e.fields[name]])));
    e.more.open = this.#readMoreOpen();
    e.form = h('form', { class: 'launch-form', novalidate: true, onsubmit: (ev) => { ev.preventDefault(); this.#press(); } },
      e.fields.agent, e.fields.workspace, e.resumeLink, e.fields.prompt, e.fields.fleetName, e.more,
      h('div', { class: 'row' },
        e.launch = h('button', { type: 'submit', class: 'button launch-button' }, 'Launch'),
        e.resend = h('button', { type: 'button', class: 'button secondary resend', hidden: true, onclick: () => this.#resend() }, 'Try again')));
    // Beside the outcome, not in the form: an outcome can come while the form is hidden, its choices not in yet (Copilot review, #8484).
    e.open = h('button', { type: 'button', class: 'button secondary launch-open', hidden: true, onclick: () => this.#openSession(true) }, 'Open session');
    e.reload = h('button', { type: 'button', class: 'button secondary launch-reload', hidden: true, onclick: () => this.refresh() }, 'Reload choices');
    // The form's own complaint is about what was picked: a change of a setting ends it.
    for (const type of ['change', 'input']) { e.form.addEventListener(type, (ev) => { this.#settingChanged(ev); this.#drawMore(); }); }
    // Only a person's pick fires change: what a draw puts in place is never remembered.
    e.form.addEventListener('change', (ev) => this.#remember(ev.target));
    e.status = h('p', { class: 'answer-status launch-status', role: 'status', 'aria-live': 'polite' });
    e.body.replaceChildren(e.machineField, e.note, e.age, e.busy, e.trust, e.form, e.status, h('div', { class: 'row' }, e.open, e.reload));
  }

  get open() { return this.#open; }

  get hostId() { return this.#target?.hostId ?? null; }
  // Whether the machine shown is shown read-only (it takes no launches now), and why.
  get inspectOnly() { return !!this.#target?.inspectOnly; }
  get readOnly() { return this.#target?.readOnly ?? null; }

  setOpen(open) {
    const opening = open && !this.#open;
    this.#open = open;
    this.els.body.hidden = !open;
    // Listed again only while it shows: opening it lists it anyway.
    if (!open) { this.#follow.stop(); this.#cancelJump(); }
    // Every time it opens: a workspace approved, a session ended, or a folder-trust question
    // begun at the machine since. The form is already on screen from the cache; this only
    // renews it, so nothing waits on it. Even when its host announces changes (#7707): PATH, git,
    // folders and profiles change with no notice, so it is asked whether the answer kept changed,
    // which an unchanged answer says in a few bytes (#7697 H2). Only when it opens: a machine picked while it shows draws its
    // current choices without asking (#7710, Copilot r5094629316); the other machines' sessions are asked again either way.
    if (open && this.#target && !this.#loading) {
      if (!opening && this.#current()) { this.#askRemotes(this.#target); } else { this.refresh({ join: true }); }
    }
  }

  // The machine said what it can launch changed (launch.options.changed, #7707): asked again at
  // once while its choices show or are being asked for, superseding an ask already on its way;
  // otherwise when they next show.
  noticed(hostId) {
    if (this.#another(hostId)) { this.#askRemotes(this.#target, { only: hostId }); return; }
    if ((this.#open || this.#loading) && this.#target?.hostId === hostId && !this.#target.held) { this.refresh(); }
  }

  // One of the other machines, whose sessions show under Resume now: what it offers is asked again on its own (#7708), never this
  // machine's choices with it.
  #another(hostId) {
    return this.#open && !!this.#target?.transfers && this.#target.hostId !== hostId;
  }

  // What shows is the machine's kept answer, and its host has said nothing changed since (#7707).
  // Not an answer to an ask the cache dropped, which may be older than the one kept.
  #current() {
    return !!this.#options && !!this.#target?.current?.() && this.#target.cached?.()?.options === this.#options;
  }

  // The machines to launch on, always shown, one too (ui.md §6.15 rule 2): [{ hostId, name, why,
  // disabled }] (../launch-machines.js), or null; picked: the one whose choices are shown
  // (setTarget), kept when it goes away. Outside the form, so another can be picked while one's
  // choices are still coming, or could not be had.
  setMachines(list, picked) {
    const e = this.els;
    const choices = list ?? [];
    e.machineField.hidden = choices.length === 0;
    const key = JSON.stringify(choices.map((m) => [m.hostId, m.name, m.why ?? null, !!m.disabled]));
    if (e.machine.dataset.list !== key) {
      e.machine.replaceChildren(...choices.map((m) => h('option', { value: m.hostId, disabled: !!m.disabled }, choiceLabel(m))));
      e.machine.dataset.list = key;
    }
    if (choices.length) { e.machine.value = picked ?? ''; }
    this.#reach = choices.some((m) => !m.disabled && m.hostId !== picked);
    // A machine no longer offered has nothing waiting here.
    const offered = new Set((list ?? []).map((m) => m.hostId));
    // Nor a reading of it still on its way, which may have nothing in #asks yet.
    for (const id of new Set([...this.#asks.keys(), ...this.#probes.keys()])) { if (!offered.has(id) && id !== picked) { this.#asks.delete(id); this.#probes.delete(id); } }
    this.#others = this.#others.filter((o) => offered.has(o.hostId) && o.hostId !== picked);
  }

  // The machine shown, or null when it can't launch: { hostId, machineName, load, transfers,
  // trust } where load() is launch.options from it, and transfers, when it takes sessions from
  // the account's other machines, is { remotes(), sign(remote, session) }: what they offer, and a
  // signed command for one (../transfer.js). trust, when it takes launch.trust.answer, is
  // { sign(question, choice), answer(data) }: a command this device signs for that choice on that
  // machine, and launch.trust.answer sent with it. inspectOnly: the machine does not take
  // launches now (read-only, or agent-ha-bridge runs there), but a folder-trust question waiting
  // on it is still shown, read-only, with why; readOnly says why when it is known. The panel
  // shows only when there is such a question. held: why nothing can be sent to the machine now (its
  // channel is down, or its list not yet current, #269), or null: Launch and Try again are off.
  setTarget(target) {
    const same = target && this.#target && target.hostId === this.#target.hostId;
    if (same) {
      const was = !!this.#target.inspectOnly;
      this.#target = target;
      this.#title();
      this.#draw();
      // Read-only begun or ended: what the machine says about its questions (answerable, why
      // not) has changed, so it is asked again, superseding any answer still on its way.
      if (!!target.inspectOnly !== was) { this.refresh(); }
      // A machine shown only for its questions, with none shown, is asked again on its next
      // update: at once when its list could not be read, else at most every so often. Nothing
      // else would ask: with no question the panel is hidden, and its Reload with it, and a
      // question can begin there at any time (a launch at its terminal).
      else if (target.inspectOnly && !this.#loading && this.#trustQuestions().length === 0
        && ((this.#error && !this.#options) || Date.now() - this.#askedAt >= LaunchPanel.recheckMs)) { this.refresh(); }
      return;
    }
    this.#unwatch?.();
    this.#unwatch = null;
    this.#follow.stop();
    this.#cancelJump();
    this.#selection++;
    this.#localLine = null;
    this.#refusedResume = null;
    this.#resumeGone = false;
    this.#target = target;
    // What the machine last said, kept from a background ask: shown at once, with its age.
    // A machine held (#269) when picked shows its held note, not a form: its choices are asked
    // for once it is current again, as before the cache.
    const cached = target?.held ? null : target?.cached?.() ?? null;
    this.#options = cached?.options ?? null;
    this.#optionsAt = cached?.options ? cached.at : 0;
    this.#remote = [];
    this.#unlisted = [];
    this.#remoteAll = ++this.#remoteAsks;
    this.#remoteOne.clear();
    this.#error = cached?.error ?? null;
    this.#loading = null;
    this.#settleDrawnWaits();
    // The last machine's questions go at once: their buttons must never act on this one.
    this.els.trust.replaceChildren();
    this.els.trust.hidden = true;
    // Another machine's choices: nothing picked on the last one carries over but the prompt.
    for (const s of this.els.form.querySelectorAll('select')) { delete s.dataset.scope; }
    for (const n of Object.values(this.els.gone)) { LaunchPanel.#gone(n, ''); }
    // With no machine able to launch, the machines listed stay in view, each with its reason (#7949).
    this.root.hidden = !target && this.els.machineField.hidden;
    if (!target) { this.#asks.clear(); this.#probes.clear(); this.#stopProbes(); this.#none(); return; }
    // Picked: its own list says from now on, and a probe of it still on its way is stale.
    this.#probes.delete(target.hostId);
    this.#others = this.#others.filter((o) => o.hostId !== target.hostId);
    this.#unwatch = this.service.watch(target.hostId, (entry) => this.#settled(entry));
    // One that finished while another machine was picked was not watched then: the list asked
    // for next supersedes the question it named, as it would have.
    this.#track(target.hostId, this.service.get(target.hostId));
    this.#title();
    this.setOpen(this.#open);
    // Choices shown from the cache are not asked for again, but the other machines' sessions
    // are not cached, so they are read for this pick. Nothing is listed to the follow-up from
    // them: they may be old, and a busy or a launch is judged only on an answer asked for after it.
    if (this.#options && !this.#loading) { this.#askRemotes(target); }
    // Its questions are looked for even with the panel closed: it shows only if there is one.
    if (target.inspectOnly && !this.#loading) { this.refresh(); }
    this.#draw();
  }

  // The other machines shown only for their questions, not the one picked: [{ hostId, load }],
  // load() being its launch.options. Each list is read now and then (as often as the picked
  // one's is asked again), on updates and on a timer while the page is in the foreground, so the
  // Launch way's dot says when a question waits there too, or no longer does, without its being
  // picked. Handed in again on every update; none, or no machine picked, stops the timer.
  probeOthers(list) {
    this.#others = this.#target ? list.filter((o) => o.hostId !== this.#target.hostId) : [];
    for (const o of this.#others) { this.#probe(o.hostId, o.load); }
    this.#armProbes();
  }

  #armProbes() {
    if (!this.#others.length) { this.#stopProbes(); return; }
    if (!this.#probeVisibility) {
      let hidden = !!globalThis.document?.hidden;
      this.#probeVisibility = () => {
        const next = !!globalThis.document?.hidden;
        if (hidden === next) { return; }
        hidden = next;
        clearTimeout(this.#probeTimer);
        this.#probeTimer = null;
        if (!hidden) {
          for (const o of this.#others) { this.#probe(o.hostId, o.load, true); }
          this.#armProbes();
        }
      };
      globalThis.document?.addEventListener?.('visibilitychange', this.#probeVisibility);
    }
    if (globalThis.document?.hidden || this.#probeTimer !== null) { return; }
    this.#probeTimer = setTimeout(() => {
      this.#probeTimer = null;
      for (const o of this.#others) { this.#probe(o.hostId, o.load, true); }
      this.#armProbes();
    }, Math.max(LaunchPanel.recheckMs, 250));
  }

  #stopProbes() {
    clearTimeout(this.#probeTimer);
    this.#probeTimer = null;
    globalThis.document?.removeEventListener?.('visibilitychange', this.#probeVisibility);
    this.#probeVisibility = null;
    this.#others = [];
  }

  #probe(hostId, load, due = false) {
    // Nobody is looking at a hidden tab: its machines aren't asked until it shows again.
    if (!this.#target || hostId === this.#target.hostId || globalThis.document?.visibilityState === 'hidden') { return; }
    const last = this.#probes.get(hostId);
    if (last && !due && Date.now() - last.at < LaunchPanel.recheckMs) { return; }
    const token = ++this.#probeSeq;
    this.#probes.set(hostId, { at: Date.now(), token });
    load().then((o) => {
      if (this.#probes.get(hostId)?.token !== token) { return; }
      this.#asks.set(hostId, (o?.trust ?? []).length > 0);
      this.waiting([...this.#asks.values()].some(Boolean));
    }, () => { if (this.#probes.get(hostId)?.token === token) { this.#probes.delete(hostId); } });
  }

  // A channel to that machine opened again, and its list is whole: one shown only for its
  // questions, with none shown, is asked for them again; one whose choices could not be read
  // (picked while away, #269) is asked for them now. Not one whose choices are still coming:
  // asking again would start the other machines' lists over.
  // The cache learned something of a machine in the background (a first answer, or a renewed one after a reconnect).
  cacheChanged(hostId) {
    const target = this.#target;
    // Read from what the cache now keeps, not asked again: the cache tells of every ask that settles, this one's too.
    if (this.#another(hostId)) { this.#askRemotes(target, { only: hostId, kept: true }); return; }
    if (target?.hostId !== hostId || this.#loading) { return; }
    const c = target.cached?.();
    if (!c) { return; }
    if (c.options && c.at !== this.#optionsAt) {
      if (!this.#options) { this.#askRemotes(target); }
      this.#options = c.options;
      this.#optionsAt = c.at;
    }
    this.#error = c.error;
    this.#draw();
  }

  reopened(hostId) {
    const target = this.#target;
    if (this.#another(hostId)) { this.#askRemotes(target, { only: hostId }); return; }
    if (target?.hostId !== hostId || this.#loading) { return; }
    if (target.inspectOnly ? this.#trustQuestions().length === 0 : !this.#options && !!this.#error) { this.refresh(); }
  }

  // No machine picked: only the Machine field, and a note, never a form that could send.
  #none() {
    const e = this.els;
    this.root.querySelector('.launch-title').textContent = 'Start a session';
    for (const el of [e.form, e.reload, e.age, e.busy]) { el.hidden = true; }
    e.note.hidden = false;
    e.note.className = 'note launch-note warn';
    e.note.textContent = 'None of your machines can start a session now.';
    this.waiting(false);
  }

  #title() {
    const name = this.#target?.machineName;
    const waiting = !this.#target?.inspectOnly || this.#trustQuestions().length > 0;
    this.root.querySelector('.launch-title').textContent = this.#target?.inspectOnly ? (waiting ? `Waiting on ${name}` : `Nothing waiting on ${name}`) : name ? `Start a session on ${name}` : 'Start a session';
    // Known only once its list has been read: a machine picked again whose list is still coming,
    // or could not be read, keeps what was last seen.
    // What waits is what the machine lists now (#live), not an answer kept here for its outcome.
    if (this.#target && (this.#options || !this.#target.inspectOnly)) { this.#asks.set(this.#target.hostId, !!this.#target.inspectOnly && this.#live.size > 0); }
    this.waiting([...this.#asks.values()].some(Boolean));
  }

  // launch.options again: a workspace approved, an agent installed, a session ended since. An ask
  // already on its way is joined only when join is set (a panel opening, which has no event to
  // wait for): after a launch outcome or a Reload, an answer asked for before it would be stale.
  refresh({ join = false } = {}) {
    const target = this.#target;
    if (!target) { return Promise.resolve(); }
    this.#error = null;
    this.#askRemotes(target);
    // The other machines' sessions are added when they arrive: asking each takes a handshake,
    // and one that is slow to answer must not hold up this machine's own choices.
    const asked = ++this.#loads;
    this.#askedAt = Date.now();
    const loading = this.#loading = target.load({ fresh: !join }).then((o) => {
      if (this.#loading !== loading) { return; }
      this.#options = o;
      this.#optionsAt = Date.now();
      // Asked for after this machine's last launch outcome: from now on this list says whether
      // the question it met still waits. Only this machine's: another's list says nothing of it.
      const seen = this.#results.get(target.hostId);
      if (seen && asked > seen.loads) { seen.superseded = true; }
    }, (e) => {
      if (this.#loading !== loading) { return; }
      this.#error = e?.reason ?? e?.message ?? String(e);
    }).finally(() => {
      if (this.#loading !== loading) { return; }
      this.#loading = null;
      // What it is busy with, as shown (a list that could not be read keeps the last one), is
      // listed again once it can have ended. Not for a machine shown only for its questions,
      // which shows no busy.
      this.#follow.listed(target.hostId, target.inspectOnly ? null : this.#options, this.sessions(target.hostId));
      this.#draw();
      this.#settleDrawnWaits();
    });
    this.#draw();
    return loading;
  }

  // Every other machine asked, or only one (kept: from what the cache keeps). Each answer is shown as it comes, by machine: one still
  // asked keeps what it last offered, and one that did not answer keeps only the session picked from it, with its key, until it says
  // that session is gone. A machine an ask of every machine no longer names goes.
  #askRemotes(target, { only = null, kept = false } = {}) {
    if (!target.transfers) { return; }
    const ask = ++this.#remoteAsks;
    if (only) { this.#remoteOne.set(only, ask); } else { this.#remoteAll = ask; this.#remoteOne.clear(); }
    const fresh = (hostId) => ask >= this.#remoteAll && ask >= (this.#remoteOne.get(hostId) ?? 0);
    const merge = (list, whole) => {
      const [, picked, pickedId] = /^@([^/]+)\/(.+)$/.exec(this.els.resume.value) ?? [];
      const answered = new Map(list.map((m) => [m.hostId, m]));
      const known = only ? [only] : [...this.#remote, ...this.#unlisted].map((m) => m.hostId);
      const remote = new Map(this.#remote.map((m) => [m.hostId, m]));
      const unlisted = new Map(this.#unlisted.map((m) => [m.hostId, m]));
      for (const hostId of new Set([...answered.keys(), ...(whole ? known : [])])) {
        if (!fresh(hostId)) { continue; }
        const m = answered.get(hostId);
        if (m?.failed) {
          unlisted.set(hostId, { hostId, machineName: m.machineName });
          const prior = hostId === picked ? remote.get(hostId) : null;
          const keep = prior?.resumable.filter((r) => r.id === pickedId) ?? [];
          if (keep.length) { remote.set(hostId, { ...prior, resumable: keep }); } else { remote.delete(hostId); }
          continue;
        }
        unlisted.delete(hostId);
        if (m) { remote.set(hostId, m); } else { remote.delete(hostId); }
      }
      this.#remote = [...remote.values()];
      this.#unlisted = [...unlisted.values()];
      this.#draw();
    };
    // Only a newer ask, or another machine picked, makes this one stale: a presence update hands in a new target object for the same
    // machine.
    target.transfers.remotes({ only, kept, onUpdate: (list) => merge(list, false) }).catch(() => (only ? null : [])).then((remote) => {
      if (remote) { merge(remote, true); }
    });
  }

  // The Headless tick: only while the machine offers it for the agent picked, for a new session in a plain workspace (a new worktree is a
  // console launch, so the tick hides there and sends nothing). The top-level flag is Copilot's alone (a stated false wins); Codex's is
  // only agents[codex].headless.
  #drawHeadless() {
    const e = this.els;
    const o = this.#options;
    const worktree = o?.workspaces.find((w) => w.label === e.workspace.value)?.isolate === true;
    const agent = this.#agent(e.agent.value);
    const offered = agent?.id === 'copilot' ? (o?.headless ?? agent.headless) === true : agent?.id === 'codex' && agent.headless;
    // #8558: only with the permissions a headless launch needs (a headless session cannot answer permission prompts): the machine's for
    // Copilot, and Allow all for Codex, whose approval requests nothing answers yet. With others it hides and says so.
    const needs = agent?.id === 'codex' ? ALLOW_ALL : o?.headlessPermissions;
    const shown = offered && !this.#resumable() && !worktree;
    e.fields.headless.hidden = !(shown && (!needs || e.permissions.value === needs));
    e.fields.headlessNeeds.hidden = !(shown && e.fields.headless.hidden);
    e.headless.checked = this.#headlessFor[agent?.id] === true;
    // Effort and context stay shown, and are sent, with Copilot's Headless ticked: its headless start applies them as a console one does
    // (#8288, #8424). A ticked headless Codex launch still hides them and sends neither: nothing applies them there yet.
    const ticked = !e.fields.headless.hidden && e.headless.checked;
    for (const axis of ['effort', 'context']) { e.fields[axis].hidden = !e.fields[axis].dataset.offered || (ticked && agent?.id !== 'copilot'); }
    e.formsOff.hidden = !(ticked && agent?.id === 'copilot' && o?.headlessForms === false);
    // Plan mode only for a ticked headless Codex launch the host offers it for. Unticked whenever it hides, so it never goes with a launch
    // it was not picked in sight for.
    e.fields.plan.hidden = !(ticked && agent?.id === 'codex' && agent.plan);
    if (e.fields.plan.hidden) { e.plan.checked = false; }
  }

  #agent(id) { return this.#options?.agents.find((a) => a.id === id) ?? null; }

  #readMoreOpen() { try { return this.storage?.getItem(MORE_KEY) === 'open'; } catch { return false; } }

  #moreToggled() {
    // Kept where the browser allows it; where it doesn't, it holds until this page closes.
    try { this.storage?.setItem(MORE_KEY, this.els.more.open ? 'open' : 'closed'); } catch { /* storage blocked or full */ }
    this.#drawMore();
  }

  #resumeASession() {
    const e = this.els;
    if (!e.more.open) { e.more.open = true; this.#moreToggled(); }
    e.resume.focus();
    e.resume.scrollIntoView?.({ block: 'nearest' });
  }

  // What in More options differs from the machine's defaults for the agent, in its order; the defaults themselves are not named.
  #moreDifferences() {
    const e = this.els;
    const o = this.#options;
    if (!o) { return []; }
    const agent = this.#agent(e.agent.value);
    const label = (select) => select.selectedOptions[0]?.textContent ?? select.value;
    const parts = [];
    const resume = this.#resumable();
    if (resume) { parts.push(`${resume.remote ? 'Bring over' : 'Resume'}: ${resume.title}`); }
    if (!e.fields.profile.hidden && e.profile.value !== (agent?.defaults.profile ?? AGENT_DEFAULT)) { parts.push(`Profile ${label(e.profile)}`); }
    for (const [axis, word] of [['model', 'Model'], ['effort', 'Effort'], ['context', 'Context']]) {
      if (!e.fields[axis].hidden && e[axis].value !== (agent?.defaults[axis] ?? AGENT_DEFAULT)) { parts.push(`${word} ${label(e[axis])}`); }
    }
    if (e.permissions.value !== ALLOW_ALL) { parts.push(label(e.permissions)); }
    if (!e.fields.headless.hidden && !e.headless.checked) { parts.push('Headless off'); }
    if (!e.fields.plan.hidden && e.plan.checked) { parts.push('Plan mode'); }
    return parts;
  }

  #drawMore() {
    const e = this.els;
    const parts = this.#moreDifferences();
    const line = shortenMore(parts);
    // Written only when it changes, as #busy: every listing redraws the panel.
    if (e.moreSummary.textContent !== line) { e.moreSummary.textContent = line; }
    const full = parts.join(' · ');
    if (e.moreDescription.textContent !== full) { e.moreDescription.textContent = full; }
    e.moreSummary.hidden = e.more.open || !line;
  }

  #resumable() {
    const value = this.els.resume.value;
    if (!value) { return null; }
    if (value.startsWith('@')) {
      const [hostId, id] = value.slice(1).split('/');
      const machine = this.#remote.find((m) => m.hostId === hostId);
      const r = machine?.resumable.find((x) => x.id === id);
      return r ? { ...r, remote: machine } : null;
    }
    return this.#options?.resumable.find((r) => r.id === value) ?? null;
  }

  // Replaces a select's options, keeping what was picked if it is still there and still about
  // the same thing (scope: the agent a model was picked for); else the first of preferred offered
  // (a remembered pick, then the configured default: never the first entry over a default, #7961).
  static #fill(select, choices, preferred, scope = '') {
    const before = select.value;
    const keep = select.dataset.scope === scope;
    select.replaceChildren(...choices.map(([value, label]) => h('option', { value }, label)));
    const values = choices.map(([value]) => value);
    const wanted = [preferred].flat().find((v) => v != null && values.includes(v));
    select.value = keep && values.includes(before) ? before : wanted ?? values[0] ?? '';
    select.dataset.scope = scope;
  }

  static #gone(note, text) {
    if (note.textContent !== text) { note.textContent = text; }
    note.hidden = !text;
  }

  #remember(control) {
    const name = control?.name;
    if (!this.#target || !['agent', 'workspace', 'permissions', ...TUNING].includes(name)) { return; }
    if (this.els.gone[name]) { LaunchPanel.#gone(this.els.gone[name], ''); }
    remember(this.storage, this.#target.hostId, name, control.value, { agentId: this.els.agent.value, label: control.selectedOptions?.[0]?.textContent ?? '' });
  }

  #draw() {
    const e = this.els;
    const o = this.#options;
    e.incomplete.hidden = !o?.resumableIncomplete;
    e.incomplete.textContent = resumableIncompleteNote(o?.resumableIncomplete?.reason);
    const named = this.#unlisted.map((m) => m.machineName);
    const names = named.length < 2 ? named.join('') : `${named.slice(0, -1).join(', ')} and ${named.at(-1)}`;
    // As the app's (LaunchViewModel): one line for every machine whose read failed (#7708).
    const unlisted = this.#unlisted.length === 0 ? '' : `Sessions on ${names} are not listed: ${this.#unlisted.length === 1 ? 'it' : 'they'} did not answer. Reload choices to try again.`;
    if (e.unlisted.textContent !== unlisted) { e.unlisted.textContent = unlisted; }
    e.unlisted.hidden = !unlisted;
    const name = this.#target?.machineName || 'this machine';
    if (this.#target?.inspectOnly) {
      const questions = this.#trustQuestions();
      // Kept, with nothing waiting, while it offers other machines: one of them may have one.
      this.root.hidden = questions.length === 0 && !this.#reach;
      this.#title();
      e.form.hidden = true;
      e.reload.hidden = questions.length > 0;
      e.reload.disabled = !!this.#loading;
      this.#busy('');
      e.note.hidden = false;
      e.note.className = 'note launch-note warn';
      e.note.textContent = `Sessions can't be started on ${name} now${this.#target.readOnly ? `: ${sentence(this.#target.readOnly)}` : '.'}`;
      this.#drawTrust();
      this.#show(this.service.get(this.#target.hostId));
      return;
    }
    if (this.#target) { this.root.hidden = false; }
    e.form.hidden = !o;
    e.reload.hidden = !o && !this.#error;
    // Held (#269): asking would only fail; its choices are asked for once it is current again.
    e.reload.disabled = !!this.#loading || !!this.#target?.held;
    if (!o) {
      this.#age('');
      e.note.hidden = false;
      e.note.textContent = this.#target?.held ?? (this.#error ? `${name} hasn't given its choices yet: ${sentence(this.#error)}` : `Getting the choices from ${name}…`);
      e.note.className = `note launch-note${this.#error || this.#target?.held ? ' warn' : ''}`;
      this.#busy('');
      // An answer pressed here stays in view, with its Try again, while the choices load or
      // fail to: the machine still answers a resend with its first outcome.
      this.#drawTrust();
      // This machine's outcome, or none: Open session sits outside the form, so the last machine's does not stay.
      this.#show(this.#target ? this.service.get(this.#target.hostId) : null);
      return;
    }

    const away = this.#remote.flatMap((m) => m.resumable.map((r) => [`@${m.hostId}/${r.id}`, `${r.title} · on ${m.machineName}`]));
    const was = e.resume.value;
    LaunchPanel.#fill(e.resume, [['', 'New session'], ...o.resumable.map((r) => [r.id, `${r.title}${r.workspace ? ` · ${r.workspace}` : ''}`]), ...away], '');
    if (this.#refusedResume && was === this.#refusedResume && e.resume.value !== was) { this.#resumeGone = true; }
    if (this.#resumeGone) { e.resume.selectedIndex = -1; }
    const resume = this.#resumable();
    const agents = resume ? o.agents.filter((a) => a.kind === resume.agent) : o.agents;
    // A machine newly picked starts from what was remembered on it (ui.md 6.15 rule 4), checked against what it offers now.
    const fresh = e.agent.dataset.scope === undefined;
    const mem = this.#target ? recall(this.storage, this.#target.hostId) : { agents: {} };
    // Checked on every draw, not only a fresh one (#7961): a remembered choice showing until a push removed it is named.
    // Said once: a later draw never clears a note; a person's pick does (#remember).
    const shown = { agent: e.agent.value, workspace: e.workspace.value };
    const lost = (key, ok) => ok && mem[key] && (fresh || shown[key] === mem[key]) && e[key].value !== mem[key];
    LaunchPanel.#fill(e.agent, agents.map((a) => [a.id, a.label]), resume?.launcher ?? [fresh ? mem.agent : null, o.defaults.agent]);
    if (lost('agent', !resume)) { LaunchPanel.#gone(e.gone.agent, goneNote(mem.agentLabel ?? mem.agent, name)); } else if (fresh) { LaunchPanel.#gone(e.gone.agent, ''); }
    const agent = this.#agent(e.agent.value);
    LaunchPanel.#fill(e.workspace, o.workspaces.map((w) => [w.label, w.isolate ? `${w.label} (new worktree)` : w.label]), [fresh ? mem.workspace : null, o.defaults.workspace]);
    if (lost('workspace', (!resume || resume.remote) && o.workspaces.length > 0)) { LaunchPanel.#gone(e.gone.workspace, goneNote(mem.workspace, name)); } else if (fresh) { LaunchPanel.#gone(e.gone.workspace, ''); }
    if (agent?.profiles) {
      // As the tuning below (#7711 L7e): another agent (or machine) starts from that agent's remembered profile here, else its default.
      const was = e.profile.dataset.scope !== agent.id ? mem.agents[agent.id]?.profile ?? null : undefined;
      const rem = mem.agents[agent.id]?.profile;
      const held = was === undefined && rem != null && e.profile.value === rem;
      LaunchPanel.#fill(e.profile, [[AGENT_DEFAULT, 'Default profile'], ...agent.profiles.map((p) => [p, p])], [was, agent.defaults.profile ?? AGENT_DEFAULT], agent.id);
      if (was !== undefined) { LaunchPanel.#gone(e.gone.profile, was !== null && e.profile.value !== was ? goneNote(was, name) : ''); }
      else if (held && e.profile.value !== rem) { LaunchPanel.#gone(e.gone.profile, goneNote(rem, name)); }
    } else {
      // No profiles here: forget the scope, so returning to the last agent starts from its remembered profile again.
      e.profile.dataset.scope = '';
    }
    for (const axis of ['model', 'effort', 'context']) {
      const values = tuning(agent?.[`${axis}s`] ?? [], agent?.defaults[axis]);
      // Another agent (or machine): that agent's remembered value here, else its default.
      const was = e[axis].dataset.scope !== (agent?.id ?? '') ? mem.agents[agent?.id]?.[axis] ?? null : undefined;
      const rem = mem.agents[agent?.id]?.[axis];
      const held = was === undefined && rem != null && e[axis].value === rem;
      LaunchPanel.#fill(e[axis], [[AGENT_DEFAULT, 'Agent default'], ...values.map((v) => [v, v])], [was, agent?.defaults[axis] ?? AGENT_DEFAULT], agent?.id ?? '');
      if (was !== undefined) { LaunchPanel.#gone(e.gone[axis], values.length > 0 && was !== null && e[axis].value !== was ? goneNote(was, name) : ''); }
      else if (held && values.length > 0 && e[axis].value !== rem) { LaunchPanel.#gone(e.gone[axis], goneNote(rem, name)); }
      e.fields[axis].hidden = values.length === 0;
      e.fields[axis].dataset.offered = values.length > 0 ? 'yes' : '';
    }
    // Allow all unless Ask was picked here (rule 4): the host's default no longer decides.
    if (e.permissions.dataset.scope !== 'set') { e.permissions.value = mem.permissions === ASK ? ASK : ALLOW_ALL; e.permissions.dataset.scope = 'set'; }

    e.fields.resume.hidden = !this.#resumeGone && o.resumable.length === 0 && away.length === 0;
    e.resumeLink.hidden = e.fields.resume.hidden;
    e.fields.agent.hidden = false;
    // A session from another machine has no folder here: it opens in the workspace picked.
    e.fields.workspace.hidden = (!!resume && !resume.remote) || o.workspaces.length === 0;
    e.fields.profile.hidden = !agent?.profiles;
    e.fields.permissions.hidden = false;
    this.#drawHeadless();
    e.fields.prompt.hidden = false;
    e.fields.fleetName.hidden = !!resume;
    this.#suggestName();
    e.prompt.placeholder = agent?.needsPrompt && !resume ? `${agent.label} starts on a first message: what should it do?` : 'What should the session do first? (optional)';

    const noAgent = o.agents.length === 0;
    const noWorkspace = (!resume || !!resume.remote) && o.workspaces.length === 0;
    e.note.className = `note launch-note${noAgent || noWorkspace ? ' warn' : ''}`;
    e.note.textContent = noAgent
      ? `No agent is installed on ${name}: install Copilot, Claude or Codex there.`
      : noWorkspace
        ? `No approved folders on ${name}. ${sentence(approveRoute(name, this.#target?.os).replace(/^./, (c) => c.toUpperCase()))}`
        : resume?.remote
          ? `This copies the session's whole conversation, with its checkpoints and files, from ${resume.remote.machineName} to ${name}, where it opens as a new session in the workspace picked. It stays on ${resume.remote.machineName} as it was.`
          : resume ? 'A resumed session reopens in its own folder.' : '';
    e.note.hidden = !e.note.textContent;
    // Its machine's channel down, or its list not yet current (#269): nothing goes until it is.
    this.#busy(this.#target?.held || (o.busy ? `${name} is busy: ${sentence(o.busy)}` : ''));
    // Current (#7707): the machine has said nothing changed since, so the answer's age says nothing.
    this.#age(this.#loading ? `Choices as of ${ago(new Date(this.#optionsAt).toISOString())}, checking for newer ones…` : this.#error
      ? `Choices as of ${ago(new Date(this.#optionsAt).toISOString())}. Couldn't get newer ones from ${name}: ${sentence(this.#error)} The machine checks every launch itself.`
      : this.#current() ? '' : `Choices as of ${ago(new Date(this.#optionsAt).toISOString())}.`);
    this.#drawTrust();
    this.#drawCount();
    this.#drawMore();
    this.#show(this.#target ? this.service.get(this.#target.hostId) : null);
  }

  #age(text) {
    const age = this.els.age;
    if (age.textContent !== text) { age.textContent = text; }
    age.hidden = !text;
  }

  // Written only when it changes: every listing redraws the panel, and the same words written
  // again into an element a screen reader is on are read again.
  #busy(text) {
    const busy = this.els.busy;
    if (busy.textContent !== text) { busy.textContent = text; }
    busy.hidden = !text;
  }

  #drawCount() {
    const e = this.els;
    const n = bytes(e.prompt.value);
    e.count.textContent = n > MAX_PROMPT * 0.8 ? `${Math.ceil(n / 1024)} of ${MAX_PROMPT / 1024} KiB` : '';
    e.count.classList.toggle('warn', n > MAX_PROMPT);
  }

  // session.launch's settings, as picked. Model, effort and context always go: "" is the
  // agent's own default, which the picker offers alongside the machine's.
  settings() {
    const e = this.els;
    const resume = this.#resumable();
    const agent = this.#agent(e.agent.value);
    const launch = { agent: e.agent.value, permissions: e.permissions.value };
    if (resume?.remote) {
      if (e.workspace.value) { launch.workspace = e.workspace.value; }
      launch.transfer = { from: resume.remote.hostId, session: resume.id };
    } else if (resume) { launch.resume = resume.id; } else if (e.workspace.value) { launch.workspace = e.workspace.value; }
    if (agent?.profiles) { launch.profile = e.profile.value; }
    for (const axis of ['model', 'effort', 'context']) {
      if (!e.fields[axis].hidden) { launch[axis] = e[axis].value; }
    }
    if (e.prompt.value.trim()) { launch.prompt = e.prompt.value; }
    // As typed: the host refuses a space at either end, so it is said here, not trimmed away. Blank sends none.
    if (!e.fields.fleetName.hidden && e.fleetName.value.trim()) { launch.fleetName = e.fleetName.value; }
    if (!e.fields.headless.hidden && e.headless.checked) { launch.headless = true; }
    // Omitted unless ticked, never false: a host from before the field sees the request it always saw.
    if (!e.fields.plan.hidden && e.plan.checked) { launch.plan = true; }
    return launch;
  }

  #pending(entry) { return launchPending(entry); }

  async #press() {
    let target = this.#target;
    if (!target || !this.#options || target.held) { return; }
    if (this.#pending(this.service.get(target.hostId)) || this.#signing) { return; }
    const launch = this.settings();
    const agent = this.#agent(launch.agent);
    const problem = (!launch.agent ? 'no agent is installed on this machine' : null)
      ?? (this.#resumeGone ? 'the session picked to resume is no longer offered; pick New session or another session to resume' : null)
      ?? (!launch.resume && !launch.workspace
        ? this.#options.workspaces.length ? 'pick a workspace' : `no approved folder on ${target.machineName || 'this machine'}; ${approveRoute(target.machineName || 'this machine', target.os)}`
        : null)
      ?? (launch.transfer && !target.transfers ? `this machine does not take sessions from other machines` : null)
      ?? (launch.transfer ? null : checkLaunch(launch))
      ?? (launch.fleetName != null ? this.#nameProblem(launch.fleetName)?.replace(/^./, (c) => c.toLowerCase()).replace(/\.$/, '') ?? null : null)
      ?? (launch.headless && this.#options.workspaces.find((w) => w.label === launch.workspace)?.isolate
        ? 'a headless session runs in an approved folder itself, not a new worktree; pick another workspace or untick Headless' : null)
      // The host refuses it (nothing answers a headless Codex session's approval requests yet): said here, the permissions left as picked.
      ?? (launch.headless && launch.agent === 'codex' && launch.permissions !== ALLOW_ALL
        ? 'a headless Codex session needs permissions “Allow all” for now: nothing answers its approval requests yet' : null)
      ?? (agent?.needsPrompt && !launch.resume && !launch.transfer && !launch.prompt ? `${agent.label} starts its session only on a first message; give it a prompt` : null);
    if (problem) {
      this.#drawNameError();
      this.#local({ text: `Not launched: ${sentence(problem)}`, tone: 'bad' });
      if (this.#resumeGone) { this.#resumeASession(); }
      return;
    }
    // #1008: Claude's own warning, shown whole before the launch where the machine takes this device's yes; signed for this press's request.
    let request = null;
    if (asksBypass(this.#options, launch) && target.trust?.signBypass) {
      const selection = this.#selection;
      this.#signing = true;
      this.#lock();
      try {
        if (!await confirmBypass(target.machineName)) {
          this.#local({ text: "Not launched: Claude's Bypass Permissions warning was not accepted.", tone: 'bad' });
          return;
        }
        request = globalThis.crypto.randomUUID();
        launch.bypass = await target.trust.signBypass(request);
      } catch (e) {
        this.#local({ text: `Not launched: couldn't sign the yes for ${target.machineName}: ${sentence(e?.message ?? String(e))}`, tone: 'bad' });
        return;
      } finally {
        this.#signing = false;
        this.#lock();
      }
      // The same machine still picked: a presence update meanwhile replaces its target object, not the choice (#9086).
      if (this.#selection !== selection) { return; }
      if (!this.#target || this.#target.held || this.#target.inspectOnly) {
        this.#local({ text: `Not launched: ${target.machineName} can't take a launch now.`, tone: 'bad' });
        return;
      }
      target = this.#target;
    }
    if (launch.transfer) {
      // Signed once, for this press: a resend carries the same command, which the machine the
      // session is on acts on once.
      const remote = this.#resumable()?.remote;
      const selection = this.#selection;
      this.#signing = true;
      this.#lock();
      try { launch.transfer.command = await target.transfers.sign(remote, launch.transfer.session); }
      catch (e) {
        this.#local({ text: `Not launched: couldn't sign the request for ${remote?.machineName ?? 'the other machine'}: ${sentence(e?.message ?? String(e))}`, tone: 'bad' });
        return;
      } finally {
        this.#signing = false;
        this.#lock();
      }
      if (this.#selection !== selection) { return; }
      const problem = checkLaunch(launch);
      if (problem) {
        this.#local({ text: `Not launched: ${sentence(problem)}`, tone: 'bad' });
        return;
      }
    }
    this.#jumped = null;
    this.#localLine = null;
    this.#refusedResume = launch.resume ?? null;
    this.launched(target.hostId);
    this.service.submit({ hostId: target.hostId, launch, request });
  }


  #resend() {
    if (!this.#target || this.#target.held) { return; }
    this.#localLine = null;
    this.service.resend(this.#target.hostId);
  }

  // ---- folder trust ----

  // The questions to show: what the machine lists now, the one the last launch met, and any
  // answered from here since, newest first.
  #trustQuestions() {
    const seen = new Map();
    const add = (q) => { if (q && !seen.has(q.id)) { seen.set(q.id, q); } };
    for (const q of this.#options?.trust ?? []) { add(q); }
    const entry = this.#target ? this.service.get(this.#target.hostId) : null;
    // The question a launch's outcome named counts only until a list asked for after it arrives.
    const last = this.#target ? this.#results.get(this.#target.hostId) : null;
    if (entry?.state === 'done' && !(last?.request === entry.request && last.superseded)) { add(entry.detail?.trust); }
    // What the machine says waits now: an answer remembered here for a question it no longer
    // lists is shown for its outcome, but never offered again (and goes, LINGER_READ_MS after the
    // machine stopped listing it, unless its outcome is one the person's own answer made).
    this.#live = new Set(seen.keys());
    const hostId = this.#target?.hostId;
    for (const a of this.#answersFor(hostId).values()) {
      if (!this.#trustLapsed(hostId, a)) { add(a.question); }
    }
    return [...seen.values()];
  }

  #live = new Set();

  // Whether a question's answer, remembered here, is for one the machine no longer lists, which
  // says so in one neutral line (#trustCard): nothing more is said of an answer that did not go
  // through (ui.md §7). Not while an answer is on its way or can be sent again, nor for the
  // outcomes of the person's own answer that started or declined.
  #trustClosing(a) {
    // What may have gone in is kept in its own words (not confirmed), neutral once the machine stops listing the question.
    const settled = a.state === 'done' && ['started', 'declined', 'unconfirmed'].includes(a.result?.outcome);
    const pending = ['signing', 'sending'].includes(a.state);
    const retry = a.state === 'failed' && !!a.data;
    return !!this.#options && !this.#live.has(a.question.id) && !settled && !pending && !retry;
  }

  // Whether that line has been read for LINGER_READ_MS, so the question goes.
  #trustLapsed(hostId, a) {
    const key = JSON.stringify([hostId, a.question.id]);
    if (!this.#trustClosing(a)) { this.#trustGoneAt.delete(key); return false; }
    const now = Date.now();
    if (!this.#trustGoneAt.has(key)) { this.#trustGoneAt.set(key, now); }
    const left = this.#trustGoneAt.get(key) + LINGER_READ_MS - now;
    if (left <= 0) { return true; }
    const due = now + left;
    if (this.#trustGoneTimer === null || due < this.#trustGoneDue) {
      clearTimeout(this.#trustGoneTimer);
      this.#trustGoneDue = due;
      this.#trustGoneTimer = setTimeout(() => { this.#trustGoneTimer = null; this.#draw(); }, left + 10);
    }
    return false;
  }
  #trustGoneDue = 0;
  // launch.options asked for so far; and by machine, its last launch outcome seen, the count
  // when it came, and whether a list asked for since has superseded it.
  #loads = 0;
  #askedAt = 0;
  // How often a machine shown only for its questions, with none shown, is asked again on updates.
  static recheckMs = 30000;
  #results = new Map();

  #answersFor(hostId) {
    let answers = this.#trustAnswers.get(hostId);
    if (!answers) { answers = new Map(); this.#trustAnswers.set(hostId, answers); }
    return answers;
  }

  #drawTrust() {
    const e = this.els;
    const questions = this.#trustQuestions();
    // Redrawn on every presence update: a button that had focus keeps it, if it is still there.
    const had = e.trust.contains(document.activeElement) ? document.activeElement : null;
    const focus = had ? { question: had.closest('[data-question]')?.dataset.question, button: [...had.classList].find((c) => c.startsWith('trust-')) } : null;
    e.trust.hidden = questions.length === 0;
    e.trust.replaceChildren(...questions.map((q) => this.#trustCard(q)));
    if (focus?.question && focus.button) {
      const again = [...e.trust.querySelectorAll('[data-question]')].find((s) => s.dataset.question === focus.question)?.querySelector(`.${focus.button}`);
      if (again && !again.disabled) { again.focus(); }
    }
  }

  #trustCard(q) {
    const hostId = this.#target?.hostId;
    const answer = this.#answersFor(hostId).get(q.id);
    const name = this.#target?.machineName || 'the machine';
    // Once something may have been typed, it is never offered again from here: the machine then
    // refuses another answer anyway, and a person at the machine finishes it.
    const settled = answer?.state === 'done' && ['started', 'declined', 'unconfirmed'].includes(answer.result?.outcome);
    const pending = answer && ['signing', 'sending'].includes(answer.state);
    // Sent, and its response lost: only that same command again, which the machine answers with
    // its first outcome, whether or not the question can still be answered afresh.
    const retry = answer?.state === 'failed' && !!answer.data;
    // Listed after its machine stopped reading the window (#4742): never answered from here.
    const unread = q.wasAskingAt ? new Date(q.wasAskingAt) : null;
    const canAnswer = q.answerable && this.#live.has(q.id) && !!this.#target?.trust && !settled && !retry;
    const shown = answer ? describeTrust(answer, q) : null;
    // Not confirmed, for a question the machine no longer lists: its words stay, in neutral tone.
    if (shown && this.#options && !this.#live.has(q.id) && shown.tone === 'warn') { shown.tone = 'closed'; }
    // No longer listed by the machine: one neutral line, and nothing of an answer that did not go through.
    if (answer && this.#trustClosing(answer)) {
      return h('section', { class: 'trust-question', dataset: { question: q.id, trust: 'gone' }, 'aria-label': `${q.label} folder trust` },
        h('p', { class: 'note trust-gone', role: 'status' }, `${this.#target?.machineName || 'The machine'} no longer lists this question.`));
    }
    return h('section', { class: 'trust-question', dataset: { question: q.id, trust: answer ? (answer.state === 'done' ? answer.result.outcome : answer.state) : 'waiting' }, 'aria-label': unread ? `${q.label} waiting at a question` : `${q.label} folder trust` },
      h('h3', { class: 'trust-title' }, unread ? `${q.label} is waiting at a question: answer at the machine ${name}` : `${q.label} on ${name} is asking whether to trust a folder`),
      h('p', { class: 'trust-line' }, h('span', { class: 'launch-label' }, 'Folder'), h('code', { class: 'trust-path trust-folder' }, q.folder)),
      q.root ? h('p', { class: 'trust-line' }, h('span', { class: 'trust-root-note' }, q.rootNote ?? 'Trusting applies to the repository root:'), h('code', { class: 'trust-path trust-root' }, q.root)) : null,
      q.warning ? h('p', { class: 'trust-warning' }, q.warning) : null,
      unread ? h('p', { class: 'note warn trust-at-machine' }, `It was asking at ${unread.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}. Its window is no longer read, so it can't be answered from here.`) : canAnswer
        ? h('div', { class: 'row' },
          h('button', { type: 'button', class: 'button trust-yes', disabled: pending, onclick: () => this.#answerTrust(q, TRUST.trust) }, 'Trust'),
          h('button', { type: 'button', class: 'button secondary trust-no', disabled: pending, onclick: () => this.#answerTrust(q, TRUST.quit) }, 'Quit'))
        : retry
          ? h('div', { class: 'row' }, h('button', { type: 'button', class: 'button secondary trust-resend', disabled: !!this.#target?.held, onclick: () => this.#resendTrust(hostId, q.id) }, 'Try again'))
          : settled || pending ? null : h('p', { class: 'note warn trust-at-machine' }, q.atMachine ?? (q.answerable ? `Answer at the machine: this app cannot answer it on ${name}.` : 'Answer at the machine.')),
      shown ? h('p', { class: `answer-status trust-status ${shown.tone}`, role: 'status', 'aria-live': 'polite' }, shown.text) : null);
  }

  // A press: signed once, for this choice; Try again resends that same command and request,
  // which the machine answers with the first outcome rather than typing again.
  async #answerTrust(q, choice) {
    const target = this.#target;
    const answers = this.#answersFor(target?.hostId);
    const known = answers.get(q.id);
    if (!target?.trust || (known && (['signing', 'sending'].includes(known.state) || (known.state === 'failed' && known.data)))) { return; }
    const answer = { hostId: target.hostId, question: q, choice, state: 'signing', data: null, result: null, reason: null, trust: target.trust };
    answers.set(q.id, answer);
    this.#drawTrust();
    try {
      answer.data = { question: q.id, choice, command: await answer.trust.sign(q.id, choice) };
    } catch (e) {
      Object.assign(answer, { state: 'failed', reason: `couldn't sign the answer: ${e?.message ?? String(e)}`, data: null });
      if (this.#target?.hostId === answer.hostId) { this.#drawTrust(); }
      return;
    }
    await this.#sendTrust(answer.hostId, q.id);
  }

  // Try again, pressed: only for the machine shown, and not while it is held (#269), when the
  // send could only fail and put "not connected" in place of why it failed.
  #resendTrust(hostId, id) {
    if (this.#target?.hostId !== hostId || this.#target.held) { return; }
    this.#sendTrust(hostId, id);
  }

  // Sends an answer's signed command, to the machine it was signed for, however the machine shown
  // has changed meanwhile.
  async #sendTrust(hostId, id) {
    const answer = this.#answersFor(hostId).get(id);
    if (!answer?.data || answer.state === 'sending') { return; }
    const trust = (this.#target?.hostId === hostId ? this.#target.trust : null) ?? answer.trust;
    const resend = (answer.sent ?? 0) > 0;
    answer.sent = (answer.sent ?? 0) + 1;
    answer.state = 'sending';
    if (this.#target?.hostId === hostId) { this.#drawTrust(); }
    try {
      answer.result = await trust.answer(answer.data);
      // A resend the machine refuses (the command expired, say) says nothing about the first
      // send, which may have typed: never read as "not answered", which would offer Trust again.
      if (resend && answer.result?.outcome === 'refused') {
        answer.result = { outcome: 'unconfirmed', reason: `Not confirmed: answer at the machine. The first answer may have reached it, and the resend was refused (${answer.result.reason ?? 'no reason given'})` };
      }
      answer.state = 'done';
    } catch (e) {
      answer.state = 'failed';
      answer.reason = e?.reason ?? e?.message ?? String(e);
    }
    // The launch from here that started the agent asking this question has now started: its first
    // message went with it, as with a launch that starts at once, and must not go again with the
    // next launch. Only that launch, however many busy ones (which send nothing) came after it,
    // and only its message unchanged: what is written since stays. Whichever machine is picked
    // now: the form, and its message, are the same for every machine. The same question, though
    // the machine may have asked it again under a new id since (#901).
    const outcome = answer.state === 'done' ? answer.result?.outcome : null;
    const late = outcome ? this.#follow.answered(hostId, answer.question, outcome) : null;
    const launched = this.#asked.get(hostId);
    if (outcome === 'started' && sameQuestion(launched?.question, answer.question)) {
      this.#asked.delete(hostId);
      this.#clearPrompt(launched.prompt);
      this.#clearName(launched.fleetName);
      // That launch's own status says so too, rather than that it was not confirmed.
      if (this.service.get(hostId)?.request === launched.request) { this.#markStarted(hostId, launched.request, answer.result?.session); }
    }
    // The launch followed since its unconfirmed outcome, whose question this was.
    if (late && this.service.get(hostId)?.request === late.request) {
      this.#clearPrompt(this.service.get(hostId).answer?.prompt);
      this.#clearName(this.service.get(hostId).answer?.fleetName);
      this.#markStarted(hostId, late.request, answer.result?.session);
    }
    if (this.#target?.hostId !== hostId) { return; }
    this.#drawTrust();
    if (answer.state !== 'done') { return; }
    if (answer.result.outcome === 'started' && answer.result.session) { this.#jumpTo(answer.result.session, hostId, this.service.get(hostId)?.request); }
    // The machine's list, and whether it is still busy, have changed.
    this.refresh();
  }
  #local(shown) {
    this.#localSeq++;
    this.#localLine = shown;
    this.#show(this.#target ? this.service.get(this.#target.hostId) : null);
  }

  // A person's pick of another value for the setting a refusal named ends "doesn't offer" (ui.md
  // §6.15 rule 8): the launch itself stays as it came, and only that request's words are put away,
  // so a later redraw of the same outcome does not say them again.
  #settingChanged(ev) {
    // On input as well: a pick redraws before its change event, and the guard would erase it.
    if ((ev?.type === 'change' || ev?.type === 'input') && ev.target === this.els.resume) { this.#refusedResume = null; this.#resumeGone = false; }
    const entry = this.#target ? this.service.get(this.#target.hostId) : null;
    const refusal = entry?.state === 'done' && entry.outcome === 'refused' && entry.request !== this.#dismissed.get(entry.hostId) ? classifyRefusal(entry.reason, entry.detail?.code) : null;
    const named = refusal?.kind === 'notOffered' && ev?.target != null && ev.target === this.els[refusal.control];
    if (named) { this.#dismissed.set(entry.hostId, entry.request); }
    if (!this.#localLine && !named) { return; }
    this.#localLine = null;
    this.#show(entry);
  }

  // A launch outcome for that machine, remembered from when it came: only a list asked for after
  // it says whether the question it named still waits.
  #track(hostId, entry) {
    if (entry?.state === 'done' && hostId && this.#results.get(hostId)?.request !== entry.request) { this.#results.set(hostId, { request: entry.request, loads: this.#loads, superseded: false }); }
    // A launch that started an agent now asking about its folder, by machine: the question, the
    // first message that went with it, and its request. A later busy launch naming it does not
    // replace it.
    if (entry?.state === 'done' && hostId && entry.outcome === 'unconfirmed' && entry.detail?.trust?.id) {
      this.#asked.set(hostId, { question: entry.detail.trust, prompt: entry.answer?.prompt ?? null, fleetName: entry.answer?.fleetName ?? null, request: entry.request });
    }
  }

  #asked = new Map();

  // A first message sent, unchanged since, goes from the box.
  #clearPrompt(sent) {
    if (!samePrompt(this.els.prompt.value, sent)) { return; }
    this.els.prompt.value = '';
    this.#drawCount();
  }

  // So does the fleet name a started launch took: its session holds it, so a second launch under it would be refused.
  // A launch that started holds its name now: the box is suggested afresh, past it.
  // One started with none (the box blank) used that clear: a box still blank is suggested afresh too (#7970).
  #clearName(sent) {
    if (sent == null) { this.#unnamedStarted(); return; }
    this.#launchedNames.add(sent);
    if (this.els.fleetName.value !== sent) { return; }
    this.els.fleetName.value = '';
    this.#nameEdited = false;
    this.#suggestName();
  }

  // A launch started on a machine not shown (picked away while it ran) holds its name too: the
  // box, unless edited, is suggested past it; an edit is kept, its problem drawn again.
  #heldName(entry) {
    const started = entry?.state === 'done' && entry.outcome === 'started';
    const sent = started ? entry.answer?.fleetName : null;
    if (started && sent == null && entry.hostId !== this.#target?.hostId && !this.#heldUnnamed.has(entry.request)) {
      this.#heldUnnamed.add(entry.request);
      this.#unnamedStarted();
      return;
    }
    if (sent == null || entry.hostId === this.#target?.hostId || this.#launchedNames.has(sent)) { return; }
    this.#launchedNames.add(sent);
    if (this.els.fleetName.value === sent) { this.#nameEdited = false; }
    this.#suggestName();
  }

  #unnamedStarted() {
    if (this.els.fleetName.value.trim()) { return; }
    this.#nameEdited = false;
    this.#suggestName();
  }

  // An edit or a clear is the person's: no redraw replaces it.
  #suggestName() {
    const e = this.els;
    if (!this.#options) { return; }
    // The text is kept, but whether it is still taken is drawn again.
    if (this.#nameEdited) { this.#drawNameError(); return; }
    const listed = new Set(this.titles());
    e.fleetName.value = e.fields.fleetName.hidden ? ''
      : suggestFleetName(this.#agent(e.agent.value)?.label, e.workspace.value, (n) => listed.has(n) || this.#launchedNames.has(n));
    this.#drawNameError();
  }

  #nameProblem(name) {
    if (!FLEET_NAME.test(name)) { return 'A fleet name is 1 to 64 letters, digits, spaces or _.+()- characters.'; }
    if (name !== name.trim()) { return 'A fleet name has no space at either end.'; }
    return this.titles().includes(name) ? `A live session is already named ${name}.` : null;
  }

  #drawNameError() {
    const e = this.els;
    const name = e.fleetName.value;
    const problem = !e.fields.fleetName.hidden && name.trim() ? this.#nameProblem(name) : null;
    e.nameError.textContent = problem ?? '';
    e.nameError.hidden = !problem;
    if (problem) { e.fleetName.setAttribute('aria-invalid', 'true'); } else { e.fleetName.removeAttribute('aria-invalid'); }
  }

  #markStarted(hostId, request, session) {
    this.#lateStarted.set(hostId, { request, session: session ?? null });
    if (this.#target?.hostId === hostId) { this.#show(this.service.get(hostId)); }
  }

  // A launch's session: the one its outcome named, or the one seen to be it since.
  #sessionOf(entry) {
    if (!entry) { return null; }
    const late = this.#lateStarted.get(entry.hostId);
    return entry.detail?.session ?? (late?.request === entry.request ? late.session : null);
  }

  // A launch followed since its unconfirmed outcome whose session has registered, as a launch
  // that started at once: its prompt went with it, and its card opens, but only while the view
  // shows that machine. A start minutes later must not take the person away from whatever they
  // are doing now: elsewhere its status and the prompt change quietly, in a view not shown.
  #startedLate(hostId, late) {
    const entry = this.service.get(hostId);
    if (entry?.request !== late.request) { return; }
    const by = this.#asked.get(hostId);
    if (late.question && sameQuestion(by?.question, late.question)) { this.#asked.delete(hostId); }
    this.#clearPrompt(entry.answer?.prompt);
    this.#clearName(entry.answer?.fleetName);
    this.#markStarted(hostId, late.request, late.session);
    if (this.#open && this.#target?.hostId === hostId) {
      this.#jumped = late.request;
      this.#jumpTo(late.session, hostId, late.request);
    }
  }

  #settled(entry) {
    const hostId = entry?.hostId ?? this.#target?.hostId;
    this.#track(hostId, entry);
    this.#show(entry);
    this.#drawTrust();
    // As on the desktop: Copilot's is off after a send that failed or a launch the machine refused, so the next press is a console session
    // unless ticked again (Try again resends the launch as it was), and ticked again after a launch starts. Codex's is off after either.
    const failed = entry?.state === 'failed' || (entry?.state === 'done' && entry.outcome === 'refused');
    const started = entry?.state === 'done' && ['started', 'unconfirmed'].includes(entry.outcome);
    if (failed || started) { this.#headlessFor = { copilot: started, codex: false }; this.#drawHeadless(); }
    if (entry?.state !== 'done') { return; }
    if (entry.outcome === 'refused' && entry.answer?.resume && hostId === this.#target?.hostId) { this.#refusedResume = entry.answer.resume; }
    if (started && hostId === this.#target?.hostId && entry.answer?.resume && entry.answer.resume === this.#refusedResume) { this.#refusedResume = null; this.#resumeGone = false; }
    if (entry.outcome === 'started') { this.els.prompt.value = ''; this.#drawCount(); this.#clearName(entry.answer?.fleetName); this.#openSession(false); }
    // What it offers has changed: a resumed session is no longer resumable, a worktree counts. A
    // busy that names a folder-trust question may name one that can be answered now, which the
    // choices shown from before may still list as not.
    // A refusal or failure may be the host saying the form shown, perhaps from the cache, is out of date.
    const refreshed = ['started', 'unconfirmed', 'refused', 'failed'].includes(entry.outcome) || (entry.outcome === 'busy' && entry.detail?.trust) ? this.refresh() : null;
    // A value no longer offered: its picker takes focus, More options opened for it, once the
    // refreshed choices are drawn (they may hide that picker, and focus is then on Launch).
    const refusal = entry.outcome === 'refused' ? classifyRefusal(entry.reason, entry.detail?.code) : null;
    // Focused once the choices drawn are the last asked for: a newer refresh (noticed, Reload) may
    // have replaced this one and may hide that picker. Not once the person has put the value right.
    if (refusal?.kind === 'notOffered') {
      const drawn = () => new Promise((resolve) => { if (this.#loading) { this.#drawnWaits.push(resolve); } else { resolve(); } });
      (refreshed ? drawn() : Promise.resolve()).then(() => {
        if (this.#open && hostId === this.#target?.hostId && this.service.get(hostId)?.request === entry.request
          && this.#dismissed.get(hostId) !== entry.request) { this.#focusPicker(refusal.control); }
      });
    }
  }

  #settleDrawnWaits() {
    const waits = this.#drawnWaits;
    this.#drawnWaits = [];
    for (const resolve of waits) { resolve(); }
  }

  #focusPicker(control) {
    const e = this.els;
    const field = e.fields[control];
    if (e.form.hidden) { return; }
    if (!e[control] || !field || field.hidden) { e.launch.focus(); return; }
    if (['profile', 'model', 'effort', 'context'].includes(control) && !e.more.open) { e.more.open = true; this.#moreToggled(); }
    e[control]?.focus();
    e[control]?.scrollIntoView?.({ block: 'nearest' });
  }

  // Jumps to the new session's card, which may arrive (session.upsert) after the outcome.
  #openSession(pressed) {
    const entry = this.#target ? this.service.get(this.#target.hostId) : null;
    const id = this.#sessionOf(entry);
    if (!id) { return; }
    if (!pressed && this.#jumped === entry.request) { return; }
    this.#jumped = entry.request;
    this.#jumpTo(id, entry.hostId, entry.request);
  }

  // Retried until the card arrives, for 15 seconds at most, and only while it would still be
  // wanted: this panel open on that machine, with that launch still its last (request, when one
  // is named). Closing it, another machine, or signing out ends the wait (#cancelJump); a page
  // hidden is not jumped in, from the first try on (#973): a start seen in the background waits
  // for it to come back, within those 15 seconds.
  #jumpTo(id, hostId, request) {
    this.#cancelJump();
    const wanted = () => this.#open && this.#target?.hostId === hostId && (!request || this.service.get(hostId)?.request === request);
    if (!wanted()) { return; }
    if (!globalThis.document?.hidden && this.jump(id, hostId)) { return; }
    const until = Date.now() + 15000;
    const tick = () => {
      if (!wanted() || Date.now() > until) { this.#cancelJump(); return; }
      if (globalThis.document?.hidden) { return; }
      if (this.jump(id, hostId)) { this.#cancelJump(); }
    };
    this.#jumpVisibility = () => {
      if (!wanted() || Date.now() > until) { this.#cancelJump(); return; }
      if (globalThis.document?.hidden) {
        clearInterval(this.#jumpTimer);
        this.#jumpTimer = null;
      } else if (this.#jumpTimer === null) {
        this.#jumpTimer = setInterval(tick, 250);
      }
    };
    globalThis.document?.addEventListener?.('visibilitychange', this.#jumpVisibility);
    this.#jumpVisibility();
  }

  #cancelJump() {
    if (this.#jumpTimer !== null) { clearInterval(this.#jumpTimer); }
    this.#jumpTimer = null;
    globalThis.document?.removeEventListener?.('visibilitychange', this.#jumpVisibility);
    this.#jumpVisibility = null;
  }

  #sayLocal(text) {
    if (this.#saidLocal === this.#localSeq) { return; }
    this.#saidLocal = this.#localSeq;
    sayAlert(text);
  }

  #sayLaunch(entry, text) {
    const key = `${entry?.request} ${entry?.attempts} ${entry?.state} ${entry?.outcome}`;
    if (this.#saidLaunch.get(entry?.hostId) === key) { return; }
    this.#saidLaunch.set(entry?.hostId, key);
    sayAlert(text);
  }

  #show(entry) {
    const e = this.els;
    // Its session, as the Open button below goes by.
    const session = this.#sessionOf(entry);
    // Unconfirmed when it came, and seen to have started since: said as a start.
    if (entry?.state === 'done' && entry.outcome === 'unconfirmed' && this.#lateStarted.get(entry.hostId)?.request === entry.request) {
      entry = { ...entry, outcome: 'started', reason: null };
    }
    const gone = entry?.state === 'done' && entry.request === this.#busyEnded;
    let shown = entry && !gone ? describeLaunch(entry, { machineName: this.#target?.machineName, os: this.#target?.os, session, agentLabel: this.#agent(entry.answer?.agent)?.label }) : { text: '', tone: '' };
    // "Try again in a moment" is over once the moment is (LAUNCH_BUSY_PAUSE_MS); a resume held back
    // while discovery runs is the waiting form (progress), which the machine's own list ends.
    if (entry?.state === 'done' && entry.outcome === 'busy' && shown.tone === 'warn' && this.#busyFor !== entry.request) {
      this.#busyFor = entry.request;
      clearTimeout(this.#busyTimer);
      this.#busyTimer = setTimeout(() => {
        this.#busyEnded = entry.request;
        this.#show(this.#target ? this.service.get(this.#target.hostId) : null);
      }, LAUNCH_BUSY_PAUSE_MS);
    }
    // What the form says of its own settings stands over the last launch's words until one changes.
    if (entry?.state === 'done' && entry.request === this.#dismissed.get(entry.hostId)) { shown = { text: '', tone: '' }; }
    if (this.#localLine) { shown = this.#localLine; }
    this.root.dataset.launch = this.#localLine ? 'invalid' : !entry ? 'none' : entry.state !== 'done' ? entry.state : entry.outcome;
    // Said once: drawn again unchanged (each listing redraws it), a polite live region would say
    // it again.
    // A failure or refusal stops the person: said assertively, on the page's alert line, and so not
    // here too (9.1 A6; 6.15 rule 9). A refusal drawn as a warning is still a refusal.
    const refused = !this.#localLine && entry?.state === 'done' && entry.outcome === 'refused';
    const alert = !!shown.text && (shown.tone === 'bad' || refused);
    e.status.setAttribute('aria-live', alert ? 'off' : 'polite');
    if (e.status.textContent !== shown.text) { e.status.textContent = shown.text; }
    if (alert) { if (this.#localLine) { this.#sayLocal(shown.text); } else { this.#sayLaunch(entry, shown.text); } }
    e.status.className = `answer-status launch-status${shown.tone ? ` ${shown.tone}` : ''}`;
    this.root.setAttribute('aria-busy', launchPending(entry) ? 'true' : 'false');
    e.resend.hidden = entry?.state !== 'failed';
    e.resend.disabled = !!this.#target?.held;
    e.open.hidden = !(entry?.state === 'done' && session);
    this.#lock(entry);
  }

  // Not disabled when it can't be pressed: a disabled button loses focus, which fell to the top
  // of the page while a launch went (#369). #press does nothing meanwhile.
  #lock(entry = this.#target ? this.service.get(this.#target.hostId) : null) {
    const off = this.#pending(entry) || this.#signing || !!this.#target?.held;
    if (off) { this.els.launch.setAttribute('aria-disabled', 'true'); } else { this.els.launch.removeAttribute('aria-disabled'); }
  }
}
// #1008: Claude's Bypass Permissions warning, word for word, with its own two answers. Resolves true only on Yes, I accept.
function confirmBypass(machineName) {
  return new Promise((resolve) => {
    let yes = false;
    const no = h('button', { type: 'button', class: 'button secondary', onclick: () => sheet.close() }, 'No, exit');
    const accept = h('button', { type: 'button', class: 'button primary', onclick: () => { yes = true; sheet.close(); } }, 'Yes, I accept');
    const content = [
      h('p', null, `Claude on ${machineName ?? 'the machine'} starts with Allow all, and shows this warning first. Your answer here is its answer there:`),
      h('p', { class: 'trust-warning bypass-warning', id: 'bypass-warning' }, BYPASS.warning),
    ];
    const sheet = openSheet({ title: "Claude's Bypass Permissions warning", kind: 'alert', cancelLabel: null, content, footer: [no, accept], initialFocus: no, describedBy: 'bypass-warning',
      onClose: () => resolve(yes) });
  });
}
