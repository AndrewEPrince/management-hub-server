// The Roster Planner and the Longlist on a phone — a browser-version addition.
//
// On a computer both are wide: the planner is a rail of teams beside one team's roster,
// shortlist and queue; the longlist is a wall of cards beside its filters. Neither folds
// into one column, so below a phone's width each gets a page of its own here, drawn in an
// element beside the hub's, which is hidden. They ask the server for the same things the
// hub's pages ask for, by the same names, so there is one set of answers and one set of rules.
//
// One card serves both pages, in the order the GM asked for: name, MMR and the button; then
// the round and the flags; then the scouts' ratings; then what each scout wrote.

// The planner's tab and the longlist's Show and Sort are kept through a reload (see hub-stay.js).
import { keep, kept } from "./web-stay.js";
// The scouting sheet's sliders: moved only by their circle (the scouts' page has the same ones).
import { RatingSlider } from "./web-slider.js";
// A sheet's grab bar pulls it down to close it (the same for every sheet, so it lives apart).
import { pullToClose } from "./web-sheets.js";
// In the off season an elevated scout is shown no MMR and no cap, and nothing in their place
// (see hub-access.js).
import { ELEVATED, hidesMmr } from "./web-access.js";

const PHONE = window.matchMedia("(max-width: 760px)");
const SLOTS = 4;   // the hub's PLANNED_SLOTS
const FLAGS = [["draft", "Draft"], ["sign", "Sign"], ["dnd", "DND"]];

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const fmt = (v, d = 0) => (v == null ? "–" : Number(v).toFixed(d));
const num = (v) => (v == null ? "–" : Math.round(v).toLocaleString("en-US"));
let call = null;   // the hub's own way of asking the server, fetched when first needed
let dnd = null;    // the DND list (hub-dnd.js), a choice under Show on the longlist
let scoutRatings = null;   // every scout's rating of a longlist player (hub-ratings.js), opened from a card
let assign = null;   // "Assign scout": give a longlist player to scouts (hub-assign.js), from a card

/** A page of this file's, mounted beside the hub's own inside one of its views. */
function mount(viewId, hubId, cls) {
  const view = document.getElementById(viewId);
  if (!view || view.querySelector(`.${cls}`)) return null;
  const root = document.createElement("div");
  root.className = `ph-page ${cls}`;
  root.hidden = true;
  view.append(root);
  const hub = document.getElementById(hubId);
  const active = () => PHONE.matches && view.classList.contains("active");
  return { view, root, hub, active };
}

// ---- the shared card ----

// The scores as tiles, one per scouting criterion. The criteria ({ key, label, short }) are the
// GM's own (Settings > Scouting) and come in the same reply as the scores, in the same order;
// their names are typed by the GM, so they are escaped. Up to six sit in one row, and more
// than that go in two even rows.
function ratings(scores, criteria) {
  if (!criteria?.length || !scores?.some((v) => v != null)) return "";
  const cols = criteria.length <= 6 ? criteria.length : Math.ceil(criteria.length / 2);
  return `<div class="ph-rt" style="--ph-cols:${cols}">${criteria.map((c, i) => {
    const v = scores[i];
    return `<div class="${v == null ? "unset" : v >= 8 ? "hi" : v < 6 ? "lo" : ""}" title="${esc(c.label)}">${v == null ? "–" : fmt(v, 1)}<small>${esc(c.short)}</small></div>`;
  }).join("")}</div>`;
}

// A note from a rating the GM or an AGM left out says so, and is shown fainter.
const comments = (notes) => (!notes?.length ? "" : `<div class="ph-cm">${notes.map((n) =>
  `<span class="${n.leftOut ? "out" : ""}"><b>${esc(n.scout)}</b>${n.leftOut ? ` <i>(left out)</i>` : ""} ${esc(n.note)}</span>`).join("")}</div>`);

/**
 * A pressed-and-held bottom panel. One at a time; tapping outside closes it. A sheet with
 * something to save hands whenClosed a function: it is run once however the sheet goes —
 * its own button, a tap outside, or another sheet opening in its place.
 */
function sheet(html, wire) {
  document.querySelector(".ph-scrim")?.phClose?.();
  document.querySelector(".ph-scrim")?.remove();
  const scrim = document.createElement("div");
  scrim.className = "ph-scrim";
  // The grip stays at the top of the sheet however far its content is scrolled: the bar to
  // pull the sheet down by, and a ✕ for anyone who does not think to pull.
  scrim.innerHTML = `<div class="ph-sheet" role="dialog"><div class="ph-grip"><span class="ph-bar"></span><button type="button" class="ph-x" aria-label="Close">✕</button></div>${html}</div>`;
  document.body.append(scrim);
  const panel = scrim.firstElementChild;
  const closing = [];
  let open = true;

  // The on-screen keyboard covers the bottom of the screen without making the page shorter,
  // and a sheet sits at the bottom. So the sheet is kept inside the part of the screen that
  // can be seen, and a box that takes the cursor is scrolled to where it shows.
  const vv = window.visualViewport;
  const fit = () => {
    const whole = Math.abs(vv.scale - 1) < 0.01;   // pinched in to read: left as it lies
    scrim.style.top = whole ? `${vv.offsetTop}px` : "";
    scrim.style.height = whole ? `${vv.height}px` : "";
    scrim.style.bottom = whole ? "auto" : "";
  };
  if (vv) { vv.addEventListener("resize", fit); vv.addEventListener("scroll", fit); fit(); }
  panel.addEventListener("focusin", (e) => {
    if (!e.target.matches?.("textarea, input")) return;
    setTimeout(() => { if (open && document.activeElement === e.target) e.target.scrollIntoView({ block: "center" }); }, 250);
  });

  const close = () => {
    if (!open) return;
    open = false;
    if (vv) { vv.removeEventListener("resize", fit); vv.removeEventListener("scroll", fit); }
    scrim.remove();
    for (const fn of closing) { try { fn(); } catch (err) { console.error(err); } }
  };
  scrim.phClose = close;
  // Closed by a tap that began outside the sheet as well as ended there: a slider dragged off
  // the sheet and let go over the dimmed part is not a tap outside.
  let outside = false;
  scrim.addEventListener("pointerdown", (e) => { outside = e.target === scrim; });
  scrim.addEventListener("click", (e) => { if (e.target === scrim && outside) close(); });
  // The ✕ and a pull on the bar go the same way out as a tap outside, so what a sheet saves
  // as it closes is saved whichever is used.
  const grip = panel.querySelector(".ph-grip");
  grip.querySelector(".ph-x").addEventListener("click", close);
  pullToClose(panel, grip, close);
  wire?.(panel, close, (fn) => closing.push(fn));
  return close;
}

// ---- the scouting sheet ----

/** A criterion as the server sends it ({ key, label, short }), and what to call it. */
function category(c, i) {
  const key = typeof c === "string" ? c : c?.key;
  return { key, label: (typeof c === "object" && c?.label) || key || `Rating ${i + 1}` };
}

// The scouting sheet that is open, if one is: which player's, and how it was opened, so it can
// be opened again with new rows when the GM changes the criteria under it.
let scouting = null;

/**
 * Your own ratings and note for one longlist player, as a bottom sheet. Opened from a
 * longlist card and, on a phone, from a tryout card's Scout button (scoutOnPhone).
 *
 * criteria are the scouting criteria as the server sent them with the entry, in the order of
 * its myRatings; there is a row for each, however many there are. say tells the page behind
 * of a refusal; done is run once the sheet has gone and what was typed has been saved.
 */
function scoutSheet(e, { criteria, say, done, typed, said }) {
  if (!e) return;
  const cats = (criteria ?? []).map(category);
  const mine = cats.map((_, i) => e.myRatings?.[i] ?? null);
  const me = { entryId: e.entryId, say, done };
  // A slider per category, as the scouts have on their phones. A slider always sits
  // somewhere, so one that has not been rated is greyed and shows a dash until it is
  // touched — otherwise "not rated" would look like a 5. Each can be undone. Only a slider's
  // circle moves it (web-slider.js): a finger anywhere else, its line included, scrolls the sheet.
  const rows = cats.map(({ key, label }, i) => { const v = mine[i]; return `<div class="ph-slide">
    <div class="ph-row"><span>${esc(label)}</span><span class="ph-sp"></span>
      <button class="ph-undo" data-undo="${esc(key)}" ${v == null ? "hidden" : ""} aria-label="Undo the ${esc(label)} rating">undo</button>
      <output data-out="${esc(key)}" class="${v == null ? "unset" : ""}">${v ?? "–"}</output></div>
    <rating-slider min="1" max="10" value="${v ?? ""}" data-slide="${esc(key)}" label="${esc(label)}, 1 to 10"></rating-slider>
    <div class="ph-ticks"><span>1</span><span>10</span></div></div>`; }).join("");
  // The ratings scroll in a part of their own, between the name and the notes: the notes box
  // and Done stay on screen however many criteria there are and however short the phone is.
  // (As one long sheet they were under the fold on a small phone, and the only way to them
  // was to scroll past every slider.)
  sheet(`<div class="ph-row"><span class="ph-nm big">Scout ${esc(e.playerName)}</span></div>
    <div id="ph-rates" tabindex="-1"><p class="ph-dim">Your own ratings, 1 to 10.</p>${rows}</div>
    <textarea id="ph-mynote" data-entry="${e.entryId}" rows="3" maxlength="4000" placeholder="your notes…" aria-label="Your notes on ${esc(e.playerName)}">${esc(typed ?? e.myNote ?? "")}</textarea>
    <p class="ph-hint ph-said" role="status">${esc(said ?? "")}</p>
    <button class="ph-act go" data-a="done">Done</button>`, (panel, close, whenClosed) => {
    panel.classList.add("ph-scout");
    // Ratings under the fold are shown to be there by a fade at the foot of the list.
    const rates = panel.querySelector("#ph-rates");
    const more = () => rates.classList.toggle("more", rates.scrollHeight - rates.scrollTop - rates.clientHeight > 4);
    rates.addEventListener("scroll", more, { passive: true });
    new ResizeObserver(more).observe(rates);
    const at = (key) => cats.findIndex((c) => c.key === key);
    const by = (attr, key) => [...panel.querySelectorAll(`[${attr}]`)].find((x) => x.getAttribute(attr) === key);
    // A refusal is said in the sheet, where it is seen, and to the page behind it.
    const refused = (err) => { panel.querySelector(".ph-said").textContent = err.message; say?.(err.message); };
    // Saves follow one another, so an undo sent straight after a rating cannot arrive first.
    let queue = Promise.resolve();
    const save = (i) => {
      const value = mine[i];
      queue = queue.then(() => call("longlist.setRating", { entryId: e.entryId, category: cats[i].key, value })).catch(refused);
      return queue;
    };
    const show = (i) => {
      const key = cats[i].key, out = by("data-out", key), v = mine[i];
      const slider = by("data-slide", key);
      if (slider.value !== v) slider.value = v;
      out.classList.toggle("unset", v == null);
      out.textContent = v ?? "–";
      by("data-undo", key).hidden = v == null;
    };
    // The number follows the circle while it moves; it is saved when the finger lifts. A
    // press and release on an untouched circle gives the value it rests on.
    panel.addEventListener("input", (ev) => {
      const i = at(ev.target.dataset?.slide);
      if (i < 0) return;
      mine[i] = ev.target.value;
      show(i);
    });
    panel.addEventListener("change", (ev) => {
      const i = at(ev.target.dataset?.slide);
      if (i < 0) return;
      mine[i] = ev.target.value;
      show(i);
      save(i);
    });

    // The note is saved when its box is left and when the sheet goes, however it goes: a tap
    // outside the sheet used to close it and throw away what had been typed.
    const box = panel.querySelector("#ph-mynote");
    // (A sheet opened again over what was being typed cannot know what the one before it
    // saved as it closed, so it saves the note once whatever it holds.)
    let saved = typed == null ? e.myNote ?? "" : null;
    const saveNote = () => {
      const note = box.value;
      if (saved != null && note.trim() === saved.trim()) return queue;
      saved = note;
      queue = queue.then(() => call("longlist.setNote", { entryId: e.entryId, note })).catch(refused);
      return queue;
    };
    box.addEventListener("blur", saveNote);
    scouting = me;
    me.typed = () => box.value;
    whenClosed(async () => { await saveNote(); if (scouting === me) scouting = null; await done?.(); });

    panel.addEventListener("click", (ev) => {
      const undo = ev.target.closest("button[data-undo]");
      if (undo) {
        const i = at(undo.dataset.undo);
        if (i < 0) return;
        mine[i] = null;
        show(i);
        save(i);
        return;
      }
      if (ev.target.closest('button[data-a="done"]')) close();
    });
  });
}

/**
 * Opens the scouting sheet for one player from another page — a tryout card's Scout button,
 * on a phone. The player has to be on the longlist already (the tryout puts them there
 * first). Says whether it opened.
 */
export async function scoutOnPhone({ rscId, playerName }) {
  call ??= (await import("./bridge.js")).call;
  const state = await call("longlist.get");
  // The same match as the computer's overlay makes (scoutPlayer in hub-longlist.js).
  const name = (playerName ?? "").trim().toLowerCase();
  const e = state.entries.find((x) => (rscId ? x.rscId === rscId : !x.rscId && x.playerName.trim().toLowerCase() === name))
    ?? state.entries.find((x) => x.playerName.trim().toLowerCase() === name);
  if (!e) return false;
  scoutSheet(e, { criteria: state.criteria });
  return true;
}

// The GM changed the scouting criteria (Settings > Scouting) while a scouting sheet is open: its
// rows are the old ones, and a rating made on one that has gone would be refused. The sheet is
// opened again on the same player with the new rows and what was typed in the note. A circle
// being dragged is let go first.
async function scoutingCriteriaChanged() {
  const was = scouting;
  if (!was || !call) return;
  if (RatingSlider.dragging) { setTimeout(scoutingCriteriaChanged, 400); return; }
  let state;
  try { state = await call("longlist.get"); } catch { return; }
  if (scouting !== was) return;
  const e = state.entries.find((x) => x.entryId === was.entryId);
  if (!e) return;
  // Someone in the middle of the note stays in it, at the same place, with the keyboard up.
  const box = document.activeElement?.id === "ph-mynote" ? document.activeElement : null;
  const caret = box ? [box.selectionStart, box.selectionEnd] : null;
  scoutSheet(e, {
    criteria: state.criteria, say: was.say, done: was.done, typed: was.typed?.(),
    said: "The GM changed the scouting criteria. These are the new ones.",
  });
  if (caret) {
    const again = document.getElementById("ph-mynote");
    again?.focus({ preventScroll: true });
    try { again?.setSelectionRange(caret[0], caret[1]); } catch { /* the note is shorter now */ }
  }
}
window.addEventListener("gmhub:criteria", scoutingCriteriaChanged);

// ============================ Roster Planner ============================

function planner() {
  const page = mount("view-roster", "roster-content", "ph-planner");
  if (!page) return;
  const { root } = page;
  let tiers = [], tierId = null, data = null, tab = "shortlist", flash = "", loading = false;
  // The tab that was open before a reload. (The tier is the server's to remember.)
  if (["roster", "shortlist", "unplaced"].includes(kept("ph-planner"))) tab = kept("ph-planner");

  const tier = () => tiers.find((t) => t.tierId === tierId);
  const say = (m) => { flash = m; const f = root.querySelector(".ph-flash"); if (f) f.textContent = m; };

  async function load(keepTab = true) {
    if (loading) return;
    loading = true;
    try {
      const { view } = await call("roster.get");
      tiers = view?.tiers ?? [];
      if (!tiers.length) { root.innerHTML = `<p class="ph-empty">${ELEVATED ? "You have not been given a team to build yet. Your GM or an AGM gives you a tier on the Team page." : "Run a sync, and set your franchise in Settings, to plan a roster."}</p>`; return; }
      if (!tiers.some((t) => t.tierId === tierId)) {
        let remembered = null;
        try { ({ tierId: remembered } = await call("ui.getSelectedTier")); } catch { /* first tier */ }
        tierId = tiers.some((t) => t.tierId === remembered) ? remembered : tiers[0].tierId;
      }
      data = await call("shortlist.get", { tierId });
      if (!keepTab) tab = "shortlist";
      draw();
    } catch (err) {
      root.innerHTML = `<p class="ph-empty">Could not load the planner — ${esc(err.message)}</p>`;
    } finally { loading = false; }
  }

  /** Does something, then shows the team as it now is. A refusal is said, not swallowed. */
  async function act(method, args, done) {
    try { const res = await call(method, args); if (done) say(typeof done === "function" ? done(res) : done); }
    catch (err) { say(err.message); }
    await load();
  }

  // Keeper rounds: whether the picks held cover the keepers planned, as the desktop shows.
  const demand = () => {
    const d = new Map();
    for (const e of data.entries) if (e.rosterSlot && e.keeperRound) d.set(Number(e.keeperRound), (d.get(Number(e.keeperRound)) ?? 0) + 1);
    return d;
  };
  function keeper(e) {
    if (!e.keeperRound) return "";
    const r = Number(e.keeperRound), have = Number(data.ownedRoundCounts?.[String(r)] ?? 0), want = demand().get(r) ?? 0;
    return `<span class="ph-keep r${r} ${have === 0 || want > have ? "short" : ""}" title="Keeper round">R${r}</span>`;
  }

  function flags(e) {
    const s = data.scouting?.[e.entryId];
    const parts = [];
    if (s?.targetRound) parts.push(`<span class="ph-fl rd">Round ${s.targetRound}</span>`);
    if (s?.designation) parts.push(`<span class="ph-fl ${s.designation}">${FLAGS.find(([k]) => k === s.designation)?.[1] ?? esc(s.designation)}</span>`);
    if (s?.priority) parts.push(`<span class="ph-fl pri">Priority</span>`);
    const k = keeper(e);
    if (k) parts.push(k);
    return parts.length ? `<div class="ph-flags">${parts.join("")}</div>` : "";
  }

  function card(e, rank, full) {
    const s = data.scouting?.[e.entryId];
    const button = e.rosterSlot
      ? `<button class="ph-btn" data-do="unplace" data-entry="${e.entryId}">in roster ×</button>`
      : `<button class="ph-btn go" data-do="place" data-entry="${e.entryId}" ${full ? "disabled" : ""}>↑ roster</button>`;
    return `<div class="ph-card" data-card="${e.entryId}" data-rank="${rank}">
      <div class="ph-row"><span class="ph-rk">${rank}</span><span class="ph-nm">${esc(e.playerName)}</span><span class="ph-sp"></span>
        <span class="ph-mmr">${num(e.currentMmr)}</span>${button}</div>
      ${flags(e)}${ratings(s?.scores, data.criteria)}${comments(s?.notes)}
      ${e.notes ? `<p class="ph-own">${esc(e.notes)}</p>` : ""}
    </div>`;
  }

  function draw() {
    keep("ph-planner", tab);
    const entries = data.entries;
    const rostered = entries.filter((e) => e.rosterSlot);
    const ranked = entries.filter((e) => e.placed);
    const unplaced = entries.filter((e) => !e.placed);
    const used = rostered.reduce((n, e) => n + (e.currentMmr ?? 0), 0);
    const cap = data.cap ?? 0, left = cap - used;
    const state = !cap ? "" : left < 0 ? "over" : left / cap < 0.05 ? "tight" : "ok";
    const full = rostered.length >= SLOTS;
    const t = tier();

    const counts = data.ownedRoundCounts ?? {};
    const need = [...demand().entries()].map(([r, want]) => [r, want - Number(counts[String(r)] ?? 0)]).filter(([, short]) => short > 0).sort((a, b) => a[0] - b[0]);
    const picks = Object.keys(counts).map(Number).sort((a, b) => a - b).map((r) => {
      const have = Number(counts[String(r)]), short = (demand().get(r) ?? 0) > have;
      return `<span class="ph-pk r${r} ${short ? "short" : ""}">R${r}${have > 1 ? `×${have}` : ""}</span>`;
    }).join("") || `<span class="ph-dim">no picks held</span>`;

    const body = tab === "roster" ? `
        <label class="ph-plan"><span class="ph-lbl">Plan</span>
          <textarea id="ph-plan" rows="2" placeholder="what you're trying to do with this team…">${esc(data.plan ?? "")}</textarea></label>
        <div class="ph-list">${Array.from({ length: SLOTS }, (_, i) => {
          const e = rostered.find((x) => Number(x.rosterSlot) === i + 1);
          return e ? `<button class="ph-line" data-open="${e.entryId}"><span class="ph-rk">${i + 1}</span><span class="ph-nm">${esc(e.playerName)}</span>${keeper(e)}<span class="ph-sp"></span><span class="ph-mmr">${num(e.currentMmr)}</span></button>`
            : `<button class="ph-line" data-tab="shortlist"><span class="ph-rk">${i + 1}</span><span class="ph-und">undecided</span><span class="ph-sp"></span><span class="ph-link">pick from shortlist ›</span></button>`;
        }).join("")}</div>`
      : tab === "shortlist" ? (ranked.length
        ? `<div class="ph-cards" id="ph-sortable">${ranked.map((e, i) => card(e, i + 1, full)).join("")}</div>
           <p class="ph-hint">Tap a player for their note and more. Press and hold a card to drag it up or down the list.</p>`
        : `<p class="ph-empty">Nothing ranked yet.${unplaced.length ? " Place someone from Not placed." : " Use ⌕ to add players."}</p>`)
      : (unplaced.length ? `<div class="ph-cards">${unplaced.map((e) => `
          <div class="ph-card" data-card="${e.entryId}">
            <div class="ph-row"><span class="ph-rk">–</span><span class="ph-nm">${esc(e.playerName)}</span><span class="ph-sp"></span><span class="ph-mmr">${num(e.currentMmr)}</span></div>
            ${flags(e)}${ratings(data.scouting?.[e.entryId]?.scores, data.criteria)}${comments(data.scouting?.[e.entryId]?.notes)}
            <div class="ph-row"><button class="ph-btn go" data-do="last" data-entry="${e.entryId}">↑ place at ${ranked.length + 1}</button>
              <label class="ph-at">or at <select data-at="${e.entryId}"><option value="">…</option>${Array.from({ length: ranked.length + 1 }, (_, i) => `<option>${i + 1}</option>`).join("")}</select></label></div>
          </div>`).join("")}</div>`
        : `<p class="ph-empty">Everyone on the shortlist has a position.</p>`);

    const at = root.querySelector(".ph-scroll")?.scrollTop ?? 0;
    root.innerHTML = `
      <div class="ph-pin">
        <div class="ph-row"><button class="ph-dd" id="ph-tier"><span class="ph-tier">${esc(data.tierName)}</span><span class="ph-nm">${esc(t?.teamName ?? "")}</span><span class="ph-sp"></span><span class="ph-dim">⌄</span></button>
          <button class="ph-icon" id="ph-search" aria-label="Add a player to the shortlist">⌕</button></div>
        ${cap ? `<div class="ph-capbar ${state}"><i style="width:${Math.min(100, (100 * used) / cap).toFixed(1)}%"></i></div>` : ""}
        ${hidesMmr() ? "" : `<div class="ph-row ph-capline"><span><b>${num(used)}</b>/${cap ? num(cap) : "—"}</span><span class="ph-sp"></span>
          ${cap ? `<span class="ph-left ${state}">${left < 0 ? `${num(-left)} over` : `${num(left)} left`}</span>` : ""}</div>`}
        <div class="ph-row ph-picks"><span class="ph-dim">Picks</span>${picks}<span class="ph-sp"></span>
          ${need.length ? `<span class="ph-need">need ${need.map(([r, n]) => `${n}× R${r}`).join(", ")}</span>` : ""}</div>
        <div class="ph-seg">
          <button data-tab="roster" class="${tab === "roster" ? "on" : ""}">Roster ${rostered.length}/${SLOTS}</button>
          <button data-tab="shortlist" class="${tab === "shortlist" ? "on" : ""}">Shortlist ${ranked.length}</button>
          <button data-tab="unplaced" class="${tab === "unplaced" ? "on" : ""}">Not placed ${unplaced.length}</button>
        </div>
      </div>
      <div class="ph-scroll">${body}</div>
      <p class="ph-flash" role="status">${esc(flash)}</p>`;
    root.querySelector(".ph-scroll").scrollTop = at;
    wire();
  }

  function openPlayer(entryId) {
    const e = data.entries.find((x) => x.entryId === entryId);
    if (!e) return;
    const ranked = data.entries.filter((x) => x.placed);
    const rank = ranked.indexOf(e) + 1;
    const rostered = data.entries.filter((x) => x.rosterSlot);
    const used = rostered.reduce((n, x) => n + (x.currentMmr ?? 0), 0);
    const left = (data.cap ?? 0) - used;
    sheet(`
      <div class="ph-row"><span class="ph-nm big">${esc(e.playerName)}</span>${keeper(e)}<span class="ph-sp"></span><span class="ph-mmr">${num(e.currentMmr)} MMR</span></div>
      <p class="ph-dim">${[e.tier ?? (ELEVATED ? "no tier" : "unrostered"), e.sbv == null ? null : `${fmt(e.sbv, 1)} SBV`, e.contractStatus ?? e.franchiseName, rank ? `${rank} on the shortlist` : "not placed"].filter(Boolean).map(esc).join(" · ")}</p>
      <textarea class="pl-notes" data-entry="${e.entryId}" rows="2" placeholder="your note on ${esc(e.playerName)}…">${esc(e.notes ?? "")}</textarea>
      ${e.rosterSlot
        ? `<button class="ph-act" data-a="unplace">Take out of the roster</button>`
        : `<button class="ph-act go" data-a="place" ${rostered.length >= SLOTS ? "disabled" : ""}>↑ Put in the roster<small>${rostered.length >= SLOTS ? "the roster is full" : data.cap ? `uses ${num(e.currentMmr)} of ${num(left)} left` : ""}</small></button>`}
      ${rank ? `<label class="ph-act">Move to rank <select data-a="rank">${ranked.map((_, i) => `<option ${i + 1 === rank ? "selected" : ""}>${i + 1}</option>`).join("")}</select></label>` : ""}
      ${e.rscId ? `<button class="ph-act" data-a="card">Scouting card ›</button>` : ""}
      <button class="ph-act bad" data-a="remove">Remove from the shortlist</button>`,
    (panel, close) => {
      const box = panel.querySelector("textarea");
      box.addEventListener("change", async () => {
        try { await call("shortlist.setNotes", { entryId: e.entryId, notes: box.value }); e.notes = box.value; }
        catch (err) { say(err.message); box.value = e.notes ?? ""; }
      });
      panel.addEventListener("click", async (ev) => {
        const b = ev.target.closest("button[data-a]");
        if (!b) return;
        const a = b.dataset.a;
        if (a === "remove" && !b.dataset.sure) { b.dataset.sure = "1"; b.textContent = "Tap again to remove"; return; }
        close();
        if (a === "place") await act("roster.place", { entryId: e.entryId }, (res) => (res?.ok === false ? "No free roster slot. Take someone out first." : ""));
        else if (a === "unplace") await act("roster.unplace", { entryId: e.entryId });
        else if (a === "remove") await act("shortlist.remove", { entryId: e.entryId }, `${e.playerName} removed from the shortlist.`);
        else if (a === "card") { const { openScouting } = await import("./scouting.js"); openScouting(e.rscId); }
      });
      panel.querySelector('select[data-a="rank"]')?.addEventListener("change", async (ev) => {
        close();
        await act("shortlist.reorder", { entryId: e.entryId, newRank: Number(ev.target.value) });
      });
    });
  }

  function openTiers() {
    sheet(`<p class="ph-lbl">Your teams</p>${tiers.map((t) => {
      const used = t.roster.reduce((n, p) => n + (p.mmr ?? 0), 0), left = (t.cap ?? 0) - used;
      return `<button class="ph-act ${t.tierId === tierId ? "on" : ""}" data-tier="${t.tierId}"><span><span class="ph-tier">${esc(t.tier)}</span> ${esc(t.teamName ?? "unassigned")}</span>
        <small>${[!hidesMmr() && t.cap ? `${num(left)} left` : null, t.shortlistCount ? `${t.shortlistCount} shortlisted` : null].filter(Boolean).join(" · ")}</small></button>`;
    }).join("")}`, (panel, close) => panel.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button[data-tier]");
      if (!b) return;
      close();
      tierId = Number(b.dataset.tier);
      call("ui.setSelectedTier", { tierId }).catch(() => {});
      flash = "";
      await load(false);
    }));
  }

  function openSearch() {
    sheet(`<p class="ph-lbl">Add to the ${esc(data.tierName)} shortlist</p>
      <input type="text" id="ph-q" placeholder="search players…" autocomplete="off" spellcheck="false">
      <div class="ph-results"></div>`, (panel, close) => {
      const q = panel.querySelector("#ph-q"), out = panel.querySelector(".ph-results");
      let timer = null;
      q.focus();
      q.addEventListener("input", () => {
        clearTimeout(timer);
        const text = q.value.trim();
        if (text.length < 2) { out.innerHTML = ""; return; }
        timer = setTimeout(async () => {
          try {
            const { results } = await call("shortlist.search", { query: text, tierId });
            if (q.value.trim() !== text) return;
            out.innerHTML = results.length ? results.map((p) => `<button class="ph-act" data-rsc="${esc(p.rscId)}" data-name="${esc(p.playerName)}">
              <span>${esc(p.playerName)}</span><small>${esc(p.tier ?? "—")}${hidesMmr() ? "" : ` · ${num(p.currentMmr)}`}</small></button>`).join("")
              : `<p class="ph-dim">No player by that name.</p>`;
          } catch { /* the next keystroke tries again */ }
        }, 220);
      });
      out.addEventListener("click", async (ev) => {
        const b = ev.target.closest("button[data-rsc]");
        if (!b) return;
        close();
        tab = "unplaced";
        await act("shortlist.add", { tierId, rscId: b.dataset.rsc, playerName: b.dataset.name }, `${b.dataset.name} added. They are under Not placed.`);
      });
    });
  }

  function wire() {
    root.querySelector("#ph-tier")?.addEventListener("click", openTiers);
    root.querySelector("#ph-search")?.addEventListener("click", openSearch);
    root.querySelectorAll("[data-tab]").forEach((b) => b.addEventListener("click", () => { tab = b.dataset.tab; draw(); }));
    root.querySelectorAll("[data-open]").forEach((b) => b.addEventListener("click", () => openPlayer(Number(b.dataset.open))));
    root.querySelectorAll("button[data-do]").forEach((b) => b.addEventListener("click", (ev) => {
      ev.stopPropagation();
      const entryId = Number(b.dataset.entry), ranked = data.entries.filter((e) => e.placed).length;
      if (b.dataset.do === "place") act("roster.place", { entryId }, (res) => (res?.ok === false ? "No free roster slot. Take someone out first." : ""));
      else if (b.dataset.do === "unplace") act("roster.unplace", { entryId });
      else if (b.dataset.do === "last") act("shortlist.place", { entryId, rank: ranked + 1 });
    }));
    root.querySelectorAll("select[data-at]").forEach((s) => s.addEventListener("change", () => {
      if (s.value) act("shortlist.place", { entryId: Number(s.dataset.at), rank: Number(s.value) });
    }));
    const plan = root.querySelector("#ph-plan");
    plan?.addEventListener("change", () => call("plan.set", { tierId, notes: plan.value }).then(() => { data.plan = plan.value; }).catch((err) => say(err.message)));
    // A tap on a card opens the player. A press that became a drag does not.
    root.querySelectorAll(".ph-card[data-card]").forEach((c) => c.addEventListener("click", (ev) => {
      if (ev.target.closest("button, select, label, .ph-cm") || c.dataset.dragged) { delete c.dataset.dragged; return; }
      openPlayer(Number(c.dataset.card));
    }));
    const list = root.querySelector("#ph-sortable");
    if (list) sortable(list, root.querySelector(".ph-scroll"), (entryId, newRank) => act("shortlist.reorder", { entryId, newRank }));
  }

  const show = () => {
    const on = page.active();
    root.hidden = !PHONE.matches;
    page.view.toggleAttribute("data-phone", PHONE.matches);
    if (on && !loading) load();
  };
  new MutationObserver(show).observe(page.view, { attributes: true, attributeFilter: ["class"] });
  PHONE.addEventListener("change", show);
  show();
  // The GM changed the scouting criteria: the tiles on the cards are the old ones.
  window.addEventListener("gmhub:criteria", () => { if (page.active() && data && !loading) load(); });
}

/**
 * Press and hold a card, then drag it to where it should go. A line shows where it will
 * land. Holding first is what tells this apart from scrolling: a finger that moves before
 * the hold has taken scrolls the page as usual.
 */
function sortable(list, scroller, drop) {
  const HOLD = 350, SLOP = 8;
  let timer = null, drag = null;
  const cards = () => [...list.querySelectorAll(".ph-card")];
  const line = document.createElement("div");
  line.className = "ph-dropline";

  const cancel = () => { clearTimeout(timer); timer = null; };
  const finish = (commit) => {
    if (!drag) return;
    const { el, index, from } = drag;
    el.classList.remove("lifted");
    el.style.transform = "";
    line.remove();
    clearInterval(drag.auto);
    drag = null;
    setTimeout(() => { delete el.dataset.dragged; }, 300);
    if (commit && index !== from) drop(Number(el.dataset.card), index + 1);
  };

  const place = (y) => {
    const others = cards().filter((c) => c !== drag.el);
    // The card lands before the first card whose middle is below the finger.
    let index = others.length;
    for (let i = 0; i < others.length; i++) {
      const r = others[i].getBoundingClientRect();
      if (y < r.top + r.height / 2) { index = i; break; }
    }
    drag.index = index;
    const before = others[index];
    if (before) list.insertBefore(line, before); else list.append(line);
  };

  list.addEventListener("pointerdown", (e) => {
    const el = e.target.closest(".ph-card");
    if (!el || e.target.closest("button, select, .ph-cm") || (e.pointerType === "mouse" && e.button !== 0)) return;
    const startY = e.clientY, startX = e.clientX;
    cancel();
    timer = setTimeout(() => {
      timer = null;
      drag = { el, from: cards().indexOf(el), index: cards().indexOf(el), startY, lastY: startY, id: e.pointerId, auto: null };
      el.classList.add("lifted");
      el.dataset.dragged = "1";
      try { el.setPointerCapture(e.pointerId); } catch { /* still follows through the list's own events */ }
      navigator.vibrate?.(10);
      place(startY);
      // Near the top or bottom edge the list scrolls under the held card.
      drag.auto = setInterval(() => {
        if (!drag) return;
        const box = scroller.getBoundingClientRect();
        const speed = drag.lastY < box.top + 50 ? -9 : drag.lastY > box.bottom - 50 ? 9 : 0;
        if (speed) { scroller.scrollTop += speed; place(drag.lastY); }
      }, 16);
    }, HOLD);
    const moved = (m) => {
      if (!drag && (Math.abs(m.clientY - startY) > SLOP || Math.abs(m.clientX - startX) > SLOP)) cancel();
    };
    const up = () => { cancel(); list.removeEventListener("pointermove", moved); };
    list.addEventListener("pointermove", moved);
    list.addEventListener("pointerup", up, { once: true });
    list.addEventListener("pointercancel", up, { once: true });
  });
  list.addEventListener("pointermove", (e) => {
    if (!drag || e.pointerId !== drag.id) return;
    drag.lastY = e.clientY;
    drag.el.style.transform = `translateY(${e.clientY - drag.startY}px)`;
    place(e.clientY);
  });
  list.addEventListener("pointerup", () => finish(true));
  list.addEventListener("pointercancel", () => finish(false));
  // While a card is held, the finger moves the card, not the page.
  list.addEventListener("touchmove", (e) => { if (drag) e.preventDefault(); }, { passive: false });
  list.addEventListener("contextmenu", (e) => { if (e.target.closest(".ph-card")) e.preventDefault(); });
}

// ============================== Longlist ==============================

function longlist() {
  const page = mount("view-longlist", "longlist-content", "ph-longlist");
  if (!page) return;
  const { root } = page;
  let state = null, tier = "", sort = 0, flash = "", loading = false;
  let find = "";                             // typed in the find box: only names containing it are shown
  let dndSort = "new", dndWaiting = false;   // tier "dnd" shows the DND list in place of the cards
  // Show and Sort as they were before a reload. A Show choice that is no longer offered is
  // dropped when the page is drawn; a Sort that is not one of the list's is dropped below.
  const before = kept("ph-longlist");
  if (typeof before?.tier === "string") tier = before.tier;

  const SORTS = [
    // Entries are numbered as they are added, so the highest number is the latest arrival.
    ["Newest first", (a, b) => b.entryId - a.entryId],
    ["Highest overall", (a, b) => (b.adjustedOverall ?? -Infinity) - (a.adjustedOverall ?? -Infinity)],
    ["Lowest overall", (a, b) => (a.adjustedOverall ?? Infinity) - (b.adjustedOverall ?? Infinity)],
    ["Unscouted first", (a, b) => a.scoutCount - b.scoutCount],
    ...(hidesMmr() ? [] : [["MMR", (a, b) => (b.mmr ?? 0) - (a.mmr ?? 0)]]),
  ];
  if (Number.isInteger(before?.sort) && before.sort >= 0 && before.sort < SORTS.length) sort = before.sort;
  const FILTERS = [["", "All"], ["fa", "Free agents"], ["de", "Draft eligible"], ["mine", "Not scouted by me"], ["undecided", "Undecided"]];
  // The contract status is the sheet's own wording, matched loosely, as on a computer.
  const status = (e) => (e.contractStatus ?? "").toLowerCase();
  const isFreeAgent = (e) => /free agent|\bperm(anent)? ?fa\b/.test(status(e));
  const isDraftEligible = (e) => status(e).includes("draft eligible");
  const named = (e) => !find || e.playerName.toLowerCase().includes(find);
  const say = (m) => { flash = m; const f = root.querySelector(".ph-flash"); if (f) f.textContent = m; };

  // Asked again while a reading is under way (a change made meanwhile may have come after it
  // read), the longlist is read once more when that one is done.
  let loadAgain = false;
  async function load() {
    if (loading) { loadAgain = true; return; }
    loading = true;
    try { state = await call("longlist.get"); draw(); }
    catch (err) { root.innerHTML = `<p class="ph-empty">Could not load the longlist — ${esc(err.message)}</p>`; }
    finally {
      loading = false;
      if (loadAgain) { loadAgain = false; load(); }
    }
  }
  async function act(method, args, done) {
    let res = null;
    try { res = await call(method, args); if (done) say(typeof done === "function" ? done(res) : done); }
    catch (err) { say(err.message); }
    await load();
    return res;
  }

  const shown = () => (state.entries ?? []).filter((e) => named(e) && (
    tier === "fa" ? isFreeAgent(e)
      : tier === "de" ? isDraftEligible(e)
      : tier === "mine" ? !e.myRatings.some((r) => r != null)
      : tier === "undecided" ? !e.designation && !e.priority
      : tier ? e.tier === tier : true)).sort(SORTS[sort][1]);

  function card(e) {
    const facts = !e.rscId ? "not in the pool" : [e.tier, e.keeperRound ? `R${e.keeperRound} keeper` : null].filter(Boolean).join(" · ");
    // Scout (or Edit my scouting) and + shortlist are the card's last row, as on a computer:
    // the first at the bottom left, the second at the bottom right, and nothing below them.
    const out = e.leftOut ?? 0;
    return `<div class="ph-card" data-card="${e.entryId}">
      <div class="ph-row"><span class="ph-nm">${esc(e.playerName)}</span><span class="ph-dim">${esc(facts)}</span><span class="ph-sp"></span>
        <span class="ph-mmr">${e.mmr == null ? "" : num(e.mmr)}</span></div>
      <div class="ph-flags">
        <label class="ph-fl rd ph-rdpick"><span aria-hidden="true">Round ${e.targetRound ?? "–"}</span><select data-round="${e.entryId}" aria-label="The round you would take ${esc(e.playerName)} at"><option value="">Round –</option>${[1, 2, 3, 4, 5, 6].map((n) => `<option value="${n}" ${e.targetRound === n ? "selected" : ""}>Round ${n}</option>`).join("")}</select></label>
        ${FLAGS.map(([k, label]) => `<button class="ph-fl ${e.designation === k ? k : ""}" data-flag="${k}" data-entry="${e.entryId}" aria-pressed="${e.designation === k}">${label}</button>`).join("")}
        <button class="ph-fl ${e.priority ? "pri" : ""}" data-flag="priority" data-entry="${e.entryId}" aria-pressed="${Boolean(e.priority)}" ${e.designation === "dnd" ? "disabled" : ""}>Priority</button>
      </div>
      ${ratings(e.adjustedScores, state.criteria)}${comments(e.notes)}
      <span class="ph-dim">${e.scoutCount ? `${e.adjustedOverall == null ? "" : `${fmt(e.adjustedOverall, 1)} overall · `}${e.scoutCount} scout${e.scoutCount === 1 ? "" : "s"}${out ? ` · <span class="ph-amb">${out} left out</span>` : ""}` : "not scouted yet"}${e.tryouts == null ? "" : ` · ${e.tryouts ? `${e.tryouts} tryout${e.tryouts === 1 ? "" : "s"} with you` : "no tryouts with you yet"}`}</span>
      ${assign ? `<div class="ph-row ph-asg"><span class="ph-dim">${esc(assign.assignedLine(e.assigned))}</span><span class="ph-sp"></span>
        <button class="ph-btn" data-do="assign" data-entry="${e.entryId}">Assign scout</button></div>` : ""}
      <div class="ph-row ph-foot">
        <button class="ph-link" data-do="scout" data-entry="${e.entryId}">${e.myRatings.some((r) => r != null) ? "Edit my scouting ›" : "Scout ›"}</button>
        <span class="wp-ty-menu"><button class="wp-trk-open wp-ty-pick" data-ty="${esc(e.rscId ?? "")}" data-name="${esc(e.playerName)}" aria-haspopup="true" aria-expanded="false">Invite to tryout ▾</button><span class="wp-ty-list" role="menu" hidden></span></span>
        <span class="ph-sp"></span>
        ${e.onShortlist ? `<span class="ph-btn done">on shortlist ✓</span>` : `<button class="ph-btn go" data-do="shortlist" data-entry="${e.entryId}">+ shortlist</button>`}</div>
    </div>`;
  }

  const dndOk = () => Boolean(dnd) && !dnd.dndRefused();
  const dndLabel = () => { const n = dnd?.dndPlayers()?.length; return n == null ? "DND" : `DND (${n})`; };

  // The usual choices, each tier, then the DND list set apart at the end.
  function showOptions(tiers) {
    return FILTERS.map(([k, l]) => `<option value="${k}" ${tier === k ? "selected" : ""}>${l}</option>`).join("")
      + tiers.map((t) => `<option value="${esc(t)}" ${tier === t ? "selected" : ""}>${esc(t)}</option>`).join("")
      + (dndOk() ? `<option disabled>──────────</option><option value="dnd" ${tier === "dnd" ? "selected" : ""}>${dndLabel()}</option>` : "");
  }

  function draw() {
    if (!state?.franchiseName) { root.innerHTML = `<p class="ph-empty">Set your franchise in Settings to use the longlist.</p>`; return; }
    const tiers = [...new Set(state.entries.map((e) => e.tier).filter(Boolean))];
    if (tier === "dnd" && !dndOk()) tier = "";
    if (tier && tier !== "dnd" && !FILTERS.some(([k]) => k === tier) && !tiers.includes(tier)) tier = "";
    keep("ph-longlist", { tier, sort });
    if (tier === "dnd") { drawDnd(tiers); return; }
    const list = shown();
    const at = root.querySelector(".ph-scroll")?.scrollTop ?? 0;
    root.innerHTML = `
      <div class="ph-pin">
        <div class="ph-row">
          <select id="ph-ll-show" aria-label="Show">${showOptions(tiers)}</select>
          <select id="ph-ll-sort" aria-label="Sort">${SORTS.map(([l], i) => `<option value="${i}" ${sort === i ? "selected" : ""}>${l}</option>`).join("")}</select>
          <button class="ph-icon" id="ph-ll-add" aria-label="Add a player to the longlist">⌕</button></div>
        <input type="text" id="ph-ll-find" class="ph-find" placeholder="find on the longlist…" autocomplete="off" spellcheck="false"
               aria-label="Find a player on the longlist" value="${esc(find)}">
        <span class="ph-dim" id="ph-ll-count">${list.length} of ${state.entries.length} on the longlist</span>
      </div>
      <div class="ph-scroll">${list.length ? `<div class="ph-cards">${list.map(card).join("")}</div>`
        : `<p class="ph-empty">${state.entries.length ? "Nobody matches that." : "Nobody on the longlist yet. Use ⌕ to add a player."}</p>`}</div>
      <p class="ph-flash" role="status">${esc(flash)}</p>`;
    root.querySelector(".ph-scroll").scrollTop = at;

    root.querySelector("#ph-ll-show").addEventListener("change", (e) => { tier = e.target.value; draw(); });
    root.querySelector("#ph-ll-sort").addEventListener("change", (e) => { sort = Number(e.target.value); draw(); });
    // Typing in the find box narrows the cards in place, so the keyboard stays up: a redraw
    // would take the box, and the focus, away. The next redraw draws the same narrowing.
    root.querySelector("#ph-ll-find").addEventListener("input", (e) => {
      find = e.target.value.trim().toLowerCase();
      const byId = (id) => state.entries.find((x) => x.entryId === id);
      let seen = 0;
      root.querySelectorAll(".ph-card[data-card]").forEach((c) => {
        const ok = named(byId(Number(c.dataset.card)) ?? { playerName: "" });
        c.hidden = !ok;
        if (ok) seen += 1;
      });
      const count = root.querySelector("#ph-ll-count");
      if (count) count.textContent = `${seen} of ${state.entries.length} on the longlist`;
    });
    root.querySelector("#ph-ll-add").addEventListener("click", openAdd);
    const entry = (id) => state.entries.find((e) => e.entryId === id);
    root.querySelectorAll("select[data-round]").forEach((s) => s.addEventListener("change", () => {
      // The pill shows the pick straight away; the save that follows redraws the card anyway.
      s.previousElementSibling.textContent = s.selectedOptions[0]?.textContent ?? "Round –";
      act("longlist.setRound", { entryId: Number(s.dataset.round), round: s.value ? Number(s.value) : null });
    }));
    root.querySelectorAll("button[data-flag]").forEach((b) => b.addEventListener("click", () => {
      const id = Number(b.dataset.entry), e = entry(id), k = b.dataset.flag;
      if (k === "priority") act("longlist.setPriority", { entryId: id, priority: !e.priority });
      else act("longlist.setDesignation", { entryId: id, designation: e.designation === k ? null : k });
    }));
    root.querySelectorAll("button[data-do]").forEach((b) => b.addEventListener("click", () => {
      const id = Number(b.dataset.entry);
      if (b.dataset.do === "shortlist") act("longlist.toShortlist", { entryId: id }, (res) => !res.ok ? `Could not shortlist — ${res.reason}`
        : res.added ? `${res.name} is on the ${res.tier} shortlist, in Not placed.` : `${res.name} was already on the ${res.tier} shortlist.`);
      else if (b.dataset.do === "assign") openAssign(entry(id));
      else openScout(entry(id));
    }));
    // A tap on a card anywhere but its buttons opens every scout's rating of that player,
    // full screen. Selecting a note's text does not.
    root.querySelectorAll(".ph-card[data-card]").forEach((c) => c.addEventListener("click", (ev) => {
      if (ev.target.closest("button, select, label, input, textarea, a")) return;
      if (String(window.getSelection?.() ?? "").trim()) return;
      const e = entry(Number(c.dataset.card));
      if (scoutRatings) openRatingsFor(e); else openMore(e);
    }));
  }

  /**
   * Every scout's rating of one player, full screen, with "‹ Longlist" to come back. Removing
   * the player, which used to be in the panel a tap opened, is at its foot.
   */
  function openRatingsFor(e) {
    if (!e) return;
    scoutRatings.openRatings(e.entryId, {
      phone: true,
      returnTo: () => root.querySelector(`.ph-card[data-card="${e.entryId}"]`),
      extras: [{ key: "remove", label: "Remove from the longlist", bad: true, confirm: "Tap again to remove" }],
      onExtra: (key) => { if (key === "remove") act("longlist.remove", { entryId: e.entryId }, `${e.playerName} removed from the longlist.`); },
      onChange: () => load(),
    });
  }

  /** DND picked under Show: the DND list in place of the cards, with its own orders and search. */
  function drawDnd(tiers) {
    const n = dnd.dndPlayers()?.length;
    const at = root.querySelector(".ph-scroll")?.scrollTop ?? 0;
    root.innerHTML = `
      <div class="ph-pin">
        <div class="ph-row">
          <select id="ph-ll-show" aria-label="Show">${showOptions(tiers)}</select>
          <select id="ph-ll-sort" aria-label="Sort">${dnd.DND_SORTS.map(([k, l]) => `<option value="${k}" ${dndSort === k ? "selected" : ""}>${l}</option>`).join("")}</select>
          <button class="ph-icon ph-dndq" id="ph-ll-add" aria-label="Add a player to the DND list">⌕</button></div>
        <span class="ph-dim">${n == null ? "&nbsp;" : `${n} ${n === 1 ? "player" : "players"} the franchise will not draft`}</span>
      </div>
      <div class="ph-scroll"><div class="ph-dnd"></div></div>
      <p class="ph-flash" role="status">${esc(flash)}</p>`;
    dnd.drawDndList(root.querySelector(".ph-dnd"), { sort: dndSort, phone: true });
    root.querySelector(".ph-scroll").scrollTop = at;
    root.querySelector("#ph-ll-show").addEventListener("change", (e) => { tier = e.target.value; draw(); });
    root.querySelector("#ph-ll-sort").addEventListener("change", (e) => { dndSort = e.target.value; draw(); });
    root.querySelector("#ph-ll-add").addEventListener("click", openDndAdd);
  }

  function openDndAdd() {
    sheet(`<p class="ph-lbl">Add to the DND list</p>
      <input type="text" id="ph-q" placeholder="search players, or type a name…" autocomplete="off" spellcheck="false">
      <div class="ph-results"></div>`, (panel, close) => {
      const q = panel.querySelector("#ph-q"), out = panel.querySelector(".ph-results");
      let timer = null;
      q.focus();
      const onList = () => new Set((dnd.dndPlayers() ?? []).map((p) => p.rscId).filter(Boolean));
      q.addEventListener("input", () => {
        clearTimeout(timer);
        const text = q.value.trim();
        if (text.length < 2) { out.innerHTML = ""; return; }
        timer = setTimeout(async () => {
          try {
            const { results } = await call("tryout.search", { query: text });
            if (q.value.trim() !== text) return;
            const on = onList();
            const exact = (results ?? []).some((p) => p.playerName.toLowerCase() === text.toLowerCase());
            // Someone not in the pool yet can be added by the name typed.
            out.innerHTML = (results ?? []).map((p) => `<button class="ph-act" data-rsc="${esc(p.rscId)}" data-name="${esc(p.playerName)}" ${on.has(p.rscId) ? "disabled" : ""}>
              <span>${esc(p.playerName)}</span><small>${on.has(p.rscId) ? "on the list" : `${esc(p.tier ?? "—")}${hidesMmr() ? "" : ` · ${num(p.mmr)}`}`}</small></button>`).join("")
              + (exact ? "" : `<button class="ph-act" data-rsc="" data-name="${esc(text)}"><span>Add “${esc(text)}” by name</span><small>not in the pool</small></button>`);
          } catch { /* the next keystroke tries again */ }
        }, 220);
      });
      out.addEventListener("click", (ev) => {
        const b = ev.target.closest("button[data-name]");
        if (!b || b.disabled) return;
        close();
        dnd.addToDnd({ rscId: b.dataset.rsc || null, name: b.dataset.name });
      });
    });
  }

  function openMore(e) {
    if (!e) return;
    sheet(`<div class="ph-row"><span class="ph-nm big">${esc(e.playerName)}</span><span class="ph-sp"></span><span class="ph-mmr">${e.mmr == null ? "" : `${num(e.mmr)} MMR`}</span></div>
      <p class="ph-dim">${esc([e.tier, e.keeperRound ? `R${e.keeperRound} keeper` : null, e.contractStatus].filter(Boolean).join(" · ") || "not in the player pool")}</p>
      <button class="ph-act" data-a="scout">${e.myRatings.some((r) => r != null) ? "Edit my scouting" : "Scout this player"}</button>
      <button class="ph-act bad" data-a="remove">Remove from the longlist</button>`, (panel, close) => panel.addEventListener("click", (ev) => {
      const b = ev.target.closest("button[data-a]");
      if (!b) return;
      if (b.dataset.a === "remove" && !b.dataset.sure) { b.dataset.sure = "1"; b.textContent = "Tap again to remove"; return; }
      close();
      if (b.dataset.a === "remove") act("longlist.remove", { entryId: e.entryId }, `${e.playerName} removed from the longlist.`);
      else openScout(e);
    }));
  }

  /**
   * "Assign scout": the scouts who cover this player's tier, each a switch, in a bottom sheet.
   * The cards behind are read again after each change, so who is assigned shows on the card.
   */
  function openAssign(e) {
    if (!e || !assign) return;
    sheet(`<div class="as-body"></div>`, (panel, close, whenClosed) => {
      const picker = assign.mountPicker(panel.querySelector(".as-body"), e.entryId, { onChange: () => load() });
      whenClosed(() => picker.destroy());
    });
  }

  /** Your own ratings and note for one player. As on a computer, nobody else's numbers show. */
  const openScout = (e) => scoutSheet(e, { criteria: state.criteria, say, done: load });

  function openAdd() {
    sheet(`<p class="ph-lbl">Add to the longlist</p>
      <input type="text" id="ph-q" placeholder="search players…" autocomplete="off" spellcheck="false">
      <div class="ph-results"></div>`, (panel, close) => {
      const q = panel.querySelector("#ph-q"), out = panel.querySelector(".ph-results");
      let timer = null;
      q.focus();
      q.addEventListener("input", () => {
        clearTimeout(timer);
        const text = q.value.trim();
        if (text.length < 2) { out.innerHTML = ""; return; }
        timer = setTimeout(async () => {
          try {
            const { results } = await call("tryout.search", { query: text });
            if (q.value.trim() !== text) return;
            out.innerHTML = (results ?? []).length ? results.map((p) => `<button class="ph-act" data-rsc="${esc(p.rscId)}" data-name="${esc(p.playerName)}">
              <span>${esc(p.playerName)}</span><small>${esc(p.tier ?? "—")}${hidesMmr() ? "" : ` · ${num(p.mmr)}`}</small></button>`).join("")
              : `<p class="ph-dim">No player by that name.</p>`;
          } catch { /* the next keystroke tries again */ }
        }, 220);
      });
      out.addEventListener("click", (ev) => {
        const b = ev.target.closest("button[data-rsc]");
        if (!b) return;
        close();
        act("longlist.add", { playerName: b.dataset.name, rscId: b.dataset.rsc }, (res) => (res.added ? `${b.dataset.name} added.` : `${b.dataset.name} is already on the longlist.`));
      });
    });
  }

  const show = () => {
    root.hidden = !PHONE.matches;
    page.view.toggleAttribute("data-phone", PHONE.matches);
    if (page.active() && !loading) load();
  };
  new MutationObserver(show).observe(page.view, { attributes: true, attributeFilter: ["class"] });
  PHONE.addEventListener("change", show);
  show();

  // Another manager left a rating out, or counted it again: the scores on the cards change.
  window.addEventListener("gmhub:ratings", () => { if (page.active() && state && tier !== "dnd") load(); });
  // The GM changed the scouting criteria: the tiles on the cards are the old ones.
  window.addEventListener("gmhub:criteria", () => { if (page.active() && state && tier !== "dnd") load(); });

  // The DND list was read again and is different. When someone came onto it or went off it,
  // their card left the longlist or came back, so the longlist is read again too; otherwise
  // only the list (or its count in the Show list) is drawn again. While a reason is being
  // typed, that waits until the box is left.
  let dndMembers = false;
  const dndCatchUp = (members) => {
    if (members) load(); else draw();
  };
  dnd?.onDndChange(({ members } = {}) => {
    if (!page.active() || !state) return;
    if (tier !== "dnd") {
      if (members) { load(); return; }
      const opt = root.querySelector('#ph-ll-show option[value="dnd"]');
      if (opt) opt.textContent = dndLabel(); else if (dndOk()) draw();
      return;
    }
    if (dnd.dndEditing(root.querySelector(".ph-dnd"))) { dndWaiting = true; dndMembers ||= members; return; }
    dndCatchUp(members);
  });
  root.addEventListener("focusout", () => setTimeout(() => {
    if (!dndWaiting || dnd?.dndEditing(root.querySelector(".ph-dnd"))) return;
    const members = dndMembers;
    dndWaiting = false; dndMembers = false;
    dndCatchUp(members);
  }, 0));
}

// ---- styles ----

const style = document.createElement("style");
style.textContent = `
  .ph-page { display: none; }
  @media (max-width: 760px) {
    #view-roster[data-phone] > #roster-content, #view-longlist[data-phone] > #longlist-content { display: none; }
    #view-roster[data-phone], #view-longlist[data-phone] { height: 100%; }
    .ph-page { display: flex; flex-direction: column; height: 100%; min-height: 0; }
    .ph-page[hidden] { display: none; }
  }
  /* the pinned head under the top bar, and the page that scrolls under it */
  .ph-pin { flex: none; display: flex; flex-direction: column; gap: 8px; padding: 10px 14px; background: rgba(var(--ground), .86); backdrop-filter: blur(14px); border-bottom: 1px solid var(--line); }
  .ph-scroll { flex: 1; min-height: 0; overflow-y: auto; padding: 14px 14px 44px; display: flex; flex-direction: column; gap: 12px; }
  .ph-row { display: flex; align-items: center; gap: 8px; min-width: 0; }
  .ph-sp { flex: 1; }
  .ph-dim { color: var(--faint); font-size: .74rem; margin: 0; }
  .ph-lbl { font-size: .72rem; letter-spacing: .12em; text-transform: uppercase; color: var(--faint); font-weight: 750; margin: 0; }
  .ph-nm { font-weight: 650; font-size: .92rem; letter-spacing: -.02em; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .ph-nm.big { font-size: 1.15rem; letter-spacing: -.03em; }
  /* a tier's name: a small badge in the tier's colour (tier-colors.js wraps it in span.tierc) */
  .ph-tier { flex: none; font-size: .66rem; letter-spacing: .04em; text-transform: uppercase; font-weight: 750; color: var(--dim); }
  .ph-tier > span.tierc { display: inline-flex; align-items: center; height: 20px; padding: 0 7px; border-radius: 6px; line-height: 1;
    border: 1px solid color-mix(in srgb, var(--tierc) 40%, transparent); background: color-mix(in srgb, var(--tierc) 12%, transparent); }
  .ph-mmr { font-variant-numeric: tabular-nums; font-weight: 700; color: var(--text); white-space: nowrap; }
  .ph-rk { width: 20px; flex: none; text-align: center; color: var(--faint); font-size: .74rem; font-variant-numeric: tabular-nums; }
  button.ph-dd { flex: 1; min-width: 0; display: flex; align-items: center; gap: 8px; height: 40px; min-height: 0; padding: 0 12px;
    background: rgba(var(--tint), .04); border: 1px solid var(--line-strong); border-radius: 10px; color: var(--text-2); font: inherit; font-size: .84rem; text-align: left; cursor: pointer; }
  button.ph-dd .ph-nm { font-size: .84rem; }
  button.ph-icon { width: 40px; height: 40px; min-height: 0; flex: none; display: grid; place-items: center; padding: 0; background: rgba(var(--tint), .04);
    border: 1px solid var(--line-strong); border-radius: 10px; color: var(--dim); font-size: 18px; line-height: 1; cursor: pointer; }
  button.ph-icon.ph-dndq { border-color: var(--crit-ln); color: var(--crit); background: var(--crit-bg); }
  .ph-pin select { flex: 1; min-width: 0; min-height: 40px; padding: 4px 28px 4px 12px; font-size: 16px; }
  .ph-capbar { height: 5px; border-radius: 99px; background: rgba(var(--tint), .055); overflow: hidden; }
  .ph-capbar i { display: block; height: 100%; border-radius: inherit; background: linear-gradient(90deg, #5fc9a4, var(--ok)); }
  .ph-capbar.tight i { background: linear-gradient(90deg, #d9a74a, var(--warn)); } .ph-capbar.over i { background: linear-gradient(90deg, var(--crit-strong), var(--crit)); }
  /* By day the good and warning colours are darker, so the bar starts from a deeper shade of each to keep the same gentle rise. */
  :root[data-theme="light"] .ph-capbar i { background: linear-gradient(90deg, #3faa83, var(--ok)); }
  :root[data-theme="light"] .ph-capbar.tight i { background: linear-gradient(90deg, #c78f2a, var(--warn)); }
  /* The light rule above outranks the plain over rule, so the over state has to be said again here or an over-cap bar would show green. */
  :root[data-theme="light"] .ph-capbar.over i { background: linear-gradient(90deg, var(--crit-strong), var(--crit)); }
  .ph-capline { font-variant-numeric: tabular-nums; font-size: .74rem; color: var(--dim); }
  .ph-pin .ph-find { width: 100%; box-sizing: border-box; min-height: 40px; font: inherit; font-size: 16px; padding: 4px 12px;
    background: var(--field); color: var(--text); border: 1px solid var(--line-strong); border-radius: 10px; }
  .ph-pin .ph-find::placeholder { color: var(--faint); }
  .ph-pin .ph-find:focus-visible { outline: none; border-color: var(--accent-ln); box-shadow: 0 0 0 3px var(--accent-bg); }
  .ph-card[hidden] { display: none; }
  .ph-capline b { color: var(--text); }
  .ph-left.ok { color: var(--ok); } .ph-left.tight { color: var(--warn); } .ph-left.over { color: var(--crit); }
  .ph-picks { flex-wrap: wrap; gap: 6px; font-size: .74rem; }
  /* pick and keeper chips, coloured by round (hot to cool), dashed red where a pick is missing */
  .ph-pk, .ph-keep { display: inline-flex; align-items: center; gap: 4px; height: 20px; padding: 0 7px; border-radius: 5px; flex: none;
    font-size: .66rem; font-weight: 750; letter-spacing: .02em; font-variant-numeric: tabular-nums; line-height: 1;
    --rc: var(--dim); color: var(--rc); border: 1px solid color-mix(in srgb, var(--rc) 40%, transparent); background: color-mix(in srgb, var(--rc) 12%, transparent); }
  .ph-pk.r1, .ph-keep.r1 { --rc: var(--r1); } .ph-pk.r2, .ph-keep.r2 { --rc: var(--r2); } .ph-pk.r3, .ph-keep.r3 { --rc: var(--r3); }
  .ph-pk.r4, .ph-keep.r4 { --rc: var(--r4); } .ph-pk.r5, .ph-keep.r5 { --rc: var(--r5); } .ph-pk.r6, .ph-keep.r6 { --rc: var(--r6); }
  .ph-pk.short, .ph-keep.short { --rc: var(--crit); border-style: dashed; }
  .ph-need { color: var(--crit); font-size: .74rem; }
  /* segmented tabs */
  .ph-seg { display: flex; gap: 4px; padding: 3px; border-radius: 9px; background: rgba(0, 0, 0, .2); }
  /* A black wash on a white page reads as a heavy grey slab; a faint ink wash keeps the white chosen button standing out. */
  :root[data-theme="light"] .ph-seg { background: rgba(var(--tint), .06); }
  .ph-seg button { flex: 1; min-height: 0; padding: 8px 6px; background: transparent; border: 0; border-radius: 7px; color: var(--faint); font: inherit; font-size: .75rem; font-weight: 550; cursor: pointer; white-space: nowrap; text-align: center; }
  .ph-seg button.on { color: var(--seg-on-tx); background: var(--seg-on); box-shadow: inset 0 0 0 1px rgba(var(--tint), .05); }
  /* cards */
  .ph-cards { display: flex; flex-direction: column; gap: 12px; }
  .ph-card { position: relative; display: flex; flex-direction: column; gap: 10px; padding: 14px; border: 1px solid var(--line); border-radius: var(--radius); min-width: 0;
    background: linear-gradient(150deg, rgba(var(--tint), .017), transparent 48%), var(--surface); box-shadow: var(--shadow);
    -webkit-touch-callout: none; -webkit-user-select: none; user-select: none; }
  .ph-card.lifted { z-index: 5; border-color: var(--accent); box-shadow: 0 0 0 1px var(--accent), var(--shadow-pop); opacity: .96; }
  .ph-dropline { height: 2px; border-radius: 99px; background: var(--accent); box-shadow: var(--glow); margin: -1px 0; }
  /* the longlist card's head: facts under the name, the MMR at the right */
  .ph-longlist .ph-card > .ph-row:first-child { display: grid; grid-template-columns: minmax(0, 1fr) auto; grid-template-areas: "nm mmr" "facts mmr"; gap: 2px 10px; align-items: start; }
  .ph-longlist .ph-card > .ph-row:first-child .ph-nm { grid-area: nm; }
  .ph-longlist .ph-card > .ph-row:first-child .ph-dim { grid-area: facts; }
  .ph-longlist .ph-card > .ph-row:first-child .ph-sp { display: none; }
  .ph-longlist .ph-card > .ph-row:first-child .ph-mmr { grid-area: mmr; }
  .ph-btn { flex: none; display: inline-flex; align-items: center; justify-content: center; gap: 5px; height: 32px; min-height: 0; padding: 0 10px; border-radius: 8px;
    border: 1px solid var(--line-strong); background: rgba(var(--tint), .04); color: var(--text-2); font: inherit; font-size: .76rem; font-weight: 550; white-space: nowrap; cursor: pointer; }
  .ph-btn.go { border-color: var(--accent-ln); background: var(--accent-bg); color: var(--accent-soft); font-weight: 600; }
  .ph-btn.done { color: var(--ok); border-color: var(--ok-ln); background: var(--ok-bg); }
  .ph-btn:disabled { opacity: .4; }
  /* By day a faded teal pill all but vanishes on white: a disabled button is drawn as a plain outline instead. */
  :root[data-theme="light"] .ph-btn:disabled { opacity: 1; color: var(--faint); background: transparent; border-color: var(--line-strong); }
  /* flags: pills, lit in their own colour when set */
  .ph-flags { display: flex; flex-wrap: wrap; align-items: center; gap: 5px; }
  .ph-fl { display: inline-flex; align-items: center; gap: 5px; height: 28px; min-height: 0; padding: 0 10px; border: 1px solid var(--line); border-radius: 99px;
    background: transparent; color: var(--faint); font: inherit; font-size: .7rem; font-weight: 650; white-space: nowrap; line-height: 1; cursor: pointer; }
  span.ph-fl { cursor: default; }
  .ph-fl.rd { color: var(--text-2); border-color: var(--line-strong); background: rgba(var(--tint), .04); }
  /* The round pill is a label showing the pick at the pills' size, with the real select laid over it unseen. The select keeps a 16px
     font, because iOS Safari zooms the page into any field smaller than that when it gets focus. Three classes, so the
     chevron is not wiped by the background the plain round pill sets, and no margin, as the page gives every label one. */
  .ph-fl.rd.ph-rdpick { position: relative; margin: 0; padding: 0 24px 0 10px; cursor: pointer;
    background-image: linear-gradient(45deg, transparent 50%, var(--faint) 50%), linear-gradient(135deg, var(--faint) 50%, transparent 50%);
    background-position: calc(100% - 13px) calc(50% - 1px), calc(100% - 9px) calc(50% - 1px); background-size: 4px 4px; background-repeat: no-repeat; }
  .ph-rdpick select { position: absolute; inset: 0; width: 100%; height: 100%; min-height: 0; margin: 0; padding: 0; border: 0; opacity: 0; font-size: 16px; cursor: pointer; appearance: none; }
  .ph-rdpick:has(select:focus-visible) { outline: 2px solid var(--accent); outline-offset: 1px; }
  .ph-fl.draft { border-color: var(--info-ln); color: var(--info-tx); background: var(--info-bg); }
  .ph-fl.sign { border-color: var(--ok-ln); color: var(--ok); background: var(--ok-bg); }
  .ph-fl.dnd { border-color: var(--crit-ln); color: var(--crit); background: var(--crit-bg); }
  .ph-fl.pri { border-color: var(--warn-ln); color: var(--warn); background: var(--warn-bg); }
  .ph-fl:disabled { opacity: .35; }
  /* the scouts' ratings as tiles */
  .ph-rt { display: grid; grid-template-columns: repeat(var(--ph-cols, 5), minmax(0, 1fr)); gap: 6px; }
  .ph-rt div { padding: 7px 4px; border: 1px solid var(--line); border-radius: var(--radius-sm); background: var(--inset); text-align: center;
    font-variant-numeric: tabular-nums; font-size: .95rem; font-weight: 680; letter-spacing: -.04em; color: var(--text); }
  .ph-rt small { display: block; margin-top: 2px; color: var(--faint); font-size: .62rem; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; }
  .ph-rt .hi { color: var(--ok); } .ph-rt .lo { color: var(--warn); } .ph-rt .unset { color: var(--ghost); }
  .ph-cm { max-height: 96px; overflow-y: auto; display: grid; gap: 4px; padding: 8px 10px; border: 1px solid var(--line-soft); border-radius: 8px; background: var(--inset);
    font-size: .74rem; color: var(--dim); -webkit-user-select: text; user-select: text; }
  .ph-cm b { color: var(--text-2); font-weight: 600; }
  .ph-cm span.out { opacity: .55; }
  .ph-cm i, .ph-amb { color: var(--warn); font-style: normal; }
  .ph-card > .ph-foot:last-child { margin-top: 2px; }
  /* who the player is assigned to, cut with an ellipsis so "Assign scout" keeps its place */
  .ph-card > .ph-asg { flex-wrap: nowrap; }
  .ph-asg > .ph-dim { flex: 0 1 auto; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .ph-own { margin: 0; font-size: .76rem; color: var(--dim); border-left: 2px solid var(--line-strong); padding-left: 9px; }
  /* the roster's four lines */
  .ph-list { display: grid; gap: 6px; }
  button.ph-line { display: flex; align-items: center; gap: 12px; width: 100%; min-height: 46px; padding: 8px 12px; border: 1px solid var(--line); border-radius: 10px;
    background: rgba(var(--tint), .02); color: var(--text-2); font: inherit; font-size: .84rem; text-align: left; cursor: pointer; }
  button.ph-line .ph-nm { font-size: .84rem; font-weight: 550; }
  button.ph-line .ph-rk { width: 24px; text-align: right; font-size: .72rem; }
  button.ph-line:has(.ph-und) { border-style: dashed; }
  .ph-und { color: var(--faint); }
  button.ph-line .ph-link { color: var(--faint); }
  .ph-link { background: none; border: 0; min-height: 0; padding: 0; color: var(--accent); font: inherit; font-size: .74rem; cursor: pointer; }
  /* At the foot of a card the link is the way into scouting, beside a 32px button: it gets a thumb's height too,
     and its margins give the height back so the card is no taller. */
  .ph-foot > .ph-link { min-height: 32px; padding: 0 8px; margin: 0 -8px; }
  .ph-plan { display: flex; flex-direction: column; gap: 5px; margin: 0; }
  .ph-page textarea, .ph-sheet textarea, .ph-sheet input[type="text"] { width: 100%; box-sizing: border-box; min-height: 0; padding: 9px 12px; font-size: 16px; resize: none;
    background: var(--field); color: var(--text-2); border: 1px solid var(--line-strong); border-radius: 10px; }
  .ph-at { font-size: .74rem; color: var(--faint); display: inline-flex; align-items: center; gap: 6px; margin: 0; }
  .ph-at select { width: auto; min-width: 72px; min-height: 36px; padding: 2px 28px 2px 10px; font-size: 16px; }
  .ph-hint, .ph-empty { margin: 0; font-size: .78rem; color: var(--faint); }
  .ph-empty { padding: 18px 6px; color: var(--dim); font-size: .86rem; }
  .ph-flash { flex: none; margin: 0; padding: 0 14px; font-size: .8rem; color: var(--warn); }
  .ph-flash:not(:empty) { padding: 8px 14px calc(8px + env(safe-area-inset-bottom, 0px)); border-top: 1px solid var(--line); background: rgba(var(--ground), .86); backdrop-filter: blur(14px); }
  /* bottom sheets */
  .ph-scrim { position: fixed; inset: 0; z-index: 50; background: rgba(4, 6, 8, .72); backdrop-filter: blur(6px); display: flex; align-items: flex-end; }
  /* By day a near-black scrim turns the page into a dark slab; a lighter ink wash still sets the sheet apart. */
  :root[data-theme="light"] .ph-scrim { background: rgba(16, 24, 32, .38); }
  .ph-sheet { width: 100%; max-height: 90%; overflow-y: auto; overscroll-behavior: contain; display: flex; flex-direction: column; gap: 12px; padding: 0 20px calc(18px + env(safe-area-inset-bottom, 0px));
    border: 1px solid var(--line-strong); border-bottom: 0; border-radius: 16px 16px 0 0; box-shadow: var(--shadow-pop);
    background: linear-gradient(150deg, rgba(var(--tint), .02), transparent 48%), var(--surface); animation: ph-rise .2s ease; }
  @keyframes ph-rise { from { opacity: 0; transform: translateY(8px); } }
  @media (prefers-reduced-motion: reduce) { .ph-sheet { animation: none; } }
  /* The grip: the bar a sheet is pulled down by, and a ✕. It keeps to the top of the sheet while what is under it
     scrolls, and it alone takes a drag from the browser, so a finger anywhere else scrolls the sheet as before. */
  .ph-grip { position: sticky; top: 0; z-index: 2; flex: none; display: flex; justify-content: center; height: 36px; margin: 0 -20px -8px; border-radius: 16px 16px 0 0;
    background: linear-gradient(rgba(var(--tint), .02), rgba(var(--tint), .02)), var(--surface); touch-action: none; cursor: grab; -webkit-user-select: none; user-select: none; }
  .ph-bar { width: 40px; height: 4px; margin-top: 8px; border-radius: 99px; background: rgba(var(--tint), .22); flex: none; }
  button.ph-x { position: absolute; top: 0; right: 4px; width: 44px; height: 36px; min-height: 0; padding: 0; display: grid; place-items: center; background: none; border: 0; border-radius: 10px;
    color: var(--dim); font: inherit; font-size: 15px; line-height: 1; cursor: pointer; }
  button.ph-x:hover:not(:disabled) { background: none; border-color: transparent; color: var(--text); }
  /* A search sheet is its full height from the start, with the box at the top and the finds scrolling under it:
     it used to jump from a strip at the foot of the screen to full height as the first finds came in, carrying
     the box being typed in away with it. */
  .ph-sheet:has(> .ph-results) { height: 90%; }
  .ph-sheet > .ph-results { flex: 1 1 0; overflow-y: auto; overscroll-behavior: contain; }
  .ph-sheet > .ph-results:empty::before { content: "Type two letters or more of a name."; padding: 6px 2px; font-size: .8rem; color: var(--faint); }
  /* A sheet taller than the screen scrolls. Nothing in it is squeezed to make it fit: the notes
     box of the scouting sheet was the one part that could shrink, and on a short phone it shrank to a sliver. */
  .ph-sheet > * { flex-shrink: 0; }
  #ph-mynote { min-height: 84px; }
  /* The scouting sheet does not scroll as a whole: its ratings do, and the notes and Done keep their place under them. */
  .ph-sheet.ph-scout { overflow: hidden; }
  .ph-sheet.ph-scout > #ph-rates { flex: 1 1 auto; min-height: 0; overflow-y: auto; overscroll-behavior: contain; -webkit-overflow-scrolling: touch;
    display: flex; flex-direction: column; gap: 6px; margin: 0 -20px; padding: 0 20px 4px; outline: 0; }
  .ph-sheet.ph-scout > #ph-rates > * { flex-shrink: 0; }
  .ph-sheet.ph-scout > #ph-rates > .ph-dim { margin: 0; }
  .ph-sheet.ph-scout > #ph-rates.more { -webkit-mask-image: linear-gradient(#000 calc(100% - 28px), transparent); mask-image: linear-gradient(#000 calc(100% - 28px), transparent); }
  .ph-sheet.ph-scout > #ph-mynote { min-height: 68px; height: 68px; }
  .ph-sheet.ph-scout .ph-ticks { display: none; }
  .ph-said:empty { display: none; }
  .ph-said { color: var(--warn); }
  .ph-sheet > .ph-dim { margin-top: -6px; }
  .ph-act { display: flex; align-items: center; gap: 10px; width: 100%; min-height: 46px; margin: 0; padding: 9px 12px; border: 1px solid var(--line); border-radius: 10px;
    background: rgba(var(--tint), .02); color: var(--text-2); font: inherit; font-size: .9rem; font-weight: 500; text-align: left; cursor: pointer; }
  .ph-act > span:first-child { min-width: 0; }
  .ph-act small { margin-left: auto; color: var(--faint); font-size: .74rem; white-space: nowrap; text-align: right; }
  .ph-act.on { border-color: var(--accent-ln); background: var(--accent-bg); }
  .ph-act.go { justify-content: center; flex-wrap: wrap; gap: 2px 10px; color: var(--accent-soft); border-color: var(--accent-ln); background: var(--accent-bg); font-weight: 600; }
  .ph-act.go small { flex-basis: 100%; margin: 0; text-align: center; color: var(--accent-soft); opacity: .75; }
  .ph-act.go small:empty { display: none; }
  .ph-act.bad { justify-content: center; color: var(--crit); border-color: var(--crit-ln); background: var(--crit-bg); }
  .ph-act:disabled { opacity: .45; }
  .ph-act select { margin-left: auto; width: auto; min-width: 84px; min-height: 36px; padding: 2px 28px 2px 10px; font-size: 16px; }
  .ph-results { display: flex; flex-direction: column; gap: 6px; min-height: 120px; }
  /* the sliders of the scouting sheet */
  .ph-slide { display: flex; flex-direction: column; gap: 0; padding: 2px 0; font-size: .84rem; color: var(--text-2); }
  .ph-slide output { min-width: 2ch; text-align: right; font-size: 1rem; font-weight: 700; color: var(--text); font-variant-numeric: tabular-nums; }
  .ph-slide output.unset { color: var(--ghost); font-weight: 400; }
  .ph-ticks { display: flex; justify-content: space-between; color: var(--faint); font-size: .68rem; padding: 0 6px; margin-top: -5px; pointer-events: none; }
  .ph-undo { background: none; border: 0; min-height: 0; color: var(--accent); font: inherit; font-size: .74rem; padding: 2px 6px; cursor: pointer; }
  .ph-undo[hidden] { display: none; }
  .ph-page button:focus-visible, .ph-sheet button:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }`;
document.head.appendChild(style);

(async () => {
  ({ call } = await import("./bridge.js"));
  dnd = await import("./web-dnd.js").catch(() => null);
  scoutRatings = await import("./web-ratings.js").catch(() => null);
  assign = await import("./web-assign.js").catch(() => null);
  planner();
  longlist();
})().catch(() => {});
