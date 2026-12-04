import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  Limits, answerability, answerRequest, buildAnswer, checkAnswer, draftText, hostJsonBytes, initialState,
  optionTone, orderOptions, problemField, tapToAnswer, utf8Bytes,
} from '../../js/answers.js';
import { readAnswerResult, readQuestion } from '../../js/protocol.js';
import { answerControls, answeredWords, describeAnswer, describeClosed } from '../../js/ui/question-view.js';

// The same questions as tests/AgentBridge.Protocol.Tests/AnswerTests.cs, read as the app
// reads them, so each case below is a case there.
const form = (...fields) => readQuestion({ id: 'q1', kind: 'form', message: 'Pick', fields, askedAt: '2026-10-28T14:00:00.000Z' });
const choice = (name, { other = false, required = true } = {}) => ({
  name, type: 'choice', options: [{ value: 'a', label: 'A (Recommended)' }, { value: 'b' }],
  ...(other ? { allowOther: true } : {}), ...(required ? { required: true } : {}),
});
const fields = (f) => ({ id: 's1', question: 'q1', request: 'r1', fields: f });

test('a choice takes one of its option values and nothing else', () => {
  const q = form(choice('answer'));
  assert.equal(checkAnswer(q, fields({ answer: 'a' })), null);
  assert.match(checkAnswer(q, fields({ answer: 'A (Recommended)' })), /not one of the choices/);
  assert.match(checkAnswer(q, fields({ answer: { other: 'c' } })), /no other answer/);
});

test('other text is accepted only where the field allows it and must say something', () => {
  const q = form(choice('answer', { other: true }));
  assert.equal(checkAnswer(q, fields({ answer: { other: 'neither, use c' } })), null);
  assert.match(checkAnswer(q, fields({ answer: { other: '  ' } })), /empty/);
  assert.match(checkAnswer(q, fields({ answer: { other: 'x'.repeat(Limits.text + 1) } })), /longer than 16 KiB/);
  assert.match(checkAnswer(q, fields({ answer: { other: 'c', also: 1 } })), /unexpected properties beside other/);
  assert.match(checkAnswer(q, fields({ answer: 3 })), /expected a choice/);
});

// #908 before #766, as Answers.Check has it: Other the machine cannot send yet is refused in the
// words the field already shows, whatever limits it also has.
test('other the machine cannot send yet is refused in its own words before the field\'s limits', () => {
  const q = form({ ...choice('answer'), otherUnavailable: 'otherNotSendable', constraints: { maxLength: 2, pattern: '^[a-z]+$' } });
  assert.equal(checkAnswer(q, fields({ answer: { other: 'DuckDB, embedded' } })), "Your own answer can't be sent from here yet. Pick an option, or answer at the machine.");
  assert.equal(checkAnswer(q, fields({ answer: 'b' })), null);
});

test('a multi choice takes a list with at most one other', () => {
  const q = form({ name: 'pick', type: 'multi', options: [{ value: 'a' }, { value: 'b' }], allowOther: true });
  assert.equal(checkAnswer(q, fields({ pick: ['a', 'b', { other: 'c' }] })), null);
  assert.match(checkAnswer(q, fields({ pick: [{ other: 'c' }, { other: 'd' }] })), /at most one other/);
  assert.match(checkAnswer(q, fields({ pick: 'a' })), /expected a list/);
  assert.match(checkAnswer(q, fields({ pick: ['z'] })), /not one of the choices/);
});

// Owner decision (Nov 23): a required multi-select needs at least one choice, for every agent; an optional one may be empty.
test('a required multi takes at least one choice and an optional one may be empty', () => {
  const required = form({ name: 'pick', type: 'multi', options: [{ value: 'a' }, { value: 'b' }], required: true });
  assert.equal(checkAnswer(required, fields({ pick: [] })), '"pick" needs an answer');
  assert.equal(checkAnswer(required, fields({ pick: ['a'] })), null);
  const withOther = form({ name: 'pick', type: 'multi', options: [{ value: 'a' }], allowOther: true, required: true });
  assert.equal(checkAnswer(withOther, fields({ pick: [{ other: 'c' }] })), null);
  const optional = form({ name: 'pick', type: 'multi', options: [{ value: 'a' }, { value: 'b' }] });
  assert.equal(checkAnswer(optional, fields({ pick: [] })), null);
});

test('booleans, numbers and text must have their own JSON type', () => {
  const q = form({ name: 'ok', type: 'boolean' }, { name: 'n', type: 'number' }, { name: 't', type: 'text' });
  assert.equal(checkAnswer(q, fields({ ok: true, n: 3, t: 'hi' })), null);
  assert.match(checkAnswer(q, fields({ ok: 'true' })), /true or false/);
  assert.match(checkAnswer(q, fields({ n: '3' })), /a number/);
  assert.match(checkAnswer(q, fields({ t: 3 })), /expected text/);
  // Not JSON numbers: JSON.stringify would send them as null.
  assert.match(checkAnswer(q, fields({ n: Number.NaN })), /a number/);
  assert.match(checkAnswer(q, fields({ n: Infinity })), /a number/);
});

test('required fields must be answered and unknown fields are refused', () => {
  const q = form(choice('answer'), choice('extra', { required: false }));
  assert.equal(checkAnswer(q, fields({ answer: 'b' })), null);
  assert.match(checkAnswer(q, fields({ extra: 'a' })), /needs an answer/);
  assert.match(checkAnswer(q, fields({ answer: 'a', nope: 1 })), /no field "nope"/);
  // A field left out entirely, when none is required, is no answer at all.
  assert.match(checkAnswer(form(choice('x', { required: false })), fields({})), /the answer is empty/);
});

// HA retirement row 17: one native form carrying every field type, answered by name as one answer. The same
// case as the host's A_form_with_one_field_of_each_of_the_five_types_is_answered_whole_by_name... in
// tests/AgentBridge.Protocol.Tests/AnswerTests.cs.
test('a form with one field of each of the five types is answered whole by name, and each field is checked on its own', () => {
  const q = form(
    { name: 'colour', type: 'choice', options: [{ value: 'red' }, { value: 'green' }], required: true },
    { name: 'toppings', type: 'multi', options: [{ value: 'x' }, { value: 'y' }, { value: 'z' }], required: true },
    { name: 'enabled', type: 'boolean', required: true },
    { name: 'notes', type: 'text', required: true },
    { name: 'count', type: 'number', required: true });
  const five = (change = (f) => f) => fields(change({
    colour: 'red', toppings: ['x', 'z'], enabled: true, notes: 'héllo – 日本語 ✓', count: 3,
  }));
  assert.equal(checkAnswer(q, five()), null);
  for (const name of ['colour', 'toppings', 'enabled', 'notes', 'count']) {
    const problem = checkAnswer(q, five((f) => { delete f[name]; return f; }));
    assert.match(problem, new RegExp(`"${name}"`));
    assert.match(problem, /needs an answer/);
  }
  const set = (key, value) => five((f) => ({ ...f, [key]: value }));
  assert.match(checkAnswer(q, set('colour', 'blue')), /not one of the choices/);
  assert.match(checkAnswer(q, set('colour', { other: 'c' })), /no other answer/);
  assert.match(checkAnswer(q, set('toppings', 'x')), /expected a list/);
  assert.match(checkAnswer(q, set('toppings', ['x', 'w'])), /not one of the choices/);
  assert.match(checkAnswer(q, set('enabled', 'true')), /true or false/);
  assert.match(checkAnswer(q, set('notes', 3)), /expected text/);
  assert.match(checkAnswer(q, set('count', '3')), /a number/);
  assert.match(checkAnswer(q, set('nope', 1)), /no field "nope"/);
});

test('a question without fields takes non-empty text, and one with fields takes no text', () => {
  const plain = form();
  assert.equal(checkAnswer(plain, { id: 's1', question: 'q1', request: 'r1', text: 'ship it' }), null);
  assert.match(checkAnswer(plain, { id: 's1', question: 'q1', request: 'r1', text: ' ' }), /empty/);
  assert.match(checkAnswer(plain, fields({ answer: 'a' })), /not fields/);
  assert.match(checkAnswer(form(choice('answer')), { text: 'a' }), /not a text answer/);
  assert.match(checkAnswer(plain, { text: 'é'.repeat(Limits.text / 2 + 1) }), /longer than 16 KiB/);
});

test('a truncated question is never answered remotely', () => {
  const q = { ...form(choice('answer')), truncated: true };
  assert.match(checkAnswer(q, fields({ answer: 'a' })), /answer it at the machine/);
  assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer']), { ok: false, why: 'truncated' });
});

test('a prompt the host marks for the machine is never answered remotely, whatever the machine offers', () => {
  const q = readQuestion({ id: 'p1', kind: 'approval', message: 'Allow?', answerAtMachine: true, fields: [{ name: 'decision', type: 'choice', options: [{ value: 'approve' }, { value: 'deny' }], required: true }] });
  assert.equal(q.answerAtMachine, true);
  assert.equal(checkAnswer(q, fields({ decision: 'approve' })), 'this prompt can only be answered at the machine');
  assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer']), { ok: false, why: 'atMachine' });
  assert.deepEqual(answerability(q, ['sessions.read']), { ok: false, why: 'atMachine' });
  // A Copilot permission prompt held at a machine that answers but does not approve.
  assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer'], 'copilot'), { ok: false, why: 'approvalOff' });
  assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer', 'sessions.approve'], 'copilot'), { ok: false, why: 'atMachine' });
  assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer'], 'claude'), { ok: false, why: 'atMachine' });
  // Anything but true, from a confused or older host, is an ordinary question.
  assert.equal(readQuestion({ id: 'p1', kind: 'approval', message: 'Allow?', answerAtMachine: 'yes' }).answerAtMachine, false);
});

test('an optional at-machine reason is display-only, including unknown and malformed values', () => {
  for (const reason of ['shape', 'future', null, [], true]) {
    const q = readQuestion({ ...form(choice('answer')), answerAtMachine: true, answerAtMachineReason: reason });
    assert.equal(q.answerAtMachineReason, typeof reason === 'string' ? reason : null);
    assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer']), { ok: false, why: 'atMachine' });
  }
});

test('an outcome from a newer host reads as unconfirmed, never as delivered', () => {
  assert.deepEqual(readAnswerResult({ outcome: 'queued', reason: 'later' }), { outcome: 'unconfirmed', reason: 'later', stage: null });
  assert.deepEqual(readAnswerResult({ outcome: 'delivered' }), { outcome: 'delivered', reason: null, stage: null });
  assert.deepEqual(readAnswerResult(null), { outcome: 'unconfirmed', reason: null, stage: null });
  for (const o of ['delivered', 'unconfirmed', 'stale', 'busy', 'refused']) { assert.equal(readAnswerResult({ outcome: o }).outcome, o); }
});

test('an unconfirmed answer says how far it got: typed into the prompt, or recorded differently (#467)', () => {
  assert.equal(readAnswerResult({ outcome: 'unconfirmed', stage: 'typed' }).stage, 'typed');
  assert.equal(readAnswerResult({ outcome: 'unconfirmed', stage: 'recorded' }).stage, 'recorded');
  // A stage from a newer host claims the least; one on any other outcome means nothing.
  assert.equal(readAnswerResult({ outcome: 'unconfirmed', stage: 'acknowledged' }).stage, 'typed');
  assert.equal(readAnswerResult({ outcome: 'delivered', stage: 'typed' }).stage, null);
  const done = (stage) => ({ state: 'done', outcome: 'unconfirmed', reason: 'why', detail: { outcome: 'unconfirmed', stage } });
  assert.match(describeAnswer(done('typed'), 'Machine A').text, /^Typed into the prompt, but not confirmed as submitted\. Check the conversation\. \(why\)$/);
  // A retry of an answer already typed (#1093): the bridge's reason only adds that this send typed nothing.
  const retried = { state: 'done', outcome: 'unconfirmed', reason: 'nothing was typed again: this repeats an answer already typed once', detail: { outcome: 'unconfirmed', stage: 'typed' } };
  assert.equal(describeAnswer(retried, 'Machine A').text, 'Typed into the prompt, but not confirmed as submitted. Check the conversation. (nothing was typed again: this repeats an answer already typed once)');
  assert.match(describeAnswer(done('recorded'), 'Machine A').text, /^The session recorded something for this question, but not confirmed as this answer\./);
  assert.match(describeAnswer(done(null), 'Machine A').text, /^Sent, but not confirmed\./);
});

// #1193: a question that left the list is "Question closed" for any answer that did not go through,
// and never a cause the host cannot prove; a form the host cancelled (formReset) says it was not delivered.
test('a closed answer is "Question closed" unless it may have gone in or the host says why it did not', () => {
  const done = (outcome, extra = {}) => ({ state: 'done', outcome, reason: 'r', ...extra });
  for (const entry of [done('stale'), done('busy'), done('refused'), { state: 'failed', reason: 'offline' }]) {
    const d = describeClosed(entry, 'Machine A');
    assert.deepEqual([d.key, d.text, d.tone], ['closed', 'Question closed', 'closed']);
  }
  // May have gone in: its words, neutral.
  const unconfirmed = describeClosed(done('unconfirmed'), 'Machine A');
  assert.deepEqual([unconfirmed.key, unconfirmed.tone], ['unconfirmed', 'closed']);
  // Delivered, and on its way, as they are.
  assert.equal(describeClosed(done('delivered'), 'Machine A').key, 'delivered');
  assert.notEqual(describeClosed({ state: 'sending' }, 'Machine A').tone, 'closed');
  // A stale answer from a form the host cancelled part answered: not delivered, never "already answered".
  const reset = describeClosed(done('stale', { detail: { code: 'formReset' } }), 'Machine A');
  assert.deepEqual([reset.key, reset.text, reset.tone], ['notDelivered', 'Not delivered: the form could not take your answer at the machine.', 'closed']);
  assert.equal(describeAnswer(done('stale', { detail: { code: 'formReset' } }), 'Machine A').tone, 'warn');
  assert.match(describeAnswer(done('stale'), 'Machine A').text, /^Already answered or gone/);
});

test('a refusal says the host\'s own words as they came, never "Already answered or gone" (#1213)', () => {
  const tall = 'This question is taller than the session window, so Slipgates cannot check it. Make the window taller, or answer it at the machine.';
  const refused = (reason) => ({ state: 'done', outcome: 'refused', reason, detail: { outcome: 'refused' } });
  const d = describeAnswer(refused(tall), 'Machine A');
  // The host's sentence already ends with its stop: no second one.
  assert.equal(d.text, `The machine refused this answer: ${tall}`);
  assert.deepEqual([d.key, d.tone], ['refused', 'bad']);
  assert.doesNotMatch(d.text, /Already answered|Question closed/);
  // A reason with no stop of its own gets one.
  assert.equal(describeAnswer(refused('the session is running elevated'), 'Machine A').text, 'The machine refused this answer: the session is running elevated.');
  // Once the question has left the list there is nothing to refuse: the neutral closed line.
  assert.deepEqual([describeClosed(refused(tall), 'Machine A').text, describeClosed(refused(tall), 'Machine A').tone], ['Question closed', 'closed']);
});

test('a stale answer can be given again only when the host cancelled its form, and what was typed is read back as typed', () => {
  assert.equal(answerControls({ state: 'done', outcome: 'stale', detail: { code: 'formReset' } }).again, true);
  assert.equal(answerControls({ state: 'done', outcome: 'stale', detail: {} }).again, false);
  const q = form(
    { name: 'db', title: 'Database', type: 'choice', required: true, options: [{ value: 'sqlite', label: 'SQLite' }, { value: 'pg', label: 'PostgreSQL' }] },
    { name: 'why', title: 'Why', type: 'text' },
  );
  assert.equal(answeredWords(q, { fields: { db: 'pg', why: 'the JSON I need' } }), 'Database: PostgreSQL\nWhy: the JSON I need');
  assert.equal(answeredWords(form({ name: 'n', type: 'text' }), { fields: { n: ' hello ' } }), 'hello');
  assert.equal(answeredWords(form(), { text: 'wait' }), 'wait');
});

test('the 16 KiB limit counts UTF-8 bytes, not characters', () => {
  const q = form({ name: 't', type: 'text' });
  // 4,097 emoji are 8,194 UTF-16 code units and 16,388 bytes: over, though far fewer characters (an emoji is 12 bytes of the host's JSON,
  // so the request budget would refuse them first; the byte count is what the limit is made of).
  assert.equal(utf8Bytes('😀'.repeat(4097)), 16388);
  assert.equal(checkAnswer(q, fields({ t: '😀'.repeat(1024) })), null);
  assert.equal(checkAnswer(q, fields({ t: 'x'.repeat(Limits.text) })), null);
  assert.equal(checkAnswer(q, fields({ t: 'é'.repeat(8192) })), null);
  assert.match(checkAnswer(q, fields({ t: 'é'.repeat(8193) })), /longer than 16 KiB/);
  assert.match(checkAnswer(q, fields({ t: '€'.repeat(5462) })), /longer than 16 KiB/);
});

test('a request over 17 KiB is refused even when each text is within its own limit', () => {
  const names = ['t0', 't1', 't2', 't3', 't4'];
  const text = 'x'.repeat(Limits.request / 4);
  const all = (n) => fields(Object.fromEntries(names.slice(0, n).map((k) => [k, text])));
  const q = (n) => form(...names.slice(0, n).map((name) => ({ name, type: 'text' })));
  assert.match(checkAnswer(q(5), all(5)), /larger than 17 KiB/);
  assert.equal(checkAnswer(q(3), all(3)), null);
  // Checked before anything else about the fields, as the host checks it.
  assert.match(checkAnswer(form(), fields(Object.fromEntries(names.map((k) => [k, text])))), /larger than 17 KiB/);
});

test('the request is measured as the host serializes it: an emoji is a 12-byte surrogate pair', () => {
  // 1,024 emoji are 4 KiB of UTF-8, within the per-text limit, but 12 KiB of the host's
  // JSON. One fits; two are over 17 KiB, though JSON.stringify makes them 8 KiB.
  const emoji = '😀'.repeat(1024);
  const q = form(...['a', 'b'].map((name) => ({ name, type: 'text' })));
  const two = fields({ a: emoji, b: emoji });
  assert.ok(utf8Bytes(JSON.stringify(two)) < Limits.request);
  assert.match(checkAnswer(q, two), /larger than 17 KiB/);
  assert.equal(checkAnswer(q, fields({ a: emoji })), null);
});

test('the host\'s JSON is counted byte for byte: escapes, raw BMP text, and no null properties', () => {
  const data = { id: 's1', question: 'q1', request: 'r1', text: 'a"b\\c\nd\u0001é€😀', fields: null };
  // {"id":"s1","question":"q1","request":"r1","text":"a\"b\\c\nd\u0001é€\uD83D\uDE00"}
  const expected = '{"id":"s1","question":"q1","request":"r1","text":"a\\"b\\\\c\\nd\\u0001é€\\uD83D\\uDE00"}';
  assert.equal(hostJsonBytes(data), utf8Bytes(expected));
  // A lone surrogate is written as the replacement character, escaped.
  assert.equal(hostJsonBytes({ text: '\ud800' }), utf8Bytes('{"text":"\\uFFFD"}'));
  // Inside fields, values are written as given, numbers and booleans included.
  assert.equal(hostJsonBytes({ fields: { n: 2.5, b: false, l: ['a', { other: 'x' }] } }), utf8Bytes('{"fields":{"n":2.5,"b":false,"l":["a",{"other":"x"}]}}'));
  assert.deepEqual(answerRequest({ sessionId: 's1', questionId: 'q1', request: 'r1', answer: { text: 'hi' } }), { id: 's1', question: 'q1', request: 'r1', text: 'hi' });
});

test('answering is offered only by a machine that takes answers, for a question that arrived whole', () => {
  const q = form(choice('answer'));
  assert.deepEqual(answerability(q, ['sessions.read']), { ok: false, why: 'machine' });
  assert.deepEqual(answerability(q, ['sessions.read', 'sessions.answer']), { ok: true, why: null });
});

test('defaults pre-fill the form, and an untouched form sends them', () => {
  const q = form(
    { name: 'plan', type: 'choice', options: [{ value: 'go' }, { value: 'change' }], default: 'go', required: true },
    { name: 'areas', type: 'multi', options: [{ value: 'host' }, { value: 'pwa' }], default: ['pwa', 'host'] },
    { name: 'urgent', type: 'boolean', default: false },
    { name: 'notes', type: 'text', default: 'none' },
    { name: 'count', type: 'number', default: 3 },
  );
  const { answer, problems } = buildAnswer(q, initialState(q));
  assert.deepEqual(problems, []);
  // Multi values go in the options' order, whatever order they were ticked in.
  assert.deepEqual(answer, { fields: { plan: 'go', areas: ['host', 'pwa'], urgent: false, notes: 'none', count: 3 } });
  assert.equal(checkAnswer(q, answer), null);
});

test('a default that is not an option becomes Other text where Other is allowed', () => {
  const q = form(
    { name: 'c', type: 'choice', options: [{ value: 'a' }], allowOther: true, default: 'something else' },
    { name: 'm', type: 'multi', options: [{ value: 'a' }], allowOther: true, default: ['a', { other: 'and b' }] },
    { name: 'n', type: 'choice', options: [{ value: 'a' }], default: 'not an option' },
  );
  const st = initialState(q);
  assert.deepEqual(st.c, { selected: null, otherChosen: true, other: 'something else' });
  assert.deepEqual(st.m, { selected: ['a'], otherChosen: true, other: 'and b', touched: false });
  assert.deepEqual(st.n, { selected: null, otherChosen: false, other: '' });
  assert.deepEqual(buildAnswer(q, st).answer.fields, { c: { other: 'something else' }, m: ['a', { other: 'and b' }] });
});

test('a multi choice with nothing ticked is built as an empty list: a required one is then refused by the check, an optional one allowed', () => {
  const q = form({ name: 'm', title: 'Areas', type: 'multi', required: true, options: [{ value: 'a' }, { value: 'b' }], default: ['a'] });
  const st = initialState(q);
  st.m.selected = [];
  const { answer } = buildAnswer(q, st);
  assert.deepEqual(answer.fields, { m: [] });
  // A required multi needs at least one choice, for every agent (owner decision, Nov 23): the check names it.
  assert.equal(checkAnswer(q, answer), '"Areas" needs an answer');
  // Required with nothing ticked and no default: [] is built, and refused by the same check.
  const req = form({ name: 'm', type: 'multi', required: true, options: [{ value: 'a' }] });
  assert.deepEqual(buildAnswer(req, initialState(req)).answer.fields, { m: [] });
  // Optional: left alone it is unanswered; cleared after ticking it is [].
  const opt = form({ name: 'm', type: 'multi', options: [{ value: 'a' }] }, { name: 't', type: 'text' });
  const os = initialState(opt);
  os.t.text = 'x';
  assert.deepEqual(buildAnswer(opt, os).answer.fields, { t: 'x' });
  os.m.touched = true;
  assert.deepEqual(buildAnswer(opt, os).answer.fields, { m: [], t: 'x' });
});

test('blank text and empty numbers are no answer; a number box holding words is a problem', () => {
  const q = form({ name: 't', type: 'text', required: true }, { name: 'n', type: 'number', title: 'Count' });
  const st = initialState(q);
  st.t.text = '   ';
  assert.deepEqual(buildAnswer(q, st).answer.fields, {});
  assert.match(checkAnswer(q, buildAnswer(q, st).answer), /"t" needs an answer/);
  st.t.text = 'hi';
  st.n.text = '-2.5';
  assert.deepEqual(buildAnswer(q, st).answer.fields, { t: 'hi', n: -2.5 });
  st.n.bad = true;
  assert.deepEqual(buildAnswer(q, st).problems, [{ field: 'n', message: '"Count": expected a number' }]);
});

test('Other ticked with nothing typed is sent as such, for the check to name', () => {
  const q = form(choice('answer', { other: true }));
  const st = initialState(q);
  st.answer.otherChosen = true;
  const { answer } = buildAnswer(q, st);
  assert.deepEqual(answer.fields, { answer: { other: '' } });
  const problem = checkAnswer(q, answer);
  assert.match(problem, /"answer": the other answer is empty/);
  assert.equal(problemField(q, problem), 'answer');
});

test('a question without fields is answered with its text', () => {
  const q = form();
  assert.deepEqual(initialState(q), { text: '' });
  assert.deepEqual(buildAnswer(q, { text: 'ship it' }).answer, { text: 'ship it' });
});

test('options labelled (Recommended) come first; otherwise the agent\'s order stands', () => {
  const opts = [{ value: 'a', label: 'Rewrite it' }, { value: 'b', label: 'Patch it in place (Recommended)' }, { value: 'c', label: 'Leave it' }];
  assert.deepEqual(orderOptions(opts).map((o) => o.value), ['b', 'a', 'c']);
  assert.deepEqual(orderOptions(opts.slice(0, 1).concat(opts.slice(2))).map((o) => o.value), ['a', 'c']);
});

test('one single-choice field answers on a tap; anything else needs Send', () => {
  assert.equal(tapToAnswer(form(choice('answer'))), true);
  assert.equal(tapToAnswer(form(choice('answer'), choice('two'))), false);
  assert.equal(tapToAnswer(form({ name: 'm', type: 'multi', options: [] })), false);
  assert.equal(tapToAnswer(form({ name: 'b', type: 'boolean' })), false);
  assert.equal(tapToAnswer(form()), false);
});

test('an approval\'s choices are toned by what they do', () => {
  assert.equal(optionTone({ value: 'yes', label: 'Yes' }), 'allow');
  assert.equal(optionTone({ value: 'always', label: 'Yes, and don\'t ask again' }), 'allow');
  assert.equal(optionTone({ value: 'no', label: 'No, and tell the agent what to do' }), 'deny');
  assert.equal(optionTone({ value: 'denied', label: 'Deny' }), 'deny');
  assert.equal(optionTone({ value: 'x', label: 'Explain first' }), 'neutral');
});

test('only text the person typed counts as a draft worth keeping', () => {
  const q = form({ name: 'notes', type: 'text', default: 'pre-filled' }, choice('answer', { other: true }), { name: 'b', type: 'boolean' });
  const st = initialState(q);
  assert.equal(draftText(q, st), '');
  st.b.value = true;
  st.answer.selected = 'a';
  assert.equal(draftText(q, st), '');
  st.notes.text = 'my notes';
  st.answer.otherChosen = true;
  st.answer.other = 'my own';
  assert.equal(draftText(q, st), 'notes: my notes\nanswer: my own');
  assert.equal(draftText(form(), { text: 'just text' }), 'just text');
});

test('text is sent well-formed: a lone surrogate, which the C# host cannot read, becomes U+FFFD', () => {
  const q = form({ name: 't', type: 'text' }, choice('c', { other: true }));
  const st = initialState(q);
  st.t.text = 'a\ud800b \udc00 😀';
  st.c.otherChosen = true;
  st.c.other = '\ud83d';
  assert.deepEqual(buildAnswer(q, st).answer.fields, { t: 'a\ufffdb \ufffd 😀', c: { other: '\ufffd' } });
  assert.deepEqual(buildAnswer(form(), { text: 'x\udbff' }).answer, { text: 'x\ufffd' });
});
