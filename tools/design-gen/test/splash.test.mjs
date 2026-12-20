// The PWA's iOS splash screens (#808): the mark on the shell colour, light and dark, one per device
// class, with the <link> tags generated from the same list.
import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { repoRoot, staleFiles } from '../generate.mjs';
import { SPLASH_DEVICES, splashSpec, splashTargets, splashImage, splashLinks, staleSplash, writeSplash } from '../lib/splash.mjs';
import { decodePng } from '../lib/raster.mjs';

const scratch = path.join(repoRoot, 'tools', 'design-gen', '.scratch', `splash-${process.pid}`);
after(() => rmSync(scratch, { recursive: true, force: true }));

const spec = splashSpec(path.join(repoRoot, 'design'));
const targets = splashTargets();
const pixel = (img, x, y) => [...img.pixels.subarray((y * img.width + x) * 4, (y * img.width + x) * 4 + 3)];
const hex = (rgb) => `#${rgb.map((v) => v.toString(16).padStart(2, '0').toUpperCase()).join('')}`;

test('every splash screen in the repository matches design/, and index.html links each one', () => {
  assert.deepEqual(staleSplash(repoRoot), [], 'run node tools/design-gen/generate.mjs and commit the result');
  assert.deepEqual(staleFiles(repoRoot).filter((f) => f === 'pwa/index.html'), []);
});

test('each device class has a light and a dark image, and an iPad one for each orientation', () => {
  const phones = SPLASH_DEVICES.filter((d) => d.idiom === 'iphone');
  const pads = SPLASH_DEVICES.filter((d) => d.idiom === 'ipad');
  assert.ok(phones.length >= 8 && pads.length >= 4, `${phones.length} iPhones, ${pads.length} iPads`);
  assert.equal(Object.keys(targets).length, (phones.length + pads.length * 2) * 2);
  for (const d of SPLASH_DEVICES) {
    assert.ok(d.width < d.height, `${d.name} is given portrait, short side first`);
    for (const scheme of ['light', 'dark']) {
      const portrait = Object.values(targets).find((t) => t.device === d && t.scheme === scheme && t.orientation === 'portrait');
      assert.deepEqual([portrait?.width, portrait?.height], [d.width * d.ratio, d.height * d.ratio], `${d.name} ${scheme}`);
      const landscape = Object.values(targets).find((t) => t.device === d && t.scheme === scheme && t.orientation === 'landscape');
      assert.equal(Boolean(landscape), d.idiom === 'ipad', `${d.name} ${scheme} landscape`);
      if (landscape) { assert.deepEqual([landscape.width, landscape.height], [d.height * d.ratio, d.width * d.ratio]); }
    }
  }
});

test('each link names its image by device size, pixel ratio, orientation and colour scheme', () => {
  const links = splashLinks(targets);
  const tags = links.match(/<link [^>]*>/g);
  assert.equal(tags.length, Object.keys(targets).length);
  for (const [rel, t] of Object.entries(targets)) {
    const href = rel.replace(/^pwa\//, '');
    const media = `screen and (device-width: ${t.device.width}px) and (device-height: ${t.device.height}px) and (-webkit-device-pixel-ratio: ${t.device.ratio}) and (orientation: ${t.orientation}) and (prefers-color-scheme: ${t.scheme})`;
    assert.ok(tags.includes(`<link rel="apple-touch-startup-image" media="${media}" href="${href}">`), rel);
  }
  const index = readFileSync(path.join(repoRoot, 'pwa', 'index.html'), 'utf8').replace(/\r\n/g, '\n');
  for (const tag of tags) { assert.ok(index.includes(tag), `index.html lacks ${tag}`); }
});

test('an image is opaque, the shell colour edge to edge, with the mark centred in the theme\'s text colour', () => {
  for (const scheme of ['light', 'dark']) {
    const [rel, t] = Object.entries(targets).find(([, x]) => x.scheme === scheme && x.device.idiom === 'iphone');
    const file = decodePng(readFileSync(path.join(repoRoot, rel)));
    assert.ok(file?.opaque, `${rel} is opaque`);
    const img = splashImage(spec, t);
    assert.deepEqual([img.width, img.height], [t.width, t.height]);
    for (const [x, y] of [[0, 0], [t.width - 1, 0], [0, t.height - 1], [t.width - 1, t.height - 1], [10, t.height >> 1]]) {
      assert.equal(hex(pixel(img, x, y)), spec.shell[scheme], `${rel} (${x}, ${y})`);
    }
    // Everything that isn't the shell is the mark: no text, no wordmark.
    const bg = [1, 3, 5].map((i) => parseInt(spec.shell[scheme].slice(i, i + 2), 16));
    const marked = [];
    for (let y = 0, i = 0; y < img.height; y += 1) {
      for (let x = 0; x < img.width; x += 1, i += 4) {
        if (img.pixels[i] !== bg[0] || img.pixels[i + 1] !== bg[1] || img.pixels[i + 2] !== bg[2]) { marked.push([x, y]); }
      }
    }
    const xs = marked.map(([x]) => x);
    const ys = marked.map(([, y]) => y);
    const [x0, x1, y0, y1] = [Math.min(...xs), Math.max(...xs), Math.min(...ys), Math.max(...ys)];
    assert.ok(Math.abs((x0 + x1) - (t.width - 1)) <= 2 && Math.abs((y0 + y1) - (t.height - 1)) <= 2, `${rel}: the mark is centred`);
    // The mark's box is its share of an icon iconPoints across; the mark itself spans most of its box's width.
    const markPx = spec.iconPoints * t.device.ratio * spec.markShare;
    assert.ok(x1 - x0 + 1 <= markPx + 1 && x1 - x0 + 1 >= 0.75 * markPx, `${rel}: the mark is ${x1 - x0 + 1} px wide in a ${markPx} px box`);
    const centre = marked.filter(([x, y]) => hex(pixel(img, x, y)) === spec.text[scheme]);
    assert.ok(centre.length > 0, `${rel}: the mark is drawn in ${spec.text[scheme]}`);
  }
});

test('--check reports a missing or changed splash image as stale, and generating writes it back', () => {
  const root = path.join(scratch, 'stale');
  rmSync(root, { recursive: true, force: true });
  cpSync(path.join(repoRoot, 'design'), path.join(root, 'design'), { recursive: true });
  const [gone, changed] = Object.keys(targets);
  mkdirSync(path.join(root, 'pwa', 'splash'), { recursive: true });
  for (const rel of Object.keys(targets)) {
    if (rel !== gone) { cpSync(path.join(repoRoot, rel), path.join(root, rel)); }
  }
  writeFileSync(path.join(root, changed), readFileSync(path.join(repoRoot, Object.keys(targets).at(-1))));
  assert.deepEqual(staleSplash(root), [gone, changed]);
  assert.deepEqual(writeSplash(root), [gone, changed]);
  assert.deepEqual(staleSplash(root), []);
  assert.ok(existsSync(path.join(root, gone)));
});

test('a mark that would not reach 3:1 on the shell is refused', () => {
  const root = path.join(scratch, 'contrast');
  rmSync(root, { recursive: true, force: true });
  cpSync(path.join(repoRoot, 'design'), path.join(root, 'design'), { recursive: true });
  const file = path.join(root, 'design', 'tokens.json');
  const tokens = JSON.parse(readFileSync(file, 'utf8'));
  tokens.surface.windows.light.text = tokens.surface.windows.light.shell;
  writeFileSync(file, JSON.stringify(tokens));
  assert.throws(() => splashSpec(path.join(root, 'design')), /3:1/);
});
