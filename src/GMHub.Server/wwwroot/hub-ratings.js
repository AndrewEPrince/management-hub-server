// Every scout's rating of a longlist player — a browser-version addition (served as
// /hub/scripts/web-ratings.js).
//
// Clicking a longlist card anywhere but its buttons opens a card in front of the longlist
// with each scout's rating of that player, side by side. The GM or an AGM can leave one out:
// it stops counting in the player's scores (and in the Roster Planner's), but stays on the
// player with the scout's name, so it is always plain that the scout rated them. "Count
// again" puts it back. The scout is never told; their own page is unchanged. The server keeps
// all of that (see LeftOutRatings.cs); this file shows it.
//
// The hub's Longlist page is its own code and redraws itself whole, so on a computer this file
// marks the cards again after each redraw: focusable, clickable, and with "· M left out" beside
// the scout count. On a phone the Longlist is the server's own page (hub-phone-lists.js), which
// opens the same thing full screen with openRatings(…, { phone: true }).

import { on } from "./bridge.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const PHONE = window.matchMedia("(max-width: 720px)");
const fmt1 = (v) => (v == null ? "–" : Number(v).toFixed(1));
const ET_DAY = new Intl.DateTimeFormat("en-GB", { timeZone: "America/New_York", day: "numeric", month: "short" });
const dayOf = (iso) => { const d = new Date(iso ?? ""); return Number.isNaN(d.getTime()) ? "" : ET_DAY.format(d); };
const FOCUSABLE = 'button:not([disabled]), input:not([disabled]), select, textarea, a[href], [tabindex]:not([tabindex="-1"])';

// ---- the server ----

// Each change this page sends goes with a name of its own (the X-GMHub-Change header), which the
// server passes on in the live word about it. The word about a change made here is then known
// by that name and not acted on twice, while word of anyone else's change, about the same player
// or not, always is.
const ownChanges = new Set();
function newChange() {
  const id = (globalThis.crypto?.randomUUID?.() ?? `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`)
    .replace(/[^A-Za-z0-9-]/g, "").slice(0, 64);
  ownChanges.add(id);
  setTimeout(() => ownChanges.delete(id), 120000);
  return id;
}

async function ask(url, body) {
  const res = await fetch(url, body === undefined ? { cache: "no-store" } : {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "X-GMHub-Change": newChange(), "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  const out = await res.json().catch(() => ({}));
  if (res.status === 401) { window.location.replace("/"); return new Promise(() => {}); }
  if (!res.ok) {
    const err = new Error(out.error ?? `The server said no (${res.status}).`);
    err.status = res.status;
    err.body = out;
    throw err;
  }
  return out;
}

/** Every scout's rating of one longlist player. */
export const loadRatings = (entryId) => ask(`/api/longlist/${entryId}/scouts`);
/** Leaves a rating out (with a reason, or none). */
export const leaveOut = (entryId, key, reason) =>
  ask(`/api/longlist/${entryId}/scouts/${encodeURIComponent(key)}/leave-out`, reason == null ? {} : { reason });
/** Changes the reason of a rating left out ("" clears it). Never leaves one out: refused (409,
 *  with the card as it is) when the rating counts again. */
export const setReason = (entryId, key, reason) =>
  ask(`/api/longlist/${entryId}/scouts/${encodeURIComponent(key)}/reason`, { reason });
export const countAgain = (entryId, key) => ask(`/api/longlist/${entryId}/scouts/${encodeURIComponent(key)}/count-again`, {});

// ---- what the longlist was last drawn from ----

// Each card's left-out count and notes, as the hub was last sent them (the bridge passes every
// longlist reply on), so the cards it draws can be marked to match exactly.
const sent = new Map();
window.addEventListener("gmhub:longlist", (e) => {
  for (const c of e.detail ?? []) sent.set(c.entryId, { leftOut: c.leftOut ?? 0, notes: c.notes ?? [] });
});

// ---- drawing ----

const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

function facts(d) {
  if (!d.inPool) return "not in the player pool";
  return [d.tier ?? "—", d.keeperRound ? `R${d.keeperRound} keeper` : null, d.contractStatus].filter(Boolean).map(esc).join(" · ");
}

function countLine(d) {
  if (!d.scoutCount) return "not scouted";
  return `${plural(d.scoutCount, "scout", "scouts")}${d.leftOut ? ` · <span class="lo-amb">${d.leftOut} left out</span>` : ""}`;
}

/** The six tiles, from the scores that count, in the mode the longlist shows. */
function tiles(d, adjusted) {
  const c = d.counted;
  const scores = adjusted ? c.adjustedScores : c.scores;
  const overall = adjusted ? c.adjustedOverall : c.overall;
  return `<div class="ll-scores lo-scores">
    ${d.categories.map((cat, i) => `<span title="${esc(cat.label)}"><b class="${scores[i] == null ? "none" : ""}">${fmt1(scores[i])}</b>${esc(cat.short)}</span>`).join("")}
    <span class="tot" title="Overall — the average of the scores${adjusted ? ", adjusted for each scout's habits" : ", as typed"}"><b>${fmt1(overall)}</b>AVG</span>
  </div>
  ${d.leftOut ? `<p class="lo-was">Everyone counted: ${fmt1(adjusted ? d.everyone.adjustedOverall : d.everyone.overall)}</p>` : ""}`;
}

/** Under a scout's numbers: when they rated, who left it out and why, and their note. */
function details(s, d) {
  const lo = s.leftOut;
  return `
    <span class="lo-when">Rated ${esc(dayOf(s.ratedAt))}${lo ? ` · left out by ${esc(lo.byName)} · ${esc(dayOf(lo.at))}` : ""}</span>
    ${lo && s.changedSinceLeftOut ? `<span class="lo-changed">changed since left out</span>` : ""}
    ${lo ? `<label class="lo-why"><span>Why it's left out (optional)</span>
      <input type="text" data-lo-reason="${esc(s.key)}" maxlength="300" value="${esc(lo.reason ?? "")}"
             placeholder="e.g. only saw one laggy game" autocomplete="off" aria-label="Why ${esc(s.name)}'s rating of ${esc(d.name)} is left out" /></label>` : ""}
    ${s.note ? `<p class="lo-note">${esc(s.note)}</p>` : ""}`;
}

const toggle = (s, d, cls = "") => s.leftOut
  ? `<button type="button" class="lo-btn back ${cls}" data-lo-toggle="${esc(s.key)}" data-lo-do="count">Count again</button>`
  : `<button type="button" class="lo-btn ${cls}" data-lo-toggle="${esc(s.key)}" data-lo-do="leave"
       title="Stop counting ${esc(s.name)}'s rating of ${esc(d.name)}">Leave out</button>`;

const chip = (s) => (s.leftOut ? `<span class="lo-chip">left out</span>` : "");

function number(s, d, i) {
  const v = s.ratings[i];
  const far = s.far[i];
  return `<span class="lo-n${v == null ? " none" : ""}${far ? " far" : ""}" title="${esc(d.categories[i].label)}${far ? ", 3 or more away from the other scouts" : ""}">${v ?? "–"}</span>`;
}

// Only a counted rating is drawn with the far marker (a left-out one is drawn plain), so only a
// counted rating's far numbers call for the key.
const legend = (d) => (d.scouts.some((s) => !s.leftOut && s.far.some(Boolean))
  ? `<p class="lo-legend"><span class="lo-n far">9</span>3 or more away from the other scouts</p>` : "");

/** The card in front of the longlist, on a computer. */
function desktopBody(d, adjusted) {
  const head = `
    <div class="lo-head">
      <div class="lo-title"><h3 id="lo-title" class="lo-name">${esc(d.name)}</h3>${d.mmr != null ? ` <span class="lo-mmr">${Math.round(d.mmr)}</span>` : ""}
        <div class="lo-meta">${facts(d)} · ${countLine(d)}</div></div>
      <button type="button" class="lo-close" data-lo-close aria-label="Close">×</button>
    </div>`;
  if (!d.scouts.length) return `${head}<p class="lo-empty">No scout has rated ${esc(d.name)} yet.</p><p class="lo-hint">Esc, × or clicking outside closes it</p>`;
  const rows = d.scouts.map((s) => `
    <div class="lo-r${s.leftOut ? " out" : ""}">
      <div class="lo-line"><span class="lo-who">${esc(s.name)}${chip(s)}</span>
        ${s.ratings.map((_, i) => number(s, d, i)).join("")}
        ${toggle(s, d)}</div>
      ${details(s, d)}
    </div>`).join("");
  return `${head}
    ${tiles(d, adjusted)}
    <div class="lo-rows">
      <div class="lo-line lo-colhead" aria-hidden="true"><span>Scout</span>${d.categories.map((c) => `<span title="${esc(c.label)}">${esc(c.short)}</span>`).join("")}<span></span></div>
      ${rows}
    </div>
    ${legend(d)}
    <p class="lo-err" role="alert"></p>
    <p class="lo-hint">Esc, × or clicking outside closes it</p>`;
}

/** The same, full screen on a phone. */
function phoneBody(d, extras) {
  const blocks = d.scouts.map((s) => `
    <div class="lo-pm${s.leftOut ? " out" : ""}">
      <div class="lo-pm-h"><span class="lo-who">${esc(s.name)}${chip(s)}</span></div>
      <div class="lo-pm-g">${d.categories.map((c, i) => `<span title="${esc(c.label)}"><b class="${s.far[i] ? "far" : ""}">${s.ratings[i] ?? "–"}</b>${esc(c.short)}</span>`).join("")}</div>
      ${details(s, d)}
      ${toggle(s, d, "big")}
    </div>`).join("");
  return `
    <div class="lo-pbar">
      <button type="button" class="lo-back" data-lo-close>‹ Longlist</button>
      <span class="lo-pname" id="lo-title">${esc(d.name)}</span>
      <span class="lo-pcount">${countLine(d)}</span>
    </div>
    <div class="lo-pbody">
      <p class="lo-meta">${d.mmr != null ? `${Math.round(d.mmr)} MMR · ` : ""}${facts(d)}</p>
      ${d.scouts.length ? `<div class="lo-ptiles">${tiles(d, true)}</div>${blocks}${legend(d)}`
        : `<p class="lo-empty">No scout has rated ${esc(d.name)} yet.</p>`}
      <p class="lo-err" role="alert"></p>
      ${(extras ?? []).map((x) => `<button type="button" class="lo-extra${x.bad ? " bad" : ""}" data-lo-extra="${esc(x.key)}">${esc(x.label)}</button>`).join("")}
    </div>`;
}

// ---- the open card ----

let open = null;   // { entryId, data, phone, el, panel, opts, busy, pending, shellInert }

/** Which scores the longlist on a computer is showing: adjusted unless switched to As typed. */
const adjustedShown = () => !document.querySelector('#longlist-content [data-adjusted="0"].on');

function paint() {
  if (!open) return;
  const a = document.activeElement;
  const keep = a && open.panel.contains(a)
    ? (a.dataset.loToggle ? `[data-lo-toggle="${CSS.escape(a.dataset.loToggle)}"]`
      : a.dataset.loReason ? `[data-lo-reason="${CSS.escape(a.dataset.loReason)}"]`
      : a.matches("[data-lo-close]") ? "[data-lo-close]" : null)
    : null;
  const scroller = open.phone ? open.panel.querySelector(".lo-pbody") : open.el;
  const at = scroller?.scrollTop ?? 0;
  open.panel.innerHTML = open.phone ? phoneBody(open.data, open.opts.extras) : desktopBody(open.data, adjustedShown());
  const again = open.phone ? open.panel.querySelector(".lo-pbody") : open.el;
  if (again) again.scrollTop = at;
  if (keep) open.panel.querySelector(keep)?.focus();
}

function say(message) {
  const el = open?.panel.querySelector(".lo-err");
  if (el) el.textContent = message ?? "";
}

/** True while a reason is being typed, when the card should not be drawn again under the typist. */
const typing = () => Boolean(open && document.activeElement?.matches?.("[data-lo-reason]") && open.panel.contains(document.activeElement));

/** Reads the card again (after someone else changed it). Waits while a reason is typed. */
async function reread() {
  if (!open) return;
  if (typing()) { open.pending = true; return; }
  const mine = open;
  try {
    const d = await loadRatings(mine.entryId);
    if (open !== mine) return;
    mine.data = d;
    paint();
  } catch (err) {
    if (open === mine) say(err.message);
  }
}

/** After a change here: the card shows the answer, and the longlist behind is read again. */
async function changed(d) {
  open.data = d;
  paint();
  if (open.phone) open.opts.onChange?.();
  else refreshWall();
}

// Changes go to the server one after another, in the order they were made. A reason box left by
// pressing Count again saves its reason first, and the rating is then counted again: never the
// other way round, which would leave it out once more.
let chain = Promise.resolve();
const serial = (fn) => (chain = chain.then(fn).catch(() => {}));

function toggleRating(button) {
  if (!open || open.busy) return;
  const mine = open, key = button.dataset.loToggle, doing = button.dataset.loDo;
  mine.busy = true;
  button.disabled = true;
  say("");
  serial(async () => {
    if (open !== mine) return;
    try {
      const d = doing === "count" ? await countAgain(mine.entryId, key) : await leaveOut(mine.entryId, key);
      if (open === mine) changed(d);
      // Closed before the answer came: the live word about it is this page's own and is not
      // acted on, so the longlist behind is read again here.
      else if (mine.phone) mine.opts.onChange?.();
      else refreshWall();
    } catch (err) {
      if (open !== mine) return;
      say(err.message);
      // The rating may have gone meanwhile (or the player left the longlist): show it as it is.
      reread();
    } finally {
      mine.busy = false;
      const b = open === mine ? mine.panel.querySelector(`[data-lo-toggle="${CSS.escape(key)}"]`) : null;
      if (b) b.disabled = false;
    }
  });
}

/**
 * Saves a left-out rating's reason, if it changed. Read from the box now; sent in turn.
 * `closing` is the card being closed with the box still in focus (Esc): the reason is still
 * sent, after the card has gone.
 */
function saveReason(box, closing = null) {
  const mine = closing ?? open;
  if (!mine) return;
  const key = box.dataset.loReason, reason = box.value.trim();
  serial(async () => {
    if (!closing && open !== mine) return;
    const s = mine.data?.scouts.find((x) => x.key === key);
    if (!s?.leftOut) return;
    if (reason === (s.leftOut.reason ?? "")) { if (mine.pending && open === mine) { mine.pending = false; reread(); } return; }
    try {
      const d = await setReason(mine.entryId, key, reason);
      if (open !== mine) return;
      mine.pending = false;
      // Only the reason changed, so neither the scores nor this longlist need drawing again;
      // the others' open longlists are told, and read theirs.
      mine.data = d;
      if (!typing()) paint();
    } catch (err) {
      if (open !== mine) return;
      // Counted again meanwhile (409, with the card as it is now), or gone: show it as it is.
      if (err.status === 409 && err.body?.card) {
        mine.data = err.body.card;
        // This rating's box goes (it is not left out any more); another box being typed in waits.
        if (typing() && document.activeElement.dataset.loReason !== key) mine.pending = true;
        else { mine.pending = false; paint(); }
      } else reread();
      say(err.message);
    }
  });
}

/** Closes the card and puts focus back where it was. */
export function closeRatings() {
  if (!open) return;
  const was = open;
  // A reason still being typed (closed with Esc) is saved, as leaving the box would have.
  const a = document.activeElement;
  if (a?.matches?.("[data-lo-reason]") && was.panel.contains(a)) saveReason(a, was);
  open = null;
  was.el.remove();
  document.removeEventListener("keydown", onKey, true);
  const shell = document.getElementById("app-shell");
  if (shell && was.shellInert) shell.inert = false;
  document.documentElement.classList.remove("lo-locked");
  const focusBack = () => {
    const back = was.opts.returnTo?.() ?? null;
    if (!back?.isConnected) return false;
    back.focus?.({ preventScroll: false });
    return true;
  };
  // The longlist behind may be in the middle of being drawn again (after a change), its card
  // not there yet: focus goes to it once it is, unless the reader has moved on meanwhile.
  if (!focusBack() && refreshing) {
    refreshing.then(() => {
      const now = document.activeElement;
      if (!open && (!now || now === document.body || now === document.documentElement)) focusBack();
    });
  }
}

function onKey(e) {
  if (!open) return;
  if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); closeRatings(); return; }
  if (e.key === "Enter" && e.target.matches?.("[data-lo-reason]")) { e.preventDefault(); saveReason(e.target); return; }
  if (e.key !== "Tab") return;
  // Tab goes round inside the card, never out to the longlist behind it.
  const items = [...open.panel.querySelectorAll(FOCUSABLE)].filter((x) => x.offsetParent !== null || x === document.activeElement);
  if (!items.length) { e.preventDefault(); open.panel.focus(); return; }
  const first = items[0], last = items[items.length - 1];
  // The card itself (where focus starts on a computer) is an edge both ways, like anything outside it.
  const a = document.activeElement;
  const edge = a === open.panel || !open.panel.contains(a);
  if (e.shiftKey && (a === first || edge)) { e.preventDefault(); last.focus(); }
  else if (!e.shiftKey && (a === last || edge)) { e.preventDefault(); first.focus(); }
}

/**
 * Opens every scout's rating of one longlist player: in front of the longlist on a computer,
 * full screen on a phone (`phone`). `returnTo()` names what gets focus back on closing.
 * On a phone, `extras` are more actions at the foot ({ key, label, bad }), handed to
 * `onExtra(key)` once the card has closed, and `onChange()` is told after a change.
 */
export async function openRatings(entryId, opts = {}) {
  closeRatings();
  const phone = Boolean(opts.phone);
  const el = document.createElement("div");
  el.className = phone ? "lo-full" : "lo-scrim";
  el.innerHTML = `<div class="${phone ? "lo-phone" : "lo-dialog"}" role="dialog" aria-modal="true" aria-labelledby="lo-title" tabindex="-1">
    <p class="lo-loading">loading…</p></div>`;
  document.body.appendChild(el);
  const panel = el.firstElementChild;
  // The page behind is out of reach while the card is up: not clickable, not in the Tab order,
  // not read out.
  const shell = document.getElementById("app-shell");
  const shellInert = Boolean(shell && !shell.inert);
  if (shellInert) shell.inert = true;
  document.documentElement.classList.add("lo-locked");
  const mine = open = { entryId, data: null, phone, el, panel, opts, busy: false, pending: false, shellInert };
  document.addEventListener("keydown", onKey, true);
  panel.focus();

  // Clicking outside closes it, but only a click that also began outside: a text selection
  // dragged from inside the card out onto the scrim ends in a click there too.
  let downOnScrim = false;
  el.addEventListener("mousedown", (e) => { downOnScrim = e.target === el; });
  el.addEventListener("click", (e) => {
    if (open !== mine) return;
    if (!phone && e.target === el) { const was = downOnScrim; downOnScrim = false; if (was) closeRatings(); return; }
    if (e.target.closest("[data-lo-close]")) { closeRatings(); return; }
    const t = e.target.closest("[data-lo-toggle]");
    if (t && !t.disabled) { toggleRating(t); return; }
    const x = e.target.closest("[data-lo-extra]");
    if (x) {
      // A second tap confirms anything that cannot be undone.
      const extra = (opts.extras ?? []).find((y) => y.key === x.dataset.loExtra);
      if (extra?.confirm && !x.dataset.sure) { x.dataset.sure = "1"; x.textContent = extra.confirm; return; }
      closeRatings();
      opts.onExtra?.(x.dataset.loExtra);
    }
  });
  el.addEventListener("focusout", (e) => {
    if (e.target.matches?.("[data-lo-reason]")) saveReason(e.target);
  });

  try {
    const d = await loadRatings(entryId);
    if (open !== mine) return;
    mine.data = d;
    paint();
    // Focus starts inside: on the way back out on a phone, on the card itself on a computer.
    (phone ? panel.querySelector("[data-lo-close]") : panel).focus();
  } catch (err) {
    if (open !== mine) return;
    panel.innerHTML = phone
      ? `<div class="lo-pbar"><button type="button" class="lo-back" data-lo-close>‹ Longlist</button></div>
         <div class="lo-pbody"><p class="lo-empty">${esc(err.message)}</p></div>`
      : `<div class="lo-head"><div class="lo-title"><h3 id="lo-title" class="lo-name">Scouts' ratings</h3></div>
           <button type="button" class="lo-close" data-lo-close aria-label="Close">×</button></div>
         <p class="lo-empty">${esc(err.message)}</p>`;
    panel.querySelector("[data-lo-close]")?.focus();
  }
}

/** The card shown now, if any. */
export const ratingsOpenFor = () => open?.entryId ?? null;

// ---- the Longlist on a computer ----

const llView = document.getElementById("view-longlist");
const llHost = document.getElementById("longlist-content");
let wallStale = false;   // changed elsewhere while it could not be redrawn: read again when it can
let refreshing = null;   // the reading under way, if any
let refreshAgain = false;   // asked for again while it was under way

const longlistShown = () => !PHONE.matches && llView?.classList.contains("active");
const dndShown = () => Boolean(llHost?.querySelector("[data-dnd-show].on"));
const editingWall = () => {
  const a = document.activeElement;
  return Boolean(a && llHost?.contains(a) && a.matches("input, textarea, select"));
};

/** A card's longlist entry, from its own buttons. */
function entryOf(card) {
  const b = card.querySelector("[data-scout], [data-remove], [data-shortlist]");
  const id = Number(b?.dataset.scout ?? b?.dataset.remove ?? b?.dataset.shortlist);
  return Number.isFinite(id) && id > 0 ? id : null;
}

/** Marks each card the hub drew: focusable, opens on a click, and its left-out count. */
function decorate() {
  if (!llHost) return;
  const cards = llHost.querySelectorAll(".ll-card");
  if (cards.length && wallStale && !editingWall()) { wallStale = false; refreshWall(); return; }
  for (const card of cards) {
    const id = entryOf(card);
    if (id == null) continue;
    card.dataset.entry = String(id);
    card.tabIndex = 0;
    card.title = "Click for every scout's rating (or press Enter)";
    const info = sent.get(id);

    const meta = card.querySelector(".ll-top > .ll-meta");
    meta?.querySelector(".lo-count")?.remove();
    if (meta && info?.leftOut > 0) {
      const lo = document.createElement("span");
      lo.className = "lo-count";
      lo.textContent = ` · ${info.leftOut} left out`;
      meta.appendChild(lo);
    }
    // The hub draws a card's notes in the order it was sent them.
    const notes = card.querySelectorAll(".ll-note");
    notes.forEach((p, i) => {
      const out = Boolean(info?.notes?.[i]?.leftOut);
      p.classList.toggle("lo-out", out);
      p.querySelector(".lo-tag")?.remove();
      if (out) {
        const tag = document.createElement("i");
        tag.className = "lo-tag";
        tag.textContent = " (left out)";
        p.querySelector("b")?.after(tag);
      }
    });
  }
}

/**
 * Reads the longlist again and draws it, where the reader was. Asked again while a reading is
 * under way, it reads once more when that one is done (a change made meanwhile may have come
 * after it read), and the promise it gives settles once the last reading is drawn.
 */
function refreshWall() {
  if (!llHost) return Promise.resolve();
  if (refreshing) { refreshAgain = true; return refreshing; }
  refreshing = (async () => {
    try {
      do {
        refreshAgain = false;
        const at = llHost.querySelector(".ll-main")?.scrollTop ?? 0;
        // A card in focus (the one the reader came back to) has it again once redrawn.
        const was = document.activeElement;
        const focused = was?.matches?.(".ll-card[data-entry]") && llHost.contains(was) ? was.dataset.entry : null;
        try {
          const m = await import("./longlist.js");
          await m.loadLonglistView();
          const main = llHost.querySelector(".ll-main");
          if (main) main.scrollTop = at;
          const now = document.activeElement;
          if (focused && !open && (!now || now === document.body))
            llHost.querySelector(`.ll-card[data-entry="${CSS.escape(focused)}"]`)?.focus({ preventScroll: true });
        } catch { /* the next change tries again */ }
      } while (refreshAgain);
    } finally { refreshing = null; }
  })();
  return refreshing;
}

function openFromCard(card) {
  const id = Number(card.dataset.entry ?? entryOf(card));
  if (!id) return;
  openRatings(id, { returnTo: () => llHost.querySelector(`.ll-card[data-entry="${id}"]`) ?? card });
}

// The card's look, for a computer and a phone alike.
const style = document.createElement("style");
style.textContent = css();
document.head.appendChild(style);

if (llView && llHost) {
  new MutationObserver(() => decorate()).observe(llHost, { childList: true });

  // A click on a card opens it, except on (or in) anything of its own that does something,
  // and except when it ends a text selection.
  llHost.addEventListener("click", (e) => {
    const card = e.target.closest?.(".ll-card");
    if (!card || !llHost.contains(card)) return;
    if (e.target.closest("button, input, select, textarea, a, label, [contenteditable]")) return;
    if (String(window.getSelection?.() ?? "").trim()) return;
    openFromCard(card);
  });
  llHost.addEventListener("keydown", (e) => {
    if ((e.key === "Enter" || e.key === " ") && e.target.classList?.contains("ll-card") && !e.repeat) {
      e.preventDefault();
      openFromCard(e.target);
    }
  });
  // Put off while something on the wall was being typed in.
  llHost.addEventListener("focusout", () => setTimeout(() => {
    if (wallStale && longlistShown() && !dndShown() && !editingWall()) { wallStale = false; refreshWall(); }
  }, 60));
  // Opened again after a change made elsewhere meanwhile.
  new MutationObserver(() => {
    if (wallStale && longlistShown() && !dndShown()) { wallStale = false; refreshWall(); }
  }).observe(llView, { attributes: true, attributeFilter: ["class"] });
}

// Someone else left a rating out or counted it again. Their longlist was redrawn already;
// this one is read again (or once it can be), and the card, if it is open on that player.
setTimeout(() => {
  on("ratings.leftout", ({ entryId, change } = {}) => {
    // Word of this page's own change, already acted on when its answer came back.
    if (change && ownChanges.delete(change)) return;
    if (open && open.entryId === entryId) reread();
    if (PHONE.matches) { window.dispatchEvent(new CustomEvent("gmhub:ratings", { detail: { entryId } })); return; }
    if (!longlistShown() || dndShown() || editingWall()) { wallStale = true; return; }
    refreshWall();
  });
}, 0);

function css() { return `
  /* The longlist's cards: the whole card opens every scout's rating. */
  #longlist-content .ll-cards { align-items: stretch; }
  #longlist-content .ll-card[data-entry] { cursor: pointer; transition: border-color .12s, background-color .12s; }
  #longlist-content .ll-card[data-entry]:hover { border-color: #34404b; background: #161b21; }
  #longlist-content .ll-card[data-entry]:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  #longlist-content .ll-card button { cursor: pointer; }
  /* Scout / Edit my scouting and + shortlist stay the last row, at the foot of the card. */
  #longlist-content .ll-card > .ll-row:last-child { margin-top: auto; }
  .lo-count, .lo-amb { color: #d9b775; }
  /* "· N left out" makes the top row longer. Rather than let the count and × wrap to a row of
     their own, the name wraps within itself, so the × stays at the top right of the card. */
  #longlist-content .ll-card .ll-top:has(.lo-count) { flex-wrap: nowrap; }
  #longlist-content .ll-card .ll-top:has(.lo-count) > .ll-nm { min-width: 0; overflow-wrap: anywhere; }
  #longlist-content .ll-card .ll-top:has(.lo-count) > .ll-meta,
  #longlist-content .ll-card .ll-top:has(.lo-count) > .ll-x { flex-shrink: 0; white-space: nowrap; }
  .ll-note.lo-out { opacity: .55; }
  .lo-tag { color: #d9b775; font-style: normal; }

  /* In front of the longlist. */
  html.lo-locked { overflow: hidden; }
  .lo-scrim { position: fixed; inset: 0; z-index: 45; background: rgba(6, 8, 10, .72); display: flex; align-items: flex-start;
    justify-content: center; padding: 28px 16px; overflow-y: auto; }
  .lo-dialog { width: min(580px, 100%); margin: auto 0; background: var(--surface); border: 1px solid var(--line); border-radius: 6px;
    padding: 18px 20px 16px; display: flex; flex-direction: column; gap: 12px; box-shadow: 0 24px 60px -20px #000; color: var(--text);
    font-family: var(--sans); font-size: 13px; }
  .lo-dialog:focus, .lo-phone:focus { outline: none; }
  .lo-dialog:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  .lo-head { display: flex; align-items: flex-start; gap: 8px; }
  .lo-title { flex: 1; min-width: 0; }
  .lo-name { display: inline; margin: 0; font-family: var(--serif); font-weight: 500; font-size: 24px; line-height: 1.1; color: var(--text); }
  .lo-mmr { font-size: 12.5px; color: var(--dim); font-variant-numeric: tabular-nums; }
  .lo-meta { margin: 4px 0 0; font-size: 11.5px; color: var(--faint); }
  button.lo-close { flex: none; background: none; border: 1px solid transparent; color: var(--dim); font-size: 18px; line-height: 1;
    padding: 4px 8px; border-radius: 3px; min-width: 32px; min-height: 32px; cursor: pointer; }
  button.lo-close:hover { color: var(--text); border-color: var(--line); }
  .lo-was { margin: -6px 0 0; font-size: 11.5px; color: var(--faint); text-align: right; }
  .lo-rows { display: flex; flex-direction: column; }
  .lo-line { display: grid; grid-template-columns: minmax(0, 1fr) repeat(5, 34px) 96px; gap: 3px; align-items: center; }
  .lo-colhead { font-size: 9.5px; letter-spacing: .06em; color: var(--faint); text-align: center; padding-bottom: 3px; }
  .lo-colhead > :first-child { text-align: left; }
  .lo-r { display: flex; flex-direction: column; gap: 3px; padding: 8px 0; border-top: 1px solid var(--line-soft); }
  .lo-who { font-size: 13.5px; color: var(--text); min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .lo-n { text-align: center; font-size: 14px; line-height: 24px; border-radius: 2px; color: var(--text); font-variant-numeric: tabular-nums; }
  .lo-n.none { color: var(--faint); }
  .lo-n.far { color: #d9b775; background: #221d13; box-shadow: inset 0 0 0 1px #4a3c22; }
  .lo-r.out .lo-n { color: var(--faint); text-decoration: line-through; }
  .lo-r.out .lo-n.far { background: none; box-shadow: none; }
  .lo-r.out .lo-who { color: var(--dim); }
  .lo-chip { display: inline-block; font-size: 9.5px; color: #d9b775; border: 1px solid #4a3c22; border-radius: 8px; padding: 0 5px;
    margin-left: 5px; vertical-align: 1px; }
  button.lo-btn { justify-self: end; padding: 3px 9px; font: inherit; font-size: 11.5px; border-radius: 3px; background: none;
    border: 1px solid var(--line); color: var(--dim); white-space: nowrap; cursor: pointer; }
  button.lo-btn:hover:not(:disabled) { color: var(--text); border-color: var(--dim); }
  button.lo-btn.back { color: #bcd0f5; border-color: #35507f; }
  button.lo-btn:disabled { opacity: .5; cursor: default; }
  button.lo-btn:focus-visible, button.lo-close:focus-visible, .lo-why input:focus-visible, button.lo-back:focus-visible,
    button.lo-extra:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  .lo-when { font-size: 11px; color: var(--faint); }
  .lo-changed { font-size: 11px; color: #d9b775; }
  .lo-why { display: flex; flex-direction: column; gap: 3px; font-size: 11px; color: var(--faint); margin: 2px 0; }
  .lo-why input { width: 100%; box-sizing: border-box; padding: 5px 8px; font: inherit; font-size: 12.5px; background: var(--bg); color: var(--text);
    border: 1px solid var(--line); border-radius: 3px; }
  .lo-note { margin: 0; font-size: 12.5px; color: var(--dim); overflow-wrap: anywhere; border-left: 2px solid var(--line); padding-left: 9px; }
  .lo-r.out .lo-note { opacity: .7; }
  .lo-legend { margin: 0; font-size: 11px; color: var(--faint); display: flex; align-items: center; gap: 6px; }
  .lo-legend .lo-n { display: inline-block; width: 22px; font-size: 11px; line-height: 18px; }
  .lo-err { margin: 0; font-size: 12px; color: var(--crit); }
  .lo-err:empty { display: none; }
  .lo-hint { margin: 0; font-size: 11.5px; color: var(--faint); }
  .lo-empty { margin: 0; color: var(--dim); font-size: 14px; }
  .lo-loading { margin: 0; color: var(--faint); font-size: 13px; }
  @media (prefers-reduced-motion: no-preference) {
    .lo-scrim { animation: lo-fade .14s ease-out; }
    .lo-dialog { animation: lo-rise .16s ease-out; }
    .lo-full { animation: lo-fade .12s ease-out; }
  }
  @media (prefers-reduced-motion: reduce) {
    #longlist-content .ll-card[data-entry] { transition: none; }
  }
  @keyframes lo-fade { from { opacity: 0; } }
  @keyframes lo-rise { from { opacity: 0; transform: translateY(8px); } }
  @media (max-width: 560px) {
    .lo-line { grid-template-columns: minmax(0, 1fr) repeat(5, 24px) 84px; }
    .lo-dialog { padding: 16px 14px 14px; }
  }

  /* Full screen, on a phone. */
  .lo-full { position: fixed; inset: 0; z-index: 55; background: var(--bg); display: flex; flex-direction: column; color: var(--text); font-family: var(--sans); }
  .lo-phone { display: flex; flex-direction: column; height: 100%; min-height: 0; }
  .lo-pbar { flex: none; display: flex; align-items: center; gap: 10px; padding: calc(8px + env(safe-area-inset-top, 0px)) 12px 8px;
    background: var(--surface); border-bottom: 1px solid var(--line); }
  button.lo-back { flex: none; background: none; border: 0; color: #bcd0f5; font: inherit; font-size: 15px; padding: 8px 4px; min-height: 40px; cursor: pointer; }
  .lo-pname { flex: 1; min-width: 0; font-family: var(--serif); font-weight: 500; font-size: 19px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .lo-pcount { flex: none; font-size: 12px; color: var(--dim); }
  .lo-pbody { flex: 1; min-height: 0; overflow-y: auto; padding: 12px 12px calc(24px + env(safe-area-inset-bottom, 0px));
    display: flex; flex-direction: column; gap: 10px; }
  .lo-ptiles { border: 1px solid var(--line); border-radius: 6px; padding: 10px; background: var(--surface); display: flex; flex-direction: column; gap: 8px; }
  .lo-ptiles .lo-was { margin: 0; }
  .lo-pm { border: 1px solid var(--line); border-radius: 6px; padding: 10px 11px; background: var(--surface); display: flex; flex-direction: column; gap: 7px; }
  .lo-pm.out { border-style: dashed; }
  .lo-pm-h { display: flex; align-items: center; gap: 8px; }
  .lo-pm-h .lo-who { font-weight: 600; font-size: 15px; flex: 1; }
  .lo-pm-g { display: grid; grid-template-columns: repeat(5, minmax(0, 1fr)); gap: 4px; }
  .lo-pm-g span { display: flex; flex-direction: column; align-items: center; font-size: 9.5px; letter-spacing: .06em; color: var(--faint);
    background: var(--bg); border: 1px solid var(--line-soft); border-radius: 3px; padding: 4px 0; }
  .lo-pm-g b { font-size: 16px; color: var(--text); letter-spacing: 0; font-variant-numeric: tabular-nums; }
  .lo-pm-g b.far { color: #d9b775; }
  .lo-pm.out .lo-pm-g b { color: var(--faint); text-decoration: line-through; }
  .lo-pm .lo-when, .lo-pm .lo-changed { font-size: 12px; }
  .lo-pm .lo-why input { font-size: 16px; padding: 8px 10px; }
  button.lo-btn.big { justify-self: stretch; width: 100%; min-height: 42px; font-size: 14px; border-radius: 5px; }
  button.lo-extra { width: 100%; padding: 13px 4px; background: none; border: 0; border-top: 1px solid var(--line); color: var(--text);
    font: inherit; font-size: 15px; text-align: left; cursor: pointer; }
  button.lo-extra.bad { color: var(--crit); }
`; }
