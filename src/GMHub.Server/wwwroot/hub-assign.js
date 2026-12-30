// "Assign scout" on a longlist card — a browser-version addition (served as
// /hub/scripts/web-assign.js).
//
// A scout's own page starts empty: it shows the players they added by searching, and the ones
// the GM or an AGM gave them here. The picker lists the scouts who cover the player's tier;
// each is a switch, and any number can be on. Taking one off never touches what that scout
// has entered: a player they have rated or noted stays on their page. The server keeps all of
// it and decides who can be chosen (see ScoutDash.cs); this file shows it.
//
// One picker, two ways of showing it: a small panel beside the card's button on a computer
// (openAssign), and inside a bottom sheet on a phone (hub-phone-lists.js mounts it with
// mountPicker). A scout goes by a key that is good for that card alone, never a Discord id.

import { on } from "./bridge.js";
import { ask, ownChange, refreshWallInPlace } from "./web-ratings.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const ET_DAY = new Intl.DateTimeFormat("en-GB", { timeZone: "America/New_York", day: "numeric", month: "short" });
const dayOf = (iso) => { const d = new Date(iso ?? ""); return Number.isNaN(d.getTime()) ? "" : ET_DAY.format(d); };
const FOCUSABLE = 'button:not([disabled]), a[href], [tabindex]:not([tabindex="-1"])';

// ---- the server ----

/** Who can be given one longlist player, and who has been. */
export const loadPicker = (entryId) => ask(`/api/longlist/${entryId}/assign`);
/** Says whether one scout should have the player (not "flip it", so two managers agree). */
export const setAssigned = (entryId, key, on) =>
  ask(`/api/longlist/${entryId}/assign/${encodeURIComponent(key)}`, { on });

/** The line a longlist card shows: who the player is assigned to. */
export const assignedLine = (names) => (names?.length ? `Scouts: ${names.join(", ")}` : "No scout assigned");

// ---- drawing ----

const tierOf = (p) => p.tier ?? "their tier";

function rows(p) {
  if (p.why === "nopool")
    return `<p class="as-none">${esc(p.name)} is not in the player pool, so they have no tier and no scout can be given them.</p>`;
  if (p.why === "notier")
    return `<p class="as-none">Your franchise has no team in ${esc(tierOf(p))}, so no scout covers it.</p>`;
  if (p.why === "noscouts")
    return `<p class="as-none">No scout covers ${esc(tierOf(p))} yet. Give a scout this tier on the Team page, under Members.</p>
      <a class="as-link" href="/?team">Open the Team page</a>`;
  return `<div class="as-list">${p.scouts.map((s) => `
    <button type="button" class="as-row${s.assigned ? " on" : ""}" data-as-key="${esc(s.key)}" aria-pressed="${s.assigned}"
            title="${s.assigned ? `Take ${esc(p.name)} off ${esc(s.name)}'s list` : `Give ${esc(p.name)} to ${esc(s.name)}`}">
      <span class="as-box" aria-hidden="true">${s.assigned ? "✓" : ""}</span>
      <span class="as-who"><span class="as-nm">${esc(s.name)}</span>${s.assigned
        ? `<small>assigned${s.byName ? ` by ${esc(s.byName)}` : ""}${dayOf(s.at) ? ` · ${esc(dayOf(s.at))}` : ""}</small>` : ""}</span>
    </button>`).join("")}</div>`;
}

// Someone the player is still assigned to who cannot see them any more: shown, never hidden,
// so nobody comes back to a player later without the GM having meant it.
const stale = (p) => (!p.stale?.length ? "" : `<div class="as-stale">${p.stale.map((s) => `
  <div class="as-old"><span>${esc(s.name)} · ${s.why === "role" ? "assigned, but is no longer a scout" : `assigned, but no longer scouts ${esc(tierOf(p))}`}</span>
    <button type="button" class="as-off" data-as-off="${esc(s.key)}" aria-label="Take ${esc(p.name)} off ${esc(s.name)}">Take off</button></div>`).join("")}</div>`);

/** The picker's whole content for one player. `closeButton` adds the × a computer's panel has. */
export function pickerHtml(p, { closeButton = false } = {}) {
  return `
    <div class="as-head">
      <div class="as-title"><h3 id="as-title">Assign scout · <span>${esc(p.name)}</span></h3>
        ${p.why === "nopool" || p.why === "notier" ? "" : `<p class="as-sub">Scouts who cover ${esc(tierOf(p))}</p>`}</div>
      ${closeButton ? `<button type="button" class="as-x" data-as-close aria-label="Close">×</button>` : ""}
    </div>
    ${rows(p)}${stale(p)}
    <p class="as-err" role="status"></p>`;
}

// ---- a picker on the page ----

const mounted = new Set();

/**
 * Puts the picker for one longlist player in `box` and keeps it right: a press is sent, the
 * row waits for the answer, and the picker is drawn again from what the server says is so now.
 * `onChange(picker)` is told after each change made here, with the names the card shows in
 * `picker.assigned`. Returns { ready, reload, destroy }.
 */
export function mountPicker(box, entryId, { onChange, closeButton = false } = {}) {
  let data = null, gone = false, busy = false;
  box.classList.add("as-body");
  box.innerHTML = `<p class="as-loading">loading…</p>`;

  const say = (message) => { const el = box.querySelector(".as-err"); if (el) el.textContent = message ?? ""; };
  function paint(message = "") {
    const a = document.activeElement;
    const keep = a && box.contains(a)
      ? (a.dataset.asKey ? `[data-as-key="${CSS.escape(a.dataset.asKey)}"]` : a.dataset.asOff ? `[data-as-off="${CSS.escape(a.dataset.asOff)}"]`
        : a.matches("[data-as-close]") ? "[data-as-close]" : null)
      : null;
    box.innerHTML = pickerHtml(data, { closeButton });
    say(message);
    if (keep) (box.querySelector(keep) ?? box.querySelector(FOCUSABLE))?.focus({ preventScroll: true });
  }
  const failed = (err) => {
    box.innerHTML = `<div class="as-head"><div class="as-title"><h3 id="as-title">Assign scout</h3></div>
      ${closeButton ? `<button type="button" class="as-x" data-as-close aria-label="Close">×</button>` : ""}</div>
      <p class="as-none">${esc(err.message)}</p>`;
  };

  async function reload() {
    if (gone || busy) return;
    try { const d = await loadPicker(entryId); if (!gone && !busy) { data = d; paint(); } }
    catch (err) { if (!gone) failed(err); }
  }

  box.addEventListener("click", async (e) => {
    const b = e.target.closest("[data-as-key], [data-as-off]");
    if (!b || !box.contains(b) || b.disabled || busy || !data) return;
    const key = b.dataset.asKey ?? b.dataset.asOff;
    const want = b.dataset.asKey != null && b.getAttribute("aria-pressed") !== "true";
    busy = true;
    b.disabled = true;
    b.classList.add("wait");
    say("");
    try {
      const d = await setAssigned(entryId, key, want);
      busy = false;
      if (gone) { onChange?.(d); return; }
      data = d;
      paint();
      onChange?.(d);
    } catch (err) {
      busy = false;
      if (gone) return;
      // Refused because things moved on (the scout lost the tier meanwhile, say): the answer
      // carries the picker as it is now. Otherwise read it again; the player may have gone.
      if (err.status === 409 && err.body?.picker) { data = err.body.picker; paint(err.message); onChange?.(data); }
      else if (err.status === 404) failed(err);
      else { await reload(); say(err.message); }
    }
  });

  const me = { entryId, reload };
  mounted.add(me);
  const ready = reload();
  return {
    ready,
    reload,
    destroy() { gone = true; mounted.delete(me); },
  };
}

// Another manager assigned or took off a scout: an open picker for that player reads again.
setTimeout(() => {
  on("longlist.changed", ({ entryId, change } = {}) => {
    if (ownChange(change)) return;
    // Sent without a card to an elevated scout (it may be another tier's): every open picker reads again.
    for (const m of mounted) if (entryId === undefined || m.entryId === entryId) m.reload();
  });
}, 0);

// ---- on a computer: a panel beside the card's button ----

let pop = null;   // { el, picker, returnTo, anchor }

function place() {
  if (!pop) return;
  const anchor = pop.returnTo?.() ?? pop.anchor;
  if (anchor?.isConnected) pop.anchor = anchor;
  const r = pop.anchor?.isConnected ? pop.anchor.getBoundingClientRect() : pop.last;
  if (!r) return;
  pop.last = r;
  const w = pop.el.offsetWidth, h = pop.el.offsetHeight, gap = 6, edge = 8;
  // Under the button and in line with its right edge; above it when there is no room below,
  // and never off the side of the window.
  let left = Math.min(Math.max(edge, r.right - w), window.innerWidth - w - edge);
  let top = r.bottom + gap;
  if (top + h > window.innerHeight - edge) top = r.top - gap - h >= edge ? r.top - gap - h : Math.max(edge, window.innerHeight - h - edge);
  pop.el.style.left = `${Math.max(edge, left)}px`;
  pop.el.style.top = `${top}px`;
}

/** Closes the panel and puts focus back on the card's button. */
export function closeAssign({ focus = true } = {}) {
  if (!pop) return;
  const was = pop;
  pop = null;
  was.picker.destroy();
  was.el.remove();
  document.removeEventListener("keydown", onKey, true);
  document.removeEventListener("mousedown", onDown, true);
  window.removeEventListener("resize", place);
  document.removeEventListener("scroll", onScroll, true);
  if (!focus) return;
  const back = () => { const b = was.returnTo?.(); if (b?.isConnected) { b.focus({ preventScroll: true }); return true; } return false; };
  // The wall behind may be being drawn again after a change; the button is then not there yet.
  if (!back()) refreshWallInPlace().then(() => { const a = document.activeElement; if (!pop && (!a || a === document.body)) back(); });
}

function onKey(e) {
  if (!pop) return;
  if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); closeAssign(); return; }
  if (e.key !== "Tab") return;
  // Tab goes round inside the panel while it is open.
  const items = [...pop.el.querySelectorAll(FOCUSABLE)];
  if (!items.length) { e.preventDefault(); pop.el.focus(); return; }
  const first = items[0], last = items[items.length - 1], a = document.activeElement;
  const edge = a === pop.el || !pop.el.contains(a);
  if (e.shiftKey && (a === first || edge)) { e.preventDefault(); last.focus(); }
  else if (!e.shiftKey && (a === last || edge)) { e.preventDefault(); first.focus(); }
}

// A press anywhere else closes it. A press on another card's Assign scout button opens that
// one instead (the wall's own handler), so focus is not pulled back here first.
function onDown(e) {
  if (!pop || pop.el.contains(e.target)) return;
  // Its own button pressed again: left to the button, which closes it.
  if (e.target.closest?.("[data-assign]")?.dataset.assign === String(pop.picker.entryId)) return;
  closeAssign({ focus: false });
}

// The wall scrolled under it: the panel follows its button, and goes when the button has.
function onScroll(e) {
  if (!pop || pop.el.contains(e.target)) return;
  const anchor = pop.returnTo?.() ?? pop.anchor;
  if (!anchor?.isConnected) return;
  const r = anchor.getBoundingClientRect();
  const box = anchor.closest(".ll-main")?.getBoundingClientRect();
  if (box && (r.bottom < box.top || r.top > box.bottom)) { closeAssign({ focus: false }); return; }
  place();
}

/**
 * Opens the picker for one longlist player beside `anchor` (the card's button). The wall is
 * drawn again after each change, so `returnTo()` finds the button as it is now.
 */
export function openAssign(entryId, { anchor, returnTo } = {}) {
  const again = pop?.picker.entryId === entryId;
  closeAssign({ focus: false });
  if (again) { returnTo?.()?.focus?.({ preventScroll: true }); return; }   // the button pressed twice: closed

  const el = document.createElement("div");
  el.className = "as-pop";
  el.setAttribute("role", "dialog");
  el.setAttribute("aria-labelledby", "as-title");
  el.tabIndex = -1;
  document.body.appendChild(el);
  // The wall behind shows the change at once: who is assigned is on the card.
  const picker = mountPicker(el, entryId, { closeButton: true, onChange: () => refreshWallInPlace() });
  picker.entryId = entryId;
  pop = { el, picker, returnTo, anchor, last: anchor?.getBoundingClientRect() ?? null };
  place();
  el.focus({ preventScroll: true });
  el.addEventListener("click", (e) => { if (e.target.closest("[data-as-close]")) closeAssign(); });
  document.addEventListener("keydown", onKey, true);
  document.addEventListener("mousedown", onDown, true);
  window.addEventListener("resize", place);
  document.addEventListener("scroll", onScroll, true);
  const mine = pop;
  picker.ready.then(() => {
    if (pop !== mine) return;
    place();
    // Focus starts on the first scout, so Space gives them the player straight away.
    if (el === document.activeElement) (el.querySelector("[data-as-key], [data-as-off], .as-link") ?? el).focus({ preventScroll: true });
  });
  // The picker grows as it is drawn again; it is kept on screen.
  new MutationObserver(() => { if (pop === mine) place(); }).observe(el, { childList: true, subtree: true });
}

/** The player the panel is open for, if it is open. */
export const assignOpenFor = () => pop?.picker.entryId ?? null;

// ---- the look, for the panel and the phone's sheet alike ----

const style = document.createElement("style");
style.textContent = `
  .as-pop { position: fixed; z-index: 44; width: min(320px, calc(100vw - 16px)); max-height: min(70vh, 460px); overflow-y: auto; overscroll-behavior: contain;
    padding: 14px; border: 1px solid var(--line-strong); border-radius: 12px; background: var(--raised, var(--surface)); box-shadow: var(--shadow-pop);
    color: var(--text); font-family: var(--font, inherit); font-size: .82rem; }
  .as-pop:focus { outline: none; }
  .as-body { display: flex; flex-direction: column; gap: 10px; min-width: 0; }
  .as-head { display: flex; align-items: flex-start; gap: 10px; }
  .as-title { flex: 1; min-width: 0; }
  .as-title h3 { margin: 0; font-size: .9rem; font-weight: 650; letter-spacing: -.02em; line-height: 1.25; color: var(--text); overflow-wrap: anywhere; }
  .as-title h3 span { font-weight: 550; }
  .as-sub { margin: 3px 0 0; font-size: .74rem; color: var(--faint); }
  button.as-x { flex: none; width: 28px; height: 28px; min-height: 0; display: grid; place-items: center; padding: 0; margin: -4px -4px 0 0; background: transparent;
    border: 1px solid transparent; border-radius: 8px; color: var(--dim); font-size: 17px; line-height: 1; cursor: pointer; }
  button.as-x:hover { color: var(--text); border-color: var(--line); background: rgba(var(--tint), .035); }
  .as-list { display: flex; flex-direction: column; gap: 6px; }
  button.as-row { display: flex; align-items: center; gap: 10px; width: 100%; min-height: 34px; height: auto; margin: 0; padding: 6px 10px; text-align: left; font: inherit; font-size: .82rem;
    border: 1px solid var(--line); border-radius: 9px; background: var(--inset); color: var(--text-2); cursor: pointer; transition: border-color .12s, background-color .12s; }
  button.as-row:hover:not(:disabled) { border-color: var(--line-strong); color: var(--text); background: var(--inset); }
  button.as-row.on { border-color: var(--accent-ln); background: var(--accent-bg); color: var(--text); }
  button.as-row.on:hover:not(:disabled) { border-color: var(--accent-ln); background: var(--accent-bg); }
  button.as-row.wait, button.as-off.wait { opacity: .55; cursor: progress; }
  .as-box { flex: none; width: 18px; height: 18px; display: grid; place-items: center; border: 1px solid var(--line-strong); border-radius: 5px; font-size: 12px; font-weight: 700;
    line-height: 1; color: var(--accent-soft); background: var(--field, transparent); }
  .as-row.on .as-box { border-color: var(--accent-ln); }
  .as-who { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 1px; }
  .as-nm { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .as-who small { font-size: .7rem; color: var(--faint); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .as-none { margin: 0; font-size: .8rem; line-height: 1.45; color: var(--dim); overflow-wrap: anywhere; }
  a.as-link { align-self: flex-start; font-size: .8rem; font-weight: 600; color: var(--accent); text-decoration: underline; text-underline-offset: 2px; }
  .as-stale { display: flex; flex-direction: column; gap: 6px; padding-top: 10px; border-top: 1px solid var(--line); }
  .as-old { display: flex; align-items: center; gap: 10px; font-size: .76rem; color: var(--faint); }
  .as-old > span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
  button.as-off { flex: none; height: 26px; min-height: 0; padding: 0 9px; font: inherit; font-size: .72rem; font-weight: 550; border-radius: 7px; white-space: nowrap; cursor: pointer;
    background: rgba(var(--tint), .04); border: 1px solid var(--line-strong); color: var(--text-2); }
  button.as-off:hover:not(:disabled) { color: var(--text); border-color: rgba(var(--tint), .16); background: rgba(var(--tint), .08); }
  .as-err { margin: 0; font-size: .76rem; color: var(--crit); overflow-wrap: anywhere; }
  .as-err:empty { display: none; }
  .as-loading { margin: 0; color: var(--faint); font-size: .8rem; }
  .as-body button:focus-visible, a.as-link:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  @media (prefers-reduced-motion: no-preference) { .as-pop { animation: as-in .12s ease-out; } }
  @keyframes as-in { from { opacity: 0; transform: translateY(-4px); } }

  /* In the phone's bottom sheet: bigger things to press. */
  .ph-sheet .as-body { gap: 12px; }
  .ph-sheet .as-title h3 { font-size: 1.02rem; }
  .ph-sheet .as-sub { font-size: .8rem; }
  .ph-sheet button.as-row { min-height: 46px; padding: 8px 12px; font-size: .92rem; border-radius: 10px; }
  .ph-sheet .as-box { width: 22px; height: 22px; font-size: 14px; }
  .ph-sheet .as-who small { font-size: .74rem; }
  .ph-sheet .as-none, .ph-sheet a.as-link { font-size: .88rem; }
  .ph-sheet a.as-link { min-height: 40px; display: inline-flex; align-items: center; }
  .ph-sheet .as-old { font-size: .8rem; }
  .ph-sheet button.as-off { height: 40px; padding: 0 14px; font-size: .84rem; border-radius: 9px; }`;
document.head.appendChild(style);
