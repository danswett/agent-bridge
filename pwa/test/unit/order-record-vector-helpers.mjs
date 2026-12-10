import { readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { canonical } from '../../js/order-record.js';

export function generateMarkerVectors() {
  const record = (h = ['a'], t = { '0\ns': 1 }) => ({ h, t, v: 1 });
  const valid = [
    { name: 'empty', text: '{"h":[],"t":{},"v":1}', markers: {} },
    { name: 'host indices and a marker without a row', text: '{"h":["","z"],"t":{"0\\norphan":0,"1\\ns":9007199254740991},"v":1}', markers: { '\norphan': 0, 'z\ns': 9007199254740991 } },
  ];
  const refused = [];
  const bad = (name, value, code) => refused.push({ name, text: typeof value === 'string' ? value : canonical(value), code });
  bad('bad JSON', '{', 'bad-json');
  bad('whitespace', '{ "h":[],"t":{},"v":1}', 'not-canonical');
  bad('key order', '{"v":1,"h":[],"t":{}}', 'not-canonical');
  bad('duplicate JSON key', '{"h":[],"h":[],"t":{},"v":1}', 'not-canonical');
  bad('fraction spelling', '{"h":[],"t":{},"v":1.0}', 'not-canonical');
  bad('not an object', [], 'bad-shape');
  bad('missing field', { h: [], v: 1 }, 'missing-field');
  bad('unknown field', { ...record(), x: {} }, 'unknown-field');
  bad('version', { ...record(), v: 2 }, 'bad-version');
  bad('not a host table', { ...record(), h: {} }, 'bad-shape');
  bad('not a turn map', { ...record(), t: [] }, 'bad-shape');
  for (const host of ['h'.repeat(65), 'a\nb', '\u007f', '\u0085', '\ud800', 1]) {
    bad(`bad host ${JSON.stringify(host)}`, record([host]), 'range');
  }
  bad('unsorted hosts', record(['z', 'a']), 'unsorted');
  bad('duplicate hosts', record(['a', 'a']), 'duplicate');
  bad('unused host', record(['a', 'z']), 'unused');
  bad('65 hosts', record(Array.from({ length: 65 }, (_, i) => String(i).padStart(2, '0'))), 'limit');
  for (const key of ['s', '00\ns', '-1\ns', '0\n', '0\ns\ns', 'r:role', `0\n${'s'.repeat(129)}`, '0\n\u009f', '0\n\udfff']) {
    bad(`bad row key ${JSON.stringify(key)}`, record(['a'], { [key]: 1 }), 'bad-key');
  }
  bad('host index', record(['a'], { '1\ns': 1 }), 'index');
  for (const turn of [-1, 0.5, 9007199254740992, '1', null, [], {}, true]) {
    bad(`turn ${JSON.stringify(turn)}`, record(['a'], { '0\ns': turn }), 'range');
  }
  bad('91 entries', record(['a'], Object.fromEntries(Array.from({ length: 91 }, (_, i) => [`0\ns${i}`, i]))), 'limit');
  return { valid, refused,
    merge: [{ a: { 'z\ns': 9, 'a\norphan': 0 }, b: { 'z\ns': 2, '\ns': 3 }, result: { 'z\ns': 9, 'a\norphan': 0, '\ns': 3 } }],
    fit: [
      { name: 'ended oldest first then tail of device order', count: 93, ended: { 'h\ns0': 10, 'h\ns1': 9 }, omitted: ['h\ns1', 'h\ns0', 'h\ns92'] },
      { name: 'exact cap', count: 90, ended: {}, omitted: [] },
    ],
    sizing: { hosts: 64, hostCharacters: 64, sessionCharacters: 128, turn: 9007199254740991, entries: 90, sealedBytes: 64931, nextRoundEntries: 100, nextRoundSealedBytes: 70291 },
  };
}

export function generateWriterVectors() {
  return { about: 'Section 5. Build merge state with h\\nsNNNN rows, ascending four-digit fractional keys, one device tag of 32 zeros; memberships are null, groups have zero-padded UUIDs. Long sessions append 123 U+10000 code points. Today is 100; tombstone days are supplied for each map. Expected counts and omitted row numbers refer to the unchanged local input.',
    fit: [
      { name: 'empty', rows: 0, kept: 0 },
      { name: 'aging applies even below size limit; future and day 30 stay', rows: 1, days: [69, 70, 100, 101], kept: 1, keptDays: [70, 100, 101] },
      { name: 'exact live caps and forty Unicode characters', rows: 500, memberships: 500, groups: 32, nameCharacters: 40, kept: 500 },
      { name: 'row 501 and its membership stay local', rows: 501, memberships: 501, kept: 500, omitted: [500] },
      { name: '33 groups cannot be dropped', rows: 1, groups: 33, kept: null, reason: 'limit' },
      { name: '501 rowless memberships cannot be dropped', rows: 0, memberships: 501, kept: null, reason: 'limit' },
      { name: '41-character group name cannot be truncated', rows: 1, groups: 1, nameCharacters: 41, kept: null, reason: 'range' },
      { name: 'oversize without ended rows stays local', rows: 125, long: true, memberships: 125, kept: null, reason: 'too-large' },
      { name: 'ended oldest first with memberships; live rows untouched', rows: 125, long: true, memberships: 125, ended: [2, 0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69], kept: 63 },
      { name: 'ended removals insufficient; no output and no other pruning', rows: 125, long: true, memberships: 125, ended: [2], kept: null, reason: 'too-large' },
    ],
  };
}

// Only record-seal.test.mjs publishes this shared fixture, with all generated sections.
export function writeOrderRecordVectors(file, sealed) {
  const original = readFileSync(file, 'utf8');
  const newline = original.includes('\r\n') ? '\r\n' : '\n';
  const source = original.replace(/\r\n/g, '\n');
  const start = source.search(/\n "(?:sealed|marker|writer)": /);
  const prefix = (start < 0 ? source.trimEnd().slice(0, -1) : source.slice(0, start)).trimEnd().replace(/,$/, '');
  const sections = Object.entries({ sealed, marker: generateMarkerVectors(), writer: generateWriterVectors() }).map(([section, generated]) => {
    const formatted = Object.entries(generated).map(([key, value]) => `  ${JSON.stringify(key)}: ${Array.isArray(value)
      ? `[\n${value.map((c) => `   ${JSON.stringify(c)}`).join(',\n')}\n  ]` : JSON.stringify(value)}`).join(',\n');
    return ` "${section}": {\n${formatted}\n }`;
  });
  const temporary = `${fileURLToPath(file)}.${process.pid}.tmp`;
  try {
    writeFileSync(temporary, `${prefix},\n${sections.join(',\n')}\n}\n`.replace(/\n/g, newline), { flag: 'wx' });
    renameSync(temporary, file);
  } finally {
    rmSync(temporary, { force: true });
  }
}
