// The shared protocol vectors (docs/protocol/vectors, README.md there), replayed through this
// app's own reading, checks and request building. The C# records generate them, and
// tests/AgentBridge.Protocol.Tests replays the same files, so a field renamed or a limit moved
// on one side fails here until this side follows. Where the two disagree today the vector file
// lists a known difference with its issue; each is checked to still differ, so fixing one fails
// here until its entry goes (tests/AgentBridge.Protocol.Tests/KnownDifferences.cs).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';
import {
  readActivity, readAnswerResult, readReplyResult, readReplyAttachmentBinding, readAttachmentState, readBackground, readDiscoveryHeld, readHello, readOwn, readProgress,
  readQuestion, readSession, readSource, readStopResult, readSubagent, readTool,
} from '../../js/protocol.js';
import { checkAnswer } from '../../js/answers.js';
import { checkReply } from '../../js/replies.js';
import { checkHistoryRequest, readDelegateEvent, readHistoryResult, readPart, readPrompt, readStart, readTurn } from '../../js/history.js';
import { briefDigestOf, checkLaunch, readBriefPreview, readLaunchOptions, readLaunchOptionsChanged, readLaunchResult, readTrustQuestion, readTrustResult } from '../../js/launch.js';
import { acceptOf, nowArgs, readBusy, readUpdateCommandResult, readUpdateState } from '../../js/update.js';
import { readSignInDevices } from '../../js/signin-devices.js';
import { readUsage } from '../../js/usage.js';
import { readDiagnostics } from '../../js/diagnostics.js';
import * as loadReaders from '../../js/load-feed.js';
import { HostClient } from '../../js/host-client.js';
import { PatchError, applyPatch, readPatch, readHandles } from '../../js/session-patch.js';
import { SessionsStore } from '../../js/sessions-store.js';
import { AnswerService } from '../../js/answer-service.js';
import { ReplyService } from '../../js/reply-service.js';
import { StopService } from '../../js/stop-service.js';
import { LaunchService } from '../../js/launch-service.js';
import { prepareAttachment, uploadAttachment } from '../../js/attachments.js';
import { P256KeyPair } from '../../js/noise-p256.js';
import { deviceIdOf } from '../../js/identity.js';
import { fromBase64url, toBase64url } from '../../js/blobs.js';
import { fromUtf8 } from '../../js/bytes.js';
import { signCommand } from '../../js/transfer.js';

const pwa = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const folder = path.join(pwa, '..', 'docs', 'protocol', 'vectors');
const load = (name) => JSON.parse(readFileSync(path.join(folder, name), 'utf8'));
const SIGNED = 'signed-command.json';
// Recorded sessions patched as a host sends them: not records, replayed on their own below.
const PATCHES = 'session-patches.json';
// The channel's IK handshake, not records: test/unit/channels.test.mjs replays it.
const NOISE = 'noise-ik-p256.json';
// The signed agent-command envelope's vectors (#722) are not records either; C# replays them.
const ENVELOPE = 'agent-envelope.json';
// Registry signature bytes are replayed by test/unit/fleet-signing-vectors.test.mjs.
const FLEET_SIGNING = 'fleet-registry-signing.json';
// The device roster's encoding, not records: test/unit/roster-vectors.test.mjs replays it.
const ROSTER = 'roster.json';
// The roster's acceptance-rule scenarios, not records: test/unit/roster-state.test.mjs replays them.
const ROSTER_STATE = 'roster-state.json';
// The roster's vetoes, person commands and attestations: test/unit/roster-commands.test.mjs replays them.
const ROSTER_COMMANDS = 'roster-commands.json';
const ROLE_CLAIM = 'role-claim.json'; // A role claim's bytes, not records: RoleClaimVectorTests.cs replays them (C# only for now).
const ORDER_RECORDS = 'order-records.json'; // The sealed order record's plaintext, not records: order-record.test.mjs replays it.
const ACCOUNT_KEY = 'account-key.json'; // Cryptographic reference bytes: account-key.test.mjs replays them.
const files = readdirSync(folder).filter((f) => f.endsWith('.json') && f !== SIGNED && f !== PATCHES && f !== NOISE && f !== ENVELOPE && f !== FLEET_SIGNING && f !== ROSTER && f !== ROSTER_STATE && f !== ROSTER_COMMANDS && f !== ROLE_CLAIM && f !== ORDER_RECORDS && f !== ACCOUNT_KEY).sort().map((f) => [f, load(f)]);
const records = new Map(files.flatMap(([file, json]) => Object.entries(json.records).map(([name, r]) => [name, { ...r, file, contexts: json.contexts }])));
const known = new Map(files.flatMap(([, json]) => json.knownDifferences).filter((d) => d.differs === 'pwa').map((d) => [`${d.vector}:${d.step}`, d]));

// ---- harness ----

// A transport the test plays the host on, as test/unit/host-client.test.mjs does.
function fakeTransport() {
  return {
    sent: [],
    onmessage: null,
    onclose: null,
    send(m) { this.sent.push(m); return Promise.resolve(); },
    close() {},
    host(m) { this.onmessage(JSON.parse(JSON.stringify(m))); },
    lastRequest(op) { return [...this.sent].reverse().find((m) => m.op === op); },
  };
}
const flush = () => new Promise((r) => setImmediate(r));
async function respond(t, op, result) {
  await flush();
  t.host({ re: t.lastRequest(op).id, ok: true, result });
}
async function subscribed({ patch = false, resumed = false, held = [] } = {}) {
  const store = new SessionsStore();
  for (const id of held) { store.upsert({ id, agent: 'copilot', status: 'idle', activity: {} }); }
  if (resumed) { Object.assign(store, { instance: 'run-1', revision: 1, whole: true }); }
  const t = fakeTransport();
  const client = new HostClient(t, { store, timeoutMs: 1000 });
  const p = client.subscribe({ patch: patch || resumed, instance: 'run-1' });
  await respond(t, 'sessions.subscribe', { revision: 1, count: 0, ...(resumed ? { resumed: true } : {}) });
  await p;
  return { t, client, store };
}

// The service worker, against a stubbed scope (as test/unit/sw.test.mjs runs it), showing one push.
const SCOPE = 'https://danswett.github.io/agent-bridge/';
async function shown(message) {
  const handlers = {};
  const list = [];
  const self = {
    registration: { scope: SCOPE, showNotification: async (title, options) => { list.push({ title, ...options }); }, getNotifications: async () => [] },
    clients: { matchAll: async () => [], openWindow: async () => {}, claim() {} },
    addEventListener: (type, fn) => { handlers[type] = fn; },
    skipWaiting() {},
  };
  vm.runInNewContext(readFileSync(path.join(pwa, 'sw.js'), 'utf8'), { self, location: new URL(SCOPE), URL, caches: {}, fetch });
  let done;
  handlers.push({ data: { json: () => JSON.parse(JSON.stringify(message)) }, waitUntil: (p) => { done = p; } });
  await done;
  const n = JSON.parse(JSON.stringify(list[0]));
  // Back into the payload's own names, to hold against the vector.
  return {
    notification: {
      title: n.title, body: n.body, tag: n.tag, lang: n.lang, silent: n.silent, navigate: n.data.url,
      // A group stands for no one session: the wire says "", which the worker reads as none.
      data: { kind: n.data.kind, machine: n.data.machine, session: n.data.session ?? (['group', 'failures'].includes(n.data.kind) ? '' : undefined), question: n.data.question, class: n.data.class, sessions: n.data.sessions, failures: n.data.failures, reminder: n.data.reminder },
    },
  };
}

// What one service sends for one press, with request as the vector's.
async function sentBy(Service, op, request, submit) {
  let data;
  const client = {
    closed: false,
    [op]: async (d) => { data = JSON.parse(JSON.stringify(d)); return { outcome: 'delivered' }; },
    attachmentStart: async (d) => ({ received: d.size, complete: true }),
  };
  submit(new Service({ current: () => ({ client, hostId: 'h' }), uuid: () => request, retryMs: 60000 }));
  for (let i = 0; i < 20 && data === undefined; i++) { await flush(); }
  return data;
}

// Every part of the vector's JSON appears, as it is, in what the PWA read, but for the parts it
// does not read (unread, by path, with [] for any element of a list).
function holds(read, wire, unread = [], at = '') {
  if (unread.includes(at)) { return; }
  const where = at || 'the record';
  if (Array.isArray(wire)) {
    assert.ok(Array.isArray(read), `${where}: read as ${JSON.stringify(read)}, not a list`);
    assert.equal(read.length, wire.length, `${where}: ${read.length} entries read of ${wire.length}`);
    wire.forEach((w, i) => holds(read[i], w, unread, `${at}[]`));
  } else if (wire !== null && typeof wire === 'object') {
    assert.ok(read !== null && typeof read === 'object', `${where}: read as ${JSON.stringify(read)}`);
    for (const [k, w] of Object.entries(wire)) { holds(read[k], w, unread, at ? `${at}.${k}` : k); }
  } else {
    assert.equal(read, wire, `${where}: read as ${JSON.stringify(read)}, sent as ${JSON.stringify(wire)}`);
  }
}

// ---- what the PWA does with each record ----

// Records a host sends, by how the PWA reads them: read returns what the views get, or null when
// it drops the record. unread: the parts it has no use for. refuses: false, with why, when it
// cannot drop one it fails to read.
const SESSION_ID = '4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b';
const ESCAPED_MESSAGE = () => records.get('Question').valid.find((v) => v.name === 'an-escaped-approval').json.message;
// A snapshot section as readDiagnostics reads it: within the vectors' whole snapshot, so a
// section it refuses drops the snapshot it came in.
const inSnapshot = (key) => (j) => {
  const s = JSON.parse(JSON.stringify(records.get('DiagnosticsSnapshot').valid.find((v) => v.name === 'a-machine').json));
  return readDiagnostics({ ...s, [key]: j })?.[key] ?? null;
};
const READS = {
  MachineLoad: { read: (j) => loadReaders.readMachineLoad(j), exact: true },
  SessionLoad: { read: (j) => loadReaders.readSessionLoad(j), exact: true },
  MachineLoadCpu: { read: (j) => loadReaders.readMachineLoadCpu(j), exact: true },
  MachineLoadMemory: { read: (j) => loadReaders.readMachineLoadMemory(j), exact: true },
  UnattributedLoad: { read: (j) => loadReaders.readUnattributedLoad(j), exact: true },
  MachineInfo: { read: (j) => readHello({ protocol: 1, machine: j, capabilities: [] }).machine, unread: ['role', 'fleetFlags'] },
  HelloResult: { read: readHello },
  ToolCall: { read: readTool },
  Option: { read: (j) => readQuestion({ fields: [{ name: 'f', type: 'choice', options: [j] }] }).fields[0].options[0] ?? null },
  Field: { read: (j) => readQuestion({ fields: [j] }).fields[0] ?? null },
  FieldConstraints: { read: (j) => readQuestion({ fields: [{ name: 'f', type: 'number', constraints: j }] }).fields[0].constraints },
  Question: { read: readQuestion },
  // One the PWA cannot read is dropped for a hold at the machine that keeps nothing of it (no shown).
  // Its marks are checked against the message they are of: the escaped approval's own.
  EscapedText: { read: (j) => { const e = readQuestion({ kind: 'approval', message: ESCAPED_MESSAGE(), escaped: j }).escaped; return e?.shown === null ? null : e; } },
  Background: { read: readBackground },
  ActivitySource: { read: readSource },
  OwnActivity: { read: readOwn },
  Activity: { read: readActivity },
  Subagent: { read: readSubagent },
  // attention (#800) is read from the PWA's own slice of it on; until then the status beside it is shown.
  Session: { read: readSession, unread: ['attention', 'transcript_bytes', 'transcript_bytes_unavailable', 'transcript_observation'] },
  QueueDeferral: { read: (j) => readSession({ id: SESSION_ID, queueDeferral: j }).queueDeferral },
  DiscoveryHeld: { read: readDiscoveryHeld },
  // As listAll pages through it: the cursor it reads is the one it sends for the next page.
  SessionList: {
    read: async (j) => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).listAll({ maxPages: 2 });
      await respond(t, 'sessions.list', j);
      await flush();
      const next = t.sent[1]?.data?.cursor;
      if (t.sent.length > 1) { t.host({ re: t.sent[1].id, ok: true, result: { sessions: [], revision: j.revision } }); }
      const { sessions, revision } = await p;
      return { sessions, revision, ...(next === undefined ? {} : { next }) };
    },
    // The live view takes the hold from sessions.synced instead.
    unread: ['discoveryHeld'],
  },
  SessionsSynced: {
    // A resumed snapshot's (with live) as a client holding each session it names; any other as a
    // fresh snapshot's. One the PWA cannot take ends no snapshot, and reads as dropped.
    read: async (j) => {
      const live = Array.isArray(j?.live) && j.live.every((id) => typeof id === 'string') ? j.live : null;
      const { t, client, store } = await subscribed(live ? { resumed: true, held: live } : {});
      t.host({ ev: 'sessions.synced', seq: 1, data: j });
      client.close();
      if (!client.synced) { return null; }
      return { revision: store.revision, discoveryHeld: store.held, ...(live ? { live: live.filter((id) => store.has(id)) } : {}) };
    },
  },
  DiscoveryChanged: {
    read: async (j) => {
      const { t, store } = await subscribed();
      t.host({ ev: 'discovery.changed', seq: 1, data: j });
      return { discoveryHeld: store.held };
    },
  },
  SessionRemoved: {
    // After the snapshot, where a removal's revision is the one a reconnect resumes from.
    read: async (j) => {
      const { t, store } = await subscribed({ patch: true });
      t.host({ ev: 'session.upsert', seq: 1, data: { id: SESSION_ID, agent: 'copilot', status: 'idle', activity: {} } });
      t.host({ ev: 'sessions.synced', seq: 2, data: { revision: 1 } });
      let removed = null;
      store.onChange((c) => { if (c.type === 'remove') { removed = c.id; } });
      t.host({ ev: 'session.remove', seq: 3, data: j });
      return removed === null ? null : { id: removed, revision: store.revision };
    },
  },
  SessionPatch: { read: readPatch },
  SubagentsPatch: { read: (j) => readPatch({ id: SESSION_ID, subagents: j })?.subagents ?? null },
  AnswerResult: { read: readAnswerResult },
  // An answer's or a reply's progress frame and its result's timings, which only a host asked
  // for progress sends (#600): read as the service gets them.
  DeliveryProgress: { read: readProgress },
  DeliveryTimings: { read: (j) => readAnswerResult({ outcome: 'delivered', timings: j }).timings ?? {} },
  ReplyResult: { read: readReplyResult, unread: ['input'] },
  ReplyAttachmentBinding: { read: readReplyAttachmentBinding },
  StopResult: { read: readStopResult },
  // session.history's page and the records in it, as the history store gets them (#292).
  HistoryResult: { read: readHistoryResult },
  HistoryStart: { read: readStart },
  HistoryTurn: { read: readTurn },
  HistoryPrompt: { read: readPrompt },
  HistoryPart: { read: readPart },
  DelegateEvent: { read: readDelegateEvent },
  AttachmentState: { read: readAttachmentState },
  AttachmentDiscarded: {
    read: async (j) => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).attachmentDiscard('x');
      await respond(t, 'attachment.discard', j);
      return { discarded: await p };
    },
  },
  // The notice for a partial list is #95 S3's; until then the PWA does not read it.
  LaunchOptions: { read: readLaunchOptions, unread: ['resumableIncomplete'] },
  LaunchOptionsChanged: { read: readLaunchOptionsChanged },
  LaunchAgent: { read: (j) => readLaunchOptions({ agents: [j] }).agents[0] ?? null },
  LaunchTuning: { read: (j) => readLaunchOptions({ agents: [{ id: 'copilot', label: 'Copilot', kind: 'copilot', defaults: j }] }).agents[0].defaults },
  LaunchWorkspace: { read: (j) => readLaunchOptions({ workspaces: [j] }).workspaces[0] ?? null },
  ResumableSession: { read: (j) => readLaunchOptions({ resumable: [j] }).resumable[0] ?? null },
  // what a host's brief.preview answered, as the launch form shows it.
  BriefPreviewResult: { read: readBriefPreview, exact: true },
  // The form shows where a launch went, not what it was started with.
  LaunchResult: { read: readLaunchResult, unread: ['launched.profile', 'launched.model', 'launched.effort', 'launched.context'] },
  LaunchedWith: { read: (j) => readLaunchResult({ launched: j }).launched, unread: ['profile', 'model', 'effort', 'context'] },
  LaunchedTransfer: { read: (j) => readLaunchResult({ launched: { agent: 'claude', transfer: j } }).launched.transfer },
  TrustQuestion: { read: readTrustQuestion },
  TrustAnswerResult: { read: readTrustResult },
  // Update now's fields (#1159) are read from its client slice (3) on.
  UpdateState: { read: readUpdateState, unread: ['bytes', 'total', 'downloaded', 'installing', 'leaving', 'back', 'mode', 'checksHeldUntil', 'policy', 'last.step'] },
  UpdateResult: { read: (j) => readUpdateState({ last: j }).last, unread: ['step'] },
  UpdateCommandResult: { read: readUpdateCommandResult, unread: ['state.bytes', 'state.total', 'state.downloaded', 'state.installing', 'state.leaving', 'state.back', 'state.mode', 'state.checksHeldUntil', 'state.policy', 'state.last.step'] },
  // What Update now would go over, and one session of it (#1159), as a confirmation shows them.
  UpdateBusy: { read: readBusy },
  UpdateBusySession: { read: (j) => readBusy({ working: 1, waiting: 0, sessions: [j] }).sessions[0] ?? null },
  SignInDevices: { read: readSignInDevices },
  SignInDevice: { read: (j) => readSignInDevices({ state: 'ready', devices: [j] })?.devices[0] ?? null },
  UsageReport: { read: readUsage },
  AgentUsage: { read: (j) => readUsage({ agents: [j] }).agents[0] ?? null },
  UsageWindow: { read: (j) => readUsage({ agents: [{ agent: 'copilot', label: 'Copilot', windows: [j] }] }).agents[0].windows[0] ?? null },
  UsageReader: { read: (j) => readUsage({ agents: [{ agent: 'copilot', label: 'Copilot', readBy: j }] }).agents[0].readBy },
  // Every push must show something, or iOS revokes the app's notifications (sw.js): the worker
  // shows a generic notice for whatever it cannot read, and never drops one.
  // agent: a signIn notice's (#800), which the worker shows only as its title and body.
  PushMessage: { read: shown, unread: ['web_push', 'notification.data.v', 'notification.data.at', 'notification.data.agent'], refuses: 'a push is always shown' },
  PushNotification: { read: async (j) => (await shown({ notification: j })).notification, unread: ['data.v', 'data.at', 'data.agent'], refuses: 'a push is always shown' },
  PushNoticeData: { read: async (j) => (await shown({ notification: { data: j } })).notification.data, unread: ['v', 'at', 'agent'], refuses: 'a push is always shown' },
  // Journal entries are read into what Review shows (readEntry), not kept as sent:
  // test/unit/diagnostics.test.mjs replays what it keeps and drops. The schema is checked, not kept.
  DiagnosticsSnapshot: { read: readDiagnostics, unread: ['schema', 'journal.entries'] },
  DiagnosticsHost: { read: inSnapshot('host') },
  DiagnosticsRestart: { read: inSnapshot('lastRestart') },
  DiagnosticsRelay: { read: inSnapshot('relay') },
  DiagnosticsHolds: { read: inSnapshot('holds') },
  DiagnosticsReadiness: { read: inSnapshot('readiness') },
  DiagnosticsAgent: { read: (j) => inSnapshot('readiness')({ checkedAt: null, omitted: 0, missing: null, agents: [j] })?.agents[0] ?? null },
  DiagnosticsJournalPart: { read: inSnapshot('journal'), unread: ['entries'] },
  DiagnosticsRoster: { read: inSnapshot('roster') },
};

// Records the PWA sends that it checks first, mirroring the host's check word for word.
const CHECKS = {
  // The PWA answers only the question it shows, by its id.
  AnswerRequest: (j, context) => {
    assert.equal(j.question, context.question.id, 'the vector answers another question than its context asks');
    return checkAnswer(readQuestion(context.question), j);
  },
  ReplyRequest: (j) => checkReply(j),
  HistoryRequest: checkHistoryRequest,
  LaunchRequest: (j) => checkLaunch(j),
  // A patch the host sends, applied as host-client.js applies it to the session its context holds
  // (from the event at seq), which must then be its context's result exactly.
  SessionPatch: (j, context = {}) => {
    const patch = readPatch(j);
    assert.ok(patch, 'a patch the PWA cannot read at all');
    let applied;
    try { applied = applyPatch(context.session ?? null, context.seq ?? null, patch); }
    catch (e) { if (e instanceof PatchError) { return e.message; } throw e; }
    if (context.result !== undefined) { assert.deepEqual(applied, context.result); }
    return null;
  },
};

// Records the PWA sends, as it builds them: each valid vector built from its own parts must be
// that vector. only: the vectors this way of sending can make. offered: refused vectors whose
// parts a person could give it, which it must refuse or change rather than send as they are.
const UUID_FILE = (id, size = 1) => ({ id, name: 'f', type: '', size, sha256: 'x', bytes: new Uint8Array(size) });
// A picked file of the vector's name, type and size (zeros, which the vectors' SHA-256 is of),
// prepared and started as the reply box does it.
async function sendPrepared(j) {
  const file = new File([new Uint8Array(j.size)], j.name, { type: j.type ?? '' });
  const prepared = await prepareAttachment(file, { uuid: () => j.attachment, shrink: async () => null });
  let sent;
  await uploadAttachment({ attachmentStart: async (d) => { sent = d; return { received: d.size, complete: true }; } }, prepared);
  return sent;
}
const BUILDS = {
  // From what the store holds of the machine: a since only for a list it holds whole from that run.
  SubscribeRequest: {
    build: async (j) => {
      const store = new SessionsStore();
      if (j.since) { Object.assign(store, { instance: j.since.instance, revision: j.since.revision, whole: true }); }
      const t = fakeTransport();
      const client = new HostClient(t, { store, timeoutMs: 1000 });
      client.subscribe({ patch: j.patch === true, instance: j.since?.instance ?? 'run-1' }).catch(() => {});
      await flush();
      client.close();
      return t.lastRequest('sessions.subscribe').data;
    },
  },
  AnswerRequest: { build: (j) => sentBy(AnswerService, 'answer', j.request, (s) => s.submit({ hostId: 'h', sessionId: j.id, questionId: j.question, answer: j.text !== undefined ? { text: j.text } : { fields: j.fields } })) },
  ReplyRequest: { build: (j) => sentBy(ReplyService, 'reply', j.request, (s) => s.submit({ hostId: 'h', sessionId: j.id, text: j.text, attachments: (j.attachments ?? []).map((a) => UUID_FILE(a.id)) })) },
  StopRequest: { build: (j) => sentBy(StopService, 'stop', j.request, (s) => s.submit({ hostId: 'h', sessionId: j.id, confirm: j.confirm ?? null })) },
  LaunchRequest: {
    // From the names LaunchView.settings() (ui/launch-view.js) and its signing give the fields,
    // never the vector's own keys: a field C# renames is then one the PWA would not send.
    build: (j) => {
      const launch = {};
      for (const k of ['agent', 'permissions', 'workspace', 'resume', 'profile', 'model', 'effort', 'context', 'prompt']) {
        if (j[k] !== undefined) { launch[k] = j[k]; }
      }
      if (j.transfer) {
        const c = j.transfer.command;
        launch.transfer = { from: j.transfer.from, session: j.transfer.session, ...(c ? { command: { body: c.body, by: c.by, mac: c.mac } } : {}) };
      }
      if (j.attachments) { launch.attachments = j.attachments.map((a) => ({ id: a.id })); }
      if (j.launchBrief) { launch.launchBrief = { role: j.launchBrief.role, provider: j.launchBrief.provider, shownDigest: j.launchBrief.shownDigest }; }
      return sentBy(LaunchService, 'launch', j.request, (s) => s.submit({ hostId: 'h', launch }));
    },
  },
  // The form's brief choice, as it goes in a launch.
  LaunchBriefChoice: {
    build: async (j) => (await BUILDS.LaunchRequest.build({ request: '00000000-0000-4000-8000-000000000000', agent: 'copilot', workspace: 'B', prompt: 'x', launchBrief: j })).launchBrief,
  },
  // As the launch form asks for the brief it shows.
  BriefPreviewRequest: {
    build: async (j) => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).briefPreview(j.role, j.provider);
      await respond(t, 'brief.preview', { text: 'x', digest: await briefDigestOf('x') });
      await p;
      return t.lastRequest('brief.preview').data;
    },
  },
  FocusRequest: {
    build: async (j) => {
      const t = fakeTransport();
      const client = new HostClient(t, { timeoutMs: 1000, focusGapMs: 0 });
      client.capabilities = ['sessions.focus'];
      client.setFocus({ visible: j.visible, open: j.open ?? null });
      await flush();
      client.close();
      return t.lastRequest('sessions.focus').data;
    },
  },
  ListRequest: {
    build: async (j) => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).listAll({ maxPages: 2 });
      await respond(t, 'sessions.list', { sessions: [], revision: 1, ...(j.cursor ? { next: j.cursor } : {}) });
      await flush();
      const sent = t.sent.at(-1).data;
      t.host({ re: t.sent.at(-1).id, ok: true, result: { sessions: [], revision: 1 } });
      await p;
      return sent;
    },
  },
  // As the history store asks: the newest page with no cursor and no limit, an earlier one by the
  // cursor it was given, each field only when it was named.
  HistoryRequest: {
    build: async (j) => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).history(j.id, { before: j.before, limit: j.limit });
      await respond(t, 'session.history', { missing: true });
      await p;
      return t.lastRequest('session.history').data;
    },
  },
  AttachmentStart: {
    // In the channel; a blob store or a direct channel is not where a phone's file goes.
    only: ['in-the-channel', 'no-type', 'at-the-channels-256-KiB-limit', 'a-name-at-255-bytes'],
    build: sendPrepared,
    // Its id and SHA-256 are the PWA's own making, so only these come from the person.
    offered: ['a-blank-name', 'a-name-over-255-bytes', 'a-type-over-127-bytes', 'empty', 'over-256-KiB-in-the-channel'],
    made: ['attachment', 'sha256'],
  },
  AttachmentChunk: {
    build: async (j, context) => {
      const bytes = new Uint8Array(context.fileSize);
      bytes.set(Uint8Array.from(Buffer.from(j.data, 'base64')), j.offset);
      let sent;
      const client = {
        attachmentStart: async () => ({ received: j.offset, complete: false }),
        // The first chunk the PWA sends from the vector's offset, whatever follows it.
        attachmentChunk: async (d) => { sent ??= d; return { received: bytes.length, complete: true }; },
      };
      await uploadAttachment(client, { id: j.attachment, name: 'f', type: '', size: bytes.length, sha256: 'x', bytes });
      return sent;
    },
  },
  AttachmentDiscard: {
    build: async (j) => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).attachmentDiscard(j.attachment);
      await respond(t, 'attachment.discard', { discarded: true });
      await p;
      return t.lastRequest('attachment.discard').data;
    },
  },
  // Without shared the PWA sends {}, which a host reads as shared: false.
  UsageRequest: {
    only: ['shared'],
    build: async () => {
      const t = fakeTransport();
      const p = new HostClient(t, { timeoutMs: 1000 }).usage({ shared: true });
      await respond(t, 'usage.get', { agents: [] });
      await p;
      return t.lastRequest('usage.get').data;
    },
  },
  // An Update now press's args (#1159): the release shown, and accept exactly as the confirmation
  // read what the machine said was busy.
  UpdateNowArgs: { build: (j) => nowArgs({ release: j.release, accept: j.accept ? acceptOf(readBusy(j.accept)) : null }) },
};

// Records the PWA neither reads nor builds through a function these tests can call, and why.
const NOT_REPLAYED = {
  LaunchBriefDigest: 'the brief a launch was composed from, on the host\'s launch ledger and fleet status; the PWA never receives it',
  RosterFieldObservedAt: 'host registry observation stamps are not projected by the PWA yet',
  RosterScreenProof: 'host registry screen proof is not projected by the PWA yet (#5793)',
  RosterSessionHealth: 'registry health fields use the signed registry schema, not a standalone PWA record reader',
  HealthObservation: 'signed registry health is not projected by the PWA yet',
  MachineHealth: 'signed registry health is not projected by the PWA yet',
  LaneDeliveryStop: 'signed registry health is not projected by the PWA yet',
  HeldSince: 'signed registry health is not projected by the PWA yet',
  HealthBand: 'signed registry health is not projected by the PWA yet',
  PendingMessage: 'opt-in queue metadata; the PWA queue view is deferred (#4891)',
  SessionQueue: 'opt-in session.get queue result; the PWA does not request it yet (#4891)',
  MachineLoadFigures: 'the local pipe\'s load.get reply, for launch admission; the PWA only talks to the relay and never receives it',
  SubscribeResult: 'the PWA waits for sessions.synced and uses nothing of this result',
  SubscribeSince: 'built only within SubscribeRequest, from what the store holds',
  PushSubscribeRequest: 'PushRegistrar sends the browser\'s own subscription, from a private method',
  PushKeys: 'part of PushSubscribeRequest',
  PushNotify: 'part of PushSubscribeRequest; PushRegistrar builds it from the Settings filters and the pinned set (test/unit/push.test.mjs)',
  PushUnsubscribeRequest: 'PushRegistrar sends the browser\'s own endpoint, from a private method',
  ThumbnailRequest: 'the PWA does not fetch sent-image thumbnails yet (#8052 slice 4)',
  ThumbnailResult: 'the PWA does not fetch sent-image thumbnails yet (#8052 slice 4)',
  PushSubscribeResult: 'the PWA does not read push.subscribe\'s result',
  PushUnsubscribeResult: 'the PWA does not read push.unsubscribe\'s result',
  PushListResult: 'the PWA does not call push.list',
  PushDevice: 'the PWA does not call push.list',
  AttachmentRef: 'written as ReplyRequest\'s attachments, replayed there',
  AttachmentFacts: 'host-only: what a signed agent message says a file is; never on the wire',
  BlobRef: 'written by the blob-store path of uploadAttachment, which needs a relay',
  ResumableIncomplete: 'read only within LaunchOptions, and not yet by the PWA (#95 S3)',
  LaunchDefaults: 'read only within LaunchOptions, where it must name an agent and a workspace offered',
  FleetLaunchOffer: 'host registry metadata for native fleet options; the PWA does not read it',
  FleetLaunchAgent: 'part of native fleet launch offers, not PWA launch.options',
  FleetLaunchWorkspace: 'part of native fleet launch offers, not PWA launch.options',
  TrustAnswerRequest: 'built in ui/launch-view.js; its command is replayed in signed-command.json',
  LaunchTransfer: 'built in ui/launch-view.js; its command is replayed in signed-command.json',
  SignedCommand: 'replayed by signing signed-command.json\'s commands again',
  CommandBody: 'replayed by signing signed-command.json\'s commands again',
  CommandPrincipal: 'replayed by signing signed-command.json\'s commands again',
  CommandTarget: 'replayed by signing signed-command.json\'s commands again',
  TransferRequest: 'host to host: no client sends it',
  TransferResult: 'host to host: no client reads it',
  UpdateCommand: 'built inside UpdateControl from a fresh request, or an Update now\'s signed press (its args replayed as UpdateNowArgs, its signing in update.test.mjs)',
  UpdateLeaving: 'optional update fact; the PWA progress slice of #2225 will read it',
  UpdateBack: 'optional update fact; the PWA progress slice of #2225 will read it',
  UpdatePolicy: 'optional update fact; the PWA batch slice of #2225 will read it',
  // #801 slice A is the host's half; the PWA's controls wait for ui.md's spec.
  ManageCommand: 'the PWA does not manage machines yet (#801)',
  ManageRepairArgs: 'the PWA does not manage machines yet (#801)',
  ManageConfigArgs: 'held until the signed roster (#55)',
  ManageHaTokenRequest: 'held until the signed roster (#55)',
  RemoteConfigChange: 'local parsed config-change helper; no receiver or PWA controls are enabled (#4834)',
  RemoteConfigUndo: 'local parsed config-undo helper; no receiver or PWA controls are enabled (#4834)',
  ManageRestarts: 'the PWA does not manage machines yet (#801)',
  ManagePending: 'the PWA does not manage machines yet (#801)',
  ManageLast: 'the PWA does not manage machines yet (#801)',
  ManageState: 'the PWA does not manage machines yet (#801)',
  ManageResult: 'the PWA does not manage machines yet (#801)',
  Attention: 'read within Session once the PWA shows attention (#800); until then Session leaves it unread',
  AgentFailure: 'contract-only attention metadata, not populated or read by the PWA yet (#2127)',
  AutoRecovery: 'contract-only attention metadata, not populated or read by the PWA yet (#2127)',
  TranscriptObservation: 'metadata for coordinator census, not displayed by the PWA (#2739)',
  // The PWA shows what a reboot took once Design's spec lands (#780, client slice); until then
  // it ignores machine.restore and reads a restored push as a question (title and body only).
  RestoreNotice: 'the PWA does not read machine.restore yet (#780)',
  RestoreSession: 'the PWA does not read machine.restore yet (#780)',
  SessionRestored: 'no host sends a session\'s restored yet, and the PWA does not read it (#780)',

  AgentHelloRequest: 'agent.hello is local pipe only; no PWA or relay channel serves it (#720)',
  AgentHelloPending: 'agent.hello is local pipe only; no PWA or relay channel serves it (#720)',
  AgentHelloResult: 'agent.hello is local pipe only; no PWA or relay channel serves it (#720)',
  AgentRenewResult: 'agent.renew is local pipe only; no PWA or relay channel serves it (#4287)',
  AgentAdoptRequest: 'agent.adopt is local pipe only; no PWA or relay channel serves it (#721)',
  AgentAdoptResult: 'agent.adopt is local pipe only; no PWA or relay channel serves it (#721)',
  AgentRevokeRequest: 'agent.adopt is local pipe only; no PWA or relay channel serves it (#721)',
  AgentRevokeResult: 'agent.adopt is local pipe only; no PWA or relay channel serves it (#721)',
  AgentCredentialResult: 'agent.adopt is local pipe only; no PWA or relay channel serves it (#721)',
  SamePcPinRequest: 'host.roster.pin is same-PC app/local pipe only; no PWA or relay channel serves it (#3450)',
  SamePcPinResult: 'host.roster.pin is same-PC app/local pipe only; no PWA or relay channel serves it (#3450)',
  ShowWindowRequest: 'the PWA does not send session.window.show yet (#5058)',
  ShowWindowResult: 'the PWA does not read session.window.show results yet (#5058)',
  ClearInputRequest: 'sent as a plain { id, confirm? } object by sessions-page clearInput; no typed writer yet (owner P0, Dec 14)',
  ClearInputResult: 'read by ClearInput by outcome only, an unknown one shown as not cleared (clear-input.test.mjs)',
  ToHeadlessRequest: 'sent as a plain { id } object by sessions-page toHeadless; no typed writer yet',
  ToHeadlessResult: 'read by ToHeadless by outcome only, an unknown one shown as not converted (to-headless.test.mjs)',

  JournalEntry: 'read by readEntry into what Review shows, not as sent; test/unit/diagnostics.test.mjs replays it',
  JournalStage: 'part of JournalEntry, read by readEntry',
  JournalException: 'part of JournalEntry: readEntry keeps a recognized type and a count of frames',
  JournalFrame: 'part of JournalEntry: readEntry keeps only how many frames there were',
  // restore.run's PWA half is slice 2 of #948.
  RestoreRunRequest: 'the PWA does not send restore.run yet (#948 slice 2)',
  RestoreRunSession: 'the PWA does not read restore.run yet (#948 slice 2)',
  RestoreRunResult: 'the PWA does not read restore.run yet (#948 slice 2)',
  RestoreRunProgress: 'the PWA does not read restore.run yet (#948 slice 2)',
  ClearedComposer: 'a guarded clear\'s host-only escrow: no producer or PWA presentation yet (#804)',
  ComposerInput: 'what a refused reply shows of a full Copilot box: no PWA presentation yet (#804 slice 3)',
  DeliverySender: 'local authenticated sender helper, never accepted from the reply wire (#2568)',
  ContextWindowUse: 'host-only measurement; signed roster metadata is replayed by fleet-registry-reader.test.mjs (#5723)',
  DeliveryHeader: 'local envelope metadata; the PWA has no delivery parser yet (#2568)',
  DeliveryEntry: 'local parser result; the PWA has no delivery parser yet (#2568)',
  RelayMessageCorrelation: 'local bound-operation helper; no PWA typed relay client yet (#5566)',
  RelayMessageReceipt: 'abstract local result; its concrete replay carrier is test-only (#5566)',
  RelayMessageQueued: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageAtHost: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageAtSession: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageFailed: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageUnknown: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageExpiredRetention: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageUnavailable: 'local typed relay result; no PWA typed relay client yet (#5566)',
  RelayMessageRefused: 'local typed relay result; no PWA typed relay client yet (#5566)',
  FleetFlagsRead: 'each host\'s fleet flags read, shown in the Windows app only; the PWA view is a follow-up (#6873)',
  LaunchBriefChoice: 'the PWA Launch form\'s brief comes with T5c (#8476)',
  BriefPreviewRequest: 'the PWA Launch form\'s brief comes with T5c (#8476)',
  BriefPreviewResult: 'the PWA Launch form\'s brief comes with T5c (#8476)',
  LaunchBriefDigest: 'the PWA Launch form\'s brief comes with T5c (#8476)',
  PausedList: 'the session.paused reply; the PWA has no relieve view yet',
  PausedSession: 'part of PausedList; the PWA has no relieve view yet',
};

// ---- the replay ----

// Known differences are asserted to still differ: a fix fails here until its entry goes.
async function agrees(key, step, check) {
  const d = known.get(`${key}:${step}`);
  if (!d) { await check(); return; }
  await assert.rejects(async () => check(), assert.AssertionError,
    `${key} no longer differs when the PWA ${step}s it: remove its known difference (#${d.issue}) from tests/AgentBridge.Protocol.Tests/KnownDifferences.cs and regenerate`);
}

test('every record in the vectors is replayed here, or says why not', () => {
  const ways = [READS, CHECKS, BUILDS, NOT_REPLAYED].flatMap(Object.keys);
  assert.deepEqual([...records.keys()].filter((r) => !ways.includes(r)), []);
  assert.deepEqual(ways.filter((r) => !records.has(r)), [], 'a table names a record the vectors do not have');
});

test('every known difference names a vector there is', () => {
  for (const { vector: key } of known.values()) {
    const [record, name] = key.split('/');
    const r = records.get(record);
    assert.ok(r && [...r.valid, ...r.refused].some((v) => v.name === name), key);
  }
});

test('every vector a builder names is one there is', () => {
  for (const [record, b] of Object.entries(BUILDS)) {
    const r = records.get(record);
    for (const name of b.only ?? []) { assert.ok(r.valid.some((v) => v.name === name), `${record}/${name}`); }
    for (const name of b.offered ?? []) { assert.ok(r.refused.some((v) => v.name === name), `${record}/${name}`); }
  }
});

for (const [record, r] of records) {
  const reads = READS[record];
  if (reads) {
    for (const v of r.valid) {
      test(`a ${record} "${v.name}" reads with every part the PWA uses intact`,       () => agrees(`${record}/${v.name}`, 'read', async () => {
        const read = await reads.read(JSON.parse(JSON.stringify(v.json)));
        holds(read, v.reads ?? v.json, reads.unread);
        if (reads.exact) { assert.deepEqual(read, v.reads ?? v.json); }
      }));
    }
    for (const v of r.refused.filter((x) => x.refusedBy === 'parse')) {
      if (reads.refuses) { continue; }
      test(`a ${record} "${v.name}" is dropped, as the host's reader refuses it`,       () => agrees(`${record}/${v.name}`, 'read', async () => {
        const read = await reads.read(JSON.parse(JSON.stringify(v.json)));
        assert.equal(read, null, `read as ${JSON.stringify(read)}`);
      }));
    }
  }
  const check = CHECKS[record];
  if (check) {
    const context = (v) => (v.context ? r.contexts[v.context] : undefined);
    for (const v of r.valid) {
      test(`a ${record} "${v.name}" passes the PWA's check`,       () => agrees(`${record}/${v.name}`, 'check', () => {
        assert.equal(check(v.json, context(v)), null);
      }));
    }
    // A record that cannot be read at all is the host's to refuse: the PWA never writes one.
    for (const v of r.refused.filter((x) => x.refusedBy !== 'parse')) {
      test(`a ${record} "${v.name}" is refused by the PWA's check in the host's words`,       () => agrees(`${record}/${v.name}`, 'check', () => {
        assert.equal(check(v.json, context(v)), v.reason);
      }));
    }
  }
  const builds = BUILDS[record];
  if (builds) {
    const context = (v) => (v.context ? r.contexts[v.context] : undefined);
    for (const v of r.valid.filter((x) => !builds.only || builds.only.includes(x.name))) {
      test(`the PWA sends a ${record} "${v.name}" exactly as the vector has it`, () => agrees(`${record}/${v.name}`, 'build', async () => {
        assert.deepEqual(await builds.build(v.json, context(v)), v.json);
      }));
    }
    for (const v of r.refused.filter((x) => builds.offered?.includes(x.name))) {
      test(`the PWA never sends a ${record} "${v.name}" as it is`, () => agrees(`${record}/${v.name}`, 'build', async () => {
        let sent;
        try { sent = await builds.build(v.json, context(v)); } catch { return; }
        // Only what the person gave counts: the id and digest the PWA makes itself would differ anyway.
        const given = (x) => Object.fromEntries(Object.entries(x).filter(([k]) => !(builds.made ?? []).includes(k)));
        assert.notDeepEqual(given(sent), given(v.json));
      }));
    }
  }
}

// ---- recorded sessions, patched ----

// openQuestion and idleMs are the PWA's own additions to sessions.focus (#1190); the vectors do not
// carry them yet, and a host that does not read them ignores them. Each goes in the request only
// beside what it belongs to, and the vectors' own two requests are unchanged by them (above).
test('a FocusRequest with the question on screen and the age of the last input is the vector\'s with those two fields added', async () => {
  const t = fakeTransport();
  const client = new HostClient(t, { timeoutMs: 1000, focusGapMs: 0 });
  client.capabilities = ['sessions.focus'];
  const open = records.get('FocusRequest').valid.find((v) => v.name === 'a-session-open').json;
  client.setFocus({ visible: open.visible, open: open.open, openQuestion: 'q1', idle: () => 1500 });
  await flush();
  client.close();
  assert.deepEqual(t.lastRequest('sessions.focus').data, { ...open, openQuestion: 'q1', idleMs: 1500 });
});

// session-patches.json: each recorded session as a host sends it to a client that asked for
// patches. Every patch, applied as the PWA applies it, must give exactly the session an upsert of
// that moment would: the JSON itself, and what the views are given of it.
const recordings = load(PATCHES).sequences;

for (const sequence of recordings) {
  test(`the recorded "${sequence.name}" patched step by step is exactly the session each upsert would be`, () => {
    let held = null;
    let heldSeq = null;
    let handles = new Map();
    for (const e of sequence.events) {
      if (e.synced) { handles = readHandles(e.synced.handles); continue; }
      if (e.upsert) { [held, heldSeq] = [e.upsert, e.seq]; continue; }
      const patch = readPatch(JSON.parse(JSON.stringify(e.patch)));
      assert.ok(patch, `seq ${e.seq} cannot be read`);
      const applied = applyPatch(held, heldSeq, patch, handles);
      assert.deepEqual(applied, e.session, `seq ${e.seq}`);
      assert.deepEqual(readSession(applied), readSession(e.session), `seq ${e.seq}`);
      [held, heldSeq] = [applied, e.seq];
    }
  });

  test(`the recorded "${sequence.name}" shown through a subscription for patches is each session as upserted`, async () => {
    const { t, client, store } = await subscribed({ patch: true });
    for (const e of sequence.events) {
      if (e.synced) { t.host({ ev: 'sessions.synced', seq: e.seq, data: e.synced }); continue; }
      t.host({ ev: e.upsert ? 'session.upsert' : 'session.patch', seq: e.seq, data: e.upsert ?? e.patch });
      const expected = readSession(e.upsert ?? e.session);
      assert.deepEqual(store.get(expected.id), expected, `seq ${e.seq}`);
    }
    assert.equal(t.sent.filter((m) => m.op === 'sessions.subscribe').length, 1, 'a patch was refused, and subscribed again');
    client.close();
  });
}

// ---- signed commands ----

const signed = load(SIGNED);
const hex = (s) => Uint8Array.from(s.match(/../g).map((b) => parseInt(b, 16)));
const pair = (k) => P256KeyPair.fromParameters(hex(k.d), hex(k.x), hex(k.y));

test('the signed-command keys are the device ids and public keys the vectors say', async () => {
  for (const k of Object.values(signed.keys)) {
    const key = await pair(k);
    assert.equal(toBase64url(key.public), k.public);
    assert.equal(await deviceIdOf(key.public), k.device);
  }
});

for (const v of signed.valid) {
  test(`the PWA signs the "${v.name}" command to the same bytes and MAC`, () => agrees(`signed-command/${v.name}`, 'sign', async () => {
    const [signer, machine] = await Promise.all([pair(signed.keys.signer), pair(signed.keys.machine)]);
    const command = await signCommand({
      key: signer, deviceId: signed.keys.signer.device, machinePublic: machine.public,
      action: v.body.action, session: v.body.target.session, question: v.body.target.question, shown: v.body.target.shown,
      args: v.body.args, to: v.body.to, now: v.body.issuedAt * 1000, request: v.body.request,
    });
    assert.deepEqual(JSON.parse(fromUtf8.decode(fromBase64url(command.body))), v.body);
    assert.deepEqual(command, v.command);
  }));
}
