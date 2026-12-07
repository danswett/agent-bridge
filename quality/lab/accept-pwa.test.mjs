import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, existsSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { loopbackOrigin, deliveredAtHost, runAcceptance } from './accept-pwa.mjs';
import { startStaticServer } from '../../pwa/test/serve.mjs';
import { startFixtureHost } from '../../pwa/test/e2e/fixture-host.mjs';

test('the driver refuses non-loopback, credential-bearing and non-origin relay inputs', () => {
  assert.equal(loopbackOrigin('http://127.0.0.1:8910/'), 'http://127.0.0.1:8910');
  for (const value of [undefined, 'https://relay.example', 'http://localhost:8910',
    'http://127.1:8910', 'http://2130706433:8910', 'http://user:password@127.0.0.1:8910',
    'http://127.0.0.1:8910/path', 'http://127.0.0.1:8910/?token=fake',
    'http://127.0.0.1:8910/#fragment', 'http://127.0.0.1:0', 'http://127.0.0.1:65536']) {
    assert.throws(() => loopbackOrigin(value));
  }
});

test('a browser receipt alone, the wrong delivery or duplicate typing cannot pass', () => {
  const answer = { id: 'accept-pwa-session', question: 'accept-pwa-question',
    request: 'f08726de-acd3-4c0d-83d2-dd4809cd56ce', fields: { answer: 'yes' } };
  assert.equal(deliveredAtHost({ answers: [answer], typed: [structuredClone(answer)] }), true);
  assert.equal(deliveredAtHost({ answers: [answer], typed: [] }), false);
  for (const change of [{ id: 'another-session' }, { question: 'stale-question' },
    { request: 'another-request' }, { fields: { answer: 'no' } }, { fields: { answer: 'yes', extra: 'field' } }]) {
    assert.equal(deliveredAtHost({ answers: [answer], typed: [{ ...answer, ...change }] }), false);
  }
  assert.equal(deliveredAtHost({ answers: [answer], typed: [answer, answer] }), false);
});

test('missing output or an invalid site port is refused before a build or sign-in', async () => {
  for (const sitePort of [0, -1, 65536, 1.5, NaN]) {
    await assert.rejects(runAcceptance({ relay: 'http://127.0.0.1:8910', out: 'unused', sitePort }));
  }
  await assert.rejects(runAcceptance({ relay: 'http://127.0.0.1:8910', sitePort: 8911 }));
});

test('a busy site port rejects startup rather than crashing the acceptance process', async () => {
  const site = await startStaticServer({ dir: os.tmpdir() });
  try {
    await assert.rejects(startStaticServer({ dir: os.tmpdir(), port: site.address().port }), { code: 'EADDRINUSE' });
  } finally { await new Promise((resolve) => site.close(resolve)); }
});

test('the built PWA signs in, pairs and delivers to the fake host', {
  skip: !process.env.ACCEPT_PWA_TEST_RELAY,
}, async () => {
  const out = mkdtempSync(path.join(os.tmpdir(), 'accept-pwa-test-'));
  try {
    const result = await runAcceptance({ relay: process.env.ACCEPT_PWA_TEST_RELAY,
      out, sitePort: Number(process.env.ACCEPT_PWA_TEST_SITE_PORT) });
    assert.equal(result.result, 'PASS', result.detail);
    assert.equal(result.screenshot, null);
    assert.ok(existsSync(path.join(out, 'pwa-result.json')));
  } finally { rmSync(out, { recursive: true }); }
});

test('a host refusal fails the step and records a failure screenshot', {
  skip: !process.env.ACCEPT_PWA_TEST_RELAY,
}, async () => {
  const out = mkdtempSync(path.join(os.tmpdir(), 'accept-pwa-refused-'));
  try {
    const result = await runAcceptance({ relay: process.env.ACCEPT_PWA_TEST_RELAY,
      out, sitePort: Number(process.env.ACCEPT_PWA_TEST_SITE_PORT) }, async (options) => {
      const host = await startFixtureHost(options);
      host.scriptAnswers('refused');
      return host;
    });
    assert.equal(result.result, 'FAIL');
    assert.equal(result.detail, 'failed at answer delivery');
    assert.equal(result.screenshot, 'pwa-failed.png');
    assert.ok(existsSync(path.join(out, result.screenshot)));
  } finally { rmSync(out, { recursive: true }); }
});
