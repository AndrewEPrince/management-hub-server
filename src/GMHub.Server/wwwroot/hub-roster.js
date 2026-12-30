// The server's own copy of the hub's Team Builder rail (served in place of scripts/roster.js;
// the desktop hub's code is left as it is). Two things differ, and only for an elevated scout.
// While they are shown no MMR (the off season, see hub-access.js) the rail has no "MMR left"
// beside a team, and nothing in its place: they are sent no cap and no MMR, and are not told
// whether a team would be under the cap. And the lines that send someone to Settings or to a
// sync are worded for someone who has neither. Everything else is the hub's, unchanged, and
// so is every export.
import { ELEVATED, hidesMmr } from "./web-access.js";
import { call } from "./bridge.js";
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
    container.innerHTML = ELEVATED ? `<p class="hint">You have not been given a team to build yet. Your GM or an AGM gives you a tier on the Team page.</p>` :`<p class="hint">No teams found for <strong>${escapeHtml(view.franchiseName)}</strong> — run a sync from Settings.</p>`;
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
      </aside>
      <div class="pane" id="team-pane"></div>
    </div>`;

  container.querySelectorAll(".rail-item").forEach((btn) => {
    btn.addEventListener("click", () => selectTier(Number(btn.dataset.tier)));
  });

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
