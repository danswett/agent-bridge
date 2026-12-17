// Attaching files and images to a reply, in demo mode: the simulated host takes them as a
// real one does (attachment.start and attachment.chunk, checked against their sha256) and
// types them as @ mentions ahead of the words. Picking, pasting, removing, the size limit and
// shrinking a large image, progress, a refusal that keeps them, and a host that takes none.
// Files over 256 KiB through the relay's blob store, simulated in the page (DemoBlobStore):
// sealed and uploaded with progress, fetched and checked by the host, cancelled, refused.
import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const IDLE = '8c4e1f20-5a7b-4d3c-9e61-0b2f7d9a1c35';
const STAGED = /^@C:\\Users\\demo\\AppData\\Local\\AgentBridge\\default\\attachments\\[0-9a-f]{32}-/;

const box = (page) => page.locator(`.session-view[data-id="${IDLE}"] form.reply`);
const typed = (page) => page.evaluate(() => window.agentBridgeDemo.host.typedReplies);
const ops = (page) => page.evaluate(() => window.agentBridgeDemo.host.attachmentLog.map((l) => l.op));

async function openDemo(page, query = '') {
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  await page.goto(`?demo=1&static=1&answerDelay=200${query}`);
  await page.waitForSelector('html[data-demo-ready]');
  // These are about the idle session's reply box: its session is opened, as a person would.
  await open(page, IDLE);
}

test.afterEach(async ({ page }) => {
  expect(await page.evaluate(() => window.__cspViolations ?? [])).toEqual([]);
});

// Pastes an image drawn in the page, as a screenshot pasted from the clipboard arrives: a
// file item with a generic name. noise: random pixels, which no image format compresses.
function pasteImage(page, { width = 24, height = 16, noise = false, name = 'image.png' } = {}) {
  return box(page).getByRole('textbox', { name: 'Reply' }).evaluate(async (input, { width, height, noise, name }) => {
    const canvas = Object.assign(document.createElement('canvas'), { width, height });
    const ctx = canvas.getContext('2d');
    const pixels = ctx.createImageData(width, height);
    for (let i = 0; i < pixels.data.length; i += 4) {
      pixels.data.set(noise ? [Math.random() * 256, Math.random() * 256, Math.random() * 256, 255] : [40, 120, (i / 4) % 256, 255], i);
    }
    ctx.putImageData(pixels, 0, 0);
    const blob = await new Promise((r) => canvas.toBlob(r, 'image/png'));
    const data = new DataTransfer();
    data.items.add(new File([blob], name, { type: 'image/png' }));
    input.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  }, { width, height, noise, name });
}

const pick = (page, ...files) => box(page).locator('input.file-picker').setInputFiles(files);
const textFile = (name, size = 40, mimeType = 'text/markdown') => ({ name, mimeType, buffer: Buffer.alloc(size, 'a') });

for (const large of [false, true]) test(`with HA off, a picked image reaches a stub host ${large ? 'through the blob store' : 'in chunks'} and renders in the conversation`, async ({ page, baseURL }) => {
  const external = [];
  await page.route('**/*', (route) => {
    if (new URL(route.request().url()).origin === new URL(baseURL).origin) { return route.continue(); }
    external.push(route.request().url());
    return route.abort();
  });
  await page.route('**/blob-ha-off-fixture', (route) => route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>Attachment fixture</title><main aria-label="Conversation"></main>' }));
  await page.goto('/blob-ha-off-fixture');
  const result = await page.evaluate(async (large) => {
    const { prepareAttachment, AttachmentLimits } = await import('/js/attachments.js');
    const { DemoBlobStore } = await import('/js/demo.js');
    const { openBlob, fromBase64url, blobIdOf } = await import('/js/blobs.js');
    const { ReplyService } = await import('/js/reply-service.js');
    const { HostClient } = await import('/js/host-client.js');
    const { accountStore } = await import('/js/signin.js');
    const { sentMessage } = await import('/js/ui/sent-message.js');
    await accountStore.save({ accountId: 'attachment-fixture', token: 'test-only' });
    const edge = large ? 320 : 96, store = new DemoBlobStore();
    const canvas = Object.assign(document.createElement('canvas'), { width: edge, height: edge });
    const context = canvas.getContext('2d'), pixels = context.createImageData(edge, edge);
    let seed = 1;
    for (let i = 0; i < pixels.data.length; i++) {
      seed ^= seed << 13; seed ^= seed >>> 17; seed ^= seed << 5;
      pixels.data[i] = i % 4 === 3 ? 255 : seed & 255;
    }
    context.putImageData(pixels, 0, 0);
    const image = await new Promise((resolve) => canvas.toBlob(resolve, 'image/png'));
    const file = await prepareAttachment(new File([image], 'picked.png', { type: 'image/png' }), { largeMax: 1024 * 1024 });
    const received = new Uint8Array(file.size), messages = [];
    const ref = '@/fixture/attachments/0123456789abcdef0123456789abcdef-picked.png';
    const transport = { async send(message) {
      messages.push(message);
      let result = { received: 0, complete: false };
      if (message.op === 'attachment.start' && message.data.blob) {
        const { blob, size } = message.data;
        received.set(await openBlob(store.read(blob.id), size, fromBase64url(blob.key), blobIdOf(blob.id)));
        result = { received: size, complete: true };
      } else if (message.op === 'attachment.chunk') {
        const bytes = Uint8Array.from(atob(message.data.data), (c) => c.charCodeAt(0));
        received.set(bytes, message.data.offset);
        const end = message.data.offset + bytes.length;
        result = { received: end, complete: end === file.size };
      } else if (message.op === 'session.reply') { result = { outcome: 'delivered', attachments: [{ id: file.id, ref }] }; }
      queueMicrotask(() => this.onmessage({ re: message.id, ok: true, result }));
    } };
    const client = new HostClient(transport), service = new ReplyService({ current: () => ({ client, hostId: 'h1' }), blobs: () => store });
    try {
      service.submit({ hostId: 'h1', sessionId: 's1', text: 'Look', attachments: [file] });
      for (let i = 0; i < 100 && service.get('h1', 's1').state !== 'done'; i++) { await new Promise((resolve) => setTimeout(resolve, 10)); }
      document.querySelector('main').append(sentMessage(`${ref} Look`, 'received-image'));
      return { outcome: service.get('h1', 's1').outcome, matches: received.every((b, i) => b === file.bytes[i]), ops: messages.map((m) => m.op), chunks: Math.ceil(file.size / AttachmentLimits.chunk), large: file.large, uploads: store.log.map((m) => m.op) };
    } finally { service.clear(); }
  }, large);
  expect(result.outcome).toBe('delivered');
  expect(result.matches).toBe(true);
  expect(result.large).toBe(large);
  expect(result.chunks).toBeGreaterThan(1);
  expect(result.ops).toEqual(['attachment.start', ...(large ? [] : Array(result.chunks).fill('attachment.chunk')), 'session.reply']);
  expect(result.uploads).toEqual(large ? ['put', 'upload'] : []);
  const rendered = page.getByRole('main', { name: 'Conversation' }).getByRole('img', { name: 'picked.png' });
  await expect(rendered).toBeVisible();
  expect(await rendered.evaluate(async (image) => { await image.decode(); return [image.naturalWidth, image.naturalHeight]; })).toEqual(large ? [320, 320] : [96, 96]);
  expect(external).toEqual([]);
});

test.describe('on a phone', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  test('a file read after a reply\'s outcome line has ended leaves no "Reading the attachment…" behind', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => window.agentBridgeDemo.scriptReplies('stale'));
    const reply = box(page);
    const input = reply.getByRole('textbox', { name: 'Reply' });
    await input.fill('first try');
    await reply.getByRole('button', { name: 'Send' }).click();
    await expect(reply.locator('.reply-status')).toHaveText('Not sent: the session has ended.');
    // The next edit ends the line; then a file is attached.
    await input.pressSequentially(' again');
    await expect(reply.locator('.reply-status')).toHaveText('');
    await pick(page, textFile('notes.md'));
    await expect(reply.getByRole('button', { name: 'Remove notes.md' })).toBeVisible();
    await expect(reply.locator('.reply-status')).toHaveText('');
  });
  test('a file being read is said once on the live line as its reading starts, as well as shown', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await pick(page, textFile('notes.md'));
    await expect(reply.locator('.receipt-live')).toHaveText('Reading the attachment');
    await expect(reply.getByRole('button', { name: 'Remove notes.md' })).toBeVisible();
  });
  test('a picked file and a pasted screenshot show as chips, go first, and reach the session as @ mentions ahead of the words', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await expect(reply.getByRole('button', { name: 'Attach a file or image' })).toBeVisible();

    await pick(page, textFile('plan notes.md'));
    await pasteImage(page);
    const chips = reply.getByRole('list', { name: 'Attachments' }).getByRole('listitem');
    await expect(chips).toHaveCount(2);
    await expect(chips.nth(0).locator('.attachment-name')).toHaveText('plan notes.md');
    await expect(chips.nth(0).locator('.attachment-size')).toHaveText('40 bytes');
    await expect(chips.nth(1).locator('.attachment-name')).toHaveText('image.png');
    // The screenshot's thumbnail is drawn from its own bytes.
    await expect(chips.nth(1).locator('img.attachment-thumb')).toHaveAttribute('src', /^blob:/);
    expect(await chips.nth(1).locator('img.attachment-thumb').evaluate((img) => img.complete && img.naturalWidth)).toBe(24);
    await expect(reply.getByRole('textbox', { name: 'Reply' })).toHaveValue('');

    await reply.getByRole('textbox', { name: 'Reply' }).fill('What do you\nmake of these?');
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');

    const [sent] = await typed(page);
    const words = sent.said.split(' ');
    expect(words[0]).toMatch(new RegExp(`${STAGED.source}plan-notes\\.md$`));
    expect(words[1]).toMatch(new RegExp(`${STAGED.source}image\\.png$`));
    expect(words.slice(2).join(' ')).toBe('What do you make of these?');
    expect(sent.files.map((f) => f.name)).toEqual(['plan notes.md', 'image.png']);
    // Each went as a start and one chunk, before the reply named them.
    expect(await ops(page)).toEqual(['attachment.start', 'attachment.chunk', 'attachment.start', 'attachment.chunk']);
    await expect(chips).toHaveCount(0);
    await expect(reply.getByRole('list', { name: 'Attachments' })).toBeHidden();
  });

  test('files alone are a reply: Send needs words or a file', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await expect(reply.getByRole('button', { name: 'Send' })).toBeDisabled();
    await pick(page, textFile('log.txt', 10, 'text/plain'));
    await expect(reply.getByRole('button', { name: 'Send' })).toBeEnabled();
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    expect((await typed(page))[0].said).toMatch(new RegExp(`${STAGED.source}log\\.txt$`));
  });

  test('a file can be taken out before sending, and only the rest go', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await pick(page, textFile('keep.md'), textFile('drop.md'));
    await reply.getByRole('button', { name: 'Remove drop.md' }).tap();
    await expect(reply.locator('.attachment-name')).toHaveText(['keep.md']);
    await reply.getByRole('textbox', { name: 'Reply' }).fill('one file');
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    expect((await typed(page))[0].files.map((f) => f.name)).toEqual(['keep.md']);
  });

  test('a reply over 16 KiB goes whole as reply.md with a note, and leaves the box empty', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    const input = reply.getByRole('textbox', { name: 'Reply' });
    await input.fill('/plan ' + 'x'.repeat(20_000));
    await expect(reply.locator('.bytes')).toHaveText('19.5 KiB: goes whole as an attached reply.md');
    await expect(input).not.toHaveAttribute('aria-invalid', 'true');
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    await expect(input).toHaveValue('');
    const [sent] = await typed(page);
    expect(sent.files).toEqual([{ name: 'reply.md', type: 'text/markdown', size: 20_006 }]);
    expect(sent.said).toContain('My reply is 20 KiB, too long to send as text, so it is attached whole as reply.md. Read it in full.');
  });

  test('on a machine without the blob store, a file over 256 KiB is refused with the reason, and a large image is made smaller to fit', async ({ page }) => {
    await openDemo(page, '&blobs=0');
    const reply = box(page);
    await pick(page, { name: 'logs.zip', mimeType: 'application/zip', buffer: Buffer.alloc(300 * 1024) });
    await expect(reply.getByRole('alert')).toHaveText("Couldn't attach logs.zip: logs.zip is 300 KiB, over the 256 KiB limit for an attachment.");
    await expect(reply.locator('.attachment')).toHaveCount(0);

    await pasteImage(page, { width: 900, height: 700, noise: true, name: 'Screenshot.png' });
    const chip = reply.locator('.attachment');
    await expect(chip).toHaveCount(1, { timeout: 15000 });
    await expect(chip.locator('.attachment-name')).toHaveText('Screenshot.jpg');
    await expect(chip.locator('.attachment-size')).toHaveText(/ KiB · made smaller$/);
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    const [{ files }] = await typed(page);
    expect(files[0].type).toBe('image/jpeg');
    expect(files[0].size).toBeLessThanOrEqual(256 * 1024);
  });

  test('a reply carries at most ten files', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await pick(page, ...Array.from({ length: 11 }, (_, i) => textFile(`f${i}.txt`, 5, 'text/plain')));
    await expect(reply.getByRole('alert')).toHaveText('A reply carries at most 10 attachments.');
    await expect(reply.locator('.attachment')).toHaveCount(10);
    await expect(reply.getByRole('button', { name: 'Attach a file or image' })).toBeDisabled();
  });

  test('progress shows while the files go, and the box is held until the outcome', async ({ page }) => {
    await openDemo(page, '&attachDelay=250');
    const reply = box(page);
    await pick(page, { name: 'big.bin', mimeType: 'application/octet-stream', buffer: Buffer.alloc(40 * 1024, 7) });
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply.locator('.reply-status')).toHaveText(/^Sending the attachment… \d+%$/);
    await expect(reply.getByRole('button', { name: 'Remove big.bin' })).toBeDisabled();
    await expect(reply.getByRole('button', { name: 'Attach a file or image' })).toBeDisabled();
    await expect(reply).toHaveAttribute('data-reply', 'delivered', { timeout: 10000 });
    // 40 KiB in chunks of 11 KiB.
    expect((await ops(page)).filter((o) => o === 'attachment.chunk')).toHaveLength(4);
  });

  test('after a file is turned down, taking one out means Try again cannot send it: Send sends what is shown', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await pick(page, textFile('keep.md'), textFile('drop.md'));
    await page.evaluate(() => { window.agentBridgeDemo.host.failNextChunk = 'the host could not take it'; });
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply.locator('.reply-status')).toHaveText("Couldn't send it: the host could not take it.");
    await expect(reply.getByRole('button', { name: 'Try again' })).toBeVisible();

    await reply.getByRole('button', { name: 'Remove drop.md' }).tap();
    await expect(reply.getByRole('button', { name: 'Try again' })).toBeHidden();
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    expect((await typed(page))[0].files.map((f) => f.name)).toEqual(['keep.md']);
  });

  test('a refused reply keeps its files, and sending again does not send their bytes again', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => window.agentBridgeDemo.scriptReplies('refused'));
    const reply = box(page);
    await pick(page, textFile('notes.md'));
    await reply.getByRole('textbox', { name: 'Reply' }).fill('see the notes');
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'refused');
    await expect(reply.locator('.attachment-name')).toHaveText(['notes.md']);

    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    expect(await ops(page)).toEqual(['attachment.start', 'attachment.chunk', 'attachment.start']);
    expect(await typed(page)).toHaveLength(1);
  });

  test('a refused long reply lets its reply.md go when a shorter reply replaces it', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => window.agentBridgeDemo.scriptReplies('refused'));
    const reply = box(page);
    const input = reply.getByRole('textbox', { name: 'Reply' });
    await input.fill('x'.repeat(17_000));
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'refused');
    await expect(reply.locator('.attachment')).toHaveCount(0);
    await input.fill('short now');
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    const log = await page.evaluate(() => window.agentBridgeDemo.host.attachmentLog.map(({ op, attachment }) => ({ op, attachment })));
    expect(log.map((l) => l.op)).toEqual(['attachment.start', 'attachment.chunk', 'attachment.chunk', 'attachment.discard']);
    expect(log[3].attachment).toBe(log[0].attachment);
    expect((await typed(page))[0]).toMatchObject({ said: 'short now', files: [] });
  });
});

test('a machine that takes replies but not files offers no Attach, and a pasted file is left alone', async ({ page }) => {
  await openDemo(page, '&attach=0');
  const reply = box(page);
  await expect(reply.getByRole('textbox', { name: 'Reply' })).toBeVisible();
  await expect(reply.getByRole('button', { name: 'Attach a file or image' })).toBeHidden();
  await pasteImage(page);
  await expect(reply.locator('.attachment')).toHaveCount(0);
  const capabilities = await page.evaluate(() => window.agentBridgeDemo.host.capabilities);
  expect(capabilities).toEqual(expect.arrayContaining(['sessions.read', 'sessions.answer', 'sessions.reply', 'sessions.stop']));
  expect(capabilities).not.toContain('sessions.attach');
});

test.describe('large files, through the blob store', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  const photo = (name = 'IMG_0042.jpg', size = 3 * 1024 * 1024) => ({ name, mimeType: 'image/jpeg', buffer: Buffer.from(Array.from({ length: size }, (_, i) => (i * 7 + 3) & 0xff)) });
  const blobs = (page) => page.evaluate(() => ({ log: window.agentBridgeDemo.blobs.log.map((l) => l.op), stored: window.agentBridgeDemo.blobs.stored.size }));

  test('a phone photo over 256 KiB goes as it is, with upload progress, and the session gets it like any attachment', async ({ page }) => {
    await openDemo(page, '&uploadDelay=1500');
    const reply = box(page);
    await pick(page, photo());
    const chip = reply.locator('.attachment');
    await expect(chip.locator('.attachment-name')).toHaveText('IMG_0042.jpg');
    await expect(chip.locator('.attachment-size')).toHaveText('3.0 MiB');

    await reply.getByRole('textbox', { name: 'Reply' }).fill('What is in this photo?');
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply.locator('.reply-status')).toHaveText(/^Uploading the attachment… \d+%$/);
    await expect(reply.getByRole('button', { name: 'Cancel' })).toBeVisible();
    await expect(reply).toHaveAttribute('data-reply', 'delivered', { timeout: 15000 });
    await expect(reply.getByRole('button', { name: 'Cancel' })).toBeHidden();

    const [sent] = await typed(page);
    expect(sent.said).toMatch(new RegExp(`${STAGED.source}IMG_0042\\.jpg What is in this photo\\?$`));
    expect(sent.files).toEqual([{ name: 'IMG_0042.jpg', type: 'image/jpeg', size: 3 * 1024 * 1024 }]);
    // Named to the host with its key, never chunked through the channel; the host deleted the
    // blob once it had checked it.
    expect(await page.evaluate(() => window.agentBridgeDemo.host.attachmentLog.every((l) => l.op === 'attachment.start' && l.blob))).toBe(true);
    expect(await blobs(page)).toEqual({ log: ['put', 'upload', 'delete'], stored: 0 });
  });

  test('an upload can be cancelled before the reply goes; the photo stays, and Send sends it', async ({ page }) => {
    await openDemo(page, '&uploadDelay=8000');
    const reply = box(page);
    await pick(page, photo());
    await reply.getByRole('button', { name: 'Send' }).tap();
    await reply.getByRole('button', { name: 'Cancel' }).tap();
    await expect(reply.locator('.reply-status')).toHaveText('Cancelled. Nothing was sent to the session.');
    await expect(reply.locator('.attachment-name')).toHaveText(['IMG_0042.jpg']);
    await expect(reply.getByRole('button', { name: 'Try again' })).toBeHidden();
    expect(await typed(page)).toHaveLength(0);

    await page.evaluate(() => { window.agentBridgeDemo.blobs.uploadDelayMs = 0; });
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered', { timeout: 15000 });
    expect(await typed(page)).toHaveLength(1);
  });

  test('a file over what the machine takes through the blob store is refused with the limit', async ({ page }) => {
    // A relay taking blobs of at most 3 MiB stored.
    await openDemo(page, `&blobMax=${3 * 1024 * 1024}`);
    const reply = box(page);
    await pick(page, { name: 'logs.zip', mimeType: 'application/zip', buffer: Buffer.alloc(5 * 1024 * 1024) });
    await expect(reply.getByRole('alert')).toHaveText("Couldn't attach logs.zip: logs.zip is 5.0 MiB, over the 3.0 MiB limit for an attachment.");
    await expect(reply.locator('.attachment')).toHaveCount(0);
  });

  test('the relay refusing a large file says why, and keeps it in the box', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await pick(page, photo('scan.pdf'));
    await page.evaluate(() => { window.agentBridgeDemo.blobs.refuseNextPut = 'quota'; });
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply.locator('.reply-status')).toHaveText("Couldn't send it: the relay's daily allowance for large attachments is used up; try again tomorrow, or send files of up to 256 KiB.");
    await expect(reply.locator('.attachment-name')).toHaveText(['scan.pdf']);
    expect(await typed(page)).toHaveLength(0);
  });

  test('a small file still goes through the channel, not the blob store', async ({ page }) => {
    await openDemo(page);
    const reply = box(page);
    await pick(page, textFile('notes.md'));
    await reply.getByRole('button', { name: 'Send' }).tap();
    await expect(reply).toHaveAttribute('data-reply', 'delivered');
    expect(await ops(page)).toEqual(['attachment.start', 'attachment.chunk']);
    expect((await blobs(page)).log).toEqual([]);
  });
});
