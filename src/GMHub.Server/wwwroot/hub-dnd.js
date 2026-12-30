// The DND list, on the Longlist — a browser-version addition (served as /hub/scripts/web-dnd.js).
//
// Players the franchise will not draft, each with the reason why. Marking someone DND on the
// longlist or at a tryout asks for the reason (askDndReason, called from hub-bridge.js) and
// puts them on the list. While someone is on it their longlist card is out of sight (kept,
// with every scout's ratings, and back once they are taken off), and scouts cannot find, add
// or rate them: to a scout they are a player outside their tiers. The server keeps all of
// that (see Dnd.cs); this file shows the list.
//
// The list is a choice of its own under Show on the Longlist, set apart below the usual ones.
// Picking it swaps the wall of cards for the DND players, the Sort choices for the list's own,
// and the rail's search for one that adds to the list. The hub's Longlist page is its own code
// and redraws itself whole, so on a computer this file adds the choice back after each redraw.
// On a phone the Longlist is the server's own page (hub-phone-lists.js), which draws the same
// list with drawDndList.

import { call, on } from "./bridge.js";
import { tierColor } from "./tier-colors.js";
// In the off season an elevated scout is sent no MMR, so their list then has no MMR order
// (see hub-access.js).
import { hidesMmr, mayOpen } from "./web-access.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const PHONE = window.matchMedia("(max-width: 760px)");

/** The list's orders, the same on a computer and a phone. */
export const DND_SORTS = [["new", "Newest first"], ["tier", "Tier"], ...(hidesMmr() ? [] : [["mmr", "MMR"]])];

// ---- the reason, asked when someone is marked DND ----

/**
 * Asks why a player is DND. Resolves to the reason, or null when cancelled.
 * `name` is the player's name, when the page that asked knows it.
 */
export function askDndReason({ name = null } = {}) {
  return new Promise((resolve) => {
    const scrim = document.createElement("div");
    scrim.className = "bd-scrim dnd-scrim";
    scrim.innerHTML = `
      <div class="bd-dialog" role="dialog" aria-modal="true" aria-labelledby="dnd-ask-title">
        <div class="bd-dialoghead"><h3 id="dnd-ask-title">Why is ${name ? esc(name) : "this player"} DND?</h3>
          <button class="bd-close" data-x aria-label="Close">×</button></div>
        <label class="bd-field"><span>Reason</span>
          <textarea data-reason rows="3" maxlength="500" placeholder="e.g. Toxic in tryout comms, left two scrims early"></textarea></label>
        <span class="dnd-hint">They leave the longlist and go under DND in its Show list. Scouts can no longer find or rate them.</span>
        <span class="dnd-err" data-err></span>
        <div class="dnd-foot"><button data-x>Cancel</button><button class="dnd-go" data-ok>Mark DND</button></div>
      </div>`;
    document.body.appendChild(scrim);
    const q = (s) => scrim.querySelector(s);
    const close = (value) => { scrim.remove(); document.removeEventListener("keydown", onKey, true); resolve(value); };
    const onKey = (e) => { if (e.key === "Escape") { e.stopPropagation(); close(null); } };
    document.addEventListener("keydown", onKey, true);
    scrim.addEventListener("click", (e) => { if (e.target === scrim || e.target.closest("[data-x]")) close(null); });
    const box = q("[data-reason]");
    box.focus();
    const ok = () => {
      const reason = box.value.trim();
      if (!reason) { q("[data-err]").textContent = "Say why they are DND."; box.focus(); return; }
      close(reason);
    };
    q("[data-ok]").addEventListener("click", ok);
    // Ctrl+Enter saves; a plain Enter is a new line in the reason.
    box.addEventListener("keydown", (e) => { if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); ok(); } });
  });
}

// ---- a short message at the foot of the screen, with Undo where there is one ----

let toastTimer = 0;
export function toast(message, undo) {
  document.querySelector(".dnd-toast")?.remove();
  const t = document.createElement("div");
  t.className = "dnd-toast";
  t.setAttribute("role", "status");
  t.innerHTML = `<span>${esc(message)}</span>${undo ? `<button type="button">Undo</button>` : ""}`;
  document.body.appendChild(t);
  if (undo) t.querySelector("button").addEventListener("click", async () => {
    t.remove();
    try { await undo(); } catch (err) { toast(err.message); }
  });
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.remove(), undo ? 8000 : 3500);
}

// ---- the list, as the server has it ----

let data = null;          // { franchise, players }
let loadFailed = null;
let refused = false;      // not the GM or an AGM: the list is not theirs to see
let loading = null;
let again = false;        // asked for again while a read was running
let wallFresh = false;    // the page that changed the list already has the longlist as it now is
let drawnSig = null;      // the list as last handed to the pages, to skip redrawing the same thing
let drawnIds = null;      // who was on it then, to tell when someone came or went
const watchers = new Set();

const sigOf = (players) => JSON.stringify(players ?? null);
const idsOf = (players) => (players ?? []).map((p) => p.id).sort((a, b) => a - b).join(",");

/** Who is on the list, or null before it has been read. */
export const dndPlayers = () => data?.players ?? null;
/** True when this person may not see the list. */
export const dndRefused = () => refused;
/**
 * Calls fn whenever the list has been read again and is different. fn gets { members }: true
 * when someone came onto it or went off it, so their longlist card left or came back.
 */
export function onDndChange(fn) { watchers.add(fn); return () => watchers.delete(fn); }

/**
 * Reads the list again, then tells every page that shows it. A read asked for while one is
 * running is made again once it ends, so a change made meanwhile is never missed.
 * `fresh`: the caller's own page already shows the longlist as it now is.
 */
export function refreshDnd({ fresh = false } = {}) {
  // Someone without the Longlist has no DND list either: the server would only refuse.
  if (!mayOpen("longlist")) { refused = true; return Promise.resolve(); }
  if (fresh) wallFresh = true;
  if (loading) { again = true; return loading; }
  loading = (async () => {
    try {
      const res = await fetch("/api/dnd", { cache: "no-store" });
      const body = await res.json().catch(() => ({}));
      if (res.status === 401) { window.location.replace("/"); return; }
      if (res.status === 403) { refused = true; data = null; return; }
      if (!res.ok) throw new Error(body.error ?? "The DND list could not be loaded.");
      data = body;
      loadFailed = null;
    } catch (err) {
      loadFailed = err.message;
    } finally {
      loading = null;
    }
    if (again) { again = false; return refreshDnd(); }
    const sig = sigOf(data?.players) + (loadFailed ?? "") + refused;
    if (sig === drawnSig) { wallFresh = false; return; }
    const ids = idsOf(data?.players);
    const members = drawnIds !== null && ids !== drawnIds && !wallFresh;
    drawnSig = sig;
    drawnIds = ids;
    wallFresh = false;
    for (const fn of watchers) { try { fn({ members }); } catch { /* one page's trouble is not another's */ } }
  })();
  return loading;
}

/** Makes what is drawn count as current, after this page changed one entry itself. */
function settle() { drawnSig = sigOf(data?.players) + (loadFailed ?? "") + refused; }

async function post(url, body) {
  const res = await fetch(url, {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify(body ?? {}),
  });
  const out = await res.json().catch(() => ({}));
  if (res.status === 401) { window.location.replace("/"); return new Promise(() => {}); }
  if (!res.ok) throw new Error(out.error ?? `The server said no (${res.status}).`);
  return out;
}

// After someone goes on or comes off the list, their longlist card leaves or comes back. The
// list is read again, and each page reads its longlist again when it sees who came or went.
const afterChange = () => refreshDnd();

/** Asks why, then adds a player to the list: one from the pool (rscId), or a typed name. */
export async function addToDnd({ rscId = null, name }) {
  if (!name) return false;
  const reason = await askDndReason({ name });
  if (reason == null) return false;
  try {
    const { player } = await post("/api/dnd", { rscId, name, reason });
    toast(`${player.name} is on the DND list.`, async () => {
      await post(`/api/dnd/${player.id}/remove`);
      toast(`${player.name} is off the DND list.`);
      await afterChange();
    });
    await afterChange();
    return true;
  } catch (err) {
    toast(err.message);
    return false;
  }
}

async function takeOff(id, button) {
  const p = data?.players.find((x) => x.id === id);
  if (!p) return;
  button.disabled = true;
  try {
    await post(`/api/dnd/${id}/remove`);
    toast(p.onLonglist ? `${p.name} is off the DND list and back on the longlist.` : `${p.name} is off the DND list.`, async () => {
      await post(`/api/dnd/${id}/restore`);
      toast(`${p.name} is back on the DND list.`);
      await afterChange();
    });
    await afterChange();
  } catch (err) {
    toast(err.message);
    button.disabled = false;
  }
}

const savingReason = new Set();

async function saveReason(box) {
  const id = Number(box.dataset.reason);
  const p = data?.players.find((x) => x.id === id);
  if (!p) return;
  const reason = box.value.trim();
  const card = box.closest(".dnd-card");
  const said = card?.querySelector("[data-saved]");
  const say = (text, cls) => { if (said) { said.textContent = text; said.className = `dnd-saved ${cls ?? ""}`; } };
  if (reason === p.reason) return;
  if (!reason) { box.value = p.reason; grow(box); say("A DND needs a reason, so the old one is kept.", "bad"); return; }
  savingReason.add(id);
  say("Saving…");
  try {
    const { player } = await post(`/api/dnd/${id}/reason`, { reason });
    Object.assign(p, player);
    settle();   // the read the save sets off then finds nothing new, and leaves the page alone
    say("Saved", "ok");
    const by = card?.querySelector(".dnd-by");
    if (by) by.innerHTML = fromLine(p);
  } catch (err) {
    say(err.message, "bad");
  } finally {
    savingReason.delete(id);
  }
}

// ---- drawing the list ----

const fmtMmr = (v) => (v == null ? "" : Math.round(v).toString());
const ET_DAY = new Intl.DateTimeFormat("en-GB", { timeZone: "America/New_York", day: "numeric", month: "short" });
const dayOf = (iso) => { const d = new Date(iso); return Number.isNaN(d.getTime()) ? "" : ET_DAY.format(d); };

function fromLine(p) {
  const where = p.from === "tryout" ? `At a tryout${p.fromDetail ? ` (${esc(p.fromDetail)})` : ""}`
    : p.from === "longlist" ? "From the longlist"
    : "Added to the DND list";
  const who = `${where} · ${esc(p.addedBy ?? "someone")}, ${esc(dayOf(p.addedAt))}`;
  return p.editedBy ? `${who} · reason edited by ${esc(p.editedBy)}, ${esc(dayOf(p.editedAt))}` : who;
}

function kept(p) {
  const n = p.scouts ?? 0;
  return n ? `${n} ${n === 1 ? "scout's" : "scouts'"} ratings kept` : "No ratings";
}

function sorted(players, sort) {
  const list = [...players];
  const byName = (a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: "base" });
  if (sort === "mmr") list.sort((a, b) => (b.mmr ?? -1) - (a.mmr ?? -1) || byName(a, b));
  // Top tier first (rank 0 is the highest), as everywhere else; no tier last.
  else if (sort === "tier") list.sort((a, b) => (a.tierRank ?? Infinity) - (b.tierRank ?? Infinity) || byName(a, b));
  return list;   // "new": as the server sends them, newest first
}

function card(p) {
  const c = p.tier ? tierColor(p.tier) : null;
  const side = p.tier || p.rscId ? esc(p.contractStatus ?? "") : "not in the player pool";
  return `
    <article class="dnd-card" data-id="${p.id}">
      <div class="dnd-top">
        <span class="dnd-name">${esc(p.name)}</span>
        ${p.tier ? `<span class="dnd-tier"${c ? ` style="color:${c}"` : ""}>${esc(p.tier)}</span>` : ""}
        ${p.mmr != null ? `<span class="dnd-mmr">${fmtMmr(p.mmr)}</span>` : ""}
        <span class="dnd-sp"></span>
        ${side ? `<span class="dnd-cs">${side}</span>` : ""}
      </div>
      <textarea class="dnd-reason" data-reason="${p.id}" rows="2" maxlength="500" aria-label="Why ${esc(p.name)} is DND">${esc(p.reason)}</textarea>
      <div class="dnd-by">${fromLine(p)}</div>
      <div class="dnd-row">
        <span class="dnd-kept">${kept(p)}</span>
        <span class="dnd-saved" data-saved></span>
        <span class="dnd-sp"></span>
        <button class="dnd-off" data-act="remove" data-id="${p.id}"
                title="${p.onLonglist ? "Take them off the DND list; their longlist card comes back with its ratings" : "Take them off the DND list"}">Take off DND</button>
      </div>
    </article>`;
}

// Reason boxes grow with what is in them.
function grow(box) { box.style.height = "auto"; box.style.height = `${box.scrollHeight + 2}px`; }

/** True while someone is typing in the list drawn in `el`, when it should not be redrawn. */
export function dndEditing(el) {
  const a = document.activeElement;
  return savingReason.size > 0 || Boolean(a && el?.contains(a) && a.matches("textarea, input"));
}

const wired = new WeakSet();
function wire(el) {
  if (wired.has(el)) return;
  wired.add(el);
  el.addEventListener("click", (e) => {
    const b = e.target.closest('[data-act="remove"]');
    if (b && el.contains(b)) takeOff(Number(b.dataset.id), b);
  });
  el.addEventListener("input", (e) => {
    if (!e.target.matches("textarea.dnd-reason")) return;
    grow(e.target);
    const said = e.target.closest(".dnd-card")?.querySelector("[data-saved]");
    if (said) { said.textContent = ""; said.className = "dnd-saved"; }
  });
  // A reason is saved when its box is left.
  el.addEventListener("focusout", (e) => {
    if (e.target.matches("textarea.dnd-reason")) saveReason(e.target);
  });
}

/**
 * Draws the list into `el`: a heading (not on a phone, whose page says it already) and a card
 * per player, with the reason editable in place and Take off DND.
 */
export function drawDndList(el, { sort = "new", phone = false } = {}) {
  if (!el) return;
  wire(el);
  if (refused) { el.innerHTML = `<p class="hint dnd-note">The DND list is for the GM and AGMs.</p>`; return; }
  if (!data) {
    el.innerHTML = loadFailed
      ? `<p class="hint error dnd-note">Could not load the DND list — ${esc(loadFailed)}</p>`
      : `<p class="hint dnd-note">loading…</p>`;
    if (!loadFailed) refreshDnd();
    return;
  }
  if (!data.franchise) { el.innerHTML = `<p class="hint dnd-note">Set your franchise in Settings to use the DND list.</p>`; return; }
  const n = data.players.length;
  el.innerHTML = `
    ${phone ? "" : `<header class="dnd-head"><h2>DND</h2>
      <span>${n} ${n === 1 ? "player" : "players"} the franchise will not draft. They are off the wall, and scouts can't find or rate them.</span></header>`}
    ${n ? `<div class="dnd-cards${phone ? " phone" : ""}">${sorted(data.players, sort).map(card).join("")}</div>`
      : `<p class="dnd-empty">Nobody is DND. Press DND on a longlist card, or use the search to add someone.</p>`}
    ${loadFailed ? `<p class="hint error dnd-note">Could not refresh — ${esc(loadFailed)}</p>` : ""}`;
  // Each box fits its reason before this returns, so a caller can put the scroll back.
  el.querySelectorAll("textarea.dnd-reason").forEach(grow);
  if (!el.isConnected || el.offsetParent === null) requestAnimationFrame(() => el.querySelectorAll("textarea.dnd-reason").forEach(grow));
}

// ---- the Longlist on a computer ----

const llView = document.getElementById("view-longlist");
const llHost = document.getElementById("longlist-content");
let dndMode = false;      // DND picked under Show
let dndSort = "new";
let results = [];
let resultsFor = "";      // the text those results are for
let wallStale = false;    // someone came or went while the list was shown: read the wall on leaving
let pointerDown = false;  // a click is under way; redrawing now would swallow it
let waiting = false;      // a redraw put off until typing or the click is over

const rail = () => llHost.querySelector(".ll-rail");
const railBlock = (sel) => [...(rail()?.children ?? [])].find((d) => d.tagName === "DIV" && d.querySelector(sel));
const longlistShown = () => !PHONE.matches && llView.classList.contains("active");

function reloadWall() {
  import("./longlist.js").then((m) => m.loadLonglistView()).catch(() => {});
}

/** Puts the DND choice under Show and, while it is picked, the list in place of the wall. */
function decorate({ list = true } = {}) {
  const r = rail();
  const main = llHost.querySelector(".ll-main");
  if (!r || !main || refused) return;
  const show = railBlock("[data-filter]");
  const opts = show?.querySelector(".ll-opts");
  if (!opts) return;

  // The choice itself is changed in place, so a click or keyboard focus on it survives.
  let button = opts.querySelector("[data-dnd-show]");
  if (!button) {
    const apart = document.createElement("div");
    apart.className = "dnd-apart";
    apart.innerHTML = `<button class="ll-opt dnd-opt" data-dnd-show title="Players the franchise will not draft, with why">DND <b></b></button>`;
    opts.appendChild(apart);
    button = apart.firstElementChild;
  }
  button.classList.toggle("on", dndMode);
  button.setAttribute("aria-pressed", String(dndMode));
  const n = data?.players?.length;
  button.querySelector("b").textContent = n == null ? "" : String(n);
  if (data == null && !loadFailed && !loading) refreshDnd();
  if (!dndMode) return;

  // The hub's own choices stay, but none of them is the one shown.
  opts.querySelectorAll("button[data-filter].on").forEach((b) => b.classList.remove("on"));

  const sortOpts = railBlock("[data-sort], [data-dnd-sort]")?.querySelector(".ll-opts");
  if (sortOpts && !sortOpts.querySelector("[data-dnd-sort]")) {
    sortOpts.innerHTML = DND_SORTS.map(([k, l]) => `<button class="ll-opt" data-dnd-sort="${k}">${l}</button>`).join("");
  }
  sortOpts?.querySelectorAll("[data-dnd-sort]").forEach((b) => b.classList.toggle("on", b.dataset.dndSort === dndSort));
  const scores = railBlock("[data-adjusted]");
  if (scores) scores.hidden = true;
  // The find box narrows the wall of cards, which is not on screen while the list is.
  const findBox = railBlock("#ll-find");
  if (findBox) findBox.hidden = true;

  // The search at the top adds to the list instead of the longlist.
  const add = r.querySelector(".ll-add");
  if (add && !add.querySelector("[data-dnd-q]")) {
    add.innerHTML = `<input type="text" class="ll-qin dnd-qin" data-dnd-q placeholder="add a player to DND…"
      autocomplete="off" spellcheck="false" aria-label="Find a player to add to the DND list" />
      <div class="ll-results" data-dnd-results hidden></div>`;
  }

  if (!list) return;
  if (dndEditing(main) || pointerDown) { waiting = true; return; }
  // Where the reader was in a long list is kept across the redraw.
  const at = main.scrollTop;
  drawDndList(main, { sort: dndSort });
  main.scrollTop = at;
}

function showResults() {
  const panel = llHost.querySelector("[data-dnd-results]");
  if (!panel) return;
  const on = new Set((data?.players ?? []).map((p) => p.rscId).filter(Boolean));
  panel.hidden = results.length === 0;
  panel.innerHTML = results.map((r, i) => `
    <button class="ll-result" data-pick="${i}" ${on.has(r.rscId) ? "disabled" : ""}>
      <span class="nm">${esc(r.playerName)}</span>
      <span class="tr">${on.has(r.rscId) ? "on the list" : `${esc(r.tier ?? "—")}${r.mmr != null ? ` · ${fmtMmr(r.mmr)}` : ""}`}</span>
    </button>`).join("");
}

let searchSeq = 0;
async function search(box) {
  const text = box.value.trim();
  const mine = ++searchSeq;
  if (text.length < 2) { results = []; resultsFor = text; showResults(); return; }
  let found = [];
  // The pool search the longlist and tryouts use — one definition of "find a player".
  try { ({ results: found = [] } = await call("tryout.search", { query: text })); } catch { found = []; }
  if (mine !== searchSeq) return;   // a slower answer for older text must not win
  results = found;
  resultsFor = text;
  showResults();
}

function pickAndAdd(r) {
  results = [];
  showResults();
  const box = llHost.querySelector("[data-dnd-q]");
  addToDnd(r).then((added) => { if (added && box) box.value = ""; });
}

if (llView && llHost) {
  const style = document.createElement("style");
  style.textContent = css();
  document.head.appendChild(style);

  // The hub redraws the whole Longlist after every change; the DND choice goes back in each time.
  new MutationObserver(() => decorate()).observe(llHost, { childList: true });

  // Any of the hub's own Show or Sort choices leaves the list, and the hub then redraws its
  // wall. Heard on the way down, before the hub's own button hears it and redraws. If someone
  // came or went while the list was up, the wall is read again once the hub has drawn it.
  llHost.addEventListener("click", (e) => {
    if (!e.target.closest("[data-filter], [data-sort]")) return;
    const leaving = dndMode;
    dndMode = false;
    if (leaving && wallStale) { wallStale = false; setTimeout(reloadWall, 0); }
  }, true);
  llHost.addEventListener("click", (e) => {
    if (e.target.closest("[data-dnd-show]")) {
      if (!dndMode) { dndMode = true; results = []; decorate(); llHost.querySelector(".ll-main")?.scrollTo(0, 0); }
      return;
    }
    const s = e.target.closest("[data-dnd-sort]");
    if (s) { dndSort = s.dataset.dndSort; decorate(); return; }
    const hit = e.target.closest("[data-pick]");
    if (hit && !hit.disabled) {
      const r = results[Number(hit.dataset.pick)];
      if (r) pickAndAdd({ rscId: r.rscId ?? null, name: r.playerName });
    }
  });
  llHost.addEventListener("input", (e) => { if (e.target.matches("[data-dnd-q]")) search(e.target); });
  llHost.addEventListener("keydown", async (e) => {
    if (!e.target.matches("[data-dnd-q]")) return;
    if (e.key === "Escape") { results = []; showResults(); }
    // Enter takes the only match, or what was typed, for someone not in the pool yet. Matches
    // still being looked up for what is in the box now are waited for first.
    if (e.key === "Enter" && e.target.value.trim()) {
      const box = e.target, text = box.value.trim();
      if (resultsFor !== text) await search(box);
      if (box.value.trim() !== text) return;   // typed on meanwhile
      const one = results.length === 1 ? results[0] : results.find((r) => r.playerName.toLowerCase() === text.toLowerCase());
      if (one && (data?.players ?? []).some((p) => p.rscId && p.rscId === one.rscId)) return;
      pickAndAdd(one ? { rscId: one.rscId ?? null, name: one.playerName } : { rscId: null, name: text });
    }
  });

  // The list was read again and is different. Someone came or went: on the wall that is
  // their card, so the wall is read again now, or on leaving the list if it is up. A redraw
  // waits while a reason is typed or a click is half done.
  onDndChange(({ members }) => {
    if (members && longlistShown()) { if (dndMode) wallStale = true; else reloadWall(); }
    decorate();
  });
  const catchUp = () => setTimeout(() => {
    if (waiting && !pointerDown && !dndEditing(llHost.querySelector(".ll-main"))) { waiting = false; decorate(); }
  }, 60);
  llHost.addEventListener("focusout", catchUp);
  llHost.addEventListener("pointerdown", () => { pointerDown = true; });
  document.addEventListener("pointerup", () => { if (pointerDown) { pointerDown = false; catchUp(); } }, true);
  document.addEventListener("pointercancel", () => { if (pointerDown) { pointerDown = false; catchUp(); } }, true);

  // Read afresh each time the Longlist is opened, and whenever it changes elsewhere.
  new MutationObserver(() => { if (llView.classList.contains("active")) refreshDnd(); })
    .observe(llView, { attributes: true, attributeFilter: ["class"] });
  setTimeout(() => {
    const reread = () => { if (llView.classList.contains("active")) refreshDnd(); else drawnSig = null; };
    on("dnd.saved", reread);
    on("sync.finished", reread);
  }, 0);
}

function css() { return `
  /* The DND choice, set apart under Show. It is ordered last outright, so it stays at the foot even if the tier pills are moved down with a CSS order. */
  .dnd-apart { order: 2; flex: 0 0 100%; margin-top: 8px; padding-top: 8px; border-top: 1px dashed var(--line); display: flex; flex-direction: column; }
  button.ll-opt.dnd-opt { display: flex; align-items: center; gap: 8px; color: var(--crit); border-color: transparent; background: transparent; }
  button.ll-opt.dnd-opt:hover:not(:disabled) { color: var(--crit); background: var(--crit-bg); border-color: transparent; }
  button.ll-opt.dnd-opt b { display: inline-flex; align-items: center; height: 18px; margin-left: auto; padding: 0 6px; font-size: .62rem; font-weight: 650; letter-spacing: .02em;
    border-radius: 6px; background: var(--crit-bg); border: 1px solid var(--crit-ln); color: var(--crit); font-variant-numeric: tabular-nums; line-height: 1; }
  button.ll-opt.dnd-opt b:empty { display: none; }
  button.ll-opt.dnd-opt.on { background: var(--crit-bg); color: var(--crit); border-color: var(--crit-ln); box-shadow: none; }
  button.ll-opt.dnd-opt.on::before { background: var(--crit); box-shadow: 0 0 12px color-mix(in srgb, var(--crit) 60%, transparent); }
  .ll-qin.dnd-qin { border-color: var(--crit-ln); }
  .ll-qin.dnd-qin:focus { border-color: var(--crit-ln); box-shadow: 0 0 0 3px var(--crit-bg); }
  /* The rail is narrow, so the results fit inside it: the name, then tier and MMR. */
  .ll-results[data-dnd-results] { width: auto; right: 0; }
  .ll-results[data-dnd-results] button.ll-result { grid-template-columns: minmax(0, 1fr) auto; }
  .ll-results[data-dnd-results] .tr { text-align: right; white-space: nowrap; font-variant-numeric: tabular-nums; }
  .ll-result[disabled] { opacity: .55; cursor: default; }

  /* The list, in place of the wall. */
  .dnd-note { margin: 0; }
  .dnd-head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 10px; padding-bottom: 12px; margin-bottom: 14px; border-bottom: 1px solid var(--line); }
  .dnd-head h2 { margin: 0; font-size: 1.05rem; font-weight: 650; letter-spacing: -.03em; color: var(--text); }
  .dnd-head span { font-size: .84rem; color: var(--dim); }
  .dnd-cards { display: grid; grid-template-columns: repeat(auto-fill, minmax(272px, 1fr)); gap: 12px; align-items: start; }
  .dnd-cards.phone { grid-template-columns: minmax(0, 1fr); gap: 10px; }
  .dnd-card { position: relative; border: 1px solid var(--line); border-left: 3px solid var(--crit); border-radius: var(--radius); padding: 14px;
    background: linear-gradient(150deg, rgba(var(--tint), .017), transparent 48%), var(--surface); display: flex; flex-direction: column; gap: 10px; min-width: 0; }
  .dnd-top, .dnd-row { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
  .dnd-sp { flex: 1; }
  .dnd-name { font-size: .92rem; font-weight: 650; letter-spacing: -.02em; color: var(--text); min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .dnd-tier { display: inline-flex; align-items: center; height: 18px; padding: 0 6px; border-radius: 6px; font-size: .62rem; font-weight: 650; letter-spacing: .02em; line-height: 1;
    border: 1px solid color-mix(in srgb, currentColor 38%, transparent); background: color-mix(in srgb, currentColor 11%, transparent); }
  .dnd-mmr { font-size: .8rem; font-weight: 700; color: var(--text-2); font-variant-numeric: tabular-nums; }
  .dnd-cs, .dnd-by, .dnd-kept { font-size: .72rem; color: var(--faint); }
  .dnd-cs { font-size: .74rem; }
  .dnd-kept { font-size: .74rem; }
  textarea.dnd-reason { display: block; width: 100%; box-sizing: border-box; resize: none; overflow: hidden; font: inherit; font-size: .84rem;
    line-height: 1.45; color: var(--text-2); background: var(--field); border: 1px solid var(--line-strong); border-radius: 10px; padding: 7px 11px; min-height: 56px;
    transition: border-color .15s; }
  textarea.dnd-reason:hover { border-color: rgba(var(--tint), .16); }
  textarea.dnd-reason:focus { outline: none; border-color: var(--accent-ln); box-shadow: 0 0 0 3px var(--accent-bg); background: var(--field); }
  .dnd-saved { font-size: .72rem; color: var(--faint); }
  .dnd-saved.ok { color: var(--ok); }
  .dnd-saved.bad { color: var(--crit); }
  button.dnd-off { display: inline-flex; align-items: center; height: 30px; padding: 0 10px; font-size: .76rem; font-weight: 550; border-radius: 8px;
    border: 1px solid var(--line-strong); background: rgba(var(--tint), .04); color: var(--text-2); white-space: nowrap; cursor: pointer; }
  button.dnd-off:hover:not(:disabled) { color: var(--text); border-color: rgba(var(--tint), .16); background: rgba(var(--tint), .08); }
  .dnd-empty { margin: 0; padding: 48px 20px; color: var(--dim); font-size: .86rem; text-align: center; }

  /* The reason question (from the longlist or a tryout). */
  .dnd-scrim { z-index: 60; background: rgba(4, 6, 8, .72); backdrop-filter: blur(6px); padding: 20px; }
  /* A near-black scrim reads as a black sheet over a light page, so light dims it gently instead. */
  :root[data-theme="light"] .dnd-scrim { background: rgba(16, 24, 32, .32); }
  .dnd-scrim .bd-dialog { max-width: 520px; padding: 0; gap: 0; border: 1px solid var(--line-strong); border-radius: 16px; overflow: hidden;
    background: linear-gradient(150deg, rgba(var(--tint), .02), transparent 48%), var(--surface); box-shadow: var(--shadow-pop); }
  /* The shared head runs edge to edge with negative margins meant for a padded dialog; this one has no side padding, so they are undone. */
  .dnd-scrim .bd-dialoghead { margin: 0; align-items: center; gap: 12px; padding: 16px 20px; border-bottom: 1px solid var(--line); }
  .dnd-scrim .bd-dialoghead h3 { margin: 0; flex: 1; min-width: 0; font-size: 1rem; font-weight: 650; letter-spacing: -.03em; }
  .dnd-scrim .bd-dialoghead .bd-close { width: 35px; height: 35px; display: grid; place-items: center; margin-left: auto; padding: 0; font-size: 18px; line-height: 1;
    border: 1px solid transparent; border-radius: 9px; background: transparent; color: var(--dim); }
  .dnd-scrim .bd-dialoghead .bd-close:hover { color: var(--text); border-color: var(--line); background: rgba(var(--tint), .035); }
  .dnd-scrim .bd-field { gap: 5px; padding: 18px 20px 0; }
  .dnd-scrim .bd-field > span { font-size: .76rem; font-weight: 600; letter-spacing: 0; text-transform: none; color: var(--dim); }
  .dnd-scrim textarea { box-sizing: border-box; min-height: 72px; padding: 7px 11px; font-size: .84rem; line-height: 1.45; border-radius: 10px;
    border: 1px solid var(--line-strong); background: var(--field); color: var(--text-2); }
  .dnd-hint { padding: 8px 20px 0; font-size: .74rem; color: var(--faint); line-height: 1.45; }
  .dnd-err { padding: 6px 20px 0; font-size: .76rem; color: var(--crit); }
  .dnd-err:empty { display: none; }
  .dnd-foot { display: flex; justify-content: flex-end; gap: 8px; margin-top: 18px; padding: 14px 20px; border-top: 1px solid var(--line); }
  .dnd-foot button { display: inline-flex; align-items: center; justify-content: center; height: 36px; padding: 0 14px; font-size: .82rem; font-weight: 550;
    border: 1px solid var(--line-strong); border-radius: 10px; background: rgba(var(--tint), .04); color: var(--text-2); white-space: nowrap; }
  .dnd-foot button:hover:not(:disabled) { background: rgba(var(--tint), .08); border-color: rgba(var(--tint), .16); color: var(--text); }
  .dnd-foot button.dnd-go { color: var(--crit); border-color: var(--crit-ln); background: var(--crit-bg); font-weight: 600; }
  .dnd-foot button.dnd-go:hover:not(:disabled) { background: color-mix(in srgb, var(--crit) 20%, transparent); border-color: var(--crit-ln); color: #ffb9b9; }
  /* The pale pink hover text would vanish on white, so light deepens the red instead. */
  :root[data-theme="light"] .dnd-foot button.dnd-go:hover:not(:disabled) { background: color-mix(in srgb, var(--crit) 14%, transparent); color: #a3302b; }

  .dnd-toast { position: fixed; left: 50%; bottom: 24px; transform: translateX(-50%); z-index: 70; background: var(--raised); border: 1px solid var(--line-strong);
    color: var(--text-2); border-radius: 12px; padding: 11px 14px; font-family: var(--font); font-size: .8rem; line-height: 1.4; display: flex; gap: 14px; align-items: center;
    box-shadow: var(--shadow-pop); max-width: calc(100% - 24px); }
  .dnd-toast button { background: none; border: 0; color: var(--accent); font: inherit; font-weight: 650; cursor: pointer; padding: 0; border-radius: 0; }
  .dnd-toast button:hover:not(:disabled) { background: none; border-color: transparent; color: var(--accent-soft); text-decoration: underline; text-underline-offset: 2px; }

  @media (max-width: 760px) {
    .dnd-card { padding: 12px 12px 12px 13px; gap: 8px; }
    .dnd-name { font-size: 1rem; }
    textarea.dnd-reason, .dnd-scrim textarea { font-size: 16px; min-height: 44px; }
    button.dnd-off { height: 34px; }
    .dnd-scrim { padding: 0; align-items: flex-end; }
    /* The reason box takes the cursor as the sheet opens, so the keyboard is up at once and the sheet has half
       a screen. It scrolls (the desktop's clipped corners stopped it), the box cannot be dragged taller, and
       Cancel and Mark DND stay at the foot of what can be seen. */
    .dnd-scrim .bd-dialog { max-width: none; border-radius: 16px 16px 0 0; border-bottom: 0; overflow: hidden auto; max-height: min(100dvh, var(--vv-h, 100dvh)); }
    .dnd-scrim textarea { resize: none; }
    .dnd-foot { position: sticky; bottom: 0; z-index: 1; background: var(--surface); padding-bottom: calc(14px + env(safe-area-inset-bottom, 0px)); }
    .dnd-scrim .bd-dialoghead { position: sticky; top: 0; z-index: 1; background: var(--surface); }
    /* A thumb needs a 44px target. The head's top and bottom padding shrink to suit, so the sheet's top stays about as tall and the x still lines up with the body's edge. */
    .dnd-scrim .bd-dialoghead { padding: 12px 20px; }
    .dnd-scrim .bd-dialoghead .bd-close { width: 44px; height: 44px; }
    .dnd-foot button { height: 44px; padding: 0 16px; }
    .dnd-toast { bottom: calc(20px + env(safe-area-inset-bottom)); }
  }
`; }
