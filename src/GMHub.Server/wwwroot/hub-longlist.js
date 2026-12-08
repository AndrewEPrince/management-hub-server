import { call } from "./bridge.js";
import { fmt, escapeHtml } from "./roster.js";

// The server's own copy of the hub's Longlist page (served in place of scripts/longlist.js;
// the desktop hub's code is left as it is). What it adds, all of it in the rail:
//   - "Newest first", the order the wall opens in: the player added last is at the top.
//   - "Free agents" and "Draft eligible" under Show, by the player's contract status.
//   - A find box, to pick out players on the longlist by name. The box above it still adds.
// Everything else — the cards, the scouting overlay, every request — is the hub's, unchanged,
// so the other scripts that work on this page (DND, every scout's ratings) see the same page.

/**
 * The longlist: everyone the franchise is looking at, as a wall of cards.
 *
 * It sits one step ahead of the Roster Planner. Players arrive here (by search, or by being
 * brought to a tryout), get scouted and designated, and the ones worth ranking are sent on to
 * a team's shortlist.
 *
 * Two screens share this file: the wall, and the scouting overlay opened from a card. The
 * overlay deliberately shows a scout nothing but the player and their own ratings — no
 * averages, no other scout's numbers — so each rating is an honest first impression.
 */

const host = document.getElementById("longlist-content");

const CATEGORY_LABEL = {
  possession: ["Possession", "POS"],
  defRotations: ["Defensive rotations", "DEF"],
  offRotations: ["Offensive rotations", "OFF"],
  personality: ["Personality", "PER"],
  decisionMaking: ["Decision making", "DEC"],
};

// What you will do about a player — one at a time. Priority is not in this list: it is a
// separate mark that can sit beside Draft or Sign, and the app refuses it beside DND.
const DESIGNATIONS = [
  ["draft", "Draft", "Take them in the draft"],
  ["sign", "Sign", "Sign them as a free agent"],
  ["dnd", "DND", "Do not draft"],
];

// Players with no score have nothing to rank by, so both score orders put them last rather
// than letting "no score" pose as the lowest or the highest.
const SORTS = [
  // Entries are numbered as they are added, so the highest number is the latest arrival.
  ["Newest first", (a, b) => b.entryId - a.entryId],
  ["Highest overall", (a, b) => (overallOf(b) ?? -Infinity) - (overallOf(a) ?? -Infinity)],
  ["Lowest overall", (a, b) => (overallOf(a) ?? Infinity) - (overallOf(b) ?? Infinity)],
  ["Unscouted first", (a, b) => a.scoutCount - b.scoutCount],
  ["MMR", (a, b) => (b.mmr ?? 0) - (a.mmr ?? 0)],
];

// Scores are shown adjusted for each scout's habits unless switched to what was typed. The
// order follows whichever is on screen, so the wall never ranks by a number it isn't showing.
// (Adjusted scores can pass 10 or drop below 1, which is why the sorts above use ±Infinity
// for "no score" rather than a number a real score could cross.)
let adjusted = true;
const scoresOf = (e) => (adjusted ? e.adjustedScores : e.scores);
const overallOf = (e) => (adjusted ? e.adjustedOverall : e.overall);

let state = null;
// The Show choices that are on, any number of them; none on means All. Choices of a kind
// widen each other (Premier and Master: either tier; Free agents and Draft eligible: either
// status), and a choice of another kind narrows: Free agents and Premier is the free agents
// in Premier. "mine" and "undecided" each narrow.
let picked = new Set();  // "fa" | "de" | "tier:<name>" | "mine" | "undecided"
let sort = 0;            // Newest first, until another order is picked
let find = "";           // what is typed in the find box: only names containing it are shown
let openId = null;       // entry in the scouting overlay
let overlay = null;
let searchResults = [];
let flashTimer = null;

export async function loadLonglistView() {
  host.innerHTML = `<p class="hint">loading…</p>`;
  try {
    state = await call("longlist.get");
  } catch (err) {
    host.innerHTML = `<p class="hint error">could not load the longlist — ${escapeHtml(err.message)}</p>`;
    return;
  }
  render();
}

/** Runs a change and takes the fresh list the app hands back with it. */
async function change(method, args) {
  const res = await call(method, args);
  if (res.state) state = res.state;
  return res;
}

// ---- the wall ----

function tiers() {
  const seen = new Map();
  for (const e of state.entries) if (e.tier) seen.set(e.tier, e.tierRank ?? 99);
  return [...seen.entries()].sort((a, b) => a[1] - b[1]).map(([name]) => name);
}

function filters() {
  return [
    ["all", "All"],
    ["fa", "Free agents"],
    ["de", "Draft eligible"],
    ["mine", "Not scouted by me"],
    ["undecided", "Undecided"],
    // the tiers last, together, so the list reads (and tabs) in the order it is drawn
    ...tiers().map((t) => [`tier:${t}`, t]),
  ];
}

// The contract status is the sheet's own wording, so it is matched loosely: "Free Agent" and
// "Perm FA" (in any spelling the sheet uses) are free agents; "Draft Eligible" is draft eligible.
const status = (e) => (e.contractStatus ?? "").toLowerCase();
const isFreeAgent = (e) => /free agent|\bperm(anent)? ?fa\b/.test(status(e));
const isDraftEligible = (e) => status(e).includes("draft eligible");

function matches(e) {
  if (find && !e.playerName.toLowerCase().includes(find)) return false;
  const statuses = [...picked].filter((k) => k === "fa" || k === "de");
  if (statuses.length && !statuses.some((k) => (k === "fa" ? isFreeAgent(e) : isDraftEligible(e)))) return false;
  const tiersOn = [...picked].filter((k) => k.startsWith("tier:")).map((k) => k.slice(5));
  if (tiersOn.length && !tiersOn.includes(e.tier)) return false;
  if (picked.has("mine") && e.myRatings.some((r) => r != null)) return false;
  if (picked.has("undecided") && (e.designation || e.priority)) return false;
  return true;
}

function visible() {
  return state.entries.filter(matches).sort(SORTS[sort][1]);
}

function render() {
  if (!state.franchiseName) {
    host.innerHTML = `<p class="hint">Pick your franchise in Settings first — the longlist belongs to a franchise.</p>`;
    return;
  }

  // A tier filter can outlive its last player; it is dropped rather than show an empty wall.
  const offered = new Set(filters().map(([k]) => k));
  for (const k of picked) if (!offered.has(k)) picked.delete(k);
  const list = visible();

  host.innerHTML = `
    <div class="ll">
      <aside class="ll-rail">
        <h1>Longlist<span class="ll-n"> ${list.length}</span></h1>
        <div class="ll-add">
          <input type="text" id="ll-q" class="ll-qin" placeholder="add a player…"
                 autocomplete="off" spellcheck="false" />
          <div class="ll-results" id="ll-results" hidden></div>
        </div>
        <div class="ll-find">
          <h2>Find</h2>
          <input type="text" id="ll-find" class="ll-qin" placeholder="find on the longlist…"
                 autocomplete="off" spellcheck="false" aria-label="Find a player on the longlist"
                 value="${escapeHtml(find)}" />
        </div>
        <div>
          <h2>Show</h2>
          <div class="ll-opts">${filters().map(([k, label]) =>
            `<button class="ll-opt${(k === "all" ? picked.size === 0 : picked.has(k)) ? " on" : ""}" data-filter="${escapeHtml(k)}"
                     aria-pressed="${k === "all" ? picked.size === 0 : picked.has(k)}"
                     title="${k === "all" ? "Show everyone" : "Click to add or take off; choices of a kind widen, others narrow"}">${escapeHtml(label)}</button>`).join("")}</div>
        </div>
        <div>
          <h2>Sort</h2>
          <div class="ll-opts">${SORTS.map(([label], i) =>
            `<button class="ll-opt${i === sort ? " on" : ""}" data-sort="${i}">${label}</button>`).join("")}</div>
        </div>
        <div>
          <h2>Scores</h2>
          <div class="ll-opts">
            <button class="ll-opt${adjusted ? " on" : ""}" data-adjusted="1"
                    title="Each rating is weighed against how that scout usually rates, then averaged">Adjusted for scouts</button>
            <button class="ll-opt${adjusted ? "" : " on"}" data-adjusted="0"
                    title="A plain average of the numbers the scouts typed">As typed</button>
          </div>
          ${state.entries.some((e) => e.overall != null && Math.abs(e.adjustedOverall - e.overall) > 1e-9)
            ? "" : `<p class="ll-why">These match for now. Adjusting needs two scouts whose ratings
            can be compared — one scout alone is always taken as typed.</p>`}
        </div>
        <p class="ll-flash" id="ll-flash"></p>
      </aside>
      <div class="ll-main">
        ${state.entries.length === 0
          ? `<p class="hint quiet">Nobody on the longlist yet. Search on the left to add a player —
             anyone you bring to a tryout is added automatically.</p>`
          : list.length === 0
            ? `<p class="hint quiet">${find ? `Nobody on the longlist is called “${escapeHtml(find)}”${picked.size === 0 ? "" : " under these filters"}.` : picked.size > 1 ? "Nobody matches all of these filters." : "Nobody matches this filter."}</p>`
            : `<div class="ll-cards">${list.map(card).join("")}</div>`}
      </div>
    </div>`;

  wire();
}

function facts(e) {
  if (!e.rscId) return "not in the player pool";
  return [e.tier ?? "—", e.keeperRound ? `R${e.keeperRound} keeper` : null, e.contractStatus]
    .filter(Boolean).map(escapeHtml).join(" · ");
}

function card(e) {
  const scores = scoresOf(e);
  const scouted = scores.some((s) => s != null);
  const mine = e.myRatings.some((r) => r != null);
  return `
    <div class="ll-card">
      <div class="ll-top">
        <span class="ll-nm" title="${escapeHtml(e.playerName)}">${escapeHtml(e.playerName)}</span>
        ${e.mmr != null ? `<span class="ll-mm">${fmt(e.mmr, 0)}</span>` : ""}
        <span class="ll-sp"></span>
        <span class="ll-meta">${e.scoutCount ? `${e.scoutCount} scout${e.scoutCount === 1 ? "" : "s"}` : "not scouted"}</span>
        <button class="ll-x" data-remove="${e.entryId}" title="Remove from the longlist">×</button>
      </div>
      <div class="ll-meta">${facts(e)}</div>

      ${scouted ? `
      <div class="ll-scores">
        ${state.categories.map((key, i) => `
          <span title="${CATEGORY_LABEL[key][0]}"><b class="${scores[i] == null ? "none" : ""}">${scores[i] == null ? "–" : fmt(scores[i], 1)}</b>${CATEGORY_LABEL[key][1]}</span>`).join("")}
        <span class="tot" title="Overall — the average of the scores"><b>${fmt(overallOf(e), 1)}</b>AVG</span>
      </div>` : ""}

      ${e.notes.map((n) => `<p class="ll-note"><b>${escapeHtml(n.scout)}</b> · ${escapeHtml(n.note)}</p>`).join("")}

      <div class="ll-row">
        <span class="ll-lbl" title="The earliest round you'd spend on them">Take at</span>
        ${[1, 2, 3, 4, 5, 6].map((n) => `
          <button class="ll-r${e.targetRound === n ? " on" : ""}" data-round="${n}" data-entry="${e.entryId}"
                  title="Would spend a round ${n} pick">${n}</button>`).join("")}
      </div>
      <div class="ll-row">
        <button class="ll-v v-priority${e.priority ? " on" : ""}" data-priority="${e.entryId}"
                title="A player to focus on — goes with Draft or Sign, never with DND">Priority</button>
        ${DESIGNATIONS.map(([k, label, hint]) => `
          <button class="ll-v v-${k}${e.designation === k ? " on" : ""}" data-designation="${k}"
                  data-entry="${e.entryId}" title="${hint}">${label}</button>`).join("")}
      </div>
      <div class="ll-row">
        <button class="ll-scout" data-scout="${e.entryId}">${mine ? "Edit my scouting" : "Scout"}</button>
        <span class="ll-sp"></span>
        ${e.onShortlist
          ? `<span class="ll-on" title="Already on a shortlist in the Roster Planner">on shortlist ✓</span>`
          : `<button class="ll-sl" data-shortlist="${e.entryId}"
                     title="Send to the Roster Planner — lands in Not placed for you to rank">+ shortlist</button>`}
      </div>
    </div>`;
}

function flash(message) {
  const el = document.getElementById("ll-flash");
  if (!el) return;
  el.textContent = message;
  clearTimeout(flashTimer);
  flashTimer = setTimeout(() => { el.textContent = ""; }, 4000);
}

function entry(id) {
  return state.entries.find((e) => e.entryId === id);
}

function wire() {
  host.querySelectorAll("[data-filter]").forEach((b) =>
    b.addEventListener("click", () => {
      // All clears every choice; any other is switched on or off and joins the rest.
      const k = b.dataset.filter;
      if (k === "all") picked.clear();
      else if (picked.has(k)) picked.delete(k);
      else picked.add(k);
      render();
    }));
  host.querySelectorAll("[data-sort]").forEach((b) =>
    b.addEventListener("click", () => { sort = Number(b.dataset.sort); render(); }));

  host.querySelectorAll("[data-adjusted]").forEach((b) =>
    b.addEventListener("click", () => { adjusted = b.dataset.adjusted === "1"; render(); }));

  host.querySelectorAll("[data-round]").forEach((b) =>
    b.addEventListener("click", async () => {
      const id = Number(b.dataset.entry), n = Number(b.dataset.round);
      // Clicking the lit round clears it, so a round set by mistake can be taken back.
      await change("longlist.setRound", { entryId: id, round: entry(id).targetRound === n ? null : n });
      render();
    }));

  host.querySelectorAll("[data-priority]").forEach((b) =>
    b.addEventListener("click", async () => {
      const id = Number(b.dataset.priority);
      await change("longlist.setPriority", { entryId: id, priority: !entry(id).priority });
      render();
    }));

  host.querySelectorAll("[data-designation]").forEach((b) =>
    b.addEventListener("click", async () => {
      const id = Number(b.dataset.entry), k = b.dataset.designation;
      await change("longlist.setDesignation", { entryId: id, designation: entry(id).designation === k ? null : k });
      render();
    }));

  host.querySelectorAll("[data-scout]").forEach((b) =>
    b.addEventListener("click", () => { openId = Number(b.dataset.scout); renderOverlay(); }));

  host.querySelectorAll("[data-shortlist]").forEach((b) =>
    b.addEventListener("click", async () => {
      const res = await change("longlist.toShortlist", { entryId: Number(b.dataset.shortlist) });
      render();
      flash(!res.ok
        ? `Could not shortlist — ${res.reason}`
        : res.added
          ? `${res.name} is on the ${res.tier} shortlist, in Not placed`
          : `${res.name} was already on the ${res.tier} shortlist`);
    }));

  host.querySelectorAll("[data-remove]").forEach((b) =>
    b.addEventListener("click", async () => {
      const e = entry(Number(b.dataset.remove));
      // Removing takes every scout's ratings with it, so anything already scouted asks twice.
      if (e.scoutCount && b.dataset.armed !== "1") {
        b.dataset.armed = "1";
        b.textContent = "remove?";
        b.classList.add("armed");
        return;
      }
      await change("longlist.remove", { entryId: e.entryId });
      render();
    }));

  wireSearch();
  wireFind();
}

/** The find box narrows the wall as you type. The page is redrawn whole, so the box is put
 *  back as it was — text, focus and caret — after each keystroke. */
function wireFind() {
  const box = host.querySelector("#ll-find");
  if (!box) return;
  box.addEventListener("input", () => {
    const typed = box.value;
    find = typed.trim().toLowerCase();
    const caret = box.selectionStart;
    render();
    const again = host.querySelector("#ll-find");
    if (!again) return;
    again.value = typed;
    again.focus({ preventScroll: true });
    again.setSelectionRange(caret, caret);
  });
  box.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && box.value) { box.value = ""; find = ""; render(); host.querySelector("#ll-find")?.focus(); }
  });
}

function wireSearch() {
  const box = host.querySelector("#ll-q");
  const panel = host.querySelector("#ll-results");
  if (!box) return;

  const add = async (playerName, rscId) => {
    const res = await change("longlist.add", rscId ? { playerName, rscId } : { playerName });
    render();
    flash(res.added ? `${playerName} added` : `${playerName} is already on the longlist`);
    host.querySelector("#ll-q")?.focus();
  };

  const show = () => {
    panel.hidden = searchResults.length === 0;
    panel.innerHTML = searchResults.map((r) => `
      <button class="ll-result" data-rsc="${escapeHtml(r.rscId)}" data-name="${escapeHtml(r.playerName)}">
        <span class="nm">${escapeHtml(r.playerName)}</span>
        <span class="mm">${fmt(r.mmr, 0)}</span>
        <span class="tr">${escapeHtml(r.tier ?? "—")}</span>
      </button>`).join("");
    panel.querySelectorAll(".ll-result").forEach((b) =>
      b.addEventListener("click", () => { searchResults = []; add(b.dataset.name, b.dataset.rsc); }));
  };

  box.addEventListener("input", async () => {
    const q = box.value.trim();
    if (q.length < 2) { searchResults = []; show(); return; }
    // The pool search the tryouts already use — one definition of "find a player".
    const { results } = await call("tryout.search", { query: q });
    if (box.value.trim() !== q) return;   // a slower answer for older text must not win
    searchResults = results;
    show();
  });

  // Enter adds exactly what was typed, for someone who is not in the pool yet.
  box.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && box.value.trim()) { searchResults = []; add(box.value.trim(), null); }
    if (e.key === "Escape") { searchResults = []; show(); }
  });
}

// ---- the scouting overlay ----

function mountOverlay() {
  if (overlay) return;
  overlay = document.createElement("div");
  overlay.className = "ll-scrim";
  overlay.hidden = true;
  // Clicking the backdrop closes; clicking inside the panel must not.
  overlay.addEventListener("mousedown", (e) => { if (e.target === overlay) closeOverlay(); });
  document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !overlay.hidden) closeOverlay(); });
  document.body.appendChild(overlay);
}

async function saveNote() {
  const box = overlay?.querySelector("#ll-note");
  if (!box || openId == null) return;
  const e = entry(openId);
  if (!e || (e.myNote ?? "") === box.value.trim()) return;
  await change("longlist.setNote", { entryId: openId, note: box.value });
}

async function closeOverlay() {
  await saveNote();
  openId = null;
  overlay.hidden = true;
  render();
}

// ---- past stats, on the right of the scouting overlay ----

const history = new Map();   // rscId -> the player's record, fetched once per visit to the tab

const pct = (v) => (v == null ? "—" : `${fmt(v * 100, 1)}%`);

/** The season-by-season table, with the all-seasons line in bold at the top. */
function statsBody(h) {
  if (!h.seasons.length) return `<p class="ll-meta">No seasons played on record.</p>`;

  const line = (s, cls = "") => `
    <tr class="${cls}">
      <td>${escapeHtml(s.season)}</td><td class="dim">${escapeHtml(s.tier ?? "")}</td>
      <td>${s.gamesPlayed ?? "—"}</td><td>${s.wins ?? 0}–${s.losses ?? 0}</td><td>${pct(s.winPct)}</td>
      <td>${fmt(s.sbv, 2)}</td><td>${fmt(s.goalsPg, 2)}</td><td>${fmt(s.assistsPg, 2)}</td><td>${fmt(s.savesPg, 2)}</td>
    </tr>`;
  return `
    <table class="ll-hist">
      <thead><tr><th>Season</th><th>Tier</th><th>GP</th><th>W–L</th><th>Win%</th><th>SBV</th><th>G</th><th>A</th><th>Sv</th></tr></thead>
      <tbody>${h.average ? line(h.average, "avg") : ""}${h.seasons.map((s) => line(s)).join("")}</tbody>
    </table>
    <p class="ll-meta">Goals, assists and saves are per game. The All line is across every season: totals for games and record, and averages for the rest.</p>`;
}

function stats(e) {
  const head = `<span class="ll-lbl">Season by season</span>`;
  if (!e.rscId) return `${head}<p class="ll-meta">Not in the player pool, so there is no record to show.</p>`;
  const h = history.get(e.rscId);
  return `${head}${h ? statsBody(h) : `<p class="ll-meta">loading…</p>`}`;
}

function wireStats(e) {
  const box = overlay.querySelector("#ll-stats");
  const redraw = () => { box.innerHTML = stats(e); };
  redraw();

  if (!e.rscId || history.has(e.rscId)) return;
  call("longlist.history", { rscId: e.rscId }).then((h) => {
    history.set(e.rscId, h);
    // Only if this player is still the one on screen — you may have stepped on already.
    if (openId === e.entryId && !overlay.hidden) redraw();
  }).catch(() => { /* the ratings are the point of this screen; it works without the record */ });
}

function renderOverlay() {
  mountOverlay();

  // Step through whoever the wall is showing, in the order it shows them. If a rating just
  // made this player stop matching the filter, they stay on screen until you move on.
  let list = visible();
  if (!list.some((e) => e.entryId === openId)) list = [...state.entries].sort(SORTS[sort][1]);
  const at = list.findIndex((e) => e.entryId === openId);
  const e = list[at];
  if (!e) { overlay.hidden = true; openId = null; return; }

  // What is typed in the note box survives a re-render caused by clicking a rating.
  const typed = overlay.querySelector("#ll-note")?.dataset.entry === String(e.entryId)
    ? overlay.querySelector("#ll-note").value : (e.myNote ?? "");

  overlay.hidden = false;
  overlay.innerHTML = `
    <div class="ll-panel" role="dialog" aria-label="Scout ${escapeHtml(e.playerName)}">
      <div class="ll-top">
        <h1>${escapeHtml(e.playerName)}</h1>
        ${e.mmr != null ? `<span class="ll-mm">${fmt(e.mmr, 0)} MMR</span>` : ""}
        <span class="ll-sp"></span>
        <span class="ll-meta">${at + 1} of ${list.length}</span>
        <button class="ll-close" title="Close">✕</button>
      </div>
      <div class="ll-meta">${facts(e)}</div>

      <div class="ll-cols">
        <div class="ll-left">
          ${state.categories.map((key, i) => `
            <div class="ll-cat">
              <span>${CATEGORY_LABEL[key][0]}</span>
              <div class="ll-keys">${[1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map((n) => `
                <button class="ll-k${e.myRatings[i] === n ? " on" : ""}" data-cat="${key}" data-n="${n}">${n}</button>`).join("")}</div>
            </div>`).join("")}

          <textarea id="ll-note" class="ll-notein" data-entry="${e.entryId}" rows="3"
                    placeholder="notes…">${escapeHtml(typed)}</textarea>

          <div class="ll-row">
            <button class="ll-nav" data-step="-1" ${at === 0 ? "disabled" : ""}>◂ previous</button>
            <span class="ll-sp"></span>
            <button class="ll-nav" data-done>done</button>
            <button class="ll-nav go" data-step="1" ${at === list.length - 1 ? "disabled" : ""}>next player ▸</button>
          </div>
        </div>
        <div class="ll-right" id="ll-stats">${stats(e)}</div>
      </div>
    </div>`;

  wireStats(e);

  overlay.querySelector(".ll-close").addEventListener("click", closeOverlay);
  overlay.querySelector("[data-done]").addEventListener("click", closeOverlay);
  overlay.querySelector("#ll-note").addEventListener("blur", saveNote);

  overlay.querySelectorAll("[data-cat]").forEach((b) =>
    b.addEventListener("click", async () => {
      const i = state.categories.indexOf(b.dataset.cat), n = Number(b.dataset.n);
      // Clicking the lit number clears that category.
      await change("longlist.setRating", {
        entryId: e.entryId, category: b.dataset.cat, value: e.myRatings[i] === n ? null : n,
      });
      renderOverlay();
    }));

  overlay.querySelectorAll("[data-step]").forEach((b) =>
    b.addEventListener("click", async () => {
      await saveNote();
      openId = list[at + Number(b.dataset.step)].entryId;
      renderOverlay();
    }));
}
