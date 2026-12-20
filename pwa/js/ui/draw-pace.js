// Pacing for work a keystroke may wait behind (#2736). A streaming reply re-renders its whole
// markdown and lays the view out again; drawn on every upsert, typing in the same view stalls.

// The turn a shown reply belongs to: the session, its latest turn and the turn the reply is from.
// `turn` may be absent (v1-sessions), and then the prompt shown stands in for it, so a new prompt
// never keeps the last one's reply under it.
export const replyTurn = (s) => JSON.stringify(s.activity.turn != null
  ? [s.id, s.activity.turn, s.activity.responseTurn ?? null]
  : [s.id, null, s.activity.responseTurn ?? null, s.activity.userMessage ?? null]);

// Draws a value at most once per `gap` ms: a change after a quiet spell is drawn at once, and changes
// inside the gap are drawn once, with the latest value, on the first frame after it ends. A value
// naming another turn than the one drawn is drawn at once, and the last turn's waiting draw dropped.
export class Coalesced {
  #draw; #gap; #now; #later; #frame; #clearLater; #clearFrame;
  #last = -Infinity;
  #value;
  #drawn;
  #turn;
  #waiting = false;
  #generation = 0;
  #timer = null;
  #frameId = null;
  #cancelled = false;

  constructor(draw, {
    gap = 150, now = () => performance.now(), later = (fn, ms) => setTimeout(fn, ms), frame = (fn) => requestAnimationFrame(fn),
    clearLater = (id) => clearTimeout(id), clearFrame = (id) => cancelAnimationFrame(id),
  } = {}) {
    if (typeof gap !== 'number' || !Number.isFinite(gap) || gap < 0) { throw new RangeError(`draw gap must be a finite, non-negative number: ${gap}`); }
    this.#draw = draw;
    this.#gap = gap;
    this.#now = now;
    this.#later = later;
    this.#frame = frame;
    this.#clearLater = clearLater;
    this.#clearFrame = clearFrame;
  }

  set(value, turn) {
    if (this.#cancelled) { return; }
    this.#value = value;
    if (turn !== undefined && turn !== this.#turn) {
      this.#turn = turn;
      this.#drop();
      this.#run();
      return;
    }
    // Back to the value on screen before the paced draw ran: nothing to draw, nor to wait for.
    if (this.#waiting) { if (value === this.#drawn) { this.#drop(); } return; }
    if (value === this.#drawn) { return; }
    const wait = this.#last + this.#gap - this.#now();
    if (wait <= 0) { this.#run(); return; }
    this.#waiting = true;
    const generation = this.#generation;
    this.#timer = this.#later(() => {
      this.#timer = null;
      this.#frameId = this.#frame(() => {
        this.#frameId = null;
        if (generation !== this.#generation) { return; }
        this.#waiting = false;
        this.#run();
      });
    }, wait);
  }

  // Drawn now (for example the view just shown); a draw still waiting is dropped. A one-off, it
  // does not hold back the next change.
  flush(value, turn) {
    if (this.#cancelled) { return; }
    this.#drop();
    if (turn !== undefined) { this.#turn = turn; }
    this.#value = value;
    this.#drawn = value;
    this.#draw(value);
  }

  // The card is gone: a draw still waiting is cleared, and nothing is drawn again.
  cancel() {
    this.#cancelled = true;
    this.#drop();
  }

  #drop() {
    this.#generation++;
    this.#waiting = false;
    if (this.#timer !== null) { this.#clearLater(this.#timer); this.#timer = null; }
    if (this.#frameId !== null) { this.#clearFrame(this.#frameId); this.#frameId = null; }
  }

  #run() {
    this.#last = this.#now();
    this.#drawn = this.#value;
    this.#draw(this.#value);
  }
}

const whenIdle = (fn) => {
  if (globalThis.requestIdleCallback) { globalThis.requestIdleCallback(fn, { timeout: 500 }); } else { setTimeout(fn, 50); }
};

// Asks for a fill when idle. `wanted` reads state only; `fits` may read layout, so it runs only in
// the idle callback, never on the drawing path. Returns whether a fill was asked for.
export function idleFill({ wanted, fits, fill, idle = whenIdle }) {
  if (!wanted()) { return false; }
  idle(() => { if (wanted() && fits()) { fill(); } });
  return true;
}
