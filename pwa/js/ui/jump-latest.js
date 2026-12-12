export const awayFrom = ({ top, max, client }) => max - top > client;
export function jumpText({ count = 0, question = false } = {}) {
  if (question) { return 'Question · Jump to latest'; }
  return count > 0 ? `${count > 9 ? '9+' : count} new · Jump to latest` : 'Jump to latest';
}
