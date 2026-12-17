import { test, expect } from '@playwright/test';
import { readFileSync } from 'node:fs';

const load = (name) => JSON.parse(readFileSync(new URL(`../../docs/protocol/vectors/${name}.json`, import.meta.url), 'utf8'));
const vectors = load('durable-message-claim');
const corpus = load('durable-message-claim-reader');

test('browser strict claim import reproduces golden bytes and the shared refusal corpus', async ({ page }) => {
  await page.goto('/?demo=1');
  const result = await page.evaluate(async ({ vectors, corpus }) => {
    const { parseClaim } = await import('/js/durable-message-claim-reader.js');
    const { encodeClaim } = await import('/js/durable-message-claim-bytes.js');
    const hex = (bytes) => Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
    const utf8 = (text) => new TextEncoder().encode(text);
    const frames = [];
    for (const v of vectors.vectors) {
      const claim = parseClaim(utf8(JSON.stringify({ claimSigningVersion: 2, claim: v.claim })));
      const frame = encodeClaim(claim);
      frames.push({ frame: hex(frame), sha256: hex(new Uint8Array(await crypto.subtle.digest('SHA-256', frame))) });
    }
    const refusals = corpus.invalidValues.map((v) => {
      const root = { claimSigningVersion: 2, claim: structuredClone(vectors.vectors.find((v) => v.name === corpus.baseVector).claim) };
      const path = v.path.split('.');
      const name = path.pop();
      const parent = path.reduce((obj, key) => obj[key], root);
      parent[name] = v.rawValue === undefined ? v.value : 'raw-token-placeholder';
      const json = JSON.stringify(root).replace('"raw-token-placeholder"', v.rawValue ?? 'null');
      try { parseClaim(utf8(json)); return null; } catch (e) { return e.code; }
    });
    return { frames, refusals };
  }, { vectors, corpus });
  expect(result.frames).toEqual(vectors.vectors.map(({ frame, sha256 }) => ({ frame, sha256 })));
  expect(result.refusals).toEqual(corpus.invalidValues.map((v) => v.refusedBy));
});
