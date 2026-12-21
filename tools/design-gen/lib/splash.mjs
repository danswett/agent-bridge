// The PWA's iOS splash screens (#808; the creative director's decision on #538, item 3): without
// them an installed app starts on a white screen, which flashes in dark mode. Each is the shell
// colour edge to edge, the colour the app opens on (and its theme-color), with the app icon's mark
// centred in the theme's text colour: no plate, no text and no wordmark. iOS picks one by an exact
// media query, so there is an image for each device class below, in each colour scheme, and for an
// iPad in each orientation. The <link> tags in pwa/index.html are generated from the same list.

import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { loadTokens, surfaceTokens } from './tokens.mjs';
import { parseColor, contrast } from './color.mjs';
import { appIconSpec, rasterize } from './app-icon.mjs';
import { encodePng, decodePng, samePixels } from './raster.mjs';

// Screens in CSS px, portrait (short side first), and their pixel ratio. iOS reports device-width
// as the short side in either orientation, so a landscape image keys on the same two sizes.
export const SPLASH_DEVICES = Object.freeze([
  { name: 'iPhone 16 Pro Max, 17 Pro Max', idiom: 'iphone', width: 440, height: 956, ratio: 3 },
  { name: 'iPhone 14 Pro Max, 15 Plus, 15 Pro Max, 16 Plus', idiom: 'iphone', width: 430, height: 932, ratio: 3 },
  { name: 'iPhone 12 Pro Max, 13 Pro Max, 14 Plus', idiom: 'iphone', width: 428, height: 926, ratio: 3 },
  { name: 'iPhone Air', idiom: 'iphone', width: 420, height: 912, ratio: 3 },
  { name: 'iPhone XS Max, 11 Pro Max', idiom: 'iphone', width: 414, height: 896, ratio: 3 },
  { name: 'iPhone XR, 11', idiom: 'iphone', width: 414, height: 896, ratio: 2 },
  { name: 'iPhone 16 Pro, 17, 17 Pro', idiom: 'iphone', width: 402, height: 874, ratio: 3 },
  { name: 'iPhone 14 Pro, 15, 15 Pro, 16', idiom: 'iphone', width: 393, height: 852, ratio: 3 },
  { name: 'iPhone 12, 13, 14, 16e', idiom: 'iphone', width: 390, height: 844, ratio: 3 },
  { name: 'iPhone X, XS, 11 Pro, 12 mini, 13 mini', idiom: 'iphone', width: 375, height: 812, ratio: 3 },
  { name: 'iPhone SE (2nd and 3rd generation), 8', idiom: 'iphone', width: 375, height: 667, ratio: 2 },
  { name: 'iPad Pro 13-inch (M4)', idiom: 'ipad', width: 1032, height: 1376, ratio: 2 },
  { name: 'iPad Pro 12.9-inch, iPad Air 13-inch', idiom: 'ipad', width: 1024, height: 1366, ratio: 2 },
  { name: 'iPad Pro 11-inch (M4)', idiom: 'ipad', width: 834, height: 1210, ratio: 2 },
  { name: 'iPad Pro 11-inch', idiom: 'ipad', width: 834, height: 1194, ratio: 2 },
  { name: 'iPad Air 11-inch, iPad (10th generation and later)', idiom: 'ipad', width: 820, height: 1180, ratio: 2 },
  { name: 'iPad (7th to 9th generation)', idiom: 'ipad', width: 810, height: 1080, ratio: 2 },
  { name: 'iPad mini (6th generation and later)', idiom: 'ipad', width: 744, height: 1133, ratio: 2 },
]);

// The mark is drawn as on an app icon this many points across: the iOS icon's mark share of it.
export const ICON_POINTS = 120;

const SCHEMES = ['light', 'dark'];

const hex = (value, what) => {
  const c = parseColor(value);
  if (c.a !== 1) { throw new Error(`splash: ${what} must be opaque, not ${value}`); }
  return `#${[c.r, c.g, c.b].map((v) => v.toString(16).padStart(2, '0')).join('').toUpperCase()}`;
};

// The shell and text surfaces in each scheme, checked: the mark is a glyph, so it reaches 3:1 on
// the shell (ui.md §3), as the app icon's mark does on its plate.
export function splashSpec(designDir) {
  const surfaces = surfaceTokens(loadTokens(designDir));
  const surface = (name) => surfaces.find((s) => s.name === name) ?? (() => { throw new Error(`splash: surface.windows has no ${name}`); })();
  const icon = appIconSpec(designDir);
  const ios = icon.containers.ios;
  const spec = { icon, shell: {}, text: {}, iconPoints: ICON_POINTS, markShare: ios.mark / ios.grid };
  for (const scheme of SCHEMES) {
    spec.shell[scheme] = hex(surface('shell')[scheme], `surface.windows.${scheme}.shell`);
    spec.text[scheme] = hex(surface('text')[scheme], `surface.windows.${scheme}.text`);
    const ratio = contrast(spec.text[scheme], spec.shell[scheme]);
    if (ratio < 3) { throw new Error(`splash: the mark is ${ratio.toFixed(2)}:1 on the ${scheme} shell, under 3:1`); }
  }
  return spec;
}

// Every image, by its file: { device, scheme, orientation, width, height } in pixels.
export function splashTargets() {
  const targets = {};
  for (const device of SPLASH_DEVICES) {
    const orientations = device.idiom === 'ipad' ? ['portrait', 'landscape'] : ['portrait'];
    for (const orientation of orientations) {
      const [w, h] = [device.width * device.ratio, device.height * device.ratio];
      const [width, height] = orientation === 'portrait' ? [w, h] : [h, w];
      for (const scheme of SCHEMES) {
        targets[`pwa/splash/${width}x${height}-${scheme}.png`] = { device, scheme, orientation, width, height };
      }
    }
  }
  return targets;
}

// The image: the shell, and the mark composited over it at its centre.
export function splashImage(spec, t) {
  const iconPx = spec.iconPoints * t.device.ratio;
  const mark = rasterize(spec.icon, 'ios', iconPx, { plate: false, markColour: spec.text[t.scheme] });
  const bg = parseColor(spec.shell[t.scheme]);
  const pixels = Buffer.alloc(t.width * t.height * 4);
  const row = Buffer.alloc(t.width * 4);
  for (let i = 0; i < row.length; i += 4) { row[i] = bg.r; row[i + 1] = bg.g; row[i + 2] = bg.b; row[i + 3] = 255; }
  for (let y = 0; y < t.height; y += 1) { row.copy(pixels, y * row.length); }
  const [x0, y0] = [(t.width - iconPx) >> 1, (t.height - iconPx) >> 1];
  const under = [bg.r, bg.g, bg.b];
  for (let y = 0; y < iconPx; y += 1) {
    for (let x = 0; x < iconPx; x += 1) {
      const m = (y * iconPx + x) * 4;
      const a = mark.pixels[m + 3];
      if (a === 0) { continue; }
      const o = ((y0 + y) * t.width + x0 + x) * 4;
      for (let k = 0; k < 3; k += 1) { pixels[o + k] = Math.floor((mark.pixels[m + k] * a + under[k] * (255 - a) + 127) / 255); }
    }
  }
  return { width: t.width, height: t.height, pixels };
}

const media = (t) => `screen and (device-width: ${t.device.width}px) and (device-height: ${t.device.height}px) and (-webkit-device-pixel-ratio: ${t.device.ratio}) and (orientation: ${t.orientation}) and (prefers-color-scheme: ${t.scheme})`;

export function splashLinks(targets) {
  return Object.entries(targets)
    .map(([rel, t]) => `  <link rel="apple-touch-startup-image" media="${media(t)}" href="${rel.replace(/^pwa\//, '')}">`)
    .join('\n');
}

const BEGIN = '<!-- iOS splash screens: generated by tools/design-gen (lib/splash.mjs). Do not edit: change design/ and run node tools/design-gen/generate.mjs -->';
const END = '<!-- end of the generated iOS splash screens -->';

// pwa/index.html with its generated block of links replaced, in the file's own line endings.
export function withSplashLinks(index, targets) {
  const eol = index.includes('\r\n') ? '\r\n' : '\n';
  const re = new RegExp(`([ \\t]*)${BEGIN.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}[\\s\\S]*?${END}`);
  const found = re.exec(index);
  if (!found) { throw new Error('pwa/index.html has no block for the generated iOS splash screens'); }
  const block = [`${found[1]}${BEGIN}`, splashLinks(targets), `${found[1]}${END}`].join('\n').replace(/\n/g, eol);
  return index.slice(0, found.index) + block + index.slice(found.index + found[0].length);
}

function upToDate(spec, file, t) {
  if (!existsSync(file)) { return false; }
  const img = decodePng(readFileSync(file));
  return Boolean(img) && img.opaque && samePixels(img, splashImage(spec, t));
}

export function staleSplash(root) {
  const spec = splashSpec(path.join(root, 'design'));
  return Object.entries(splashTargets()).filter(([rel, t]) => !upToDate(spec, path.join(root, rel), t)).map(([rel]) => rel);
}

export function writeSplash(root) {
  const spec = splashSpec(path.join(root, 'design'));
  const written = [];
  for (const [rel, t] of Object.entries(splashTargets())) {
    const f = path.join(root, rel);
    if (upToDate(spec, f, t)) { continue; }
    mkdirSync(path.dirname(f), { recursive: true });
    writeFileSync(f, encodePng(splashImage(spec, t), { opaque: true }));
    written.push(rel);
  }
  return written;
}
