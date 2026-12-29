import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { holdOf } from '../../js/ui/hold.js';

// #10503 S2: Make Chief sends the person's press only once they confirm Eng R8's exact words.
const source = readFileSync(new URL('../../js/ui/make-chief.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const { MakeChief, CHIEF_PROMPT, sendChief } = vm.runInNewContext(`${source}\n({ MakeChief, CHIEF_PROMPT, sendChief: typeof sendChief === 'function' ? sendChief : undefined })`, {
  holdOf, AbortController, openSheet: () => { throw new Error('no sheet in unit tests'); },
  h: (_tag, props) => ({ ...props, dataset: {}, textContent: '', disabled: false, attributes: {},
    setAttribute(name, value) { this.attributes[name] = value; }, removeAttribute(name) { delete this.attributes[name]; } }),
});

test('the prompt is the ruled text, and nothing is sent until the person confirms', async () => {
  assert.equal(CHIEF_PROMPT, 'This session becomes Chief and can end any session on your account; it hands the role to the Chief it launches. Clearing chiefRole revokes.');
  let calls = 0;
  let yes = false;
  let result = { outcome: 'refused', reason: 'invalid-value', detail: 'a Chief seat needs agents.chiefRole set; nothing was changed' };
  const view = new MakeChief({ machineName: 'Test PC', confirm: () => yes, make: () => { calls++; return result; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(view.status.textContent, 'Not made Chief.');
  assert.equal(calls, 0);
  yes = true;
  await view.press();
  assert.equal(view.status.textContent, 'Not made Chief on Test PC: a Chief seat needs agents.chiefRole set; nothing was changed.');
  result = { outcome: 'done' };
  await view.press();
  assert.equal(view.status.textContent, 'Chief on Test PC.');
  assert.equal(calls, 2);
});

test('a stale, hidden or gone card sends nothing', async () => {
  let calls = 0;
  const view = new MakeChief({ confirm: () => true, make: () => { calls++; return { outcome: 'done' }; } });
  for (const state of [{ offered: false }, { offered: true, held: 'The machine is offline' }, { offered: true, held: { updating: true } }]) {
    view.update(state);
    await view.press();
  }
  view.update({ offered: true });
  view.destroy();
  await view.press();
  assert.equal(calls, 0);
});

// r5080623933/r5081109094 (P1): the card going stale, unoffered or onto another session while the sheet is open sends nothing.
test('a card that changes while its sheet is open sends nothing', async () => {
  let calls = 0;
  let session = 'a';
  for (const [change, said] of [
    [(v) => v.update({ offered: true, held: 'The machine is offline' }), 'Not made Chief: the card changed while you confirmed; nothing was sent.'],
    [(v) => v.update({ offered: false }), 'Not made Chief: the card changed while you confirmed; nothing was sent.'],
    [() => { session = 'b'; }, 'Not made Chief: the card moved to another session; nothing was sent.'],
  ]) {
    session = 'a';
    const view = new MakeChief({ key: () => session, confirm: () => { change(view); return true; }, make: () => { calls++; return { outcome: 'done' }; } });
    view.update({ offered: true });
    await view.press();
    assert.equal(view.status.textContent, said);
  }
  assert.equal(calls, 0);
});

// r5080624073 (P1): a lost reply (no answer from the host) may have seated the Chief, so it is never told as not made.
test('a lost reply says the session may now be Chief, and a host refusal says not made', async () => {
  let error = Object.assign(new Error('no answer from the machine'), { fromHost: false });
  const view = new MakeChief({ machineName: 'Test PC', confirm: () => true, make: () => { throw error; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(view.status.textContent, 'Not confirmed: no answer from the machine; this session may now be Chief on Test PC. Make Chief again to check.');
  assert.equal(view.status.dataset.tone, 'warn');
  assert.equal(view.button.disabled, false);
  error = Object.assign(new Error('refused'), { fromHost: true });
  const fresh = new MakeChief({ machineName: 'Test PC', confirm: () => true, make: () => { throw error; } });
  fresh.update({ offered: true });
  await fresh.press();
  assert.equal(fresh.status.textContent, 'Not made Chief on Test PC: refused.');
});

// r5081910570: after a lost reply, a retry that is cancelled, or that sends nothing because the card changed, keeps the warning: the
// first press may still have seated the session. A press that gets an answer replaces it.
test('a retry that sends nothing after a lost reply keeps the may-now-be-Chief warning', async () => {
  const lost = 'Not confirmed: no answer from the machine; this session may now be Chief on Test PC. Make Chief again to check.';
  let calls = 0;
  let yes = true;
  let change = () => {};
  const view = new MakeChief({ machineName: 'Test PC', confirm: () => { change(view); return yes; },
    make: () => { if (calls++ === 0) { throw Object.assign(new Error('no answer from the machine'), { fromHost: false }); } return { outcome: 'unchanged' }; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(view.status.textContent, lost);
  yes = false;
  await view.press();
  assert.equal(view.status.textContent, lost);
  assert.equal(view.status.dataset.tone, 'warn');
  yes = true;
  change = (v) => v.update({ offered: true, held: { updating: true } });
  await view.press();
  assert.equal(view.status.textContent, lost);
  change = () => {};
  view.update({ offered: true });
  await view.press();
  assert.equal(view.status.textContent, 'Chief on Test PC.');
  yes = false;
  await view.press();
  assert.equal(view.status.textContent, 'Not made Chief.');
  assert.equal(calls, 2);
});

// r5082037511: after a lost reply, a retry that fails before it is sent (the route went stale while it was signed, or signing failed)
// keeps the warning; only an answer from the machine clears it.
test('a retry that fails locally after a lost reply keeps the may-now-be-Chief warning', async () => {
  let calls = 0;
  let fail = () => Object.assign(new Error('no answer from the machine'), { fromHost: false });
  const view = new MakeChief({ machineName: 'Test PC', confirm: () => true, make: () => { calls++; throw fail(); } });
  view.update({ offered: true });
  await view.press();
  fail = () => new Error('the session list changed while the press was signed; nothing was sent');
  await view.press();
  assert.equal(view.status.textContent, 'Not sent: the session list changed while the press was signed; nothing was sent. The earlier press may have made this session Chief on Test PC; Make Chief again to check.');
  assert.equal(view.status.dataset.tone, 'warn');
  await view.press();
  assert.match(view.status.textContent, /may have made this session Chief/);
  fail = () => Object.assign(new Error('refused'), { fromHost: true });
  await view.press();
  assert.equal(view.status.textContent, 'Not confirmed: refused. The earlier press may have made this session Chief on Test PC; Make Chief again to check.');
  assert.equal(view.status.dataset.tone, 'warn');
  fail = () => new Error('signing failed');
  await view.press();
  assert.equal(view.status.textContent, 'Not sent: signing failed. The earlier press may have made this session Chief on Test PC; Make Chief again to check.');
  assert.equal(calls, 5);
});

// r5090210004: after a lost reply, a retry the machine refuses (a fresh request can be rate-limited before the seat is read) keeps
// the warning; only a success clears it.
test('a refused retry after a lost reply keeps the may-now-be-Chief warning until a success', async () => {
  let answer = () => { throw Object.assign(new Error('no answer from the machine'), { fromHost: false }); };
  const view = new MakeChief({ machineName: 'Test PC', confirm: () => true, make: () => answer() });
  view.update({ offered: true });
  await view.press();
  answer = () => ({ outcome: 'refused', reason: 'rate-limited', detail: 'too many presses of Make Chief from this device just now; try again in 1 min' });
  await view.press();
  assert.equal(view.status.textContent, 'Not confirmed: too many presses of Make Chief from this device just now; try again in 1 min. The earlier press may have made this session Chief on Test PC; Make Chief again to check.');
  assert.equal(view.status.dataset.tone, 'warn');
  answer = () => ({ outcome: 'unchanged' });
  await view.press();
  assert.equal(view.status.textContent, 'Chief on Test PC.');
  answer = () => ({ outcome: 'refused', reason: 'invalid-value' });
  await view.press();
  assert.equal(view.status.textContent, 'Not made Chief on Test PC: invalid-value.');
});

// r5080624013: the opener stays focusable while the sheet is open, so the sheet can give focus back to it.
test('the button stays focusable while its sheet is open and pressing it again then does nothing', async () => {
  let calls = 0;
  let seen = null;
  const view = new MakeChief({ confirm: async () => { seen = [view.button.disabled, view.button.attributes['aria-disabled']]; await view.press(); return true; },
    make: () => { calls++; return { outcome: 'done' }; } });
  view.update({ offered: true });
  await view.press();
  assert.deepEqual(seen, [false, 'true']);
  assert.equal(calls, 1);
  assert.equal(view.button.attributes['aria-disabled'], undefined);
});

// r5081519394 (P1): the press is sent only on the machine's route as it stood before signing; a session list gone stale (or the
// channel replaced) while signCommand() is pending sends nothing.
test('a route that goes stale or changes while the press is being signed sends nothing', async () => {
  const sent = [];
  const client = { request: (op, data) => { sent.push([op, data]); return { outcome: 'done' }; } };
  for (const after of [null, { client: { request: () => { throw new Error('sent on the new channel'); } } }]) {
    let route = { client };
    let signed;
    const signing = new Promise((resolve) => { signed = resolve; });
    const send = sendChief({ route: () => route, key: () => [1, 2, 3], sign: () => signing, op: 'manage.agents.set' });
    route = after;
    signed('signed');
    await assert.rejects(send, /nothing was sent/);
  }
  assert.equal(sent.length, 0);
  await assert.rejects(sendChief({ route: () => null, key: () => [1], sign: () => 'signed', op: 'manage.agents.set' }), /nothing was sent/);
  assert.deepEqual(await sendChief({ route: () => ({ client }), key: () => [1], sign: (k) => { assert.deepEqual([...k], [1]); return 'signed'; }, op: 'manage.agents.set' }), { outcome: 'done' });
  assert.equal(JSON.stringify(sent), JSON.stringify([['manage.agents.set', { command: 'signed' }]]));
});
