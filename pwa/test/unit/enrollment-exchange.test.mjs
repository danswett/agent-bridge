// The PWA's port of the roster library's joining side of the code exchange (src/AgentBridge.Roster/EnrollmentExchange.cs; docs/protocol/
// devices.md "The exchange state machines"): the same values for the same inputs, the same limits, no I/O.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fromHex, hex } from '../../js/roster/codec.js';
import { shown } from '../../js/roster/enrollment.js';
import { EnrollmentLockout, EnrollmentJoiner } from '../../js/enrollment-exchange.js';

const V = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/roster.json', import.meta.url), 'utf8')).enrollment.exchanges[0];
const MIN = 60_000;
const WRONG = '000000';
const clock = () => { const c = { t: 1_000_000, now: () => c.t }; return c; };
const lockout = (c) => new EnrollmentLockout('ended-attempts', c.now);
const joiner = (c, lock = lockout(c), opts = {}) => EnrollmentJoiner.create(V.account, fromHex(V.h), lock, c.now, { nonce: fromHex(V.nN), ...opts });
// A joiner that has committed and taken the approver's offer.
const offered = async (c, lock) => { const j = await joiner(c, lock); j.commit(); await j.onOffer(fromHex(V.nA)); return j; };

test('the joiner computes the library\'s commitment, reveal and code 1 for the same values, and takes code 2', async () => {
  const c = clock();
  const j = await joiner(c);
  assert.equal(j.code1Shown, null);
  assert.equal(hex(j.commit()), V.commit);
  assert.equal(hex(await j.onOffer(fromHex(V.nA))), V.nN);
  assert.equal(j.code1Shown, shown(V.code1));
  assert.equal(j.enterCode2(shown(V.code2)), 'match');
});

test('an offer before the commit, a second offer, or a peer value of the wrong shape is refused', async () => {
  const c = clock();
  assert.equal(await (await joiner(c)).onOffer(fromHex(V.nA)), null);
  const j = await joiner(c);
  j.commit();
  for (const bad of [new Uint8Array(5), null, 'x'.repeat(32), undefined]) assert.equal(await j.onOffer(bad), null);
  assert.ok(await j.onOffer(fromHex(V.nA)));
  assert.equal(await j.onOffer(fromHex(V.nA)), null);
});

test('anything but the right code is wrong, three wrong entries end the attempt, and an ended attempt stays ended', async () => {
  const j = await offered(clock());
  assert.deepEqual(['12345', 'abcdef'].map((bad) => j.enterCode2(bad)), ['wrong', 'wrong']);
  assert.equal(j.enterCode2(WRONG), 'ended');
  assert.equal(j.enterCode2(V.code2), 'ended');
});

test('three ended attempts in an hour lock joining for 15 minutes, and a lock refuses the commitment', async () => {
  const c = clock();
  const lock = lockout(c);
  for (let i = 0; i < 3; i++) {
    const j = await offered(c, lock);
    assert.deepEqual([j.enterCode2(WRONG), j.enterCode2(WRONG), j.enterCode2(WRONG)], ['wrong', 'wrong', 'ended']);
  }
  assert.equal((await joiner(c, lock)).commit(), null);
  c.t += 15 * MIN;
  assert.ok((await joiner(c, lock)).commit());
});

test('an attempt ends after five minutes and counts as an ended attempt', async () => {
  const c = clock();
  const lock = lockout(c);
  for (let i = 0; i < 3; i++) { const j = await offered(c, lock); c.t += 5 * MIN; assert.equal(j.enterCode2(V.code2), 'ended'); }
  assert.equal((await joiner(c, lock)).commit(), null);
});

test('two offers at once are not both answered, and a code that is not text is a wrong entry', async () => {
  const j = await joiner(clock());
  j.commit();
  const [a, b] = await Promise.all([j.onOffer(fromHex(V.nA)), j.onOffer(new Uint8Array(32).fill(7))]);
  assert.deepEqual([a !== null, b], [true, null]);
  assert.equal(j.code1Shown, shown(V.code1));
  for (const bad of [123456, null]) assert.equal(j.enterCode2(bad), 'wrong');
});

test('an attempt that runs out of time takes its wrong entries with it: the next attempt on the same lockout has all three', async () => {
  const c = clock();
  const lock = lockout(c);
  const first = await offered(c, lock);
  assert.deepEqual([first.enterCode2(WRONG), first.enterCode2(WRONG)], ['wrong', 'wrong']);
  c.t += 5 * MIN;
  assert.equal(first.enterCode2(WRONG), 'ended');
  const next = await offered(c, lock);
  assert.deepEqual([next.enterCode2(WRONG), next.enterCode2(WRONG), next.enterCode2(WRONG)], ['wrong', 'wrong', 'ended']);
});

test('a second commitment, or one after the attempt is over, is refused', async () => {
  const c = clock();
  const j = await joiner(c);
  assert.ok(j.commit());
  assert.equal(j.commit(), null);
  const late = await joiner(c);
  c.t += 5 * MIN;
  assert.equal(late.commit(), null);
  const ended = await offered(c, lockout(c));
  [WRONG, WRONG, WRONG].forEach((w) => ended.enterCode2(w));
  assert.equal(ended.commit(), null);
});

test('a lock set while an offer is being hashed refuses that offer', async () => {
  const c = clock();
  const lock = lockout(c);
  const j = await joiner(c, lock);
  j.commit();
  const pending = j.onOffer(fromHex(V.nA));
  for (let i = 0; i < 3; i++) lock.recordEnded('attempt');
  assert.equal(await pending, null);
  assert.equal(j.code1Shown, null);
});

test('a matched attempt clears its wrong entries without counting as ended: the next attempt on the same lockout has all three', async () => {
  const c = clock();
  const lock = lockout(c);
  for (let i = 0; i < 3; i++) {
    const j = await offered(c, lock);
    assert.deepEqual([j.enterCode2(WRONG), j.enterCode2(WRONG), j.enterCode2(shown(V.code2))], ['wrong', 'wrong', 'match']);
  }
  const next = await offered(c, lock);
  assert.deepEqual([next.enterCode2(WRONG), next.enterCode2(WRONG), next.enterCode2(WRONG)], ['wrong', 'wrong', 'ended']);
});