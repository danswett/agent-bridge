import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  readUpdateState, readUpdateCommandResult, updateLine, updateDetails, lastLine, canInstall, canCheck, underWay, UpdateControl,
  canUpdateNow, updateNowReason, notUpdated, nowSheet, acceptOf, quiet, readBusy, nowAnnouncement, RESTARTING, BUSY_MOST,
} from '../../js/update.js';
import { signUpdateNow } from '../../js/transfer.js';
import { P256KeyPair } from '../../js/noise-p256.js';
import { deviceIdOf } from '../../js/identity.js';
import { fromUtf8 } from '../../js/bytes.js';
import { fromBase64url } from '../../js/blobs.js';

const NOW = Date.parse('2026-11-02T18:00:00.000Z');
const found = readUpdateState({ current: '0.4.0', installer: true, available: '0.5.0', checkedAt: '2026-11-02T17:55:00.000Z', phase: 'idle' });

test('a new-app held check still offers only Check now in an already installed PWA', () => {
  const raw = JSON.parse(readFileSync(new URL('../../../tests/fixtures/updates/held-check.json', import.meta.url), 'utf8'));
  for (const outcome of ['failed', 'refused']) {
    const s = readUpdateState({ ...raw, last: { ...raw.last, outcome } });
    const idle = s.installer && s.phase === 'idle' && !s.waiting;
    // Frozen from e70f1b30's updateRow; do not replace this with the new checkHeld helper.
    const heldCheck = idle && !s.last?.code && ['failed', 'refused'].includes(s.last?.outcome)
      && s.last.reason?.startsWith("the release feed's rate limit refused the check");
    const checkFailed = heldCheck && !(Date.parse(s.checkedAt) > Date.parse(s.last.at));
    const compact = idle && (s.available ? checkFailed : s.current && s.checkedAt
      && (!s.last || ['current', 'failed', 'refused'].includes(s.last.outcome)));
    const offerNow = !compact && canUpdateNow(s);
    const actions = [
      (compact && !s.available) || offerNow || compact ? 'Check now' : 'Check',
      s.available && !compact && !offerNow ? 'Install' : null,
      offerNow ? 'Update now' : null,
    ].filter(Boolean);
    assert.deepEqual(actions, ['Check now']);
    assert.ok(canCheck(s));
    assert.equal(lastLine(s, NOW), 'Checking again soon.');
    assert.deepEqual(updateDetails(s, NOW), ['Checked 20 minutes ago \u00b7 checking again soon']);
  }
});

test('a legacy held check is plain retry wording, never a parsed machine clock or quota', () => {
  for (const reason of [
    "the release feed's rate limit refused the check (rate limit exceeded); checking again after 9:46 AM",
    "the release feed's rate limit refused the check; checking again after not-a-clock",
    'checking again soon',
  ]) {
    const state = readUpdateState({
      installer: true, checkedAt: '2026-11-02T17:40:00Z', checkSource: 'github',
      gitHubRemaining: 0, gitHubQuotaAt: '2026-11-02T17:59:00Z',
      last: { outcome: 'failed', reason, at: '2026-11-02T17:59:00Z' },
    });
    assert.equal(lastLine(state, NOW), 'Checking again soon.');
    assert.deepEqual(updateDetails(state, NOW), ['Checked 20 minutes ago \u00b7 checking again soon']);
    assert.ok(canCheck(state));
  }
});

test('historical discovery quota alone never adds a visible allowance', () => {
  for (const gitHubRemaining of [0, 1, 2]) {
    const state = { gitHubRemaining, gitHubQuotaAt: '2026-11-02T17:55:00Z' };
    assert.deepEqual(updateDetails(state, NOW), []);
  }
});

for (const [minutes, words] of [[0, 'under a minute'], [59, '59 min'], [60, '1 h'], [125, '2 h']]) {
  test(`the quiet check age reads as ${words} after ${minutes} minutes`, () => {
    const at = new Date(NOW - minutes * 60000).toISOString();
    const state = { checkSource: 'cdn', checkedAt: at, gitHubRemaining: 2, gitHubQuotaAt: at };
    assert.deepEqual(updateDetails(state, NOW), [`Checked ${words} ago`]);
  });
}

test('update discovery keeps the successful source and historical direct quota, including zero', () => {
  for (const remaining of [43, 0]) {
    const s = readUpdateState({ checkSource: 'cdn', gitHubRemaining: remaining, gitHubQuotaAt: '2026-11-02T17:55:00Z' });
    assert.equal(s.checkSource, 'cdn');
    assert.equal(s.gitHubRemaining, remaining);
    assert.equal(s.gitHubQuotaAt, '2026-11-02T17:55:00Z');
  }
  assert.equal(readUpdateState({ checkSource: 'github' }).checkSource, 'github');
});

test('unknown discovery data stays unknown instead of becoming a fresh or zero quota', () => {
  const missing = readUpdateState({});
  assert.equal(missing.checkSource, null);
  assert.equal(missing.gitHubRemaining, null);
  assert.equal(missing.gitHubQuotaAt, null);
  assert.equal(readUpdateState({ checkSource: '__proto__' }).checkSource, null);
  for (const gitHubRemaining of [-1, 1.5, '43', Infinity, 2147483648, null]) {
    const s = readUpdateState({ gitHubRemaining, gitHubQuotaAt: '2026-11-02T17:55:00Z' });
    assert.equal(s.gitHubRemaining, null);
    assert.equal(s.gitHubQuotaAt, null);
  }
  for (const gitHubQuotaAt of [null, 0, 'not a time']) {
    const s = readUpdateState({ gitHubRemaining: 43, gitHubQuotaAt });
    assert.equal(s.gitHubRemaining, null);
    assert.equal(s.gitHubQuotaAt, null);
  }
});

test('a state from a newer host reads safely: an unknown phase as idle and an unknown outcome as failed', () => {
  const s = readUpdateState({ installer: true, phase: 'rebooting', progress: 140, last: { outcome: 'rolled-back', at: '2026-11-02T18:00:00.000Z' } });
  assert.equal(s.phase, 'idle');
  assert.equal(s.progress, 100);
  assert.equal(s.last.outcome, 'failed');
  assert.deepEqual(readUpdateCommandResult({ outcome: 'maybe' }), { outcome: 'refused', reason: null, state: null, code: null, retryAt: null });
});

test('each phase reads as a line, and Install is offered only when a release is found and nothing is under way', () => {
  assert.equal(updateLine(found, NOW), '0.5.0 is available (running 0.4.0).');
  assert.ok(canInstall(found) && canCheck(found) && !underWay(found));
  const downloading = { ...found, phase: 'downloading', progress: 40 };
  assert.equal(updateLine(downloading, NOW), 'Downloading 0.5.0 (40%)\u2026');
  assert.ok(!canInstall(downloading) && underWay(downloading));
  const waiting = { ...found, phase: 'waiting', waiting: 'a session on this machine has a turn running', request: 'r1' };
  assert.equal(updateLine(waiting, NOW), 'Update ready \u00b7 0.5.0 \u00b7 A session on this machine has a turn running.');
  assert.equal(updateLine({ ...waiting, waiting: 'it waits for the update window 02:00-05:00 Pacific Time' }, NOW),
    'Update ready \u00b7 0.5.0 \u00b7 It waits for the update window 02:00-05:00 Pacific Time.');
  assert.ok(underWay(waiting));
  // Waiting for idle by itself (automatic updates), asked by nobody: nothing to watch closely.
  assert.ok(!underWay({ ...waiting, request: null }));
  assert.equal(updateLine({ ...found, available: null }, NOW), 'Up to date: 0.4.0, checked 5m ago.');
  // #8409: a newer pre-release skipped because pre-releases are off is not "up to date".
  assert.equal(updateLine(readUpdateState({ ...found, available: null, skipped: '0.6.0', checkedAt: '2026-11-02T17:55:00.000Z' }), NOW),
    'Running 0.4.0; 0.6.0 is a pre-release, which this machine does not take while Include pre-releases is off. Checked 5m ago.');
  // No check finished yet: not called up to date.
  assert.equal(updateLine({ ...found, available: null, checkedAt: null }, NOW), 'Running 0.4.0; not checked for updates yet.');
  const noApp = readUpdateState({ current: '0.4.0', installer: false, unavailable: 'the Slipgates app is not running on this machine, and it is what installs updates' });
  assert.equal(updateLine(noApp, NOW), 'The Slipgates app is not running on this machine, and it is what installs updates.');
  assert.ok(!canCheck(noApp));
});

test("a machine whose update needs you says so in any phase, in the host's own words", () => {
  const needsYou = 'Needs you: the update to 0.5.0 has waited since 11/2/2026 9:00 AM because it is downloaded and waits for Restart to update on this machine';
  const idle = { ...found, waiting: needsYou };
  assert.equal(updateLine(idle, NOW), `${needsYou}.`);
  assert.ok(canInstall(idle));
  assert.equal(updateLine({ ...idle, phase: 'checking' }, NOW), `${needsYou}.`);
});

// Creative on #719 (6674096426): an update the backstop holds back for a question waiting reads
// exactly as the host words it.
test('a machine whose update waits for a question to be answered says so in the host\'s words', () => {
  const held = { ...found, phase: 'waiting', automatic: true, waiting: 'Update ready \u00b7 waiting for a question to be answered' };
  assert.equal(updateLine(held, NOW), 'Update ready \u00b7 waiting for a question to be answered');
});

test('the last outcome reads as what happened', () => {
  const at = '2026-11-02T17:00:00.000Z';
  assert.equal(lastLine({ last: { outcome: 'updated', from: '0.4.0', to: '0.5.0', at } }, NOW), 'Updated to 0.5.0.');
  assert.equal(lastLine({ last: { outcome: 'refused', reason: "another profile's host runs from this installation", at } }, NOW), "Not updated: another profile's host runs from this installation.");
  assert.equal(lastLine({ last: { outcome: 'failed', reason: 'the package is damaged', at } }, NOW), 'The update failed: the package is damaged.');
  assert.equal(lastLine(found, NOW), null);
});

function fakeFleet(answer) {
  const states = new Map([['a', found], ['b', { ...found, phase: 'installing' }], ['c', found]]);
  const calls = [];
  const watched = [];
  return {
    calls,
    watched,
    states,
    update: (id) => states.get(id) ?? null,
    noteUpdate: (id, s) => states.set(id, s),
    watch: (id) => watched.push(id),
    async call(id, op, data) { calls.push({ id, op, data }); return answer(id, op); },
  };
}

test('Install sends one press with a request of its own, and a refusal shows on that row until the next press', async () => {
  const fleet = fakeFleet(() => ({ outcome: 'refused', reason: 'only a person\'s phone, browser or Windows app can ask a machine to update' }));
  let n = 0;
  const control = new UpdateControl({ fleet, newRequest: () => `r${++n}` });
  const pressing = control.press('a', 'install');
  assert.equal(control.stateOf('a').busy, true);
  // A second press while the first is on its way does nothing.
  await control.press('a', 'install');
  await pressing;

  assert.deepEqual(fleet.calls, [{ id: 'a', op: 'update.install', data: { request: 'r1' } }]);
  assert.deepEqual(control.stateOf('a'), { busy: false, asking: false, note: "Only a person's phone, browser or Windows app can ask a machine to update.", queued: false, locked: false, outcome: null });
});

test('an accepted press takes the state the machine answered with, and an unreachable machine says so', async () => {
  const fleet = fakeFleet((id) => {
    if (id === 'c') { throw new Error('the machine is offline'); }
    return { outcome: 'accepted', state: { ...found, phase: 'checking' } };
  });
  const control = new UpdateControl({ fleet, newRequest: () => 'r' });
  await control.press('a', 'check');
  assert.equal(fleet.update('a').phase, 'checking');
  assert.equal(control.stateOf('a').note, null);
  // Looked at closely now, whatever the state says yet.
  assert.deepEqual(fleet.watched, ['a']);
  await control.press('c', 'check');
  assert.equal(control.stateOf('c').note, 'It did not take it: the machine is offline.');
});

test('Check all asks every machine that can check now, and none that is busy installing', async () => {
  const fleet = fakeFleet(() => ({ outcome: 'accepted' }));
  const control = new UpdateControl({ fleet, newRequest: () => 'r' });
  await control.checkAll(['a', 'b', 'c', 'gone']);
  assert.deepEqual(fleet.calls.map((c) => [c.id, c.op]), [['a', 'update.check'], ['c', 'update.check']]);
});

test("a press's answer does not replace an update.state that came while it was on its way", async () => {
  const fleet = fakeFleet(() => {
    // The machine's app took it and reported, before the answer (the state from before) arrived.
    fleet.states.set('a', { ...found, phase: 'downloading', progress: 30 });
    return { outcome: 'accepted', state: found };
  });
  const control = new UpdateControl({ fleet, newRequest: () => 'r' });
  await control.press('a', 'install');
  assert.equal(fleet.update('a').phase, 'downloading');
});

// ---- Update now (#1159) ----

const ready = readUpdateState({
  current: '0.4.0', installer: true, available: '0.5.0', checkedAt: '2026-11-02T17:55:00.000Z', phase: 'idle', canUpdateNow: true,
  busy: { working: 0, waiting: 0 },
});
const busyTwo = readBusy({ working: 1, waiting: 1, sessions: [{ id: 's-turn', state: 'working' }, { id: 's-ask', state: 'approval' }] });

test('a busy state reads approvals first, and no count past 1,000,000', () => {
  assert.deepEqual(busyTwo.sessions.map((s) => s.state), ['approval', 'working']);
  const huge = readBusy({ working: 5_000_000, waiting: -3, moreApprovals: 2.5, moreOther: BUSY_MOST + 1 });
  assert.deepEqual([huge.working, huge.waiting, huge.moreApprovals, huge.moreOther], [BUSY_MOST, 0, 0, BUSY_MOST]);
  assert.ok(quiet(ready.busy) && !quiet(busyTwo) && !quiet(readBusy({ working: 0, waiting: 0, unknown: true })));
});

test('no Update now is offered on a machine that cannot press it, and the row says why in its own words', () => {
  assert.ok(canUpdateNow(ready));
  assert.equal(updateNowReason(ready), null);
  const why = (code, extra = {}) => updateNowReason({ ...ready, canUpdateNow: false, updateNowWhy: code, ...extra });
  assert.ok(!canUpdateNow({ ...ready, canUpdateNow: false, updateNowWhy: 'old-app' }));
  assert.equal(why('disabled'), 'Update now is off on this machine');
  assert.equal(why('old-app'), 'Update now needs a newer app there. Install still works.');
  assert.equal(why('busy'), 'Another update or restart is under way there');
  // At restart-cap the button stays: the machine takes it as an ordinary Install (owner, Dec 11).
  assert.ok(canUpdateNow({ ...ready, canUpdateNow: false, busy: null, updateNowWhy: 'restart-cap', updateNowAt: '2026-11-02T20:30:00.000Z' }));
  assert.equal(why('restart-cap'), null);
  assert.ok(!canUpdateNow({ ...ready, canUpdateNow: false, updateNowWhy: 'restart-cap', phase: 'downloading' }));
  // A code this device doesn't know, or nothing ready: nothing said, and no button.
  assert.equal(why('something-new'), null);
  assert.equal(updateNowReason({ ...ready, available: null, canUpdateNow: false, updateNowWhy: 'disabled' }), null);
  // Nothing newer, or the app downloading already: no button either.
  assert.ok(!canUpdateNow({ ...ready, available: null }));
  assert.ok(!canUpdateNow({ ...ready, phase: 'downloading' }));
});

test("an Update now waiting, downloading or restarting is worded from its state, never the machine's waiting text", () => {
  const waiting = (code) => updateLine({ ...ready, phase: 'waiting', requestNow: true, waitingCode: code, waiting: 'host words nobody sees' }, NOW);
  assert.equal(waiting('turn-running'), 'Update ready \u00b7 waiting for the current turn to finish');
  assert.equal(waiting('question-waiting'), 'Update ready \u00b7 waiting for a question to be answered');
  assert.equal(waiting('usage-check'), 'Update ready \u00b7 waiting for a Codex usage check to finish');
  assert.equal(waiting('unknown'), 'Update ready \u00b7 waiting until sessions here are quiet');
  // A code missing or new to this device: the unknown line, still never the machine's text.
  assert.equal(waiting('something-new'), 'Update ready \u00b7 waiting until sessions here are quiet');
  assert.equal(waiting(null), 'Update ready \u00b7 waiting until sessions here are quiet');
  assert.equal(waiting('constructor'), 'Update ready \u00b7 waiting until sessions here are quiet');
  assert.equal(updateLine({ ...ready, phase: 'downloading', progress: 40, requestNow: true }, NOW), 'Downloading 0.5.0 \u00b7 40%');
  assert.equal(updateLine({ ...ready, phase: 'installing', requestNow: true }, NOW), RESTARTING);
});

test("an Update now's outcome is worded from its code, never the machine's reason", () => {
  const last = (l) => lastLine({ ...ready, updateNowAt: null, last: { at: '2026-11-02T17:00:00.000Z', reason: 'host words nobody sees', ...l } }, NOW);
  assert.equal(last({ outcome: 'refused', code: 'expired' }), 'Not updated: not done within 15 minutes. Press Update now again.');
  assert.equal(last({ outcome: 'refused', code: 'usage-check' }), 'Not updated: a Codex usage check was still running');
  assert.equal(last({ outcome: 'refused', code: 'release-changed' }), 'Not updated: the update changed. Check for updates again.');
  assert.equal(last({ outcome: 'refused', code: 'not-quiet' }), 'Not updated: a message was being delivered there the whole time.');
  assert.equal(last({ outcome: 'refused', code: 'restart-cap' }), 'Not updated: Update now has used its restarts for the last 6 hours; try again later.');
  assert.equal(last({ outcome: 'refused', code: 'someday-code' }), 'Not updated: the machine refused it.');
  assert.equal(last({ outcome: 'failed', code: 'other-profile' }), "Not updated: the update didn't take.");
  // One this device pressed reads as Update now's even without a code.
  assert.equal(lastLine({ last: { outcome: 'updated', from: '0.4.0', to: '0.5.0', request: 'r1' } }, NOW, { updateNow: true }), 'Updated to 0.5.0.');
  assert.equal(notUpdated('not-person'), "Not updated: this device can't update that machine.");
});

test('the confirmation lists each busy session by name and state, says how many it left out and warns of a waiting approval', () => {
  const names = { 's-ask': 'Fix the relay' };
  const sheet = nowSheet({ machine: 'Laptop', busy: busyTwo, nameOf: (id) => names[id] ?? null });
  assert.equal(sheet.title, 'Update Laptop now?');
  assert.deepEqual(sheet.sessions.map((s) => [s.name, s.state]), [['Fix the relay', 'Approval waiting'], ['A session', 'Mid-turn']]);
  assert.equal(sheet.more, null);
  assert.equal(sheet.pause, 'They pause while the bridge restarts, usually under a minute.');
  assert.equal(sheet.warn, 'A question or approval waiting may have to be answered at the machine afterwards.');
  // Turns only: no warning. Past 32: how many more, and how many of those wait on an approval.
  assert.equal(nowSheet({ machine: 'L', busy: readBusy({ working: 1, waiting: 0, sessions: [{ id: 'a', state: 'working' }] }) }).warn, null);
  const many = readBusy({ working: 3, waiting: 32, sessions: Array.from({ length: 32 }, (_, i) => ({ id: `s${i}`, state: 'approval' })), moreApprovals: 1, moreOther: 2 });
  assert.equal(nowSheet({ machine: 'L', busy: many }).more, 'and 3 more, 1 of them with an approval waiting');
  // Can't tell: it says so, and warns.
  const unsure = nowSheet({ machine: 'L', busy: readBusy({ working: 0, waiting: 0, unknown: true }) });
  assert.equal(unsure.unknown, "Some sessions there haven't reported yet.");
  assert.ok(unsure.warn);
  // What is sent back is what was shown.
  assert.deepEqual(acceptOf(many), { working: 3, waiting: 32, sessions: many.sessions, moreApprovals: 1, moreOther: 2 });
});

function nowFleet(state, answers) {
  const states = new Map([['a', state]]);
  const calls = [];
  return {
    calls,
    states,
    update: (id) => states.get(id) ?? null,
    noteUpdate: (id, s) => states.set(id, s),
    watch: () => {},
    async call(id, op, data) {
      const made = typeof data === 'function' ? await data(new Uint8Array([4])) : data;
      calls.push({ id, op, data: made });
      return answers.shift() ?? { outcome: 'accepted' };
    },
  };
}
const signs = [];
const fakeSign = async (a) => { signs.push(a); return { body: 'b', by: 'y', mac: 'm' }; };

for (const kind of ['ordinary', 'signed']) {
  const press = async (answer) => {
    const fleet = kind === 'ordinary' ? fakeFleet(() => answer) : nowFleet(ready, [answer]);
    const control = new UpdateControl({ fleet, newRequest: () => 'r1', sign: fakeSign });
    if (kind === 'ordinary') { await control.press('a', 'install'); } else { await control.pressNow('a'); }
    return control.stateOf('a').note;
  };
  test(`retryAt on ${kind} update refusals uses the viewer clock`, async () => {
    const retryAt = '2026-11-02T20:12:00.000Z';
    const answer = { outcome: 'refused', code: 'rate-limited', retryAt, reason: 'host words nobody sees' };
    const time = new Date(retryAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
    assert.equal(await press(answer), `Not updated yet. Try again after ${time}.`);
  });
  test(`retryAt missing or invalid on ${kind} update refusals gets a plain fallback`, async () => {
    for (const retryAt of [undefined, null, 'not a time', 123]) {
      const answer = { outcome: 'refused', code: 'rate-limited', retryAt, reason: 'host words nobody sees' };
      assert.equal(await press(answer), 'Not updated yet. Try again in a few minutes.');
    }
  });
}

test('Update now on a quiet machine goes on one press, asking nothing and accepting nothing', async () => {
  signs.length = 0;
  const fleet = nowFleet(ready, []);
  let asked = 0;
  const control = new UpdateControl({ fleet, newRequest: () => 'r1', sign: fakeSign });
  await control.pressNow('a', { machine: 'Laptop', confirm: async () => { asked += 1; return true; } });
  assert.equal(asked, 0);
  assert.deepEqual(fleet.calls, [{ id: 'a', op: 'update.install', data: { now: { body: 'b', by: 'y', mac: 'm' } } }]);
  assert.deepEqual(signs.map(({ release, accept, request }) => ({ release, accept, request })), [{ release: '0.5.0', accept: null, request: 'r1' }]);
  assert.ok(control.isUpdateNow('r1'));
});

test('Cancel on a busy machine sends nothing, and Update now sends what the confirmation showed', async () => {
  signs.length = 0;
  const fleet = nowFleet({ ...ready, busy: busyTwo }, []);
  const control = new UpdateControl({ fleet, newRequest: () => 'r2', sign: fakeSign });
  await control.pressNow('a', { machine: 'Laptop', confirm: async () => false });
  assert.deepEqual(fleet.calls, []);
  let shown = null;
  await control.pressNow('a', { machine: 'Laptop', confirm: async (sheet) => { shown = sheet; return true; } });
  assert.deepEqual(shown.sessions.map((s) => s.state), ['Approval waiting', 'Mid-turn']);
  assert.deepEqual(signs[0].accept, { working: 1, waiting: 1, sessions: [{ id: 's-ask', state: 'approval' }, { id: 's-turn', state: 'working' }] });
});

test('a confirm outcome shows the confirmation again with what is busy now, and a refusal is worded from its code', async () => {
  signs.length = 0;
  const now = { working: 1, waiting: 2, sessions: [{ id: 'q', state: 'question' }, { id: 'p', state: 'approval' }, { id: 't', state: 'working' }] };
  const fleet = nowFleet(ready, [
    { outcome: 'confirm', reason: 'busier', state: { ...ready, busy: now } },
    { outcome: 'refused', reason: 'host words nobody sees', code: 'rate-limited' },
  ]);
  const sheets = [];
  let n = 0;
  const control = new UpdateControl({ fleet, newRequest: () => `r${++n}`, sign: fakeSign });
  await control.pressNow('a', { machine: 'Laptop', confirm: async (sheet) => { sheets.push(sheet); return true; } });
  // Quiet when pressed: no confirmation then; the machine's confirm brought it up, with what it named.
  assert.equal(sheets.length, 1);
  assert.deepEqual(sheets[0].sessions.map((s) => [s.id, s.state]), [['p', 'Approval waiting'], ['q', 'Question waiting'], ['t', 'Mid-turn']]);
  assert.deepEqual(signs.map((s) => [s.request, s.accept?.waiting ?? null]), [['r1', null], ['r2', 2]]);
  assert.equal(control.stateOf('a').note, 'Not updated yet. Try again in a few minutes.');
});

test('a single Update now refused for unchecked bad-release protection asks once with the warning, and only Update now there signs unchecked', async () => {
  signs.length = 0;
  const fleet = nowFleet(ready, [{ outcome: 'refused', code: 'policy-unreadable', reason: 'host words nobody sees', state: ready }]);
  const sheets = [];
  let n = 0;
  const control = new UpdateControl({ fleet, newRequest: () => `r${++n}`, sign: fakeSign });
  await control.pressNow('a', { machine: 'Laptop', confirm: async (sheet) => { sheets.push(sheet); return true; } });
  assert.deepEqual(sheets.map((s) => s.policy), ['Bad-release protection could not be checked on this machine.']);
  assert.deepEqual(signs.map((s) => [s.request, s.unchecked === true]), [['r1', false], ['r2', true]]);
  assert.equal(control.stateOf('a').note, null);
  assert.ok(control.isUpdateNow('r2'));
});

test('Cancel on the bad-release warning sends nothing more, and a refusal after the warning or a halt is worded, not asked again', async () => {
  signs.length = 0;
  const unreadable = { outcome: 'refused', code: 'policy-unreadable', reason: 'host words nobody sees' };
  const fleet = nowFleet(ready, [unreadable]);
  const control = new UpdateControl({ fleet, newRequest: () => 'r1', sign: fakeSign });
  await control.pressNow('a', { machine: 'Laptop', confirm: async () => false });
  assert.equal(fleet.calls.length, 1);
  assert.ok(signs.every((s) => s.unchecked !== true));
  let asked = 0;
  const again = new UpdateControl({ fleet: nowFleet(ready, [unreadable, unreadable]), newRequest: () => 'r2', sign: fakeSign });
  await again.pressNow('a', { machine: 'Laptop', confirm: async () => { asked += 1; return true; } });
  assert.equal(asked, 1);
  assert.equal(again.stateOf('a').note, "Not updated: bad-release protection couldn't be checked there.");
  const halted = new UpdateControl({ fleet: nowFleet(ready, [{ outcome: 'refused', code: 'halted' }]), newRequest: () => 'r3', sign: fakeSign });
  await halted.pressNow('a', { machine: 'Laptop', confirm: async () => { asked += 1; return true; } });
  assert.equal(asked, 1);
  assert.equal(halted.stateOf('a').note, 'Not updated: this release has been halted.');
});

test('a machine forgotten while its Update now is on its way ignores the late answer: no warning, signature, send, note or state', async () => {
  for (const late of [
    { outcome: 'refused', code: 'policy-unreadable', state: { ...ready, phase: 'checking' } },
    { outcome: 'confirm', state: { ...ready, busy: busyTwo } },
    { outcome: 'accepted', state: { ...ready, phase: 'downloading' } },
    { outcome: 'refused', code: 'halted' },
  ]) {
    signs.length = 0;
    const fleet = nowFleet(ready, []);
    let sent; let answer; let watched = 0; let asked = 0;
    const on = new Promise((r) => { sent = r; });
    fleet.call = async (id, op, data) => {
      fleet.calls.push({ id, op, data: await data(new Uint8Array([4])) });
      if (fleet.calls.length > 1) { return { outcome: 'accepted' }; }
      sent();
      return new Promise((r) => { answer = r; });
    };
    fleet.watch = () => { watched += 1; };
    const control = new UpdateControl({ fleet, newRequest: () => 'r1', sign: fakeSign });
    const pressing = control.pressNow('a', { machine: 'Laptop', confirm: async () => { asked += 1; return true; } });
    await on;
    control.forget('a');
    answer(late);
    await pressing;
    assert.deepEqual([asked, signs.length, fleet.calls.length, watched], [0, 1, 1, 0], late.outcome);
    assert.equal(control.stateOf('a').note, null);
    assert.equal(fleet.states.get('a'), ready);
    assert.ok(!control.isUpdateNow('r1'));
  }
});

test('a machine forgotten before the channel to it opens is never signed or sent an Update now', async () => {
  signs.length = 0;
  const fleet = nowFleet(ready, []);
  let open;
  const opening = new Promise((r) => { open = r; });
  const call = fleet.call;
  fleet.call = async (...a) => { await opening; return call(...a); };
  const control = new UpdateControl({ fleet, newRequest: () => 'r1', sign: fakeSign });
  const pressing = control.pressNow('a', { machine: 'Laptop', confirm: async () => true });
  control.forget('a');
  open();
  const logged = console.error;
  console.error = () => {};
  try { await pressing; } finally { console.error = logged; }
  assert.deepEqual([signs.length, fleet.calls.length], [0, 0]);
  assert.equal(control.stateOf('a').note, null);
});

test('a press that gets no answer says so and never says it was not sent', async () => {
  const fleet = nowFleet(ready, []);
  fleet.call = async () => { throw new Error('timed out'); };
  const control = new UpdateControl({ fleet, newRequest: () => 'r1', sign: fakeSign });
  const logged = console.error;
  console.error = () => {};
  try { await control.pressNow('a', { machine: 'Laptop', confirm: async () => true }); } finally { console.error = logged; }
  assert.equal(control.stateOf('a').note, 'No answer from the machine; check it before pressing again.');
});

test('a confirmation open when the account is cleared closes as Cancel, and nothing is signed or sent', async () => {
  signs.length = 0;
  const fleet = nowFleet({ ...ready, busy: busyTwo }, []);
  const control = new UpdateControl({ fleet, newRequest: () => 'r9', sign: fakeSign });
  let signal = null;
  let answer = null;
  const pressed = control.pressNow('a', { machine: 'Laptop', confirm: (sheet, o) => { signal = o.signal; return new Promise((r) => { answer = r; }); } });
  await new Promise((r) => setImmediate(r));
  assert.equal(control.stateOf('a').asking, true);
  control.clear();
  assert.equal(signal.aborted, true);
  // Even a confirmation that answered Update now as it went is not sent.
  answer(true);
  await pressed;
  assert.deepEqual([fleet.calls, signs], [[], []]);
  assert.equal(control.stateOf('a').asking, false);
});

test('a machine that left for an Update now reads Restarting to update for 90 seconds, then Offline', async () => {
  let clock = 0;
  const fleet = nowFleet({ ...ready, phase: 'installing', requestNow: true }, []);
  const control = new UpdateControl({ fleet, sign: fakeSign, now: () => clock, restartMs: 90000 });
  assert.equal(control.restarting('a', true), true);
  assert.deepEqual(control.leavingIds(), ['a']);
  clock = 1000;
  assert.equal(control.restarting('a', false), true);
  clock = 90000;
  assert.equal(control.restarting('a', false), true);
  clock = 91001;
  assert.equal(control.restarting('a', false), false);
  // A plain Install restarting is not Update now's: Offline as ever.
  const plain = new UpdateControl({ fleet: nowFleet({ ...ready, phase: 'installing' }, []), sign: fakeSign });
  assert.equal(plain.restarting('a', false), false);
  control.clear();
});

test('an Update now is announced once as each step starts, never at each percent', () => {
  const down = { ...ready, phase: 'downloading', progress: 10, requestNow: true };
  const first = nowAnnouncement(down);
  assert.equal(first.text, 'Downloading 0.5.0');
  assert.equal(nowAnnouncement({ ...down, progress: 60 }, first.key).text, null);
  assert.equal(nowAnnouncement({ ...down, phase: 'installing' }, first.key).text, RESTARTING);
});

test('an Update now press is signed for that machine alone, lives two minutes, and binds now, the release and accept', async () => {
  const [me, machine] = await Promise.all([P256KeyPair.generate(), P256KeyPair.generate()]);
  const deviceId = await deviceIdOf(me.public);
  const accept = acceptOf(busyTwo);
  const command = await signUpdateNow({ key: me, deviceId, machinePublic: machine.public, release: '0.5.0', accept, request: '7d0f3a2e-1c4b-4d5e-8f60-112233445566', now: 1_793_300_000_000 });
  const body = JSON.parse(fromUtf8.decode(fromBase64url(command.body)));
  const id = await deviceIdOf(machine.public);
  assert.deepEqual(body, {
    v: 1, action: 'update.install.now', request: '7d0f3a2e-1c4b-4d5e-8f60-112233445566', principal: { kind: 'user', device: deviceId },
    target: { machine: id }, to: id, issuedAt: 1_793_300_000, expiresAt: 1_793_300_120,
    args: { now: true, release: '0.5.0', accept },
  });
  const warned = await signUpdateNow({ key: me, deviceId, machinePublic: machine.public, release: '0.5.0', unchecked: true, request: '7d0f3a2e-1c4b-4d5e-8f60-112233445567' });
  assert.deepEqual(JSON.parse(fromUtf8.decode(fromBase64url(warned.body))).args, { now: true, release: '0.5.0', unchecked: true });
});

// Update all machines (#6365): a quiet, b busy (asks first), c waiting for the update window, d with nothing ready.
function allFleet(answers = []) {
  const fleet = nowFleet(ready, answers);
  fleet.states.set('b', { ...ready, busy: busyTwo });
  fleet.states.set('c', { ...ready, phase: 'waiting', waiting: 'it waits for the update window 02:00-05:00 Pacific Time' });
  fleet.states.set('d', { ...ready, available: null, canUpdateNow: false });
  return fleet;
}

test('Update all machines presses Update now on each machine that can take it, one at a time, window or not', async () => {
  signs.length = 0;
  const fleet = allFleet();
  let n = 0;
  const control = new UpdateControl({ fleet, newRequest: () => `r${++n}`, sign: fakeSign });
  assert.ok(control.canUpdateAll(['a', 'b', 'c', 'd']));
  assert.ok(!control.canUpdateAll(['a', 'd']), 'one machine alone keeps its own Update now');
  assert.equal(control.allSummary(), null);
  const seen = [], asked = [];
  const run = control.updateAll(['a', 'b', 'c', 'd'], { nameOf: (id) => `PC ${id}`, confirm: async (sheet) => { asked.push(sheet.title); seen.push(['b', control.stateOf('b').queued, 'c', control.stateOf('c').queued]); return true; } });
  assert.ok(control.stateOf('c').queued, 'a machine waiting its turn says so');
  assert.ok(!control.stateOf('d').queued, 'a machine with nothing to install is left out');
  await run;
  assert.deepEqual(fleet.calls.map((c) => c.id), ['a', 'b', 'c']);
  assert.deepEqual(asked, ['Update PC b now?']);
  assert.deepEqual(seen, [['b', false, 'c', true]]);
  assert.deepEqual(signs.map((s) => [s.id, s.request]), [['a', 'r1'], ['b', 'r2'], ['c', 'r3']]);
  assert.equal(control.allSummary(), 'Update all machines: 3 under way.');

  fleet.states.set('a', { ...ready, available: null, last: { outcome: 'updated', to: '0.5.0', request: 'r1' } });
  fleet.states.set('b', { ...ready, last: { outcome: 'refused', code: 'not-quiet', request: 'r2' } });
  fleet.states.set('c', { ...ready, phase: 'waiting', request: 'r3', requestNow: true });
  assert.equal(control.allSummary(), 'Update all machines: 1 updated, 1 under way, 1 not updated.');
  assert.ok(control.isUpdateNow('r3'));

  // A later check's result keeps what each machine's update came to, there and on its row; c's, seen, is replaced.
  fleet.states.set('a', { ...ready, available: null, last: { outcome: 'current', request: 'r9' } });
  fleet.states.set('b', { ...ready, last: { outcome: 'current', request: 'r10' } });
  fleet.states.set('c', { ...ready, phase: 'waiting', request: 'newer', requestNow: true });
  assert.equal(control.allSummary(), 'Update all machines: 1 updated, 2 not updated.');
  assert.deepEqual(['a', 'b', 'c'].map((id) => control.stateOf(id).outcome), ['Updated to 0.5.0.', 'Not updated: a message was being delivered there the whole time.', 'Not updated: a newer Update now replaced it.']);
});

test('Update all machines stays offered at the restart cap, and a capped machine is pressed without a confirmation', async () => {
  signs.length = 0;
  const fleet = nowFleet(ready, []);
  const cap = { ...ready, canUpdateNow: false, busy: null, updateNowWhy: 'restart-cap', updateNowAt: '2026-11-02T20:30:00.000Z' };
  fleet.states.set('a', cap);
  fleet.states.set('b', { ...cap, phase: 'waiting', waiting: 'it waits for the update window 02:00-05:00 Pacific Time' });
  fleet.states.set('d', { ...ready, available: null, canUpdateNow: false });
  let n = 0;
  const control = new UpdateControl({ fleet, newRequest: () => `r${++n}`, sign: fakeSign });
  assert.ok(control.canUpdateAll(['a', 'b', 'd']));
  await control.updateAll(['a', 'b', 'd'], { nameOf: (id) => id, confirm: async () => assert.fail('a capped machine installs as Install does') });
  assert.deepEqual(fleet.calls.map((c) => c.id), ['a', 'b']);
  assert.deepEqual(signs.map((s) => [s.id, s.request]), [['a', 'r1'], ['b', 'r2']]);
  assert.equal(control.allSummary(), 'Update all machines: 2 under way.');
});

test('Update all machines follows its own press, not a row\'s Update now that is answered meanwhile', async () => {
  const fleet = allFleet();
  fleet.states.set('x', { ...ready });
  let n = 0;
  const control = new UpdateControl({ fleet, newRequest: () => `r${++n}`, sign: fakeSign });
  let open; const gate = new Promise((r) => { open = r; });
  const call = fleet.call;
  fleet.call = async (id, op, data) => { if (id === 'x') { await gate; } if (id === 'a') { open(); await new Promise((r) => setTimeout(r, 0)); } return call(id, op, data); };
  const row = control.pressNow('x', { machine: 'x' });
  await control.updateAll(['a'], { nameOf: (id) => id });
  await row;
  assert.ok(control.isUpdateNow('r1') && control.isUpdateNow('r2'));
  fleet.states.set('a', { ...ready, available: null, last: { outcome: 'updated', to: '0.5.0', request: 'r2' } });
  assert.equal(control.allSummary(), 'Update all machines: 1 updated.');
});

for (const code of ['release-changed', 'restart-cap', 'rate-limited']) test(`Update all machines keeps ${code} after a check, distinguishes unsent and unanswered presses, and needs a person`, async () => {
  const fleet = allFleet([{ outcome: 'refused', code, reason: 'untrusted remote detail', state: { ...ready, updateNowAt: '2026-11-02T18:30:00Z' }, retryAt: '2026-11-02T18:30:00Z' }, { outcome: 'accepted' }]);
  for (const id of ['e', 'f']) { fleet.states.set(id, { ...ready }); }
  const control = new UpdateControl({ fleet, sign: fakeSign });
  const failing = fleet.call;
  fleet.call = async (id, op, data) => { if (id === 'f') { throw new Error('closed'); } return failing(id, op, data); };
  await control.updateAll(['a', 'b', 'c', 'e', 'f'], { nameOf: (id) => id, confirm: async () => { fleet.states.set('e', { ...ready, canUpdateNow: false }); return false; } });
  assert.deepEqual(fleet.calls.map((c) => c.id), ['a', 'c']);
  assert.equal(control.allSummary(), 'Update all machines: 1 under way, 1 not updated, 2 not sent, 1 no answer.');
  assert.deepEqual(['b', 'e'].map((id) => control.stateOf(id).outcome), ['Not sent.', 'Not sent.']);
  assert.equal(control.stateOf('a').note, notUpdated(code, { at: '2026-11-02T18:30:00Z', retryAt: '2026-11-02T18:30:00Z' }));
  await control.press('a', 'check');
  assert.equal(control.stateOf('a').outcome, notUpdated(code, { at: '2026-11-02T18:30:00Z', retryAt: '2026-11-02T18:30:00Z' }));
  await control.press('b', 'check'); assert.equal(control.stateOf('b').outcome, 'Not sent.');
  const unsigned = new UpdateControl({ fleet: allFleet(), sign: null });
  assert.ok(!unsigned.canUpdateAll(['a', 'b', 'c']));
  await unsigned.updateAll(['a', 'b', 'c'], { confirm: async () => true });
  assert.equal(unsigned.allSummary(), null);
});

for (const outcome of ['superseded', 'updated', 'refused']) for (const lost of [false, true]) {
  test(`checks cannot take a queued machine away; ${outcome} survives a ${lost ? 'lost' : 'delayed'} acknowledgement`, async (t) => {
    t.mock.method(console, 'error', () => {});
    const fleet = allFleet();
    fleet.states.set('c', ready);
    let release;
    const pending = new Promise((r) => { release = r; });
    const call = fleet.call;
    fleet.call = async (id, op, data) => { const result = await call(id, op, data); if (id === 'a') { await pending; if (lost) { throw new Error('closed after send'); } } return result; };
    const control = new UpdateControl({ fleet, sign: fakeSign, newRequest: () => 'r-all' });
    const run = control.updateAll(['a', 'c']);
    assert.equal(control.stateOf('c').locked, true);
    await control.checkAll(['c', 'd']);
    await control.press('c', 'check');
    assert.deepEqual(fleet.calls.filter((c) => c.op === 'update.check').map((c) => [c.id, c.op]), [['d', 'update.check']]);
    // Observe a's request or terminal result, then let another device replace it before the acknowledgement.
    fleet.states.set('a', outcome === 'superseded' ? { ...ready, phase: 'waiting', request: 'r-all', requestNow: true } : { ...ready, last: { request: 'r-all', outcome, code: 'not-quiet' } });
    assert.equal(control.allSummary(), `Update all machines: ${outcome === 'updated' ? '1 updated' : outcome === 'refused' ? '1 not updated' : '1 under way'}, 1 waiting to go.`);
    fleet.states.set('a', outcome === 'superseded' ? { ...ready, phase: 'waiting', request: 'newer', requestNow: true } : { ...ready, last: { request: 'later-check', outcome: 'current' } });
    release();
    await run;
    assert.deepEqual(fleet.calls.filter((c) => c.op === 'update.install').map((c) => [c.id, c.op]), [['a', 'update.install'], ['c', 'update.install']]);
    assert.equal(control.allSummary(), outcome === 'updated' ? 'Update all machines: 1 updated, 1 under way.' : 'Update all machines: 1 under way, 1 not updated.');
    assert.equal(control.stateOf('a').note, null);
    assert.equal(control.stateOf('a').outcome, outcome === 'updated' ? 'Updated to the new release.' : outcome === 'refused' ? 'Not updated: a message was being delivered there the whole time.' : 'Not updated: a newer Update now replaced it.');
    assert.equal(control.stateOf('c').locked, false);
  });
}

for (const [phase, completion, before, fresh] of [['checking', 'state'], ['idle', 'terminal'], ['idle', 'state'], ['idle', 'state', true], ['idle', 'found'], ['idle', 'found', false, true]]) {
  test(`Update all machines waits for an earlier check acknowledged as ${phase}, completed by ${completion}${before ? ' before the run' : ''}${fresh ? ', its ACK newer than this device knew' : ''}`, async (t) => {
    const fleet = allFleet();
    let answer; const listeners = new Set(), call = fleet.call;
    fleet.onChange = (fn) => { listeners.add(fn); return () => listeners.delete(fn); };
    fleet.call = (id, op, data) => op === 'update.check' ? new Promise((r) => { answer = r; }) : call(id, op, data);
    const control = new UpdateControl({ fleet, sign: fakeSign, newRequest: () => 'earlier-check' });
    t.after(() => control.clear());
    const check = control.press('a', 'check');
    let run = before ? null : control.updateAll(['a', 'c']);
    assert.equal(control.stateOf('a').queued, !before);
    answer({ outcome: 'accepted', state: { ...ready, phase, ...(fresh ? { checkedAt: '2026-11-02T17:58:00.000Z' } : {}) } });
    await check;
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(fleet.calls, [], 'the accepted check is still running on the machine');
    if (completion !== 'terminal') { fleet.states.set('a', { ...ready, phase: completion === 'found' ? 'downloading' : 'checking', request: 'earlier-check', ...(completion === 'found' ? { checkedAt: '2026-11-02T18:00:00.000Z' } : {}) }); control.state('a'); for (const fn of [...listeners]) { fn(); } await new Promise((resolve) => setImmediate(resolve)); }
    fleet.states.set('a', { ...ready, available: '0.6.0', last: completion === 'terminal' ? { request: 'earlier-check', outcome: 'current' } : null, ...(completion === 'found' ? { checkedAt: '2026-11-02T18:00:00.000Z' } : {}) });
    for (const fn of listeners) { fn(); }
    run ??= control.updateAll(['a', 'c']);
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(fleet.calls.map((c) => c.id), ['a', 'c']);
    await run;
    assert.equal(listeners.size, 0);
    assert.equal(signs.at(-2).release, '0.6.0');
  });
}

test('an earlier check that never ends holds its Update all turn 30 seconds at most; the update still goes', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const fleet = allFleet([{ outcome: 'accepted', state: ready }]);
  const control = new UpdateControl({ fleet, sign: fakeSign });
  t.after(() => control.clear());
  await control.press('a', 'check');
  const run = control.updateAll(['a', 'c']);
  t.mock.timers.tick(30000);
  await new Promise((resolve) => setImmediate(resolve));
  assert.deepEqual(fleet.calls.map((c) => [c.id, c.op]), [['a', 'update.check'], ['a', 'update.install'], ['c', 'update.install']]);
  await run;
  assert.equal(control.allSummary(), 'Update all machines: 2 under way.');
  assert.equal(control.stateOf('a').note, null);
});

for (const action of ['clear', 'forget']) {
  test(`${action} releases an Update all turn waiting on an earlier check`, async () => {
    let answer;
    const fleet = allFleet([new Promise((r) => { answer = r; })]);
    const control = new UpdateControl({ fleet, sign: fakeSign });
    const check = control.press('a', 'check');
    const run = control.updateAll(['a', 'c']);
    control[action]('a');
    await run;
    assert.deepEqual(fleet.calls.filter((c) => c.op === 'update.install').map((c) => c.id), action === 'clear' ? [] : ['c']);
    answer({ outcome: 'accepted' });
    await check;
    assert.equal(control.updatingAll, false);
  });
}

test('an unanswered Update all press follows only its own later terminal result', async (t) => {
  t.mock.method(console, 'error', () => {});
  const fleet = allFleet();
  let request;
  const control = new UpdateControl({ fleet, newRequest: () => 'lost-ack', sign: async (s) => { request = s.request; return {}; } });
  fleet.call = async (id, op, make) => { await make(new Uint8Array([4])); throw new Error('closed after send'); };
  await control.updateAll(['a']);
  assert.equal(control.allSummary(), 'Update all machines: 1 no answer.');
  fleet.states.set('a', { ...ready, last: { request: 'another-press', outcome: 'updated' } });
  assert.equal(control.allSummary(), 'Update all machines: 1 no answer.');
  assert.match(control.stateOf('a').note, /^No answer from the machine/);
  fleet.call = async () => ({ outcome: 'accepted' });
  await control.checkAll(['a']);
  assert.equal(control.stateOf('a').note, null);
  assert.equal(control.stateOf('a').outcome, 'No answer from the machine; check it before pressing again.');
  assert.equal(control.allSummary(), 'Update all machines: 1 no answer.');
  fleet.states.set('a', { ...ready, last: { request, outcome: 'updated' } });
  assert.equal(control.allSummary(), 'Update all machines: 1 updated.');
  assert.deepEqual([control.stateOf('a').note, control.stateOf('a').outcome], [null, null], 'its own result clears no answer and still shows as the machine\'s');
  assert.equal(control.stateOf('a', null).outcome, 'Updated to the new release.', 'its own result remains available offline');
  assert.ok(control.isUpdateNow(request));
  fleet.states.set('a', { ...ready, last: { request: 'later-check', outcome: 'current' } });
  assert.equal(control.allSummary(), 'Update all machines: 1 updated.');
  assert.equal(control.stateOf('a').outcome, 'Updated to the new release.');
});

test('clearing the account ends an Update all machines run; forgetting a machine drops it', async () => {
  const fleet = allFleet();
  const control = new UpdateControl({ fleet, sign: fakeSign });
  let release;
  const run = control.updateAll(['b', 'a', 'c'], { nameOf: (id) => id, confirm: () => new Promise((r) => { release = r; }) });
  await new Promise((r) => setTimeout(r, 0));
  control.forget('c');
  assert.ok(!control.stateOf('c').queued);
  control.clear();
  release(true);
  await run;
  assert.deepEqual(fleet.calls, []);
  assert.equal(control.allSummary(), null);
});