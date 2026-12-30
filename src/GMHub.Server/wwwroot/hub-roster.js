// The server's own copy of the hub's Team Builder rail (served in place of scripts/roster.js;
// the desktop hub's code is left as it is). Two things differ, and only for an elevated scout.
// While they are shown no MMR (the off season, see hub-access.js) the rail has no "MMR left"
// beside a team, and nothing in its place: they are sent no cap and no MMR, and are not told
// whether a team would be under the cap. And the lines that send someone to Settings or to a
// sync are worded for someone who has neither. Everything else is the hub's, unchanged, and
// so is every export.
//
// A third thing is the GM's: while Off season is checked, "Off season tiers" under the rail
// gives the franchise a tier for the season to come, or takes one away (see OffSeasonTiers on
// the server). The league's sheets still show the season that ended.
import { ELEVATED, hidesMmr } from "./web-access.js";
import { call, on } from "./bridge.js";
import { renderTeamPane } from "./teampane.js";

const container = document.getElementById("roster-content");

export const PLANNED_SLOTS = 4; // top 4 of the shortlist are the planned squad

export function fmt(v, digits = 0) {
  return v === null || v === undefined ? "—" : Number(v).toFixed(digits);
}

export function escapeHtml(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) =>
    ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
}

export function capState(cap, used) {
  if (!cap) return "";
  const left = cap - used;
  if (left < 0) return "over";
  if (left === 0) return "full";
  if (left / cap < 0.05) return "tight";
  return "";
}

let view = null;
let selectedTierId = null;

function railItem(tier) {
  const used = tier.roster.reduce((s, p) => s + (p.mmr ?? 0), 0);
  const cap = tier.cap ?? 0;
  const left = cap - used;
  const state = capState(cap, used);
  const filled = tier.roster.length;
  const pips = Array.from({ length: PLANNED_SLOTS }, (_, i) =>
    `<i class="pip ${i < filled ? (state === "full" ? "on full" : "on") : ""}"></i>`).join("");

  // Kept from someone who is shown no MMR, with nothing put in its place.
  const room = hidesMmr() ? ""
    : `<span class="ri-left ${state}">${!cap ? "—" : state === "full" ? "at cap" : fmt(left)}</span>`;

  return `
    <button class="rail-item ${tier.tierId === selectedTierId ? "sel" : ""}" data-tier="${tier.tierId}">
      <span class="ri-top">
        <span class="ri-tier">${escapeHtml(tier.tier)}</span>
        ${room}
      </span>
      <span class="ri-bot">
        <span class="ri-team">${escapeHtml(tier.teamName ?? "unassigned")}</span>
        <span class="ri-meta">
          ${tier.shortlistCount ? `<span class="ri-sl">${tier.shortlistCount}</span>` : ""}
          <span class="pips">${pips}</span>
        </span>
      </span>
    </button>`;
}

function firstRun(hasLeagueData) {
  // A seeded build already has the league loaded, so telling that user to sync first would
  // send them off on a two-minute detour they don't need.
  const body = hasLeagueData
    ? `<p>The league is already loaded — one thing left.</p>
       <ol>
         <li><strong>Pick your franchise</strong> in Settings and press Save.</li>
       </ol>
       <p class="firstrun-aside">Everything here is a local copy, so it's instant and read-only.
          Sync whenever you want fresher rosters.</p>`
    : `<p>Three things, in this order, and you're set up. It takes about a minute.</p>
       <ol>
         <li><strong>Check Google access.</strong> The app needs the league's key file to read the sheets.</li>
         <li><strong>Sync.</strong> Pulls every franchise, roster, contract, keeper round and draft pick.</li>
         <li><strong>Pick your franchise.</strong> This list only fills in after a sync, which is why it's last.</li>
       </ol>`;

  return `
    <div class="firstrun">
      <h1>Welcome to GM Hub</h1>
      ${body}
      <button id="fr-settings">Open Settings</button>
    </div>`;
}

export async function loadRosterView() {
  container.innerHTML = `<p class="hint">loading…</p>`;
  let hasLeagueData = false;
  try {
    ({ view, hasLeagueData } = await call("roster.get"));
  } catch (err) {
    container.innerHTML = `<p class="hint error">could not load rosters — ${escapeHtml(err.message)}</p>`;
    return;
  }

  // Sync has to come first: the franchise list is built from synced data, so it's empty
  // until then. Saying "pick your franchise" to someone who hasn't synced sends them to a
  // dropdown with nothing in it.
  if (!view.franchiseName) {
    container.innerHTML = firstRun(hasLeagueData);
    container.querySelector("#fr-settings")
      .addEventListener("click", () => document.querySelector('#main-nav button[data-view="settings"]').click());
    return;
  }
  if (view.tiers.length === 0) {
    // An elevated scout sees the teams of the tiers they hold, and has no sync to run.
    container.innerHTML = ELEVATED ? `<p class="hint">You have not been given a team to build yet. Your GM or an AGM gives you a tier on the Team page.</p>` :`<p class="hint">No teams found for <strong>${escapeHtml(view.franchiseName)}</strong> — run a sync from Settings.</p><div id="ost-slot"></div>`;
    offerTiers();
    return;
  }

  // Keep the current selection across refreshes; on a fresh start, reopen the team that
  // was last being worked on, falling back to the top tier.
  if (!view.tiers.some((t) => t.tierId === selectedTierId)) {
    let remembered = null;
    try { ({ tierId: remembered } = await call("ui.getSelectedTier")); } catch { /* fall through */ }
    selectedTierId = view.tiers.some((t) => t.tierId === remembered)
      ? remembered
      : view.tiers[0].tierId;
  }

  container.innerHTML = `
    <div class="planner">
      <aside class="rail">
        <header class="rail-head">
          <h1>${escapeHtml(view.franchiseName)}</h1>
          ${view.gmName ? `<span class="rail-gm">${escapeHtml(view.gmName)}</span>` : ""}
        </header>
        <div class="rail-list">${view.tiers.map(railItem).join("")}</div>
        ${view.sbvSeason
          ? `<p class="rail-foot">SBV &amp; prior tier from <strong>${escapeHtml(view.sbvSeason)}</strong><br />${hidesMmr() ? "Contracts live" : "MMR &amp; contracts live"}</p>`
          : ""}
        <div id="ost-slot"></div>
      </aside>
      <div class="pane" id="team-pane"></div>
    </div>`;

  container.querySelectorAll(".rail-item").forEach((btn) => {
    btn.addEventListener("click", () => selectTier(Number(btn.dataset.tier)));
  });

  offerTiers();
  await selectTier(selectedTierId);
}

export async function selectTier(tierId) {
  const changed = selectedTierId !== tierId;
  selectedTierId = tierId;
  container.querySelectorAll(".rail-item").forEach((b) =>
    b.classList.toggle("sel", Number(b.dataset.tier) === tierId));
  if (changed) call("ui.setSelectedTier", { tierId }).catch(() => { /* not worth surfacing */ });

  const tier = view.tiers.find((t) => t.tierId === tierId);
  await renderTeamPane(document.getElementById("team-pane"), tierId, tier, view.sbvSeason);
}

/// Refreshes the rail's counts (shortlist size changed) without losing the selection.
export async function refreshRailCounts() {
  let fresh;
  try {
    // DESTRUCTURED, like the load above: roster.get answers { view, hasLeagueData }, and
    // assigning that whole reply to `view` put the wrapper where the view belongs. From then
    // on view.tiers was undefined, so this function threw into its own catch and the rail
    // never updated — and worse, `view` stayed broken, so the next team you clicked threw
    // before the pane could re-render and the planner went dead until you left the tab and
    // came back, which reloads it.
    ({ view: fresh } = await call("roster.get"));
  } catch {
    // A failed read leaves the previous view in place: the pane still shows correct data,
    // and a stale count is not worth breaking the screen over.
    return;
  }

  view = fresh;

  const list = container.querySelector(".rail-list");
  if (!list) return;

  list.innerHTML = view.tiers.map(railItem).join("");
  list.querySelectorAll(".rail-item").forEach((btn) => {
    btn.addEventListener("click", () => selectTier(Number(btn.dataset.tier)));
  });
}

export function currentTier() {
  return view?.tiers.find((t) => t.tierId === selectedTierId) ?? null;
}

// ---- Off season tiers (the GM's) ----

async function tiersState() {
  const r = await fetch("/api/offseason-tiers", { credentials: "same-origin" });
  if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error ?? "could not read the tiers");
  return r.json();
}

/// Puts the button under the rail, for the GM while Off season is checked. Nobody else is
/// shown it, and a failed read shows nothing: the planner works without it.
async function offerTiers() {
  if (ELEVATED) return;
  let state;
  try { state = await tiersState(); } catch { return; }
  const slot = container.querySelector("#ost-slot");
  if (!slot || !state.offSeason || !state.mayChange) return;
  slot.innerHTML = `<button type="button" class="ost-open">Off season tiers</button>`;
  slot.querySelector(".ost-open").addEventListener("click", () => openTiers(state));
}

function openTiers(state) {
  document.querySelector("dialog.ost")?.remove();
  const dlg = document.createElement("dialog");
  dlg.className = "ost";
  dlg.setAttribute("aria-labelledby", "ost-title");
  document.body.appendChild(dlg);
  let changed = false;
  let naming = null;   // the tier being given, while its team is named
  let problem = "";

  const draw = () => {
    dlg.innerHTML = `
      <header><h2 id="ost-title">Off season tiers</h2><button type="button" class="ost-x" aria-label="Close">×</button></header>
      <p class="ost-why">The league's sheets still show last season's teams. Give ${escapeHtml(state.franchise ?? "your franchise")} a tier it has for the season to come, or take away one it has lost. This lasts until Off season is unchecked.</p>
      <ul class="ost-list">${state.tiers.map((t) => `
        <li data-tier="${t.id}">
          <label><input type="checkbox" data-tier="${t.id}" ${t.on || naming === t.id ? "checked" : ""} />
            <span class="ost-tier">${escapeHtml(t.name)}</span></label>
          <span class="ost-team">${t.on ? escapeHtml(t.teamName ?? "") + (t.how === "added" ? ` <em>added by you</em>` : "") : t.how === "hidden" ? `<em>taken away by you</em>` : ""}</span>
          ${naming === t.id ? `<form class="ost-name"><input type="text" maxlength="40" aria-label="Team name for ${escapeHtml(t.name)}" placeholder="Team name" value="${escapeHtml(state.franchise ?? "")}" /><button type="submit">Add</button></form>` : ""}
        </li>`).join("")}</ul>
      <p class="ost-problem" role="alert">${escapeHtml(problem)}</p>
      <footer><button type="button" class="ost-done">Done</button></footer>`;
    dlg.querySelector(".ost-name input")?.select();
  };

  const save = async (tierId, onNow, teamName) => {
    problem = "";
    try {
      const r = await fetch("/api/offseason-tiers", {
        method: "POST", credentials: "same-origin", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
        body: JSON.stringify({ tierId, on: onNow, teamName }),
      });
      const body = await r.json().catch(() => ({}));
      if (!r.ok) throw new Error(body.error ?? "could not save");
      state = body; changed = true; naming = null;
    } catch (err) { problem = err.message; }
    draw();
  };

  dlg.addEventListener("change", (e) => {
    const box = e.target.closest("input[type=checkbox][data-tier]");
    if (!box) return;
    const tier = state.tiers.find((t) => t.id === Number(box.dataset.tier));
    if (!box.checked) { if (naming === tier.id) { naming = null; draw(); } else save(tier.id, false); return; }
    // A tier whose team the sheets already have comes straight back; a new one needs its team's name.
    if (tier.teamName && tier.teamName.trim()) save(tier.id, true); else { naming = tier.id; problem = ""; draw(); }
  });
  dlg.addEventListener("submit", (e) => {
    const form = e.target.closest(".ost-name");
    if (!form) return;
    e.preventDefault();
    save(naming, true, form.querySelector("input").value);
  });
  dlg.addEventListener("click", (e) => { if (e.target.closest(".ost-x, .ost-done") || e.target === dlg) dlg.close(); });
  dlg.addEventListener("close", () => { dlg.remove(); if (changed) loadRosterView(); });
  draw();
  dlg.showModal();
}

// Another page changed the tiers (the GM on a second device): the rail is read again.
on("offseason.tiers", () => {
  if (document.querySelector("dialog.ost")) return;
  if (document.getElementById("view-roster")?.classList.contains("active")) loadRosterView();
});

const ostStyle = document.createElement("style");
ostStyle.textContent = `
  #ost-slot:empty { display: none; }
  #ost-slot { padding: 10px 16px 14px; border-top: 1px solid var(--line); }
  .ost-open { width: 100%; padding: 7px 10px; border: 1px solid var(--line-strong); border-radius: 8px; background: transparent; color: var(--dim); font: inherit; font-size: .76rem; font-weight: 600; cursor: pointer; }
  .ost-open:hover { color: var(--text); border-color: var(--accent-2); }
  .ost-open:focus-visible, dialog.ost button:focus-visible, dialog.ost input:focus-visible { outline: 2px solid var(--accent-2); outline-offset: 2px; }
  dialog.ost { width: min(440px, calc(100vw - 24px)); max-height: calc(100vh - 32px); overflow-y: auto; padding: 18px 20px; border: 1px solid var(--line-strong); border-radius: 14px; background: var(--raised, var(--surface)); color: var(--text); box-shadow: var(--shadow-pop); font-size: .84rem; }
  dialog.ost::backdrop { background: rgba(0, 0, 0, .55); }
  dialog.ost header { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
  dialog.ost h2 { margin: 0; font-size: 1.02rem; }
  .ost-x { border: 0; background: transparent; color: var(--dim); font-size: 1.3rem; line-height: 1; cursor: pointer; padding: 2px 6px; }
  .ost-why { margin: 8px 0 12px; color: var(--dim); line-height: 1.5; font-size: .78rem; }
  .ost-list { list-style: none; margin: 0; padding: 0; }
  .ost-list li { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 12px; padding: 7px 0; border-top: 1px solid var(--line); }
  .ost-list label { display: inline-flex; align-items: center; gap: 9px; cursor: pointer; min-width: 132px; min-height: 28px; }
  .ost-list input[type=checkbox] { width: 16px; height: 16px; accent-color: var(--accent-2); }
  .ost-tier { font-weight: 650; }
  .ost-team { color: var(--dim); font-size: .78rem; }
  .ost-team em { color: var(--faint); font-style: normal; }
  .ost-name { display: flex; gap: 8px; flex-basis: 100%; padding: 2px 0 4px 25px; }
  .ost-name input { flex: 1; min-width: 0; padding: 6px 9px; border: 1px solid var(--line-strong); border-radius: 7px; background: var(--surface); color: var(--text); font: inherit; }
  .ost-name button, .ost-done { padding: 6px 14px; border: 1px solid var(--accent-2); border-radius: 7px; background: transparent; color: var(--text); font: inherit; font-weight: 600; cursor: pointer; }
  .ost-problem { margin: 8px 0 0; color: var(--crit-strong, #e5484d); font-size: .78rem; }
  .ost-problem:empty { display: none; }
  dialog.ost footer { display: flex; justify-content: flex-end; margin-top: 12px; }
`;
document.head.appendChild(ostStyle);
