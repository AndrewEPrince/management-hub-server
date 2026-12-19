// The Off Season pages on a phone — a browser-version addition.
//
// Trade, Trade Board, Tryouts, Draft and Invites keep the hub's own pages here: what the hub
// draws is rearranged into one column rather than drawn a second time. Where a page needs
// something a phone layout adds — tabs, a pinned summary — it sits in a bar beside the page,
// outside what the hub redraws, and what is open is kept as a class on the page's outer
// element. So the hub goes on drawing, saving and refreshing exactly as it does on a computer.

// Which tab is open on each page is kept through a reload (see hub-stay.js).
import { keep, kept } from "./web-stay.js";

const PHONE = window.matchMedia("(max-width: 760px)");
const STILL = window.matchMedia("(prefers-reduced-motion: reduce)");

const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
};
const say = (node, text) => { if (node && node.textContent !== text) node.textContent = text; };
const count = (root, selector) => root.querySelectorAll(selector).length;

/**
 * Sets one page up: marks it as having a phone layout, gives it a bar of its own, and calls
 * `sync` whenever the hub redraws it or the screen changes width.
 */
function page(name, sync, build) {
  const view = document.getElementById(`view-${name}`);
  const host = document.getElementById(`${name}-content`);
  if (!view || !host) return;
  const bar = el("div", `po-bar po-${name}`);
  host.before(bar);
  build?.(bar, view, host);
  let queued = false;
  const run = () => {
    queued = false;
    view.toggleAttribute("data-phone", PHONE.matches);
    if (PHONE.matches) sync?.(bar, view, host);
  };
  // Batched: the hub often changes a page several times in a row.
  const later = () => { if (!queued) { queued = true; setTimeout(run, 0); } };
  new MutationObserver(later).observe(host, { childList: true, subtree: true, attributes: true, attributeFilter: ["class", "checked", "hidden"] });
  host.addEventListener("change", later);
  PHONE.addEventListener("change", run);
  run();
}

/**
 * A search box whose finds open under it: taking the cursor, it is brought up to just under
 * the page's pinned bar, so the finds open on the screen and above the on-screen keyboard
 * rather than off the foot of it. As far as the page can scroll, that is.
 */
function liftWhenUsed(host, bar, id) {
  host.addEventListener("focusin", (e) => {
    if (e.target.id !== id || !PHONE.matches) return;
    const content = document.getElementById("content");
    // A frame later: by then the page has any room to scroll that its styles give it.
    requestAnimationFrame(() => {
      if (document.activeElement !== e.target) return;
      const by = e.target.getBoundingClientRect().top - bar.getBoundingClientRect().bottom - 10;
      if (Math.abs(by) > 4) content?.scrollBy({ top: by, behavior: STILL.matches ? "auto" : "smooth" });
    });
  });
}

/** A row of tabs whose choice is one class on the page: `prefix-key`. */
function tabs(bar, view, prefix, keys) {
  const seg = el("div", "po-seg");
  for (const key of keys) {
    const b = el("button", null, key);
    b.dataset.tab = key;
    b.addEventListener("click", () => choose(key));
    seg.append(b);
  }
  const choose = (key) => {
    for (const k of keys) view.classList.toggle(`${prefix}-${k}`, k === key);
    for (const b of seg.children) b.classList.toggle("on", b.dataset.tab === key);
    keep(`tab:${prefix}`, key);
  };
  bar.append(seg);
  // The tab that was open before a reload, else the first.
  const before = kept(`tab:${prefix}`);
  choose(keys.includes(before) ? before : keys[0]);
  return { label: (key, text) => say(seg.querySelector(`[data-tab="${key}"]`), text), choose };
}

// ---- Trade: your picks and theirs, a tab each, with the balance held at the top ----

page("trade", (bar, view, host) => {
  // On a phone only the tiers both franchises hold picks in are shown: with one side per
  // tab, a tier the other side has nothing in is just a row to scroll past. The hub's own
  // switch does the filtering; it is turned on here and kept out of sight.
  const common = host.querySelector("#tc-common");
  if (common && !common.checked) { common.checked = true; common.dispatchEvent(new Event("change", { bubbles: true })); return; }

  const give = count(host, '.tc[data-side="mine"].sel, .tc[data-side="mine"].sel-keeper') + count(host, ".tp-row.out");
  const get = count(host, '.tc[data-side="theirs"].sel, .tc[data-side="theirs"].sel-keeper') + count(host, ".tp-row.in");
  bar.tabs.label("give", `You give${give ? ` · ${give}` : ""}`);
  bar.tabs.label("get", `You get${get ? ` · ${get}` : ""}`);
  bar.tabs.label("message", "Message");

  // The balance, copied up from the page so it stays in view while the picks scroll.
  const bal = host.querySelector(".tc-bal");
  const totals = [...host.querySelectorAll(".tc-head b")].map((b) => b.textContent);
  bar.hidden = !bal;
  if (!bal) return;
  bar.balance.className = `po-bal ${bal.classList.contains("gain") ? "gain" : bal.classList.contains("loss") ? "loss" : ""}`;
  say(bar.balance.firstElementChild, bal.querySelector(".n")?.textContent ?? "");
  say(bar.balance.lastElementChild, `${bal.querySelector(".l")?.textContent ?? ""}${totals.length === 2 ? ` · give ${totals[0]} · get ${totals[1]}` : ""}`);
}, (bar, view, host) => {
  // The player search is the last thing on the page, and its finds open under it.
  liftWhenUsed(host, bar, "tp-q");
  bar.balance = el("div", "po-bal");
  bar.balance.append(el("b"), el("span"));
  bar.append(bar.balance);
  bar.tabs = tabs(bar, view, "pot", ["give", "get", "message"]);
});

// ---- Trade Board: the lanes one under another. Rearranged by the styles alone. ----

page("board");

// ---- Tryouts: the round, or the players; sessions behind a button ----

page("tryout", (bar, view, host) => {
  const title = host.querySelector(".ty-title")?.textContent;
  const tier = host.querySelector(".ty-bar .ty-tag")?.textContent;
  say(bar.session.firstElementChild, title ? `${tier ? `${tier} · ` : ""}${title}` : "Pick or start a session");
  const round = host.querySelector(".ty-runner .ty-rhead h2")?.textContent.replace(/\s+/g, " ").trim();
  bar.tabs.label("round", round || "Round");
  bar.tabs.label("players", `Players ${count(host, ".ty-card:not(.out)")}`);
  bar.querySelector(".po-seg").hidden = !title;
  // A session started from the list of sessions closes the list (see the build below).
  const open = host.querySelector(".ty-sess.on")?.dataset.session ?? "";
  if (bar.open != null && open && open !== bar.open && view.classList.contains("poy-sessions")) bar.sessions(false);
  bar.open = open;

  // A − and a + beside each score, so a series is scored without the keyboard coming up.
  for (const input of host.querySelectorAll(".ty-in")) {
    if (input.previousElementSibling?.classList.contains("po-step")) continue;
    const step = (by, text) => {
      const b = el("button", "po-step", text);
      b.type = "button";
      b.setAttribute("aria-label", `${by > 0 ? "Add one to" : "Take one from"} ${input.dataset.side}`);
      b.addEventListener("click", () => {
        const now = input.value.trim() === "" ? 0 : Number(input.value);
        input.value = String(Math.max(0, now + by));
        input.dispatchEvent(new Event("change", { bubbles: true }));
      });
      return b;
    };
    input.before(step(-1, "−"));
    input.after(step(1, "+"));
  }
}, (bar, view, host) => {
  bar.session = el("button", "po-dd");
  bar.session.append(el("span"), el("i", null, "⌄"));
  const done = el("button", "po-done", "Done");
  const sessions = (on) => { view.classList.toggle("poy-sessions", on); done.hidden = !on; };
  bar.session.addEventListener("click", () => sessions(true));
  done.addEventListener("click", () => sessions(false));
  done.hidden = true;
  view.append(done);
  // Choosing a session is the reason the list was opened, so it closes itself. Starting one
  // asks for a name and a day first, and that can be cancelled: the list closes when a new
  // session has in fact been made (the sync above sees the open session change), so Cancel
  // comes back to the list being chosen from.
  host.addEventListener("click", (e) => { if (e.target.closest(".ty-sess")) sessions(false); });
  bar.sessions = sessions;
  // The add-a-player box: its finds open under it, so it comes up under the bar when used.
  liftWhenUsed(host, bar, "ty-q");
  bar.append(bar.session);
  bar.tabs = tabs(bar, view, "poy", ["round", "players"]);
});

// ---- Draft: the shortlist in rank order. Rearranged by the styles alone. ----

page("draft");

// ---- Invites: who is still to be invited comes first ----

page("invites", (bar, view, host) => {
  const all = count(host, ".iv-card");
  const invited = count(host, '.iv-card input[data-flag="invited"]:checked');
  const joined = count(host, '.iv-card input[data-flag="joined"]:checked');
  bar.hidden = all === 0;
  say(bar.progress.firstElementChild, `${invited} of ${all} invited · ${joined} joined`);
  bar.progress.lastElementChild.firstElementChild.style.width = `${all ? (100 * invited) / all : 0}%`;
  bar.tabs.label("todo", `To invite ${all - invited}`);
  bar.tabs.label("invited", `Invited ${invited}`);
  bar.tabs.label("all", `All ${all}`);
}, (bar, view) => {
  bar.progress = el("div", "po-prog");
  const track = el("div", "po-track");
  track.append(el("i"));
  bar.progress.append(el("span"), track);
  bar.append(bar.progress);
  bar.tabs = tabs(bar, view, "poi", ["todo", "invited", "all"]);
});

const style = document.createElement("style");
style.textContent = `
  .po-bar, .po-done { display: none; }
  @media (max-width: 760px) {
    /* ---- shared: the pinned bar, segmented tabs, the big Done ---- */
    .view[data-phone] > .po-bar { display: flex; flex-direction: column; gap: 8px; position: sticky; top: 0; z-index: 6;
      padding: 10px 14px; background: rgba(var(--ground), .86); backdrop-filter: blur(14px); border-bottom: 1px solid var(--line); }
    .view[data-phone] > .po-bar[hidden], .view[data-phone] > .po-bar:empty { display: none; }
    /* The top bar names the page: the drawn eyebrows and the page titles under them go. */
    #view-trade[data-phone] .tc-bar h1::before, #view-board[data-phone] .bd-bar h1::before, #view-invites[data-phone] .iv-bar h2::before,
    #view-draft[data-phone] #draft-content::before, #view-draft[data-phone] #draft-content::after { display: none; }
    #view-invites[data-phone] .iv-bar h2, #view-tryout[data-phone] .ty-title { font-size: 1.15rem; letter-spacing: -.03em; }
    /* A faint wash inside a drawn edge, so the tabs read as one control on the dark bar too. A black well under
       the bar's blur showed no edge and left a dark smudge beside the tabs not chosen. */
    .po-seg { display: flex; gap: 4px; padding: 3px; border-radius: 9px; background: rgba(var(--tint), .04); box-shadow: inset 0 0 0 1px var(--line); }
    .po-seg[hidden] { display: none; }
    /* The tabs not chosen are still tabs to tap, so they take the same grey as the desktop tabs, not the faint one that reads as disabled. */
    .po-seg button { flex: 1; min-height: 0; padding: 8px 6px; background: transparent; border: 0; border-radius: 7px; color: var(--dim); font: inherit; font-size: .75rem; font-weight: 550; white-space: nowrap; cursor: pointer; }
    .po-seg button:not(.on):hover { color: var(--text-2); }
    .po-seg button.on { color: var(--seg-on-tx); background: var(--seg-on); box-shadow: inset 0 0 0 1px rgba(var(--tint), .05); }
    .po-done { display: block; position: fixed; z-index: 31; left: 12px; right: 12px; bottom: calc(12px + env(safe-area-inset-bottom, 0px)); height: 44px; min-height: 0;
      border-radius: 10px; border: 1px solid transparent; background: linear-gradient(135deg, var(--accent-soft), var(--accent)); color: var(--accent-ink);
      box-shadow: 0 0 20px rgba(67, 214, 231, .25), var(--shadow-pop); font: inherit; font-size: .9rem; font-weight: 650; cursor: pointer; }
    .po-done[hidden] { display: none; }
    /* By day a black well turns grey and heavy, so the tabs sit in a soft wash the white chosen
       button stands out from, and the Done glow takes the deeper teal the light accent uses. */
    :root[data-theme="light"] .po-seg { background: rgba(var(--tint), .07); }
    :root[data-theme="light"] .po-done { box-shadow: 0 0 16px rgba(8, 151, 170, .22), var(--shadow-pop); }
    #view-trade[data-phone],#view-board[data-phone], #view-tryout[data-phone], #view-draft[data-phone], #view-invites[data-phone] { padding: 0; }
    #view-trade[data-phone] > #trade-content, #view-board[data-phone] > #board-content, #view-tryout[data-phone] > #tryout-content,
    #view-draft[data-phone] > #draft-content, #view-invites[data-phone] > #invites-content { padding: 14px 14px 48px; }

    /* ---- Trade ---- */
    .po-bal { display: flex; align-items: baseline; gap: 8px; font-size: .74rem; color: var(--dim); font-variant-numeric: tabular-nums; }
    .po-bal b { font-size: 1.3rem; font-weight: 700; letter-spacing: -.04em; color: var(--text); } .po-bal.gain b { color: var(--ok); } .po-bal.loss b { color: var(--crit); }
    #view-trade[data-phone] .tc-bar { flex-wrap: wrap; gap: 8px; margin-bottom: 10px; }
    #view-trade[data-phone] .tc-bar h1, #view-trade[data-phone] .tc-bar .tc-bal, #view-trade[data-phone] .tc-bar .tc-sp { display: none; }
    #view-trade[data-phone] .tc-vs { flex: 1; min-width: 0; }
    #view-trade[data-phone] .tc-vs select { flex: 1; min-width: 0; font-size: 16px; }
    #view-trade[data-phone] .tc-legend { gap: 6px 12px; font-size: .74rem; }
    #view-trade[data-phone] .tc-toggle:has(#tc-common) { display: none; }
    #view-trade[data-phone] .tc-head, #view-trade[data-phone] .tc-band { grid-template-columns: 88px minmax(0, 1fr); gap: 10px; }
    /* The tier column is too narrow for "free: you / them" beside "tier", so the key goes whole on the line under it,
       the way each tier's "N / M free" sits under its name, rather than breaking wherever the width runs out. */
    #view-trade[data-phone] .tc-head small { display: block; margin-top: 2px; white-space: nowrap; }
    #view-trade[data-phone].pot-give .tc-head > :nth-child(3), #view-trade[data-phone].pot-give .tc-band > :nth-child(3),
    #view-trade[data-phone].pot-get .tc-head > :nth-child(2), #view-trade[data-phone].pot-get .tc-band > :nth-child(2) { display: none; }
    /* The chips are what a trade is built from, so on a phone they grow past the desktop's fixed 26px to a size a thumb can hit. */
    #view-trade[data-phone] .tc { height: auto; min-height: 36px; padding: 6px 10px; font-size: .84rem; }
    #view-trade[data-phone] .tc-now { gap: 6px; }
    #view-trade[data-phone].pot-give .tp-row.in, #view-trade[data-phone].pot-get .tp-row.out { display: none; }
    #view-trade[data-phone].pot-message :is(.tc-legend, .tc-note, .tc-head, .tc-bands, .tc-players) { display: none; }
    #view-trade[data-phone]:not(.pot-message) .tc-out { display: none; }
    #view-trade[data-phone] .tc-out { margin-top: 0; padding-top: 0; border-top: 0; }
    #view-trade[data-phone] .tp-row { grid-template-columns: 40px minmax(0, 1fr) auto 28px; grid-template-areas: "dir name val del" "dir to to to"; gap: 3px 8px; padding: 9px 8px; }
    /* These are kept to the rows: the search hits use the same class names, and a hit's grid has no named areas,
       so the name would fall into a 0px column and the hit would show only the franchise. */
    #view-trade[data-phone] .tp-row .tp-dir { grid-area: dir; } #view-trade[data-phone] .tp-row .tp-name { grid-area: name; }
    #view-trade[data-phone] .tp-row .tp-val { grid-area: val; } #view-trade[data-phone] .tp-row .tp-del { grid-area: del; }
    #view-trade[data-phone] .tp-row .tp-to { grid-area: to; font-size: .74rem; }
    #view-trade[data-phone] .tp-row :is(.tp-tier, .tp-mmr, .tp-keep) { display: none; }
    /* A hit is one row a thumb can tap: the name, the MMR and the franchise it comes from. */
    #view-trade[data-phone] .tp-hit { grid-template-columns: minmax(0, 1fr) auto minmax(0, 38%); align-items: center; min-height: 44px; gap: 8px; }
    #view-trade[data-phone] .tp-hit :is(.tp-tier, .tp-keep) { display: none; }
    #view-trade[data-phone] .tp-hit :is(.tp-name, .tp-from) { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    #view-trade[data-phone] .tp-search input { width: 100%; box-sizing: border-box; font-size: 16px; }
    /* The search box is the last thing on the page and its finds open under it, off the foot of the screen. While
       it is in use the page has room below to scroll, and the box is brought up under the pinned bar (see the
       focusin below), so the finds are on the screen. */
    #view-trade[data-phone] > #trade-content:has(#tp-q:focus, #tp-results.open) { padding-bottom: 70vh; }
    #view-trade[data-phone] .tp-results { max-height: min(280px, 40vh); overscroll-behavior: contain; }
    #view-trade[data-phone] #tc-text { font-size: 16px; }

    /* ---- Trade Board: the lanes one under another, dialogs as bottom sheets ---- */
    #view-board[data-phone] .bd-bar { flex-wrap: wrap; gap: 6px 10px; margin-bottom: 12px; }
    #view-board[data-phone] .bd-bar h1 { display: none; }
    #view-board[data-phone] .bd-hint { order: 5; flex-basis: 100%; }
    #view-board[data-phone] .bd-lanes { display: flex; flex-direction: column; gap: 12px; }
    #view-board[data-phone] .bd-lane { min-height: 0; }
    #view-board[data-phone] .bd-scrim { align-items: flex-end; padding: 0; }
    #view-board[data-phone] .bd-dialog, #view-board[data-phone] .bd-dialog.bd-wide { max-width: none; max-height: 90vh; max-height: min(90dvh, calc(var(--vv-h, 100dvh) * .9)); overflow-y: auto; border-radius: 16px 16px 0 0; border-bottom: 0;
      padding-bottom: calc(16px + env(safe-area-inset-bottom, 0px)); }
    #view-board[data-phone] .bd-dialoghead { flex-wrap: wrap; }
    /* (That cap is what can be seen: vh counts the room under the address bar, and --vv-h is what the keyboard
       leaves, see web-sheets.js.) The sheet is the one thing that scrolls: the list of picks is not a second
       scroll box inside it, and the head, with the ×, stays at the top however far down the list goes. */
    #view-board[data-phone] .bd-bands { max-height: none; overflow: visible; }
    #view-board[data-phone] .bd-dialoghead { position: sticky; top: 0; z-index: 2; background: var(--surface); }
    /* The foot's negative margin was cut for the desktop's 18px of padding; here the padding differs, and the
       foot hung 2px out of the sheet. */
    #view-board[data-phone] .bd-dialogfoot { margin-bottom: calc(-16px - env(safe-area-inset-bottom, 0px)); padding-bottom: calc(14px + env(safe-area-inset-bottom, 0px)); }
    /* The title, futures and the close don't fit on one row beside the hint, so the hint goes under them, as the
       trade-kind sheet does it, and the close stays at the right at a size a thumb can hit. Futures keeps its auto
       margin, which carries the close to the right with it; with no futures, the close keeps its own. The close's
       negative margins let its bigger tap area overhang the padding, so the head is no taller and the × sits where it did. */
    #view-board[data-phone] .bd-dialoghead { row-gap: 4px; }
    #view-board[data-phone] .bd-dialoghead .bd-pickhint { order: 9; flex-basis: 100%; white-space: normal; }
    #view-board[data-phone] .bd-dialoghead .bd-close { min-width: 44px; min-height: 44px; margin-top: -8px; margin-bottom: -8px; margin-right: -8px; }
    #view-board[data-phone] .bd-typeit { grid-template-columns: 1fr 1fr; }
    #view-board[data-phone] .bd-typeit .bd-or { grid-column: 1 / -1; }
    #view-board[data-phone] .bd-typeit input { grid-column: 1 / -1; font-size: 16px; }
    /* The words across the top, then the tier and Add side by side under them. */
    #view-board[data-phone] .bd-typeit input { order: 1; }
    #view-board[data-phone] .bd-typeit select { order: 2; }
    #view-board[data-phone] .bd-typeit button { order: 3; min-height: 40px; }
    #view-board[data-phone] .bd-dialog :is(input[type="text"], textarea, select) { font-size: 16px; }
    #view-board[data-phone] .bd-chip { min-height: 32px; padding: 0 10px; font-size: .8rem; }

    /* ---- Tryouts: sessions behind a button, the round or the players ---- */
    .po-dd { display: flex; align-items: center; gap: 8px; width: 100%; height: 40px; min-height: 0; padding: 0 12px; background: rgba(var(--tint), .04); border: 1px solid var(--line-strong); border-radius: 10px;
      color: var(--text-2); font: inherit; font-size: .84rem; font-weight: 600; text-align: left; cursor: pointer; }
    .po-dd span { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .po-dd i { font-style: normal; color: var(--faint); }
    #view-tryout[data-phone] .ty-wrap { display: block; }
    #view-tryout[data-phone] .ty-tiers { display: none; }
    #view-tryout[data-phone].poy-sessions .ty-tiers { display: flex; position: fixed; inset: 0; z-index: 30; background: var(--bg); overflow-y: auto;
      padding: calc(16px + env(safe-area-inset-top, 0px)) 16px calc(84px + env(safe-area-inset-bottom, 0px)); }
    #view-tryout[data-phone] button.ty-sess { min-height: 44px; padding: 10px 12px; font-size: .9rem; white-space: normal; }
    #view-tryout[data-phone] button.ty-newbtn { min-height: 32px; padding: 0 12px; font-size: .78rem; }
    /* Once the bar wraps, the title sits centred on the date and Rename beside it, as it did before; the desktop
       keeps its bottom alignment, and the small bottom margins that served it would pull the controls up here. */
    #view-tryout[data-phone] .ty-bar { flex-wrap: wrap; align-items: center; padding-bottom: 10px; }
    #view-tryout[data-phone] .ty-bar > .web-tywhen, #view-tryout[data-phone] .ty-bar > button.pv-tab, #view-tryout[data-phone] .ty-bar > .web-tygo { margin-bottom: 0; }
    #view-tryout[data-phone] .ty-bar .ty-tag { display: none; }
    #view-tryout[data-phone].poy-round .ty-roster, #view-tryout[data-phone].poy-players .ty-runner { display: none; }
    #view-tryout[data-phone] .ty-roster { margin-top: 0; }
    #view-tryout[data-phone] .ty-runner { padding: 12px; }
    /* minmax(0, ...) lets the column be narrower than a long name that will not wrap, so the name ends in "…"
       instead of pushing every card, its × and its notes past the right edge. */
    #view-tryout[data-phone] .ty-lobbies, #view-tryout[data-phone] .ty-cards { grid-template-columns: minmax(0, 1fr); }
    #view-tryout[data-phone] .ty-vs { grid-template-columns: 1fr 1fr; grid-template-areas: "b o" "s s"; gap: 10px; }
    #view-tryout[data-phone] .ty-side.b { grid-area: b; } #view-tryout[data-phone] .ty-side.o { grid-area: o; }
    #view-tryout[data-phone] .ty-p { font-size: .92rem; padding: 3px 0; }
    #view-tryout[data-phone] .ty-score { grid-area: s; padding-top: 4px; display: flex; flex-wrap: wrap; align-items: center; justify-content: center; gap: 4px; }
    /* The four steppers keep their 40px and the two scores give way instead: they count as nothing when the row is
       laid out, so the row never wraps on a narrow phone, then grow into the room left, up to 48px. */
    #view-tryout[data-phone] .ty-in { flex: 1 1 0; width: auto; min-width: 34px; max-width: 48px; min-height: 40px; padding: 4px 0; text-align: center; font-size: 1.3rem; font-weight: 700; -moz-appearance: textfield; }
    #view-tryout[data-phone] .ty-in::-webkit-outer-spin-button, #view-tryout[data-phone] .ty-in::-webkit-inner-spin-button { -webkit-appearance: none; margin: 0; }
    #view-tryout[data-phone] .ty-colon { margin: 0 4px; }
    #view-tryout[data-phone] .ty-cap { flex-basis: 100%; }
    .po-step { width: 40px; height: 40px; min-height: 0; padding: 0; border-radius: 10px; border: 1px solid var(--line-strong); background: rgba(var(--tint), .04); color: var(--text-2); font: inherit; font-size: 1.3rem; line-height: 1; cursor: pointer; }
    #view-tryout[data-phone] .ty-rhead { gap: 6px 10px; }
    /* Who sits out can run long, so it takes its own line under the round, and ‹ › stay together at the right of the title row. */
    #view-tryout[data-phone] .ty-rhead .ty-bench { order: 9; flex-basis: 100%; }
    #view-tryout[data-phone] .ty-hint { display: none; }
    /* min-width 0, and a search box with no width of its own: a text box is otherwise as wide
       as twenty letters whatever the screen, which pushed the line past the edge at 360. */
    #view-tryout[data-phone] .ty-add { flex-basis: 100%; min-width: 0; }
    /* The Longlist button and the search box share the line; either one's list is as wide as
       the line and no wider, so it cannot hang off the side of a narrow phone. */
    #view-tryout[data-phone] .ty-qin { flex: 1 1 0; min-width: 0; width: 0; min-height: 40px; box-sizing: border-box; font-size: 16px; }
    #view-tryout[data-phone] button.ty-llbtn { min-height: 40px; padding: 0 12px; font-size: .82rem; }
    #view-tryout[data-phone] .ty-results { left: 0; right: 0; width: auto; max-width: none; max-height: 50vh; max-height: max(96px, min(50dvh, calc(var(--vv-h, 100dvh) - 230px))); overscroll-behavior: contain; }
    #view-tryout[data-phone] button.ty-result { min-height: 44px; align-items: center; }
    #view-tryout[data-phone] button.ty-result:not([data-pick]) { grid-template-columns: minmax(0,1fr) 44px 60px 70px; }
    #view-tryout[data-phone] .ty-pickrow > button.ty-result { grid-template-columns: minmax(0,1fr) 60px 62px; }
    #view-tryout[data-phone] .ty-pickrow .mm { display: none; }
    #view-tryout[data-phone] .ty-pickrow .nm { align-items: center; }
    #view-tryout[data-phone] button.ty-unv { width: 40px; font-size: 18px; }
    #view-tryout[data-phone] input.ty-llq { min-height: 40px; font-size: 16px; }
    #view-tryout[data-phone] .ty-note { font-size: 16px; }
    #view-tryout[data-phone] button.ty-pin, #view-tryout[data-phone] button.ty-leave { height: 36px; padding: 0 12px; font-size: .78rem; }
    /* Scout opens the rating sheet, so it is as tall as the other things a finger presses on a card. */
    #view-tryout[data-phone] button.ty-scout { height: 36px; padding: 0 14px; font-size: .78rem; }
    /* So are the list button, Invite to next and the DND call beside and below it. */
    #view-tryout[data-phone] button.ty-sl, #view-tryout[data-phone] button.ty-inv { height: 36px; padding: 0 10px; font-size: .78rem; }
    #view-tryout[data-phone] button.ty-v { height: 36px; padding: 0 14px; font-size: .78rem; }
    #view-tryout[data-phone] .ty-acts { gap: 6px; }
    #view-tryout[data-phone] .ty-dot { width: 28px; height: 28px; }

    /* ---- Draft ---- */
    #view-draft[data-phone] .df-row { grid-template-columns: 24px minmax(0, 1fr) auto auto; grid-template-areas: "rank name kpr mmr" "rank where where pick" "rank note note note";
      gap: 2px 8px; padding: 10px 10px; align-items: baseline; }
    #view-draft[data-phone] .df-rank { grid-area: rank; } #view-draft[data-phone] .df-name { grid-area: name; font-size: .9rem; }
    #view-draft[data-phone] .df-kpr { grid-area: kpr; } #view-draft[data-phone] .df-mmr { grid-area: mmr; }
    #view-draft[data-phone] .df-where { grid-area: where; } #view-draft[data-phone] .df-pick { grid-area: pick; text-align: right; }
    #view-draft[data-phone] .df-note { grid-area: note; white-space: normal; }
    #view-draft[data-phone] .df-note:empty, #view-draft[data-phone] .df-pick:empty { display: none; }
    /* Welcoming a drafted player is done on the Invites page; this list is for watching the draft. */
    #view-draft[data-phone] .df-inv { display: none; }
    #view-draft[data-phone] .df-bar { gap: 8px; }
    #view-draft[data-phone] .df-bar .df-sp { display: none; }
    #view-draft[data-phone] .df-bar select { flex: 1 1 100%; font-size: 16px; }
    #view-draft[data-phone] .df-counts { flex: 1 1 100%; justify-content: space-between; font-size: .78rem; }
    #view-draft[data-phone] .df-pool { flex: 1; font-size: .74rem; }

    /* ---- Invites ---- */
    .po-prog { display: flex; flex-direction: column; gap: 6px; font-size: .78rem; color: var(--dim); font-variant-numeric: tabular-nums; }
    .po-track { height: 5px; border-radius: 99px; background: rgba(var(--tint), .055); overflow: hidden; }
    .po-track i { display: block; height: 100%; border-radius: inherit; background: linear-gradient(90deg, #5fc9a4, var(--ok)); transition: width .3s ease; }
    /* The pale mint start washes out on white; a mid green leads into the darker day green. */
    :root[data-theme="light"] .po-track i { background: linear-gradient(90deg, #3fae84, var(--ok)); }
    #view-invites[data-phone].poi-todo .iv-card:has(input[data-flag="invited"]:checked),
    #view-invites[data-phone].poi-invited .iv-card:not(:has(input[data-flag="invited"]:checked)),
    #view-invites[data-phone].poi-todo .iv-tier:not(:has(input[data-flag="invited"]:not(:checked))),
    #view-invites[data-phone].poi-invited .iv-tier:not(:has(input[data-flag="invited"]:checked)) { display: none; }
    #view-invites[data-phone] .iv-bar { gap: 6px; }
    #view-invites[data-phone] .iv-bar h2 { flex-basis: 100%; font-size: 1.1rem; }
    #view-invites[data-phone] .iv-card { padding: 14px; }
    #view-invites[data-phone] .iv-top { gap: 6px 9px; }
    #view-invites[data-phone] .iv-chk { font-size: .82rem; gap: 6px; padding: 4px 0; }
    #view-invites[data-phone] .iv-chk input { width: 18px; height: 18px; }
    /* No margin under the buttons: the message box keeps its own space above it when it opens, and a closed card
       would otherwise end in an empty band under "preview". */
    #view-invites[data-phone] .iv-ctl { flex-wrap: wrap; gap: 8px; margin: 10px 0 0; }
    #view-invites[data-phone] button.iv-copy, #view-invites[data-phone] button.iv-dm { flex: 1 1 0; min-height: 40px; padding: 0 8px; font-size: .84rem; }
    #view-invites[data-phone] button.iv-copy::before { content: "1. "; } #view-invites[data-phone] button.iv-dm::before { content: "2. "; }
    #view-invites[data-phone] .iv-ctl .df-sp { display: none; }
    /* "preview" is a whole-width row a thumb can hit, lined up with the buttons above it. Its negative margins give
       back the room the taller row takes, so the card keeps even space above and below, and a tap leaves no box drawn. */
    #view-invites[data-phone] .iv-peek { flex-basis: 100%; min-height: 40px; margin: -8px 0 -10px; padding: 0; text-align: left; }
    #view-invites[data-phone] .iv-peek:hover { border-color: transparent; background: transparent; }
    #view-invites[data-phone] .iv-fields { grid-template-columns: 1fr; }
    #view-invites[data-phone] :is(.iv-fields input, #iv-template, .iv-msg) { font-size: 16px; }
  }`;
document.head.appendChild(style);
