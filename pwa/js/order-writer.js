import { canonical, fromMergeForm, isGroupId, LIMITS, OrderRecordError, parseOrder } from './order-record.js';
import { sealedSize } from './record-seal.js';

const object = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
const day = (v) => Number.isSafeInteger(v) && v >= 0 && v <= LIMITS.maxDay;
const cmp = (a, b) => a < b ? -1 : a > b ? 1 : 0;

// Fit a projection, never the device's merge state. Ended days are local knowledge only.
export function fitOrder(merge, { nowDay, ended = {} }) {
  if (!object(merge) || !['rows', 'membership', 'groups'].every((k) => object(merge[k])) || !object(ended)) {
    throw new OrderRecordError('bad-shape');
  }
  if (!day(nowDay) || !Object.values(ended).every(day)) { throw new OrderRecordError('range'); }
  const state = {};
  for (const name of ['rows', 'membership', 'groups']) {
    state[name] = Object.fromEntries(Object.entries(merge[name]).filter(([key, r]) => {
      if (!object(r)) { throw new OrderRecordError('bad-shape'); }
      if (name === 'groups' && !isGroupId(key)) { throw new OrderRecordError('bad-key'); }
      if (name !== 'groups' && !key.includes('\n')) { throw new OrderRecordError('bad-key'); }
      if (name === 'rows' && r.tombstone !== true && !object(r.value)) { throw new OrderRecordError('bad-shape'); }
      if (r.tombstone !== true) { return true; }
      const written = r.day ?? nowDay;
      if (!day(written)) { throw new OrderRecordError('range'); }
      return nowDay - written <= LIMITS.tombstoneDays;
    }));
  }
  const rows = Object.keys(state.rows).filter((k) => state.rows[k].tombstone !== true).sort((a, b) =>
    cmp(state.rows[a].value?.key, state.rows[b].value?.key)
    || cmp(state.rows[a].deviceTag, state.rows[b].deviceTag) || cmp(a, b));
  const omitted = [];
  const leaveOut = (key) => {
    delete state.rows[key];
    delete state.membership[key];
    omitted.push(key);
  };
  rows.slice(LIMITS.rows).forEach(leaveOut);
  const candidates = rows.slice(0, LIMITS.rows).filter((k) => Object.hasOwn(ended, k))
    .sort((a, b) => ended[a] - ended[b] || cmp(a, b));
  let text = canonical(fromMergeForm(state, { nowDay }));
  while (sealedSize(new TextEncoder().encode(text)) > LIMITS.bytes && candidates.length) {
    leaveOut(candidates.shift());
    text = canonical(fromMergeForm(state, { nowDay }));
  }
  try { parseOrder(text); }
  catch (e) {
    if (!(e instanceof OrderRecordError)) { throw e; }
    return { text: null, fullySynced: false, omitted: [], reason: e.code };
  }
  return { text, fullySynced: omitted.length === 0, omitted };
}
