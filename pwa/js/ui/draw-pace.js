// Pacing for work a keystroke may wait behind (#2736). A streaming reply re-renders its whole
// markdown and lays the view out again; drawn on every upsert, typing in the same view stalls.

// Draws a value at most once per `gap` ms: a change after a quiet spell is drawn at once, and changes
// inside the gap are drawn once, with the latest value, on the first frame after it ends.
export class Coalesced {
  #draw; #gap; #now; #later; #frame;
  #last = -Infinity;
  #value;
  #drawn;
  #waiting = false;
  #generation = 0;

  constructor(draw, { gap = 150, now = () => performance.now(), later = (fn, ms) => setTimeout(fn, ms), frame = (fn) => requestAnimationFrame(fn) } = {}) {
    this.#draw = draw;
    this.#gap = gap;
    this.#now = now;
    this.#later = later;
    this.#frame = frame;
  }

  set(value) {
    this.#value = value;
    if (this.#waiting || value === this.#drawn) { return; }
    const wait = this.#last + this.#gap - this.#now();
    if (wait <= 0) { this.#run(); return; }
    this.#waiting = true;
    const generation = this.#generation;
    this.#later(() => this.#frame(() => {
      if (generation !== this.#generation) { return; }
      this.#waiting = false;
      this.#run();
    }), wait);
  }

  // Drawn now (for example the view just shown); a draw still waiting is dropped. A one-off, it
  // does not hold back the next change.
  flush(value) {
    this.#value = value;
    this.#generation++;
    this.#waiting = false;
    this.#drawn = value;
    this.#draw(value);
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
