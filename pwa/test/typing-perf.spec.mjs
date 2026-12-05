import { test, expect } from '@playwright/test';
import { open, view } from './nav.mjs';
import { loadEarlierTo } from './history-fixture.mjs';

const ID = 'typing-perf';
const BUDGET_MS = 100;

for (const profile of [
  { name: 'Windows', viewport: { width: 1280, height: 800 }, hasTouch: false },
  { name: 'iPad', viewport: { width: 1024, height: 768 }, hasTouch: true },
  { name: 'phone', viewport: { width: 390, height: 844 }, hasTouch: true },
]) {
  test.describe(profile.name, () => {
    test.use({ viewport: profile.viewport, hasTouch: profile.hasTouch });

    test('compose keystrokes reach a rendering opportunity within 100 ms with history, streaming and many sessions', async ({ page }, testInfo) => {
      await page.goto('?demo=1&static=1&signin=1#/sessions');
      await page.waitForSelector('html[data-demo-ready]');
      await page.evaluate((id) => {
        const at = new Date().toISOString();
        const session = {
          agent: 'copilot', cwd: 'C:\\demo', status: 'working', statusSince: at,
          startedAt: at, updatedAt: at, processId: 4300,
          activity: { userMessage: 'A long conversation', turnCount: 500, longReplies: true },
        };
        for (let i = 0; i < 24; i++) {
          window.agentBridgeDemo.upsert({ ...session, id: `typing-other-${i}`, title: `Session ${i}`, activity: {} });
        }
        window.agentBridgeDemo.upsert({ ...session, id, title: 'Typing performance' });
      }, ID);
      await open(page, ID);
      const pane = view(page, ID);
      await loadEarlierTo(pane.locator('.stream-scroll'), 104);
      const input = pane.getByRole('textbox', { name: 'Reply', exact: true });
      // A large, wrapped draft already at the phone's six-line ceiling.
      await input.fill('Draft words '.repeat(5000));
      await input.focus();
      await input.evaluate((el) => el.setSelectionRange(el.value.length, el.value.length));
      const idleFrames = await page.evaluate(async () => {
        const frames = [];
        let at = performance.now();
        for (let i = 0; i < 4; i++) {
          await new Promise((resolve) => requestAnimationFrame(resolve));
          const now = performance.now();
          frames.push(now - at);
          at = now;
        }
        return frames;
      });
      await page.evaluate((id) => {
        const state = window.typingPerf = {
          samples: [], fitMs: 0, fitCalls: 0, rectMs: 0, encodingMs: 0, streaming: 0,
        };
        const input = document.querySelector(`.session-view[data-id="${id}"] textarea.reply-input`);
        const rects = input.getClientRects.bind(input);
        input.getClientRects = () => {
          const start = performance.now();
          try { return rects(); }
          finally { state.rectMs += performance.now() - start; }
        };
        const encode = TextEncoder.prototype.encode;
        TextEncoder.prototype.encode = function (...args) {
          const start = performance.now();
          try { return encode.apply(this, args); }
          finally { state.encodingMs += performance.now() - start; }
        };
        const descriptor = Object.getOwnPropertyDescriptor(Element.prototype, 'scrollHeight');
        Object.defineProperty(input, 'scrollHeight', {
          configurable: true,
          get() {
            const start = performance.now();
            try { return descriptor.get.call(this); }
            finally { state.fitCalls++; state.fitMs += performance.now() - start; }
          },
        });
        input.addEventListener('keydown', (event) => {
          if (event.key.length !== 1) { return; }
          const sample = { start: performance.now(), inputMs: null, frameMs: null, paintMs: null, twoFrameMs: null };
          state.samples.push(sample);
          requestAnimationFrame(() => {
            sample.frameMs = performance.now() - sample.start;
            // A following task observes this rendering opportunity without waiting another frame.
            setTimeout(() => { sample.paintMs = performance.now() - sample.start; }, 0);
            requestAnimationFrame(() => { sample.twoFrameMs = performance.now() - sample.start; });
          });
        });
        input.addEventListener('input', () => {
          const sample = state.samples.at(-1);
          if (sample) { sample.inputMs = performance.now() - sample.start; }
        });
        const host = window.agentBridgeDemo.host;
        state.timer = setInterval(() => {
          const s = host.get(id);
          state.streaming++;
          window.agentBridgeDemo.upsert({
            ...s, updatedAt: new Date().toISOString(),
            activity: { ...s.activity, response: `Streaming update ${state.streaming}` },
          });
        }, 120);
      }, ID);
      try {
        await input.pressSequentially('measured typing!', { delay: 50 });
        await page.waitForFunction(() => window.typingPerf.samples.length === 16
          && window.typingPerf.samples.every((s) => s.paintMs !== null && s.inputMs !== null && s.twoFrameMs !== null));
        const metrics = await page.evaluate(() => {
          const s = window.typingPerf;
          const percentile = (values, p) => [...values].sort((a, b) => a - b)[Math.ceil(values.length * p) - 1];
          const paints = s.samples.map((x) => x.paintMs);
          return {
            samples: s.samples.length,
            p50: percentile(paints, 0.5), p95: percentile(paints, 0.95), max: Math.max(...paints),
            inputMax: Math.max(...s.samples.map((x) => x.inputMs)),
            frameMax: Math.max(...s.samples.map((x) => x.frameMs)),
            twoFrameMax: Math.max(...s.samples.map((x) => x.twoFrameMs)),
            fitCalls: s.fitCalls, fitMs: s.fitMs, rectMs: s.rectMs, encodingMs: s.encodingMs, streaming: s.streaming,
          };
        });
        metrics.idleFrames = idleFrames;
        console.log(`${profile.name}/${testInfo.project.name}: ${JSON.stringify(metrics)}`);
        await testInfo.attach('typing-latency', { body: JSON.stringify(metrics), contentType: 'application/json' });
        expect(metrics.streaming).toBeGreaterThan(0);
        expect(metrics.p95).toBeLessThan(BUDGET_MS);
        expect(metrics.max).toBeLessThan(BUDGET_MS);
        expect(metrics.inputMax).toBeLessThan(BUDGET_MS);
        await expect(input).toHaveValue(`${'Draft words '.repeat(5000)}measured typing!`);
      } finally {
        await page.evaluate(() => clearInterval(window.typingPerf.timer));
      }
    });
  });
}
