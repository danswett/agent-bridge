// Launching and resuming sessions: docs/protocol/v1-launch.md. Mirrors
// src/AgentBridge.Protocol/Launch.cs: the op names, the tolerant reading of launch.options and
// of a launch's result, and checkLaunch, which is LaunchProtocol.Check case for case, with its
// wording, so a launch the machine would refuse is never sent.
import { readAgent } from './protocol.js';
import { INVISIBLE } from './answers.js';
import { BRAND } from './brand.js';

export const LAUNCH = Object.freeze({
  capability: 'sessions.launch',
  options: 'launch.options',
  // A host offering notice announces each change to what launch.options answers, as the event changed { version } (#7698).
  notice: 'launch.options.notice',
  changed: 'launch.options.changed',
  launch: 'session.launch',
});

export const LAUNCHERS = Object.freeze(['agency', 'copilot', 'claude', 'codex']);
// The kinds whose headless keeper sends a launch's attachments with its first prompt (LaunchProtocol.HeadlessAttachments).
const HEADLESS_ATTACHMENTS = Object.freeze(['copilot']);
export const ASK = 'ask';
export const ALLOW_ALL = 'allowAll';
export const MAX_PROMPT = 16 * 1024;
// ui.md 6.15 rule 7: where a machine's folders are approved. No client approves one remotely: a
// Windows host's in its app's Settings, any other at its terminal.
export const approveRoute = (name, os) => (os === 'windows'
  ? `approve a folder at ${name}, in the ${BRAND.name} app's Settings`
  : `at ${name}, run: agent-bridge-host workspace add <folder>`);
// ui.md 6.15 rule 8 (#7712): what a refusal is, read from the host's code where it gives one, else
// its fixed phrasing; anything else is 'other', shown in the host's words. control: the picker named.
// A workspace refusal names no value; any other always quotes one after the machine's name, which
// may itself say " for ", so the value is required there, never optional.
const NOT_OFFERED = /^(agent|profile|model|effort|context) not offered by .*: '([^']*)'(?: for [^;]*)?; it offers/;
const NO_WORKSPACE = /^(workspace) not offered by [^;]*; it offers/;
const UNKNOWN = /^Unknown (agent|workspace|profile|model|effort|context) '([^']*)'/;
export function classifyRefusal(reason, code) {
  if (code === 'kill-switch' || /^(launching is turned off|agent launch is off)/.test(reason ?? '')) { return { kind: 'off' }; }
  if (!reason) { return { kind: 'other' }; }
  if (reason.startsWith('no workspace is approved')) { return { kind: 'noFolder', control: 'workspace' }; }
  const m = NOT_OFFERED.exec(reason) ?? NO_WORKSPACE.exec(reason) ?? UNKNOWN.exec(reason);
  return m ? { kind: 'notOffered', control: m[1], value: m[1] === 'workspace' ? null : m[2] || null } : { kind: 'other' };
}
// ui.md 6.15 rule 5 (#7713): a fleet name suggested from the agent and workspace, in the host's characters only, with " 2", " 3" past
// a name taken; room is kept for the number. Empty when nothing is left of them.
export function suggestFleetName(agentLabel, workspace, taken) {
  const base = `${agentLabel ?? ''} ${workspace ?? ''}`.replace(/[^A-Za-z0-9_.+()-]+/g, ' ').trim().slice(0, 61).trim();
  if (!base || !agentLabel) { return ''; }
  for (let i = 1; i < 100; i++) { const name = i === 1 ? base : `${base} ${i}`; if (!taken(name)) { return name; } }
  return '';
}
const MAX_NAME = 256;
const MAX_ATTACHMENTS = 10;
const MAX_COMMAND_BODY = 2048;
const MAX_COMMAND_KEY = 96;
const MAX_COMMAND_MAC = 64;
const TUNING = /^[A-Za-z0-9][A-Za-z0-9._:[\]-]{0,127}$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
// The host's fleet name rule (FleetNames.IsValidName): the host checks it, and duplicates, again.
export const FLEET_NAME = /^[A-Za-z0-9 _.+()-]{1,64}$/;

export const LaunchOutcomes = Object.freeze(['started', 'unconfirmed', 'busy', 'refused', 'failed']);
// Something may have started: an outcome from a newer host is never read as refused.
export const readLaunchOutcome = (v) => (LaunchOutcomes.includes(v) ? v : 'unconfirmed');

const utf8 = (s) => new TextEncoder().encode(s).length;
const cut = (s) => { let out = ''; for (const ch of s) { if (utf8(out + ch) > 64) { break; } out += ch; } return out; };
const isControl = (c) => /[\u0000-\u001f\u007f-\u009f]/.test(c);
const commandPart = (s, max) => typeof s === 'string' && s.length > 0 && s.length <= max && !/[^A-Za-z0-9_-]/.test(s);
// LaunchProtocol.IsAssignment: ids only, never titles or other text (#9062).
const MAX_ASSIGNMENT_REFERENCES = 4;
const INT32_MAX = 2147483647; // the host reads the numbers as Int32
const ASSIGNMENT_NAME = /^[A-Za-z0-9._-]{1,100}$/;
const ids = (n) => n == null || (Array.isArray(n) && n.every((i) => Number.isInteger(i) && i > 0 && i <= INT32_MAX) && new Set(n).size === n.length);
const isAssignment = (a) => {
  const repo = typeof a.repository === 'string' ? a.repository.split('/') : [];
  return typeof a.project === 'string' && ASSIGNMENT_NAME.test(a.project) && repo.length === 2 && repo.every((s) => ASSIGNMENT_NAME.test(s))
    && ids(a.workItems) && ids(a.prs) && (a.workItems?.length ?? 0) + (a.prs?.length ?? 0) <= MAX_ASSIGNMENT_REFERENCES;
};

// Null when the launch can be sent; otherwise why not, in the host's words.
export function checkLaunch(l) {
  if (l.fleetName != null && (l.resume != null || l.transfer != null)) { return 'fleetName is only for a new session'; }
  if (l.agent != null && !LAUNCHERS.includes(l.agent)) { return `unknown agent '${cut(l.agent)}'; this protocol launches ${LAUNCHERS.join(', ')}`; }
  // #8288 row 11: attachments go with a headless launch's first prompt only for a kind whose keeper sends them.
  if (l.headless === true && (l.attachments?.length ?? 0) > 0 && l.agent != null && !HEADLESS_ATTACHMENTS.includes(l.agent)) {
    return `headless ${cut(l.agent)} can't take attachments yet`;
  }
  if (l.headless === true && (!['copilot', 'codex'].includes(l.agent) || l.resume != null || l.transfer != null || l.oneShot === true)) {
    return 'headless is only for an explicit new copilot or codex session, without oneShot';
  }
  // Plan mode is a headless Codex session's alone: only there does the host start the turns.
  if (l.plan === true && (l.agent !== 'codex' || l.headless !== true)) { return 'plan is only for a headless codex session'; }
  for (const name of ['workspace', 'resume', 'profile', 'model', 'effort', 'context']) {
    const v = l[name];
    if (v == null) { continue; }
    if (utf8(v) > MAX_NAME) { return `the ${name} is longer than ${MAX_NAME} bytes`; }
    if ([...v].some(isControl)) { return `the ${name} holds control characters`; }
  }
  for (const name of ['model', 'effort', 'context']) {
    const v = l[name];
    if (v && !TUNING.test(v)) { return `'${cut(v)}' is not a ${name} any agent offers`; }
  }
  if (l.resume != null && l.workspace != null) { return 'a resumed session reopens in its own folder; name a workspace or a session to resume, not both'; }
  if (l.resume === '') { return 'the session to resume is empty'; }
  if (l.transfer != null) {
    if (l.resume != null) { return 'a transferred session is brought from another machine; name a session to resume or one to transfer, not both'; }
    if (l.workspace == null) { return 'a session from another machine has no folder here; name the workspace it opens in'; }
    const t = l.transfer;
    if (typeof t.from !== 'string' || t.from.length !== 32 || !/^[0-9a-f]{32}$/.test(t.from)) { return 'transfer.from must be the device id of the machine the session is on'; }
    if (typeof t.session !== 'string' || !UUID.test(t.session)) { return 'transfer.session must be the UUID of a session on that machine'; }
    if (t.command == null) { return 'transfer.command is missing: a transfer needs a command signed by the device asking for it'; }
    if (!commandPart(t.command.body, MAX_COMMAND_BODY) || !commandPart(t.command.by, MAX_COMMAND_KEY) || !commandPart(t.command.mac, MAX_COMMAND_MAC)) { return 'the signed command is malformed'; }
  }
  if (l.workspace === '') { return 'the workspace is empty'; }
  if (l.permissions != null && l.permissions !== ASK && l.permissions !== ALLOW_ALL) { return `unknown permissions '${cut(l.permissions)}'; use '${ASK}' or '${ALLOW_ALL}'`; }
  const attachments = l.attachments ?? [];
  if (attachments.length > MAX_ATTACHMENTS) { return `a launch carries at most ${MAX_ATTACHMENTS} attachments`; }
  if (attachments.some((a) => !a || typeof a.id !== 'string' || !UUID.test(a.id))) { return 'each attachment must be the UUID of one sent with attachment.start'; }
  if (new Set(attachments.map((a) => a.id.toLowerCase())).size !== attachments.length) { return 'the same attachment is in the launch twice'; }
  if (l.assignment != null) {
    if (l.claim == null) { return 'assignment requires claim'; }
    if (!isAssignment(l.assignment)) { return `assignment holds ids only: a project, an owner/name repository and at most ${MAX_ASSIGNMENT_REFERENCES} distinct positive work item and PR numbers`; }
  }
  const prompt = l.prompt ?? '';
  if (utf8(prompt) > MAX_PROMPT) { return `the prompt is longer than ${MAX_PROMPT / 1024} KiB; send the rest as an attachment or a reply once it has started`; }
  // Judged by its first visible character, as the host does (INVISIBLE, #448).
  const first = [...prompt].find((c) => !INVISIBLE.test(c));
  if (first === '/') { return 'a prompt cannot start with /, which the agent would run as a command; type commands at the machine'; }
  if (first === '!') { return 'a prompt cannot start with !, which the agent would run as a shell command; type commands at the machine'; }
  return null;
}

// The prompt as the agent receives it: one line.
export function flattenPrompt(prompt) {
  return [...(prompt ?? '')].map((c) => (isControl(c) || c === '\u2028' || c === '\u2029' ? ' ' : c)).join('').trim();
}

const str = (v) => (typeof v === 'string' ? v : null);
const obj = (v) => (v !== null && typeof v === 'object' && !Array.isArray(v) ? v : null);
const strings = (v, max = 64) => (Array.isArray(v) ? [...new Set(v.filter((x) => typeof x === 'string' && x.length > 0))].slice(0, max) : []);

// launch.options, as the form uses it. Anything unreadable is left out, never guessed at: a
// launcher this client does not know cannot be launched from it.
// launch.options.changed's data, as the host reads it: a version missing or of the wrong type is 0,
// which no answer names, so it still reads as a change.
export function readLaunchOptionsChanged(raw) {
  return { version: Number.isSafeInteger(raw?.version) ? raw.version : 0 };
}

// launch.options asked with ifVersion (#7697 H2): { unchanged: true, version } when the answer carries unchanged at all (a version
// missing or of the wrong type is 0, which no ask names), else the whole answer.
export function readLaunchOptionsAnswer(raw) {
  return obj(raw) && Object.hasOwn(raw, 'unchanged') ? { unchanged: true, ...readLaunchOptionsChanged(raw) } : readLaunchOptions(raw);
}

export function readLaunchOptions(raw) {
  const o = obj(raw) ?? {};
  const agents = (Array.isArray(o.agents) ? o.agents : []).map((a) => {
    const x = obj(a);
    if (!x || !LAUNCHERS.includes(x.id)) { return null; }
    const d = obj(x.defaults) ?? {};
    return {
      id: x.id,
      label: str(x.label) ?? x.id,
      kind: readAgent(x.kind),
      models: strings(x.models),
      efforts: strings(x.efforts),
      contexts: strings(x.contexts),
      profiles: Array.isArray(x.profiles) ? strings(x.profiles) : null,
      defaults: { model: str(d.model), effort: str(d.effort), context: str(d.context), profile: str(d.profile) },
      attachments: x.attachments === true,
      needsPrompt: x.needsPrompt === true,
      // The host would admit a headless launch of it now, and may be asked for Plan mode with one (v1-launch.md).
      headless: x.headless === true,
      plan: x.plan === true,
    };
  }).filter(Boolean);
  const workspaces = (Array.isArray(o.workspaces) ? o.workspaces : []).map((w) => {
    const x = obj(w);
    return x && str(x.label) ? { label: x.label, path: str(x.path) ?? '', isolate: x.isolate === true } : null;
  }).filter(Boolean);
  const resumable = (Array.isArray(o.resumable) ? o.resumable : []).map((r) => {
    const x = obj(r);
    if (!x || !str(x.id) || !LAUNCHERS.includes(x.launcher)) { return null; }
    return { id: x.id, agent: readAgent(x.agent), launcher: x.launcher, title: str(x.title) ?? x.id, cwd: str(x.cwd), workspace: str(x.workspace), updatedAt: str(x.updatedAt) };
  }).filter(Boolean);
  const incomplete = obj(o.resumableIncomplete);
  const d = obj(o.defaults) ?? {};
  return {
    agents,
    workspaces,
    resumable,
    ...(incomplete && Number.isSafeInteger(incomplete.omitted) && incomplete.omitted > 0
      ? { resumableIncomplete: { omitted: incomplete.omitted, reason: str(incomplete.reason) } } : {}),
    defaults: {
      agent: agents.some((a) => a.id === d.agent) ? d.agent : agents[0]?.id ?? null,
      workspace: workspaces.some((w) => w.label === d.workspace) ? d.workspace : workspaces[0]?.label ?? null,
      permissions: d.permissions === ALLOW_ALL ? ALLOW_ALL : ASK,
    },
    busy: str(o.busy),
    // The host admits a headless Copilot launch now (agents.headless.copilot on): the form may offer its Headless tick. Null when it
    // does not say, so agents[copilot].headless may; a stated false wins.
    headless: typeof o.headless === 'boolean' ? o.headless : null,
    // L1b: false beside an offered Headless tick while the person's agents.headless.forms is off (that session's forms are cancelled);
    // null otherwise, read as on.
    headlessForms: o.headlessForms === false ? false : null,
    // #8558: with headless, the permissions a headless launch needs (allowAll: a headless session cannot answer permission prompts).
    headlessPermissions: str(o.headlessPermissions),
    trust: (Array.isArray(o.trust) ? o.trust : []).map(readTrustQuestion).filter(Boolean),
    // #1008: the machine takes this device's yes to Claude's Bypass Permissions warning now (BYPASS).
    bypass: o.bypass === true,
    // From a host with launch.options.notice: the answer's version, which its notices name.
    ...(Number.isSafeInteger(o.version) ? { version: o.version } : {}),
  };
}

// session.launch's result: { outcome, reason, code, session, launched, trust }.
export function readLaunchResult(raw) {
  const r = obj(raw) ?? {};
  const l = obj(r.launched);
  return {
    outcome: readLaunchOutcome(r.outcome),
    reason: str(r.reason),
    code: str(r.code),
    session: str(r.session),
    launched: l ? {
      agent: str(l.agent), workspace: str(l.workspace), resume: str(l.resume), cwd: str(l.cwd), worktree: l.worktree === true, permissions: str(l.permissions),
      transfer: obj(l.transfer) && str(l.transfer.from) ? { from: l.transfer.from, session: str(l.transfer.session), bytes: typeof l.transfer.bytes === 'number' ? l.transfer.bytes : null } : null,
    } : null,
    trust: readTrustQuestion(r.trust),
  };
}

// ---- folder trust: docs/protocol/v1-launch.md, "Folder trust" ----
// Mirrors src/AgentBridge.Protocol/LaunchTrust.cs. A launched agent asking whether to trust its
// folder, which a person may answer from here (Trust or Quit) where the machine allows it.

export const TRUST = Object.freeze({
  capability: 'launch.trust',
  answer: 'launch.trust.answer',
  trust: 'trust',
  quit: 'quit',
});

// The signed command's action: one choice's command cannot be sent as the other.
export const trustAction = (choice) => `launch.trust:${choice}`;

// #1008: a person's own yes to Claude's Bypass Permissions warning, signed for one launch and sent as session.launch's bypass. Mirrors
// TrustProtocol.Bypass, BypassWarning and BypassShown: the words are Claude's, shown whole, and shown is their digest, so the yes is to
// exactly these words. A yes the machine would not take refuses the whole launch, so it is asked for only where launch.options says bypass.
export const BYPASS = Object.freeze({
  action: 'launch.bypass:accept',
  warning: 'WARNING: Claude Code running in Bypass Permissions mode\n\n'
    + 'In Bypass Permissions mode, Claude Code will not ask for your approval before running potentially dangerous commands.\n'
    + 'This mode should only be used in a sandboxed container/VM that has restricted internet access and can easily be restored if damaged.\n\n'
    + 'By proceeding, you accept all responsibility for actions taken while running in Bypass Permissions mode.',
  shown: 'f393d5816894840d6761ac363bc00517e4167be73f44358bbda66b5053082f11',
});

// Whether a launch with these settings meets Claude's warning, and the machine would take this device's yes to it: a new local
// launch only; a resumed, transferred or restored one keeps the machine-side warning (v1-launch.md, bypass).
export const asksBypass = (options, launch) => options?.bypass === true && launch.agent === 'claude' && launch.permissions === ALLOW_ALL && launch.headless !== true
  && launch.resume == null && launch.transfer == null;

export const TrustOutcomes = Object.freeze(['started', 'declined', 'unconfirmed', 'refused']);
// Something may have been typed: an outcome from a newer host is never read as refused.
export const readTrustOutcome = (v) => (TrustOutcomes.includes(v) ? v : 'unconfirmed');

// A question as the machine describes it; null when it has no id or folder to show.
export function readTrustQuestion(raw) {
  const q = obj(raw);
  if (!q || !str(q.id) || !str(q.folder)) { return null; }
  return {
    id: q.id,
    agent: str(q.agent),
    kind: readAgent(q.kind),
    label: str(q.label) ?? str(q.agent) ?? 'The agent',
    workspace: str(q.workspace),
    folder: q.folder,
    root: str(q.root),
    rootNote: str(q.rootNote),
    warning: str(q.warning),
    askedAt: str(q.askedAt),
    answerable: q.answerable === true,
    atMachine: str(q.atMachine),
    // Set only once the machine stopped reading the window: when it last saw the question there.
    ...(str(q.wasAskingAt) ? { wasAskingAt: q.wasAskingAt } : {}),
  };
}

// launch.trust.answer's result: { outcome, reason, session }.
export function readTrustResult(raw) {
  const r = obj(raw) ?? {};
  return { outcome: readTrustOutcome(r.outcome), reason: str(r.reason), session: str(r.session) };
}
