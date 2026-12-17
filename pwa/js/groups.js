export class GroupNameError extends RangeError {
  constructor(code, message) {
    super(message);
    this.name = 'GroupNameError';
    this.code = code;
  }
}

export function validateGroupName(name, groups, except = null) {
  const trimmed = typeof name === 'string' ? name.trim() : '';
  if (!trimmed || [...trimmed].length > 40) {
    throw new GroupNameError('length', 'Group name must be 1 to 40 characters.');
  }
  // The order record refuses these (order-records.md §3), and one such name would make every
  // other device refuse the whole record.
  if (/[\u0000-\u001F\u007F-\u009F]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/.test(trimmed)) {
    throw new GroupNameError('character', 'Group name can\'t contain control characters.');
  }
  if (groups.some((group) => group.id !== except && group.name.toLowerCase() === trimmed.toLowerCase())) {
    throw new GroupNameError('duplicate', 'A group with that name already exists.');
  }
  return trimmed;
}

// Keep SessionOrder as the only owner of persistence and membership.
export class Groups {
  constructor(order) { this.order = order; }

  validateName(name, except = null) {
    return validateGroupName(name, this.order.groups, except);
  }

  // Pass the current unpinned live rows, as for SessionOrder.groupRows.
  counts(entries) {
    return new Map(this.order.groupRows(entries).groups.map(({ id, count }) => [id, count]));
  }
}
