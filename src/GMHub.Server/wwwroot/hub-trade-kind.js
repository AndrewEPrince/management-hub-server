// The Trade Board's Trade Up and Trade Down lanes, asking what kind of trade first — a
// browser-version addition (served as /hub/scripts/web-tradekind.js).
//
// The hub's Trade Board is its own code and is unchanged. Its "+ add" on Trade Up or Trade
// Down is caught here before the hub sees it, and a card asks which kind of trade it is:
//
//   - "... to a round": one of your picks, then the round you want to reach with it. The entry
//     reads "3rd Round (40) → 2nd Round" and is filed against that pick, as a picked chip is.
//   - "... a pick": exactly what the board did before. The click is handed on to the hub, which
//     opens its own picker for the lane.
//
// Both keep the "or type it" box. The other lanes, and editing a card, are the hub's as ever.

import { call } from "./bridge.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

const LANES = {
  trade_up: { label: "Trade Up", dir: "up" },
  trade_down: { label: "Trade Down", dir: "down" },
};

// The board's own wording, copied from board.js (which does not export it), so an entry made
// here reads exactly like one made there.
function ordinal(n) {
  const teen = n % 100;
  if (teen >= 11 && teen <= 13) return `${n}th`;
  return `${n}${["th", "st", "nd", "rd"][n % 10] ?? "th"}`.replace(/(\d)(?:th)(?=st|nd|rd)/, "$1");
}

/** "1st Round (16)", or "3rd Round S28 future". */
function pickText(p, nextSeason) {
  return p.isFuture
    ? `${ordinal(p.round)} Round ${nextSeason} future`
    : `${ordinal(p.round)} Round (${p.overallNumber})`;
}

const groupBy = (items, key) => {
  const out = {};
  for (const item of items) (out[key(item)] ??= []).push(item);
  return out;
};

// ---- what is open ----

let st = null;          // { lane, scrim, step: "kind"|"pick"|"round", pick, loading, data, options, rounds, futures, busy, error, loadError }
let passing = false;    // a click being handed on to the hub's own picker

const addButton = (lane) => document.querySelector(`#board-content .bd-add[data-lane="${lane}"]`);

// Caught on the way down, before the hub's own handler on the button.
document.addEventListener("click", (e) => {
  if (passing) return;
  const button = e.target instanceof Element ? e.target.closest("#board-content .bd-add[data-lane]") : null;
  if (!button || !LANES[button.dataset.lane]) return;
  e.preventDefault();
  e.stopImmediatePropagation();
  openKind(button.dataset.lane);
}, true);

document.addEventListener("keydown", (e) => {
  if (!st || e.key !== "Escape") return;
  e.stopPropagation();   // the board's own Escape has nothing open to close
  close();
}, true);

/** Everything the round path needs, read fresh: the board (what is on the lane), your picks,
 *  and how many rounds each tier's draft has. */
function load() {
  return Promise.all([
    call("board.get"),
    call("board.options"),
    fetch("/api/board/rounds", { cache: "no-store", headers: { "X-GMHub-Request": "1" } })
      .then((r) => (r.ok ? r.json() : null)).catch(() => null),
  ]).then(([data, options, rounds]) => ({ data, options, rounds }));
}

function openKind(lane) {
  close({ refocus: false });
  const scrim = document.createElement("div");
  scrim.className = "bd-scrim tk-scrim";
  scrim.addEventListener("click", (e) => { if (e.target === scrim) close(); });
  // Inside the board's page, so the phone layout's bottom-sheet styles apply to it too; but
  // outside what the hub redraws, so a redraw leaves it be.
  (document.getElementById("view-board") ?? document.body).appendChild(scrim);
  st = { lane, scrim, step: "kind", pick: null, data: null, options: null, rounds: null, futures: false, busy: false, error: null, loadError: null, loading: null };
  st.loading = load();
  st.loading.catch(() => {});   // shown if the round path is chosen; otherwise never needed
  addButton(lane)?.classList.add("open");
  draw();
}

function close({ refocus = true } = {}) {
  if (!st) return;
  const { scrim, lane } = st;
  st = null;
  scrim.remove();
  const button = addButton(lane);
  button?.classList.remove("open");
  if (refocus) button?.focus({ preventScroll: true });
}

/** "... a pick": the hub's own picker, exactly as before. */
function handOn(lane) {
  close({ refocus: false });
  const button = addButton(lane);
  if (!button) return;
  passing = true;
  try { button.click(); } finally { passing = false; }
}

async function chooseRound() {
  st.step = "pick";
  st.error = null;
  draw();
  const mine = st;
  try {
    const got = await mine.loading;
    if (st !== mine) return;
    // Read once; after that, what is on the lane is kept up to date by the typed box.
    if (!mine.options) Object.assign(mine, got);
  } catch (err) {
    if (st !== mine) return;
    mine.loadError = `could not load your picks — ${err.message}`;
  }
  draw();
}

// ---- rounds ----

/** The last round of the draft this pick is in: the tier's own, from the synced draft board. */
function lastRound(p) {
  const kind = p.isFuture ? "future" : "current";
  const tiers = st.rounds?.tiers ?? [];
  let n = tiers.find((t) => t.tierId === p.tierId)?.[kind] ?? null;
  if (n == null) {
    const known = tiers.map((t) => t[kind]).filter((v) => v != null);
    n = known.length ? Math.max(...known) : null;
  }
  if (n == null && p.isFuture) n = st.rounds?.futureDefault ?? null;
  // Never fewer than the picks you hold in that draft.
  const own = st.options.picks.filter((q) => q.tierId === p.tierId && !!q.isFuture === !!p.isFuture).map((q) => q.round);
  return Math.max(n ?? 0, p.round, ...own);
}

/** The rounds this pick could be traded to: earlier ones going up, later ones going down. */
function targets(p) {
  const out = [];
  if (LANES[st.lane].dir === "up") for (let r = 1; r < p.round; r++) out.push(r);
  else for (let r = p.round + 1, last = lastRound(p); r <= last; r++) out.push(r);
  return out;
}

const pickKey = (p) => `${p.tierId}:${p.round}:${p.isFuture ? "null" : p.overallNumber}`;
const findPick = (key) => st.options?.picks.find((p) => pickKey(p) === key) ?? null;

// ---- drawing ----

function head(title, hint, { back = false, futures = false } = {}) {
  return `
    <header class="bd-dialoghead">
      ${back ? `<button type="button" class="tk-back" data-back>‹ Back</button>` : ""}
      <span class="bd-lanename" id="tk-title">${esc(title)}</span>
      ${hint ? `<span class="bd-pickhint">${esc(hint)}</span>` : ""}
      ${futures ? `
        <label class="bd-futtoggle">
          <input type="checkbox" data-futures ${st.futures ? "checked" : ""} /> futures
        </label>` : ""}
      <button type="button" class="bd-close" data-x title="Close" aria-label="Close">×</button>
    </header>`;
}

function typeIt(tierId = null) {
  return `
    <form class="bd-typeit" data-typeit>
      <span class="bd-or">or type it</span>
      <select name="tier" aria-label="Tier">
        ${(st.data?.tiers ?? []).map((t) =>
          `<option value="${t.tierId}"${t.tierId === tierId ? " selected" : ""}>${esc(t.name)}</option>`).join("")}
      </select>
      <input name="text" type="text" placeholder="e.g. 2x 4th → 3rd, or a round you want"
             aria-label="Entry" autocomplete="off" spellcheck="false" />
      <button type="submit">Add</button>
    </form>`;
}

function kindCard() {
  const { label, dir } = LANES[st.lane];
  const word = dir === "up" ? "up" : "down";
  return `
    <div class="bd-dialog tk-dialog lane-${st.lane}" role="dialog" aria-modal="true" aria-labelledby="tk-title">
      ${head(`Add to ${label}`, "what kind of trade?")}
      <div class="tk-choices">
        <button type="button" class="tk-choice" data-kind="round">
          <b>Trade ${word} to a round</b>
          <span>Pick one of your picks, then the round you want to ${dir === "up" ? "reach" : "drop to"}.</span>
        </button>
        <button type="button" class="tk-choice" data-kind="pick">
          <b>Trade ${word} a pick</b>
          <span>One of your picks, as the board does now.</span>
        </button>
      </div>
    </div>`;
}

function pickStep() {
  const { label, dir } = LANES[st.lane];
  const shell = (body, extra = "") => `
    <div class="bd-dialog bd-wide tk-dialog lane-${st.lane}" role="dialog" aria-modal="true" aria-labelledby="tk-title">
      ${head(`Add to ${label}`, "pick the one to trade", { back: true, futures: !!st.options })}
      ${body}
      ${extra}
    </div>`;
  if (st.loadError) return shell(`<p class="hint error">${esc(st.loadError)}</p>`);
  if (!st.options) return shell(`<p class="hint">loading your picks…</p>`);

  const taken = new Set(st.data.entries.filter((e) => e.category === st.lane)
    .map((e) => `${e.tierId}:${e.round}:${e.overallNumber}`));
  const picks = st.options.picks.filter((p) => st.futures || !p.isFuture);
  const bands = Object.entries(groupBy(picks, (p) => p.tier)).map(([tier, list]) => `
    <div class="bd-band">
      <div class="bd-bandtier">${esc(tier)}</div>
      <div class="bd-bandpicks">
        ${list.map((p) => {
          const already = taken.has(pickKey(p));
          const none = !already && targets(p).length === 0;
          const keeper = !p.isFree;
          const title = already ? "Already on this lane"
            : none ? (dir === "up"
              ? "A 1st-round pick has no earlier round to trade up to"
              : `The ${ordinal(lastRound(p))} round is the draft's last, so there is no later round to trade down to`)
            : keeper ? `Keeps ${p.keeperNote}` : "";
          return `
            <button type="button" class="bd-chip${already ? " taken" : ""}${none ? " tk-none" : ""}${keeper ? " keeper" : ""}${p.isFuture ? " fut" : ""}"
                    ${already || none ? "disabled" : ""} data-pick="${esc(pickKey(p))}" title="${esc(title)}">
              R${p.round}<span class="s">${p.isFuture ? "fut" : p.overallNumber}</span>
            </button>`;
        }).join("")}
      </div>
    </div>`).join("");

  return shell(`<div class="bd-bands">${bands || `<p class="hint quiet">nothing to pick from</p>`}</div>`,
    `${st.error ? `<p class="hint error">${esc(st.error)}</p>` : ""}${typeIt()}`);
}

function roundStep() {
  const { label, dir } = LANES[st.lane];
  const p = st.pick;
  return `
    <div class="bd-dialog bd-wide tk-dialog lane-${st.lane}" role="dialog" aria-modal="true" aria-labelledby="tk-title">
      ${head(`Add to ${label}`, "pick the round", { back: true })}
      <div class="tk-ask">
        <span class="bd-tier">${esc(p.tier)}</span>
        <span class="tk-q">Trade <b>${esc(pickText(p, st.options.nextSeason))}</b> ${dir} to:</span>
      </div>
      <div class="tk-rounds">
        ${targets(p).map((r) => `<button type="button" class="tk-round" data-round="${r}">${ordinal(r)} Round</button>`).join("")}
      </div>
      ${st.error ? `<p class="hint error">${esc(st.error)}</p>` : ""}
      ${typeIt(p.tierId)}
    </div>`;
}

function draw() {
  if (!st) return;
  st.scrim.innerHTML = st.step === "kind" ? kindCard() : st.step === "pick" ? pickStep() : roundStep();
  wire();
  const first = st.step === "kind" ? ".tk-choice"
    : st.step === "round" ? ".tk-round"
    : ".bd-chip:not(:disabled)";
  (st.scrim.querySelector(first) ?? st.scrim.querySelector('[data-typeit] input[name="text"]') ?? st.scrim.querySelector("[data-x]"))?.focus();
}

function wire() {
  const q = (s) => st.scrim.querySelector(s);
  q("[data-x]")?.addEventListener("click", () => close());

  st.scrim.querySelectorAll("[data-kind]").forEach((b) => b.addEventListener("click", () => {
    if (b.dataset.kind === "pick") handOn(st.lane);
    else chooseRound();
  }));

  q("[data-back]")?.addEventListener("click", () => {
    st.error = null;
    st.step = st.step === "round" ? "pick" : "kind";
    draw();
  });

  q("[data-futures]")?.addEventListener("change", (e) => { st.futures = e.target.checked; draw(); });

  st.scrim.querySelectorAll(".bd-chip[data-pick]").forEach((b) => b.addEventListener("click", () => {
    const pick = findPick(b.dataset.pick);
    if (!pick) return;
    st.pick = pick;
    st.step = "round";
    st.error = null;
    draw();
  }));

  st.scrim.querySelectorAll(".tk-round").forEach((b) => b.addEventListener("click", async () => {
    const mine = st;
    const p = st.pick;
    const target = Number(b.dataset.round);
    const ok = await add({
      tierId: Number(p.tierId),
      category: st.lane,
      text: `${pickText(p, st.options.nextSeason)} → ${ordinal(target)} Round`,
      round: Number(p.round),
      overallNumber: p.isFuture ? null : Number(p.overallNumber),
    });
    // Only this card: if it was closed while the add ran, another may be open by now.
    // The board has been redrawn by now, so close() puts focus on the new "+ add" button.
    if (ok && st === mine) close();
  }));

  const form = q("[data-typeit]");
  form?.addEventListener("submit", async (e) => {
    e.preventDefault();
    const input = form.querySelector('input[name="text"]');
    const text = input.value.trim();
    if (!text) return;
    const mine = st;
    const ok = await add({ tierId: Number(form.querySelector('select[name="tier"]').value), category: st.lane, text });
    // As the board's own box: it stays open, so a run of entries can go in.
    if (ok && st === mine) {
      try { mine.data = await call("board.get"); } catch { /* the lane's marks stay as they were */ }
      if (st !== mine) return;
      draw();
      st.scrim.querySelector('[data-typeit] input[name="text"]')?.focus();
    }
  });
}

/** Adds an entry, then has the board draw itself again with it, and only returns once it has.
 *  False when it was refused. */
async function add(payload) {
  if (!st || st.busy) return false;
  const mine = st;
  mine.busy = true;
  mine.scrim.querySelectorAll("button").forEach((b) => { b.disabled = true; });
  try {
    await call("board.add", payload);
  } catch (err) {
    mine.busy = false;
    if (st === mine) { mine.error = `could not add it — ${err.message}`; draw(); }
    return false;
  }
  await redrawBoard();
  mine.busy = false;
  // Closed while it ran: the "+ add" that took focus then has been replaced since, so focus
  // fell to the page. Put it on the new one, unless something else has it now.
  if (!st) {
    const at = document.activeElement;
    if (!at || at === document.body || !at.isConnected) addButton(mine.lane)?.focus({ preventScroll: true });
  }
  return true;
}

/** The board on screen, drawn again. loadBoardView is the same board.js the page runs, but it
 *  first cuts the board to one "loading…" line while it fetches, which would pull the page
 *  (#content scrolls) back to the top. So the board keeps its height meanwhile, and the page
 *  its place. */
async function redrawBoard() {
  const host = document.getElementById("board-content");
  const scroller = document.getElementById("content");
  const top = scroller?.scrollTop ?? 0;
  const held = host?.style.minHeight ?? "";
  if (host) host.style.minHeight = `${host.offsetHeight}px`;
  try {
    const m = await import("./board.js");
    await m.loadBoardView();
  } catch { /* the board shows its own error */ }
  if (host) host.style.minHeight = held;
  if (scroller) scroller.scrollTop = top;
}

// ---- styles ----

const style = document.createElement("style");
style.textContent = `
  .tk-scrim .bd-dialog:not(.bd-wide) { max-width: 520px; }
  .tk-scrim .bd-dialoghead { align-items: center; }
  .tk-scrim .bd-dialoghead .bd-close { margin-left: auto; }
  .tk-scrim .bd-dialoghead .bd-futtoggle + .bd-close { margin-left: 0; }
  /* the lane's colour marks the dialog's title dot, as it does the lane head */
  .tk-scrim .lane-trade_up { --lc: var(--ok); }
  .tk-scrim .lane-trade_down { --lc: var(--warn); }
  .tk-scrim .bd-dialoghead .bd-lanename::before { content: ""; display: inline-block; width: 7px; height: 7px; margin-right: 9px; vertical-align: 2px;
    border-radius: 50%; background: var(--lc, var(--dim)); box-shadow: 0 0 8px color-mix(in srgb, var(--lc, var(--dim)) 60%, transparent); }
  .tk-back { display: inline-flex; align-items: center; height: 30px; padding: 0 10px; margin-left: -8px; margin-right: 2px; font: inherit; font-size: .76rem; font-weight: 550;
    background: transparent; border: 1px solid transparent; border-radius: 8px; color: var(--dim); cursor: pointer; white-space: nowrap; }
  .tk-back:hover { background: rgba(var(--tint), .05); color: var(--text); text-decoration: none; }
  .tk-choices { display: grid; grid-template-columns: 1fr; gap: 10px; }
  button.tk-choice { display: grid; gap: 3px; width: 100%; text-align: left;
    padding: 12px 14px; min-height: 0; background: rgba(var(--tint), .02); color: var(--text-2);
    border: 1px solid var(--line); border-radius: 10px; font: inherit; font-size: .86rem; cursor: pointer;
    transition: border-color .15s ease, background-color .15s ease; }
  button.tk-choice b { font-size: .86rem; font-weight: 650; color: var(--text); }
  button.tk-choice span { font-size: .76rem; color: var(--dim); line-height: 1.45; }
  .lane-trade_up button.tk-choice, .lane-trade_down button.tk-choice { box-shadow: none; }
  .lane-trade_up button.tk-choice:is(:hover, :focus-visible), .lane-trade_down button.tk-choice:is(:hover, :focus-visible) {
    border-color: var(--accent-ln); background: var(--accent-bg); }
  button.bd-chip.tk-none { opacity: 0.32; cursor: default; }
  .tk-ask { display: flex; flex-direction: column; align-items: flex-start; gap: 8px; }
  .tk-ask .bd-tier { margin: 0; }
  .tk-q { font-size: .86rem; color: var(--dim); }
  .tk-q b { color: var(--accent-soft); font-weight: 650; }
  .tk-rounds { display: flex; flex-wrap: wrap; gap: 8px; }
  button.tk-round { display: inline-flex; align-items: center; justify-content: center; min-width: 110px; height: 36px; padding: 0 14px;
    font: inherit; font-size: .82rem; font-weight: 550; background: rgba(var(--tint), .04); color: var(--text-2);
    border: 1px solid var(--line-strong); border-radius: 10px; cursor: pointer; transition: .15s ease; }
  .lane-trade_up button.tk-round:is(:hover, :focus-visible):not(:disabled), .lane-trade_down button.tk-round:is(:hover, :focus-visible):not(:disabled) {
    border-color: var(--accent-ln); background: var(--accent-bg); color: var(--accent-soft); }
  @media (max-width: 760px) {
    .tk-scrim { align-items: flex-end; padding: 0; }
    /* No taller than what can be seen: dvh where the browser has it (vh counts the room under the address bar),
       and what the keyboard leaves while it is up (--vv-h, web-sheets.js). */
    .tk-scrim .bd-dialog, .tk-scrim .bd-dialog.bd-wide { max-width: none; max-height: 88vh; max-height: min(90dvh, calc(var(--vv-h, 100dvh) * .9)); overflow-y: auto; border-radius: 16px 16px 0 0; border-bottom: 0;
      padding-bottom: calc(16px + env(safe-area-inset-bottom, 0px)); }
    .tk-scrim .bd-dialoghead { flex-wrap: wrap; }
    /* The sheet is the one thing that scrolls: the list of picks is not a second scroll box inside it, and the
       head, with Back and ×, stays at the top however far down the list goes. */
    .tk-scrim .bd-bands { max-height: none; overflow: visible; }
    .tk-scrim .bd-dialoghead { position: sticky; top: 0; z-index: 2; background: var(--surface); }
    /* The hint takes a row of its own below, so Back, the title, futures and × stay on the first
       row, with × at the top right as on the other steps. */
    .tk-scrim .bd-dialoghead .bd-pickhint { order: 9; flex-basis: 100%; }
    .tk-choices { grid-template-columns: 1fr; }
    button.tk-choice { width: 100%; min-height: 44px; }
    .tk-rounds { display: grid; grid-template-columns: 1fr 1fr; }
    button.tk-round, .tk-scrim .bd-close, .tk-back { min-height: 44px; }
    .tk-scrim .bd-close { min-width: 44px; }
    .tk-scrim .bd-chip { padding: 7px 10px; font-size: 13px; }
    .tk-scrim .bd-typeit { grid-template-columns: 1fr 1fr; }
    .tk-scrim .bd-typeit .bd-or { grid-column: 1 / -1; }
    .tk-scrim .bd-typeit input { grid-column: 1 / -1; }
    /* The words across the top, then the tier and Add side by side under them. */
    .tk-scrim .bd-typeit input { order: 1; }
    .tk-scrim .bd-typeit select { order: 2; }
    .tk-scrim .bd-typeit button { order: 3; }
    .tk-scrim .bd-typeit :is(input, select) { font-size: 16px; padding: 9px 10px; }
    .tk-scrim .bd-typeit button { min-height: 44px; }
  }
`;
document.head.appendChild(style);
