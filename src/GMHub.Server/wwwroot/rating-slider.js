// A rating slider for a finger: <rating-slider min="1" max="10" value="7" label="…">.
//
// The browser's own slider takes a touch anywhere on its line, so a thumb scrolling the page
// past a row of them set a rating on the way. This one moves only when its circle is pressed.
// The line has no listeners at all: a tap on it does nothing, and a finger that lands on it
// scrolls the page as it would anywhere else. Once the circle is held, the drag is followed
// wherever the finger goes, on or off the slider, until it lifts.
//
// One file for both places a phone rates a player: the scouts' page loads it as
// /rating-slider.js and the hub's phone scouting sheet as scripts/web-slider.js.
//
// To the page it behaves like the input it replaces: it sends a bubbling "input" while the
// value changes and a "change" when the finger lifts (or per key), and has a .value. The one
// difference is that .value is null while nothing has been rated: the circle then rests in
// the middle, greyed, so that "not rated" does not look like a 5.

const css = `
  rating-slider { display: block; position: relative; height: 44px; --rs-pad: 16px; --rs-at: .5;
    -webkit-tap-highlight-color: transparent; }
  rating-slider .rs-track { position: absolute; left: var(--rs-pad); right: var(--rs-pad); top: 50%; height: 4px; margin-top: -2px;
    border-radius: 99px; background: rgba(var(--tint), .12); overflow: hidden; }
  rating-slider .rs-fill { display: block; height: 100%; width: calc(var(--rs-at) * 100%); background: var(--accent); opacity: .5; }
  /* The part that is pressed: 60px wide and 48px high around the 30px circle (no higher, or
     it would lie over the undo button of its own row), so a finger that is a
     little off the circle still has it. Only here is the browser told to leave the touch to
     the page; everywhere else on the slider a finger scrolls as usual. */
  rating-slider .rs-thumb { position: absolute; top: 50%; left: calc(var(--rs-pad) + var(--rs-at) * (100% - 2 * var(--rs-pad)));
    width: 60px; height: 48px; margin: -24px 0 0 -30px; border-radius: 14px; cursor: grab; outline: 0;
    touch-action: none; -webkit-user-select: none; user-select: none; -webkit-touch-callout: none; -webkit-tap-highlight-color: transparent; }
  rating-slider .rs-thumb::before { content: ""; position: absolute; inset: 9px 15px; box-sizing: border-box; border-radius: 50%;
    background: var(--accent-soft); border: 3px solid var(--bg); box-shadow: var(--glow); transition: transform .12s ease; }
  rating-slider .rs-thumb.drag { cursor: grabbing; }
  rating-slider .rs-thumb.drag::before { transform: scale(1.18); }
  rating-slider .rs-thumb:focus-visible::before { outline: 2px solid var(--accent); outline-offset: 2px; }
  rating-slider.unset .rs-track { opacity: .5; }
  rating-slider.unset .rs-fill { width: 0; }
  rating-slider.unset .rs-thumb::before { background: var(--faint); box-shadow: none; }
  @media (prefers-reduced-motion: reduce) { rating-slider .rs-thumb::before { transition: none; } }`;

const DRAG_FROM = 4;     // px sideways before the circle follows the finger
const SWIPE_AT = 22;     // px up or down, before any drag, that make the touch a swipe and not a rating
const TAP_WITHIN = 10;   // px a finger may wander and still have tapped

const clamp =(v, lo, hi) => Math.min(hi, Math.max(lo, v));

export class RatingSlider extends HTMLElement {
  constructor() {
    super();
    this._value = null;
    this._thumb = null;
    this._track = null;
    this._drag = null;   // { id, start, grab, x, y, far, following, move, up } while the circle is held
  }

  get min() { const n = Number(this.getAttribute("min")); return Number.isFinite(n) && this.hasAttribute("min") ? n : 1; }
  get max() { const n = Number(this.getAttribute("max")); return Number.isFinite(n) && this.hasAttribute("max") ? n : 10; }
  /** Where the circle rests while nothing is rated, and what a first press or key gives. */
  get resting() { return Math.floor((this.min + this.max) / 2); }

  get value() { return this._value; }
  set value(v) {
    const n = v == null || v === "" ? null : Number(v);
    this._value = n == null || !Number.isFinite(n) ? null : clamp(Math.round(n), this.min, this.max);
    this._show();
  }

  connectedCallback() {
    if (this._thumb) return;   // moved, not made: it is already drawn
    if (!document.getElementById("rating-slider-style")) {
      const style = document.createElement("style");
      style.id = "rating-slider-style";
      style.textContent = css;
      document.head.appendChild(style);
    }
    this.innerHTML = `<div class="rs-track"><i class="rs-fill"></i></div><div class="rs-thumb" role="slider" tabindex="0"></div>`;
    this._track = this.firstElementChild;
    this._thumb = this.lastElementChild;
    const t = this._thumb;
    t.setAttribute("aria-label", this.getAttribute("label") ?? "Rating");
    t.setAttribute("aria-valuemin", this.min);
    t.setAttribute("aria-valuemax", this.max);
    t.setAttribute("aria-orientation", "horizontal");
    t.addEventListener("pointerdown", (e) => this._down(e));
    t.addEventListener("keydown", (e) => this._key(e));
    // A long press must not bring up a menu in the middle of a drag.
    t.addEventListener("contextmenu", (e) => e.preventDefault());
    // Older iPhones scroll the page under a held finger unless the touch itself is refused.
    t.addEventListener("touchmove", (e) => { if (this._drag && e.cancelable) e.preventDefault(); }, { passive: false });
    this.value = this.getAttribute("value");
  }

  disconnectedCallback() { if (this._drag) this._end(false); }

  _show() {
    const t = this._thumb;
    if (!t) return;
    const v = this._value, span = this.max - this.min || 1;
    this.classList.toggle("unset", v == null);
    this.style.setProperty("--rs-at", String(((v ?? (this.min + this.max) / 2) - this.min) / span));
    if (v == null) { t.removeAttribute("aria-valuenow"); t.setAttribute("aria-valuetext", "not rated"); }
    else { t.setAttribute("aria-valuenow", v); t.setAttribute("aria-valuetext", String(v)); }
  }

  _send(name) { this.dispatchEvent(new Event(name, { bubbles: true })); }

  /** Sets the value as the person's doing: the page is told with "input" if it changed. */
  _set(v) {
    const before = this._value;
    this.value = v;
    if (this._value === before) return false;
    this._send("input");
    return true;
  }

  // ---- the finger ----

  _down(e) {
    if (this._drag || (e.pointerType === "mouse" && e.button !== 0)) return;
    e.preventDefault();
    const t = this._thumb, box = t.getBoundingClientRect();
    // The drag belongs to the circle from here on, wherever the finger goes. A browser that
    // refuses the capture is still followed, by the listeners on the window below.
    try { t.setPointerCapture(e.pointerId); } catch { /* not a pointer the browser can capture */ }
    // Leaves a note box that had the cursor, so its text is saved and the keyboard goes away.
    try { t.focus({ preventScroll: true }); } catch { /* nothing to focus */ }
    // Where on the circle it was pressed, so the circle does not jump to sit under the finger.
    this._drag = { id: e.pointerId, start: this._value, grab: e.clientX - (box.left + box.width / 2),
      x: e.clientX, y: e.clientY, far: 0, following: false };
    this._drag.move = (ev) => this._move(ev);
    this._drag.up = (ev) => { if (ev.pointerId === this._drag?.id) this._end(ev.type === "pointerup"); };
    window.addEventListener("pointermove", this._drag.move);
    window.addEventListener("pointerup", this._drag.up);
    window.addEventListener("pointercancel", this._drag.up);
    t.classList.add("drag");
    RatingSlider.dragging += 1;
  }

  _move(e) {
    const d = this._drag;
    if (!d || e.pointerId !== d.id) return;
    // The circle is not moved until the finger has gone sideways a little, so a tap that
    // wobbles is still a tap. After that it follows the finger whatever else the finger does.
    const dx = e.clientX - d.x, dy = e.clientY - d.y;
    d.far = Math.max(d.far, Math.hypot(dx, dy));
    if (!d.following) {
      // A finger that set off up or down was scrolling and happened to land on a circle: it
      // rates nothing, however it wanders afterwards. Anything else sideways is a drag at once.
      if (d.swipe) return;
      if (Math.abs(dy) >= SWIPE_AT && Math.abs(dy) > 2 * Math.abs(dx)) { d.swipe = true; return; }
      if (Math.abs(dx) < DRAG_FROM || Math.abs(dy) > 2 * Math.abs(dx)) return;
      d.following = true;
    }
    const line = this._track.getBoundingClientRect();
    if (!line.width) return;
    const ratio = clamp((e.clientX - d.grab - line.left) / line.width, 0, 1);
    this._set(this.min + Math.round(ratio * (this.max - this.min)));
    // The circle stays under the finger between whole numbers, and settles on its number
    // when the finger lifts: jumping from one number to the next, it felt as if it had slipped.
    this.style.setProperty("--rs-at", String(ratio));
  }

  /** The finger lifted (kept), or the browser took the touch away (put back as it was). */
  _end(kept) {
    const d = this._drag, t = this._thumb;
    if (!d) return;
    this._drag = null;
    window.removeEventListener("pointermove", d.move);
    window.removeEventListener("pointerup", d.up);
    window.removeEventListener("pointercancel", d.up);
    try { t.releasePointerCapture(d.id); } catch { /* never captured, or already let go */ }
    t.classList.remove("drag");
    RatingSlider.dragging = Math.max(0, RatingSlider.dragging - 1);
    this._show();   // the circle settles on its number
    if (!kept) {
      if (this._value !== d.start) { this.value = d.start; this._send("input"); }
      return;
    }
    // A press and release on a circle that has no rating yet gives the value it rests on:
    // otherwise the middle rating could only be given by dragging away and back. Only a tap
    // does: a finger that travelled without ever dragging the circle was a swipe, and rates nothing.
    if (!d.following && d.far > TAP_WITHIN) return;
    // A finger that barely moved tapped, even if the circle crept after it: the rating is as
    // it was, or the resting one where there was none.
    if (d.following && d.far <= TAP_WITHIN) this._set(d.start ?? this.resting);
    if (this._value == null) this._set(this.resting);
    if (this._value !== d.start) this._send("change");
  }

  // ---- the keyboard ----

  _key(e) {
    if (e.altKey || e.ctrlKey || e.metaKey) return;
    const v = this._value, lo = this.min, hi = this.max;
    const step = { ArrowRight: 1, ArrowUp: 1, ArrowLeft: -1, ArrowDown: -1, PageUp: 2, PageDown: -2 }[e.key];
    let next;
    if (step != null) next = v == null ? this.resting : clamp(v + step, lo, hi);
    else if (e.key === "Home") next = lo;
    else if (e.key === "End") next = hi;
    else if (e.key === "Delete" || e.key === "Backspace") next = null;
    else return;
    e.preventDefault();
    if (this._set(next)) this._send("change");
  }
}

/** How many sliders are being dragged right now. A page must not redraw one under a finger. */
RatingSlider.dragging = 0;

if (!customElements.get("rating-slider")) customElements.define("rating-slider", RatingSlider);
