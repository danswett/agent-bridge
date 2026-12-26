// Row registers for Your order (session-order-roaming.md §5): a row's fractional key places it
// among the rows that have one, so a move on one device lands in the same place on another.
// Pure: no storage, no clock.
import { orderedRows } from './order-merge.js';

const DIGITS = '0123456789abcdefghijklmnopqrstuvwxyz';
const MAX = 32;

// A key strictly between lo ('' for none) and hi (null for none), in code unit order; null if
// there is none of at most 32 digits.
export function keyBetween(lo, hi) {
  if (hi !== null && lo >= hi) { return null; }
  const top = hi;
  let out = '';
  for (let i = 0; i < MAX; i += 1) {
    const x = i < lo.length ? DIGITS.indexOf(lo[i]) : 0;
    const y = hi === null ? 36 : i < hi.length ? DIGITS.indexOf(hi[i]) : 0;
    if (x < 0 || y < 0) { return null; }
    // Past the end of lo, a prefix of hi that is longer than lo already sorts between them.
    if (x === y && i >= lo.length && hi !== null && i < hi.length - 1) { return out + DIGITS[x]; }
    if (x === y) { out += DIGITS[x]; continue; }
    const mid = Math.floor((x + y) / 2);
    if (mid > x) { return out + DIGITS[mid]; }
    out += DIGITS[x];
    hi = null;
  }
  // The last digit can still have made a key between them, e.g. lo + '0' below lo + '1'.
  return out > lo && (top === null || out < top) ? out : null;
}

// n keys evenly spread, in order, each three digits: room for 500 rows and inserts between them.
export function spread(n) {
  return Array.from({ length: n }, (_, i) => Math.floor(((i + 1) * 46656) / (n + 1)).toString(36).padStart(3, '0'));
}

// The lists a merge state draws, from the lists this device has. Rows with a register take the
// register's order and pin, among the slots such rows hold; rows without one keep their slots,
// and a registered row this device has not seen goes just before its successor in the register
// order (or last).
export function arrangeRows(merge, { pinned, order }) {
  const rows = orderedRows(merge);
  const pinOf = new Map(rows.map((r) => [r.row, r.pinned]));
  const fill = (local, want) => {
    const target = rows.filter((r) => r.pinned === want).map((r) => r.row);
    const here = new Set(local);
    const out = [];
    let t = 0;
    const next = () => {
      while (t < target.length && !here.has(target[t])) { out.push(target[t]); t += 1; }
      if (t < target.length) { out.push(target[t]); t += 1; }
    };
    for (const k of local) {
      if (!pinOf.has(k)) { out.push(k); } else { next(); }
    }
    while (t < target.length) { out.push(target[t]); t += 1; }
    return out;
  };
  const stay = (list, want) => list.filter((k) => !pinOf.has(k) || pinOf.get(k) === want);
  // A row whose register moved it to the other list takes a slot there as an unseen row would.
  const p = fill(stay(pinned, true), true);
  const pins = new Set(p);
  const o = fill(stay(order, false), false).filter((k) => !pins.has(k));
  return { pinned: p, order: o };
}
