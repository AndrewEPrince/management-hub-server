// "Current Rosters" — a screen the browser version adds to the hub, just before Roster Planner.
//
// Who is on each of the franchise's teams right now, with each player's season and the
// team's record. It is the Season screen's "My franchise" view, laid out like the Roster
// Planner's Teams screen: the franchise's teams down the left, one team on the right.
//
// It asks the hub the same two questions the Season screen asks ("season.get" for the
// franchise's teams, "season.schedule" for a team's squad), so the numbers are the ones the
// Season screen shows. One difference: it asks for the squads as they are now ("now"). In the
// off season that is next season's roster, while the Season screen keeps the season that
// ended as it was. It uses the hub's own styles for the rail, the team header and the squad
// table, so it reads as part of the hub.

import { call, on } from "./bridge.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const fmt = (v, digits = 0) => (v === null || v === undefined ? "—" : Number(v).toFixed(digits));

const nav = document.getElementById("main-nav");
const content = document.getElementById("content");
const planner = nav?.querySelector('button[data-group="planner"]');

if (nav && content && planner && !document.getElementById("view-current")) {
  // A real tab: the hub's own navigation code finds it when it wires the top row, and
  // switches to the section below like any other. Only the loading is done here.
  const tab = document.createElement("button");
  tab.dataset.view = "current";
  tab.textContent = "Current Rosters";
  planner.before(tab);

  const section = document.createElement("section");
  section.id = "view-current";
  section.className = "view";
  section.innerHTML = `<div id="current-content"></div>`;
  content.appendChild(section);

  const style = document.createElement("style");
  style.textContent = `
    #view-current { height: 100%; }
    #current-content { height: 100%; }
    #current-content { display: flex; flex-direction: column; }
    #current-content > .planner { flex: 1; min-height: 0; height: auto; }
    .cr-sub { display: flex; gap: 3px; padding: 7px 16px; background: var(--surface); border-bottom: 1px solid var(--line); flex: none; }
    .cr-sub button { background: none; border: 1px solid transparent; border-radius: 4px; color: var(--faint); padding: 4px 12px; font-size: 12.5px; }
    .cr-sub button:hover:not(.active) { color: var(--dim); }
    .cr-sub button.active { background: #1b2740; border-color: #35507f; color: #bcd0f5; }
    .cr-all { flex: 1; min-height: 0; overflow-y: auto; padding: 18px 22px 44px; }
    .cr-all-head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 10px; padding-bottom: 10px; border-bottom: 1px solid var(--line); margin-bottom: 16px; }
    .cr-all-head h1 { font-family: var(--serif); font-weight: 500; font-size: 20px; margin: 0; }
    .cr-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(250px, 1fr)); gap: 12px; }
    button.cr-card { display: flex; flex-direction: column; gap: 7px; text-align: left; padding: 12px 14px; border: 1px solid var(--line); border-radius: 6px;
      background: var(--surface); color: var(--text); font: inherit; cursor: pointer; }
    button.cr-card:hover { border-color: var(--dim); }
    .cr-top { display: flex; align-items: baseline; gap: 9px; }
    .cr-team { font-family: var(--serif); font-size: 19px; }
    .cr-cols, .cr-row { display: grid; grid-template-columns: 1fr 44px 48px; gap: 8px; }
    .cr-cols { font-size: 9.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); }
    .cr-cols span:not(:first-child), .cr-row span:not(:first-child) { text-align: right; font-variant-numeric: tabular-nums; }
    .cr-players { display: block; }
    .cr-row { font-size: 13px; padding: 4px 0; border-top: 1px solid var(--line-soft); }
    .cr-row .ell { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .cr-sbv { color: var(--accent); }
    .cr-mmr { color: var(--dim); }
    .cr-note { display: block; padding: 8px 0; font-size: 12.5px; color: var(--faint); border-top: 1px solid var(--line-soft); }
    .cr-foot { display: flex; justify-content: space-between; gap: 8px; margin-top: auto; padding-top: 7px; border-top: 1px solid var(--line);
      font-size: 12px; color: var(--dim); font-variant-numeric: tabular-nums; }
    .cr-stats { display: flex; flex-wrap: wrap; gap: 10px; margin: 16px 0 20px; }
    .cr-stat { min-width: 92px; padding: 9px 12px; border: 1px solid var(--line-soft); border-radius: 5px; background: var(--surface); }
    .cr-stat b { display: block; font-size: 17px; font-weight: 600; font-variant-numeric: tabular-nums; }
    .cr-stat span { font-size: 10.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); }
    .cr-rank { font-size: 11.5px; color: var(--faint); }
    /* The team view's table: two more columns than the Season screen's, and set a size up,
       since here the players are the whole point of the screen. */
    #view-current .sn-sqt { grid-template-columns: minmax(150px, 1fr) 62px 58px 58px 62px 64px 46px 74px 66px 46px 46px 46px; }
    #view-current .sn-sqt > .h { font-size: 10.5px; padding: 0 7px 7px; }
    #view-current .sn-sqt > .c { font-size: 14.5px; padding: 9px 7px; }
    #view-current .sn-sqt > .c.nm, #view-current .sn-sqt > .c.tot:first-of-type { font-size: 15.5px; font-weight: 600; }
    #view-current .sn-sqt > button.sq-open { border-bottom: none; }
    #view-current .sn-sq h2 { font-size: 16px; margin-bottom: 10px; }
    /* A player is two rows: their numbers, then their note across the full width. The line
       between players goes under the note, so each pair reads as one. */
    #view-current .sn-sqt > .c:not(.tot):not(.cr-pnote) { border-bottom: none; padding-bottom: 3px; }
    #view-current .sn-sqt > .c.cr-pnote { grid-column: 1 / -1; padding: 0 7px 9px; overflow: visible; }
    .cr-pnote textarea { display: block; width: 100%; resize: none; overflow: hidden; font: inherit; font-size: 13px; line-height: 1.4;
      color: var(--dim); background: none; border: 1px solid transparent; border-radius: 4px; padding: 4px 7px; margin-left: -7px; }
    .cr-pnote textarea::placeholder { color: var(--faint); opacity: .7; }
    .cr-pnote textarea:hover { border-color: var(--line-soft); }
    .cr-pnote textarea:focus { outline: none; border-color: var(--accent); background: var(--surface); color: var(--text); }
    .cr-pnote textarea.unsaved { border-color: var(--crit); }
    .cr-used { font-weight: 700; color: var(--text); }
    .cr-left { color: var(--ok); }
    .cr-left.over, .cr-left.full { color: var(--crit); }
    .cr-stat.tight b { color: var(--warn); }
    .cr-stat.full b, .cr-stat.over b { color: var(--crit); }
    #view-current .sn-sqt > .c.tot { font-weight: 700; background: var(--surface); border-bottom: 1px solid var(--line); }
    /* A contract running out with the season just ended (the off season only). */
    .cr-exp { display: inline-block; flex: none; margin-left: 8px; padding: 0 6px; font-style: normal; border: 1px solid #6b5420; border-radius: 3px; background: #2a2212;
      color: var(--warn); font-size: 10px; font-weight: 600; letter-spacing: .06em; text-transform: uppercase; line-height: 16px;
      vertical-align: 2px; white-space: nowrap; }
    .cr-nmx { display: flex; align-items: center; min-width: 0; }
    .cr-nmx > .ell { flex: 0 1 auto; min-width: 3em; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .sq-open > .cr-nmx { width: 100%; }
    /* On Inactive Reserve: on the roster, not playing. Quieter than the expiring mark. */
    .cr-ir { display: inline-block; flex: none; margin-left: 8px; padding: 0 5px; font-style: normal; border: 1px solid var(--line); border-radius: 3px;
      color: var(--dim); font-size: 10px; font-weight: 600; letter-spacing: .06em; line-height: 16px; vertical-align: 2px; white-space: nowrap; }
    .cr-sl { font-variant-numeric: tabular-nums; }
    .cr-sl.last { color: var(--text); font-weight: 600; }
    .cr-sl.end { color: var(--warn); font-weight: 600; }
    .cr-row.cr-ending .ell, .cr-row.cr-ending .cr-mmr { color: var(--dim); }
    .cr-stat.ending b { color: var(--warn); }`;
  document.head.appendChild(style);

  tab.addEventListener("click", load);
  // A sync changes the rosters, and in the off season their contracts: drawn again if open.
  // Not subscribed until this turn is over: the bridge imports this file before its own code
  // has run, so calling into it now would find it not yet set up.
  setTimeout(() => on("sync.finished", reloadAfterSync), 0);
}

// A note being written is never redrawn away: the reload waits until it is saved and left.
let saving = 0;            // note saves on their way to the server
let reloadWanted = false;  // a sync finished while a note was being written
const writingNote = () => noteTimers.size > 0 || saving > 0
  || (document.activeElement?.matches?.("textarea[data-note]") && host()?.contains(document.activeElement));
function reloadAfterSync() {
  if (!(data && host()?.offsetParent)) { reloadWanted = false; return; }
  if (writingNote()) { reloadWanted = true; return; }
  reloadWanted = false;
  load();
}
const reloadIfWanted = () => { if (reloadWanted) setTimeout(reloadAfterSync, 0); };

let data = null;        // the franchise's teams this season
let selected = null;    // { tier, team }
let squads = new Map(); // "tier|team" -> players, or "loading" / "failed"
let caps = new Map();   // tier name -> that tier's roster cap in MMR
let notes = {};         // player id -> the franchise's note on them
let expiring = new Map(); // team name, lower case -> players whose contract runs out (off season only)
let contracts = new Map(); // player id -> { seasonsLeft, status }
let countedDown = false;   // the off season has counted every contract down a season
const noteTimers = new Map();
/** Someone else has just saved a note on this player: kept, so a redraw shows their text. */export function setRosterNote(rscId, text) {  if (text) notes[rscId] = text; else delete notes[rscId];}

/** Saves one player's note. Shared with the GM and AGMs; an empty note removes it. */
async function saveNote(rscId, text, box) {
  notes[rscId] = text;
  saving++;
  try {
    const res = await fetch("/api/roster/note", {
      method: "POST",
      headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
      body: JSON.stringify({ rscId, note: text }),
    });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? "not saved");
    box?.classList.remove("unsaved");
  } catch {
    // Left marked, so a note that did not reach the server is not mistaken for a saved one.
    box?.classList.add("unsaved");
  } finally {
    saving--;
    reloadIfWanted();
  }
}

/** Those still under contract: an expiring player is shown but takes up none of the cap. */
const signedOnly = (players) => players.filter((p) => !p.expiring);

/** Not on the roster next season, though under contract: left out for having no effective MMR. */
const leavingUnderContract = (p) => p.expiring && (p.seasonsLeft ?? 0) > 0;

/** The mark on a player who is not on the roster next season: their contract runs out with the
 *  season just ended, or they are not playing. Where room is short (a franchise card, a phone's
 *  list) it is the one word; the rest is in its title. */
const expiringTag = (p, short = false) => {
  if (!p.expiring) return "";
  if (leavingUnderContract(p)) return `<i class="cr-exp" title="${esc(
    `${p.playerName} is under contract for ${p.seasonsLeft} more season${p.seasonsLeft === 1 ? "" : "s"}, but is not in the Tier Maker, so not playing next season. Not counted in the cap.`)}">Leaving</i>`;
  return `<i class="cr-exp" title="${esc(
    `${p.playerName}'s contract runs out with ${data.season}${p.formerStatus ? ` (was ${p.formerStatus})` : ""}. `
    + (p.returning ? "A free agent next season, so not counted in the cap." : "Not in the Tier Maker, so not playing next season."))}">${
    p.returning || short ? "Expiring" : "Leaving"}</i>`;
};

/** Inactive Reserve (or AGM IR): on the team's roster, so counted with it, but not playing. */
const onIr = (p) => {
  const s = p.rscId ? contracts.get(p.rscId)?.status ?? "" : "";
  return /^(inactive reserve|agm ir)$/i.test(s.trim()) ? s.trim() : null;
};
const irTag = (p) => {
  const s = onIr(p);
  return s ? `<i class="cr-ir" title="${esc(`${p.playerName} is on ${s}`)}">${/^agm/i.test(s) ? "AGM IR" : "IR"}</i>` : "";
};
const tagsOf = (p, short = false) => irTag(p) + expiringTag(p, short);

/** Seasons left on a player's contract, with what the number counts from. */
function seasonsLeft(p) {
  if (leavingUnderContract(p)) return { n: p.seasonsLeft, cls: "end",
    title: `${p.seasonsLeft} season${p.seasonsLeft === 1 ? "" : "s"} left on ${p.playerName}'s contract, from next season — but not playing` };
  if (p.expiring) return { n: 0, cls: "end", title: `${p.playerName}'s contract runs out with ${data.season}` };
  const n = p.rscId ? contracts.get(p.rscId)?.seasonsLeft : null;
  if (n == null) return null;
  const s = `${n} season${n === 1 ? "" : "s"} left on ${p.playerName}'s contract`;
  return countedDown
    ? { n, cls: "", title: `${s}, from next season` }
    : { n, cls: n <= 1 ? "last" : "", title: n <= 1 ? `${s}: it ends with ${data.season}` : `${s}, counting ${data.season}` };
}

/** A name with its marks after it: the name gives way to the marks when the space is narrow. */
const nameWithTag = (p) => `<span class="cr-nmx"><span class="ell">${esc(p.playerName)}</span>${tagsOf(p, true)}</span>`;

const host = () => document.getElementById("current-content");
const key = (r) => `${r.tier}|${r.team}`;
const record = (r) => (r.wins == null && r.losses == null ? "—" : `${r.wins ?? 0}–${r.losses ?? 0}`);
const pct = (v) => (v == null ? "—" : `${fmt(v * 100, 1)}%`);

async function load() {
  host().innerHTML = `<p class="hint" style="padding:18px 22px">loading…</p>`;
  squads = new Map();
  try {
    data = await call("season.get", {});
  } catch (err) {
    host().innerHTML = `<p class="hint error" style="padding:18px 22px">could not load rosters — ${esc(err.message)}</p>`;
    return;
  }

  if (!data.ownFranchise) {
    host().innerHTML = `<p class="hint" style="padding:18px 22px">Set your franchise in <strong>Settings</strong> to use this view.</p>`;
    return;
  }
  const teams = data.mine ?? [];
  if (!teams.length) {
    host().innerHTML = `<p class="hint" style="padding:18px 22px">No teams found for <strong>${esc(data.ownFranchise)}</strong> — run a sync from Settings.</p>`;
    return;
  }

  // Each tier's roster cap, as the Roster Planner has it, and the notes kept on players.
  // Neither is worth failing the screen over: without them the cap and notes are just blank.
  const asked = (url) => fetch(url).then((r) => (r.ok ? r.json() : null)).catch(() => null);
  const [roster, saved, ending, signed] = await Promise.all([
    call("roster.get").catch(() => null),
    asked("/api/roster/notes"), asked("/api/expiring-contracts"), asked("/api/roster/contracts"),
  ]);
  caps = new Map((roster?.view?.tiers ?? []).map((t) => [String(t.tier).toLowerCase(), t.cap]));
  notes = saved?.notes ?? {};
  contracts = new Map((signed?.contracts ?? []).map((c) => [c.rscId, c]));
  countedDown = !!(signed?.countedDown);

  // In the off season, the players whose contract has run out are free agents and no longer in
  // their team's squad. They are put back, marked, so the GM sees who is expiring — but only
  // for the season they were recorded against, which is the one this screen shows.
  expiring = new Map();
  if (ending?.offSeason && ending.season === data.season) {
    for (const p of ending.players ?? []) {
      const team = String(p.teamName ?? "").toLowerCase();
      if (!expiring.has(team)) expiring.set(team, []);
      expiring.get(team).push({ ...p, expiring: true });
    }
  }

  if (!selected || !teams.some((r) => key(r) === key(selected))) selected = { tier: teams[0].tier, team: teams[0].team };
  show(scope);
}

function railItem(r) {
  const sel = key(r) === key(selected);
  return `
    <button class="rail-item ${sel ? "sel" : ""}" data-tier="${esc(r.tier)}" data-team="${esc(r.team)}">
      <span class="ri-top">
        <span class="ri-tier">${esc(r.tier ?? "—")}</span>
        <span class="ri-left">${data.hasStandings ? record(r) : ""}</span>
      </span>
      <span class="ri-bot">
        <span class="ri-team">${esc(r.team)}</span>
        <span class="ri-meta"><span class="cr-rank">${data.hasStandings && r.rank ? `${r.rank} of ${r.tierSize}` : ""}</span></span>
      </span>
    </button>`;
}

let scope = "team";     // which sub-section is open: "team" | "franchise"

/** The two sub-sections, as a row of the hub's own second-row buttons. */
const subNav = () => `
  <nav class="cr-sub">
    <button data-scope="team" class="${scope === "team" ? "active" : ""}">Team view</button>
    <button data-scope="franchise" class="${scope === "franchise" ? "active" : ""}">Franchise view</button>
  </nav>`;

function render() {
  document.getElementById("view-current")?.toggleAttribute("data-phone", phone.matches);
  if (phone.matches) renderPhone(); else renderWide();
}

function renderWide() {
  const teams = data.mine;
  host().innerHTML = scope === "franchise"
    ? `${subNav()}<div class="cr-all">${franchise()}</div>`
    : `${subNav()}
    <div class="planner">
      <aside class="rail">
        <header class="rail-head">
          <h1>${esc(data.ownFranchise)}</h1>
          <span class="rail-gm">${esc(data.season)}</span>
        </header>
        <div class="rail-list">${teams.map(railItem).join("")}</div>
        <p class="rail-foot">Rosters from the <strong>Contracts</strong> sheet<br />stats from ${esc(data.season)}</p>
      </aside>
      <div class="pane" id="current-pane">${pane()}</div>
    </div>`;

  host().querySelectorAll(".cr-sub button").forEach((b) =>
    b.addEventListener("click", () => show(b.dataset.scope)));
  host().querySelectorAll(".rail-item").forEach((b) =>
    b.addEventListener("click", () => open({ tier: b.dataset.tier, team: b.dataset.team })));
  wireNotes();
  // A card in the franchise view opens that team in the team view.
  host().querySelectorAll(".cr-card").forEach((b) =>
    b.addEventListener("click", () => { scope = "team"; open({ tier: b.dataset.tier, team: b.dataset.team }); }));
}

/** Notes that save themselves, and names that open a profile: the same on any layout. */
function wireNotes() {
  // Notes save themselves a moment after typing stops, and at once on leaving the box. The
  // box grows with what is in it.
  host().querySelectorAll("textarea[data-note]").forEach((box) => {
    const fit = () => { box.style.height = "auto"; box.style.height = `${box.scrollHeight}px`; };
    fit();
    const save = () => {
      clearTimeout(noteTimers.get(box.dataset.note));
      noteTimers.delete(box.dataset.note);
      saveNote(box.dataset.note, box.value, box);
    };
    box.addEventListener("input", () => {
      fit();
      notes[box.dataset.note] = box.value;
      clearTimeout(noteTimers.get(box.dataset.note));
      noteTimers.set(box.dataset.note, setTimeout(save, 700));
    });
    box.addEventListener("blur", () => { if (noteTimers.has(box.dataset.note)) save(); else reloadIfWanted(); });
  });
  // A player's name opens their profile. The hub's own profile card is fetched when first
  // asked for, not as this file loads: it belongs to screens that are still loading then.
  host().querySelectorAll(".sq-open").forEach((b) =>
    b.addEventListener("click", async () => {
      const { openPlayerCard } = await import("./playercard.js");
      openPlayerCard(b.dataset.rsc);
    }));
}

function show(which) {
  scope = which;
  render();
  if (phone.matches || scope === "franchise") data.mine.forEach((r) => fetchSquad(r));
  else open(selected);
}

/** Reads one team's squad, once. The screen is redrawn when it arrives. */
async function fetchSquad(team) {
  const k = key(team);
  if (squads.has(k)) return;
  squads.set(k, "loading");
  try {
    const res = await call("season.schedule", { season: data.season, tier: team.tier, team: team.team, now: true });
    const signed = res.players ?? [];
    const ending = (expiring.get(String(team.team).toLowerCase()) ?? [])
      .filter((p) => !signed.some((s) => s.rscId && s.rscId === p.rscId));
    squads.set(k, [...signed, ...ending]);
  } catch {
    squads.set(k, "failed");
  }
  if (phone.matches || scope === "franchise" || key(selected) === k) render();
}

async function open(team) {
  selected = { tier: team.tier, team: team.team };
  render();
  await fetchSquad(selected);
}

/** Franchise view: every team at once, a card each — its record and place on top, its
 *  players underneath with SBV and MMR. */
function franchise() {
  const live = data.hasStandings;
  const none = `<span class="none">–</span>`;
  const w = data.mine.reduce((n, r) => n + (r.wins ?? 0), 0);
  const l = data.mine.reduce((n, r) => n + (r.losses ?? 0), 0);

  const card = (r) => {
    const players = squads.get(key(r));
    const body = !players || players === "loading" ? `<span class="cr-note">loading…</span>`
      : players === "failed" ? `<span class="cr-note">This roster could not be loaded.</span>`
      : !players.length ? `<span class="cr-note">Nobody is signed to this team.</span>`
      : players.map((p) => `
          <span class="cr-row${p.expiring ? " cr-ending" : ""}">${nameWithTag(p)}
            <span class="cr-sbv">${p.fromRoster === 1 ? "0" : p.sbv == null ? none : fmt(p.sbv, 1)}</span>
            <span class="cr-mmr">${p.mmr == null ? none : fmt(p.mmr, 0)}</span></span>`).join("");
    const mmr = Array.isArray(players) ? signedOnly(players).reduce((n, p) => n + (p.mmr ?? 0), 0) : null;

    // After the win rate: MMR used over the tier's cap, then what is left under it. A plus
    // is room to spare; a minus is how far over the cap the team is.
    const cap = caps.get(String(r.tier ?? "").toLowerCase()) || null;
    const left = mmr == null || cap == null ? null : cap - mmr;
    const capLine = mmr == null ? ""
      : cap == null ? ` · ${fmt(mmr)} MMR`
      : ` · <b class="cr-used">${fmt(mmr)}</b>/${fmt(cap)} · <span class="cr-left ${left < 0 ? "over" : left === 0 ? "full" : ""}">${left > 0 ? "+" : left < 0 ? "−" : ""}${fmt(Math.abs(left))}</span>`;

    return `
      <button class="cr-card" data-tier="${esc(r.tier)}" data-team="${esc(r.team)}" title="Open ${esc(r.team)} in Team view">
        <span class="cr-top"><span class="ri-tier">${esc(r.tier ?? "—")}</span><span class="cr-team">${esc(r.team)}</span></span>
        <span class="cr-cols"><span></span><span>SBV</span><span>MMR</span></span>
        <span class="cr-players">${body}</span>
        <span class="cr-foot">
          <span>${live ? `${record(r)} · ${pct(r.winPct)}` : "not started"}${capLine}</span>
          <span>${live && r.rank ? `${r.rank} of ${r.tierSize}` : ""}</span>
        </span>
      </button>`;
  };

  return `
    <header class="cr-all-head">
      <h1>${esc(data.ownFranchise)}</h1>
      <span class="sn-meta">${esc(data.season)} · ${data.mine.length} teams${live ? ` · ${w}–${l} overall` : ""}</span>
    </header>
    <div class="cr-grid">${data.mine.map(card).join("")}</div>`;
}

function pane() {
  const row = data.mine.find((r) => key(r) === key(selected));
  if (!row) return `<p class="hint">Pick a team on the left.</p>`;
  const players = squads.get(key(selected));

  const where = [row.conference, row.division].filter(Boolean).join(" · ");
  const head = `
    <header class="pane-head">
      <div class="ph-who">
        <h2>${esc(row.tier ?? "")}</h2>
        <span class="ph-team">${esc(row.team)}</span>
      </div>
      <div class="ph-cap"><span class="pc-cap">${esc(where)}</span></div>
    </header>`;

  if (!players || players === "loading") return `${head}<p class="hint">loading…</p>`;
  if (players === "failed") return `${head}<p class="hint error">This team's roster could not be loaded.</p>`;

  return `${head}${teamStats(row, players)}${squad(players)}`;
}

/** The team's own numbers: its record and place, and what its players add up to. */
function teamStats(row, players) {
  const live = data.hasStandings;
  const signed = signedOnly(players), ending = players.length - signed.length;
  const leaving = players.filter(leavingUnderContract).length, runOut = ending - leaving;
  const mmr = signed.reduce((n, p) => n + (p.mmr ?? 0), 0);
  const withSbv = players.filter((p) => p.sbv != null && p.fromRoster !== 1);
  const sbv = withSbv.length ? withSbv.reduce((n, p) => n + p.sbv, 0) / withSbv.length : null;
  const stat = (value, label, cls = "") => `<div class="cr-stat ${cls}"><b>${value}</b><span>${label}</span></div>`;

  // The tier's roster cap and what is left under it, worked out the way the Roster Planner
  // does: the cap less the MMR of everyone signed to the team.
  const cap = caps.get(String(row.tier ?? "").toLowerCase()) || null;
  const left = cap == null ? null : cap - mmr;
  const state = left == null ? "" : left < 0 ? "over" : left === 0 ? "full" : left / cap < 0.05 ? "tight" : "";

  return `<div class="cr-stats">
      ${stat(live ? record(row) : "—", "Record")}
      ${stat(live ? pct(row.winPct) : "—", "Win %")}
      ${stat(live && row.rank ? `${row.rank}<small style="font-size:11px;color:var(--faint);font-weight:400"> of ${row.tierSize}</small>` : "—", "Rank")}
      ${stat(signed.length, "Players")}
      ${signed.some(onIr) ? stat(signed.filter(onIr).length, "On IR") : ""}
      ${runOut ? stat(runOut, "Expiring", "ending") : ""}
      ${leaving ? stat(leaving, "Leaving", "ending") : ""}
      ${stat(fmt(mmr), "MMR used")}
      ${stat(cap == null ? "—" : fmt(cap), "Roster cap")}
      ${stat(left == null ? "—" : left < 0 ? `${fmt(-left)} over` : fmt(left), "Cap left", state)}
      ${stat(sbv == null ? "—" : fmt(sbv, 1), "Avg SBV")}
    </div>
    ${live ? "" : `<p class="hint">${esc(data.season)} has not started, so there are no results yet. The rosters are current.</p>`}`;
}

/** The squad, in the Season screen's own table. */
function squad(players) {
  if (!players.length) return `<p class="hint">Nobody is signed to this team.</p>`;

  const none = `<span class="none">–</span>`;
  // Someone on the roster with no stat line has not played yet: their counts are 0, not unknown.
  const yetToPlay = (p) => p.fromRoster === 1;
  const shared = (p) => (p.statTeams ?? "").includes(" / ");
  const otherTeams = (p) => p.statTeams.split(" / ")
    .filter((t) => t.trim().toLowerCase() !== String(selected.team).toLowerCase()).join(", ");
  const num = (p, v) => (yetToPlay(p) ? "0" : v == null ? none : fmt(v, 0));
  const sbv = (p) => (yetToPlay(p) ? "0" : p.sbv == null ? none : fmt(p.sbv, 1));
  const rec = (p) => (yetToPlay(p) ? "0–0" : p.wins == null && p.losses == null ? none : `${p.wins ?? 0}–${p.losses ?? 0}`);
  const winPct = (p) => {
    if (yetToPlay(p)) return none;
    const played = (p.wins ?? 0) + (p.losses ?? 0);
    if (played === 0) return p.winPct == null ? none : `${fmt(p.winPct * 100, 1)}%`;
    return `${fmt((100 * (p.wins ?? 0)) / played, 1)}%`;
  };
  const sum = (pick) => players.reduce((n, p) => n + (yetToPlay(p) ? 0 : (pick(p) ?? 0)), 0);
  const waiting = players.filter(yetToPlay).length;
  const signed = signedOnly(players), ending = players.length - signed.length;
  const ir = signed.filter(onIr).length;
  const leaving = players.filter(leavingUnderContract).length, runOut = ending - leaving;
  const left = (p) => {
    const c = seasonsLeft(p);
    return c ? `<span class="cr-sl ${c.cls}" title="${esc(c.title)}">${c.n}</span>` : none;
  };

  // The team's own line, first in the table: its record, and what its players add up to.
  // SBV is the average of those who have played.
  const team = data.mine.find((r) => key(r) === key(selected));
  const withSbv = players.filter((p) => p.sbv != null && !yetToPlay(p));
  const teamSbv = withSbv.length ? withSbv.reduce((n, p) => n + p.sbv, 0) / withSbv.length : null;

  // IDR and RPV, from the season's RPV sheet. Blank until that sheet has been read, and for
  // anyone it has no figure for. The team's line is the average of the players who have one.
  const rating = (p, v) => (v == null ? none : fmt(v, 1));
  const avg = (pick) => {
    const have = players.map(pick).filter((v) => v != null);
    return have.length ? fmt(have.reduce((n, v) => n + v, 0) / have.length, 1) : "";
  };

  return `
    <section class="sn-sq">
      <h2>Current roster
        <span class="sn-meta">${signed.length} player${signed.length === 1 ? "" : "s"}${
          ir ? ` · ${ir} on Inactive Reserve` : ""}${
          runOut ? ` · ${runOut} contract${runOut === 1 ? "" : "s"} expiring` : ""}${
          leaving ? ` · ${leaving} under contract but leaving` : ""}${
          waiting === players.length ? " · no games played yet" : waiting ? ` · ${waiting} yet to play` : ""}</span>
      </h2>
      <div class="sn-sqt">
        <div class="h">Player</div>
        <div class="h r">SBV</div><div class="h r">IDR</div><div class="h r">RPV</div><div class="h r">MMR</div>
        <div class="h r" title="${countedDown ? "Seasons left on each contract, from next season" : `Seasons left on each contract, counting ${esc(data.season)}`}">Seasons left</div><div class="h r">GP</div>
        <div class="h r">W–L</div><div class="h r">Win%</div>
        <div class="h r">G</div><div class="h r">A</div><div class="h r">S</div>
        <div class="c tot ell" title="${esc(selected.team)} — the whole team">${esc(selected.team)}</div>
        <div class="c r tot sbv">${teamSbv == null ? "" : fmt(teamSbv, 1)}</div><div class="c r tot">${avg((p) => p.idr)}</div><div class="c r tot">${avg((p) => p.rpv)}</div><div class="c r tot dim" title="${ending ? "Players who are expiring or leaving are not counted" : ""}">${fmt(signed.reduce((n, p) => n + (p.mmr ?? 0), 0))}</div><div class="c r tot"></div><div class="c r tot">${fmt(sum((p) => p.gamesPlayed))}</div>
        <div class="c r tot wl">${team && data.hasStandings ? record(team) : ""}</div><div class="c r tot">${team && data.hasStandings ? pct(team.winPct) : ""}</div>
        <div class="c r tot">${fmt(sum((p) => p.goals))}</div>
        <div class="c r tot">${fmt(sum((p) => p.assists))}</div>
        <div class="c r tot">${fmt(sum((p) => p.saves))}</div>
        ${players.map((p) => `
          ${p.rscId
            // The name opens the player's full profile — the same card the Players tab and the
            // Season screen show — over this screen, so the roster is still there on closing it.
            ? `<button class="c nm ell sq-open" data-rsc="${esc(p.rscId)}" title="${shared(p)
                ? `Season total across ${esc(p.statTeams)} — the sheet does not split it by team. Click for the full profile`
                : `Open ${esc(p.playerName)}'s stats`}">${tagsOf(p)
                // The name gives way to the tags, rather than the tags being cut off with it.
                ? `<span class="cr-nmx"><span class="ell">${esc(p.playerName)}${shared(p) && !p.expiring ? `<span class="sq-multi">+ ${esc(otherTeams(p))}</span>` : ""}</span>${tagsOf(p)}</span>`
                : `${esc(p.playerName)}${shared(p) ? `<span class="sq-multi">+ ${esc(otherTeams(p))}</span>` : ""}`}</button>`
            : `<div class="c nm ell" title="${esc(p.playerName)}">${esc(p.playerName)}</div>`}
          <div class="c r sbv${yetToPlay(p) ? " zero" : ""}">${sbv(p)}</div>
          <div class="c r">${rating(p, p.idr)}</div>
          <div class="c r">${rating(p, p.rpv)}</div>
          <div class="c r dim">${p.mmr == null ? none : fmt(p.mmr, 0)}</div>
          <div class="c r">${left(p)}</div>
          <div class="c r dim">${num(p, p.gamesPlayed)}</div>
          <div class="c r wl">${rec(p)}</div>
          <div class="c r">${winPct(p)}</div>
          <div class="c r">${num(p, p.goals)}</div>
          <div class="c r">${num(p, p.assists)}</div>
          <div class="c r">${num(p, p.saves)}</div>
          ${p.rscId ? `<div class="c cr-pnote"><textarea rows="1" maxlength="4000" data-note="${esc(p.rscId)}"
              placeholder="add a note on ${esc(p.playerName)}…" aria-label="Note on ${esc(p.playerName)}">${esc(notes[p.rscId] ?? "")}</textarea></div>` : `<div class="c cr-pnote"></div>`}`).join("")}
      </div>
    </section>`;
}

// ---- on a phone ----
//
// One column has no room for the two halves side by side, so a phone opens on the franchise:
// one line per team with its record, its place and its cap room, which drops down to show the
// players. From there a team can be opened on its own, where each player drops down to their
// stats, the shared note and the way to their full profile.

const phone = window.matchMedia("(max-width: 720px)");
let phoneTeam = null;     // the team opened on its own, as "tier|team"; null is the franchise list
let phoneOpen = null;     // the team dropped down in the franchise list
let phonePlayer = null;   // the player dropped down in a team

phone.addEventListener("change", () => {
  if (!data?.mine?.length) return;
  render();
  if (phone.matches) data.mine.forEach((r) => fetchSquad(r));
});

/** What a team's players add up to against its tier's cap. Null until its squad has arrived. */
function capOf(r) {
  const players = squads.get(key(r));
  if (!Array.isArray(players)) return null;
  const used = signedOnly(players).reduce((n, p) => n + (p.mmr ?? 0), 0);
  const cap = caps.get(String(r.tier ?? "").toLowerCase()) || null;
  const left = cap == null ? null : cap - used;
  const state = left == null ? "" : left < 0 ? "over" : left / cap < 0.05 ? "tight" : "ok";
  return { used, cap, left, state };
}

const leftText = (c) => (c?.left == null ? "" : `${c.left > 0 ? "+" : c.left < 0 ? "−" : ""}${fmt(Math.abs(c.left))}`);

function phoneFranchise() {
  const live = data.hasStandings;
  const w = data.mine.reduce((n, r) => n + (r.wins ?? 0), 0);
  const l = data.mine.reduce((n, r) => n + (r.losses ?? 0), 0);

  const team = (r) => {
    const k = key(r), open = phoneOpen === k, c = capOf(r), players = squads.get(k);
    const body = !open ? ""
      : !players || players === "loading" ? `<div class="crp-body"><span class="cr-note">loading…</span></div>`
      : players === "failed" ? `<div class="crp-body"><span class="cr-note">This roster could not be loaded.</span></div>`
      : `<div class="crp-body">
          ${players.length ? `<div class="crp-mini"><span></span><span class="h">SBV</span><span class="h">MMR</span>
            ${players.map((p) => `${nameWithTag(p)}
              <span>${p.fromRoster === 1 ? "0" : p.sbv == null ? "–" : fmt(p.sbv, 1)}</span>
              <span>${p.mmr == null ? "–" : fmt(p.mmr, 0)}</span>`).join("")}</div>`
            : `<span class="cr-note">Nobody is signed to this team.</span>`}
          <div class="crp-foot"><span>${c?.cap == null ? (c ? `${fmt(c.used)} MMR` : "") : `<b>${fmt(c.used)}</b>/${fmt(c.cap)}`}</span>
            <button class="crp-go" data-go="${esc(k)}">Open in Team view ›</button></div>
        </div>`;
    return `<div class="crp-team${open ? " open" : ""}">
      <button class="crp-row" data-drop="${esc(k)}" aria-expanded="${open}">
        <span class="crp-id"><span class="ri-tier">${esc(r.tier ?? "—")}</span><span class="crp-nm ell">${esc(r.team)}</span></span>
        <span class="crp-r"><span class="crp-rec">${live ? `${record(r)}${r.rank ? ` · ${r.rank} of ${r.tierSize}` : ""}` : "not started"}</span>
          <span class="crp-left ${c?.state ?? ""}">${leftText(c)}</span></span>
        <span class="crp-chev">${open ? "⌄" : "›"}</span>
      </button>${body}</div>`;
  };

  return `<div class="crp">
    <header class="crp-head"><h1>${esc(data.ownFranchise)}</h1>
      <span>${esc(data.season)} · ${data.mine.length} teams${live ? ` · ${w}–${l} overall` : ""}</span></header>
    <div class="crp-list">${data.mine.map(team).join("")}</div>
    <p class="crp-hint">The number on the right is the MMR left under each tier's cap. Amber is nearly at the cap, red is over it.</p>
  </div>`;
}

function phoneTeamView(r) {
  const players = squads.get(key(r)), c = capOf(r), live = data.hasStandings;
  const none = "–";
  const yet = (p) => p.fromRoster === 1;
  const one = (v, d = 1) => (v == null ? none : fmt(v, d));
  const winPct = (p) => {
    if (yet(p)) return none;
    const played = (p.wins ?? 0) + (p.losses ?? 0);
    return played ? `${fmt((100 * (p.wins ?? 0)) / played, 0)}%` : p.winPct == null ? none : `${fmt(p.winPct * 100, 0)}%`;
  };
  const stat = (v, label) => `<div>${v}<small>${label}</small></div>`;

  const player = (p, i) => {
    const id = p.rscId ?? `#${i}`, open = phonePlayer === id;
    return `<div class="crp-team${open ? " open" : ""}">
      <button class="crp-row" data-player="${esc(id)}" aria-expanded="${open}">
        <span class="crp-nm cr-nmx"><span class="ell">${esc(p.playerName)}</span>${p.rscId && notes[p.rscId] ? `<i class="crp-dot" title="Has a note"></i>` : ""}${tagsOf(p, true)}</span>
        <span class="crp-num">${yet(p) ? "0" : one(p.sbv)} <small>SBV</small></span>
        <span class="crp-num strong">${p.mmr == null ? none : fmt(p.mmr, 0)}</span>
        <span class="crp-chev">${open ? "⌄" : "›"}</span>
      </button>
      ${!open ? "" : `<div class="crp-body">
        <div class="crp-stats">${stat(one(p.idr), "IDR")}${stat(one(p.rpv), "RPV")}${stat(winPct(p), "WIN")}${stat(yet(p) ? "0" : one(p.gamesPlayed, 0), "GP")}</div>
        <div class="crp-stats">${stat(yet(p) ? "0–0" : `${p.wins ?? 0}–${p.losses ?? 0}`, "W–L")}${stat(yet(p) ? "0" : one(p.goals, 0), "G")}${stat(yet(p) ? "0" : one(p.assists, 0), "A")}${stat(yet(p) ? "0" : one(p.saves, 0), "SV")}</div>
        ${(() => { const c = seasonsLeft(p); return c ? `<div class="crp-line" title="${esc(c.title)}"><span>Seasons left on contract</span><span class="cr-sl ${c.cls}">${c.n}</span></div>` : ""; })()}
        ${p.rscId ? `<textarea rows="1" maxlength="4000" data-note="${esc(p.rscId)}" placeholder="add a note on ${esc(p.playerName)}…"
            aria-label="Note on ${esc(p.playerName)}">${esc(notes[p.rscId] ?? "")}</textarea>
          <button class="crp-go sq-open" data-rsc="${esc(p.rscId)}">Full profile ›</button>` : ""}
      </div>`}</div>`;
  };

  return `<div class="crp">
    <button class="crp-back" data-back>‹ All teams</button>
    <div class="crp-card">
      <div class="crp-line"><span class="ri-tier">${esc(r.tier ?? "—")}</span><span class="crp-rec">${live
        ? `${record(r)} · ${pct(r.winPct)}${r.rank ? ` · ${r.rank} of ${r.tierSize}` : ""}` : `${esc(data.season)} has not started`}</span></div>
      <h1>${esc(r.team)}</h1>
      ${c?.cap == null ? "" : `<div class="crp-cap ${c.state}"><i style="width:${Math.min(100, Math.max(0, (100 * c.used) / c.cap)).toFixed(1)}%"></i></div>
        <div class="crp-line"><span><b>${fmt(c.used)}</b>/${fmt(c.cap)} MMR</span><span class="crp-left ${c.state}">${c.left < 0 ? `${fmt(-c.left)} over` : `${fmt(c.left)} left`}</span></div>`}
    </div>
    ${!players || players === "loading" ? `<p class="hint">loading…</p>`
      : players === "failed" ? `<p class="hint error">This team's roster could not be loaded.</p>`
      : !players.length ? `<p class="hint">Nobody is signed to this team.</p>`
      : `<div class="crp-list">${players.map(player).join("")}</div>`}
  </div>`;
}

function renderPhone() {
  const r = phoneTeam ? data.mine.find((t) => key(t) === phoneTeam) : null;
  if (phoneTeam && !r) phoneTeam = null;
  const at = host().querySelector(".crp")?.scrollTop ?? 0;
  host().innerHTML = r ? phoneTeamView(r) : phoneFranchise();
  const page = host().querySelector(".crp");
  if (page) page.scrollTop = at;

  host().querySelectorAll("[data-drop]").forEach((b) => b.addEventListener("click", () => {
    phoneOpen = phoneOpen === b.dataset.drop ? null : b.dataset.drop;
    render();
  }));
  host().querySelectorAll("[data-go]").forEach((b) => b.addEventListener("click", () => {
    phoneTeam = b.dataset.go; phonePlayer = null;
    render();
    host().querySelector(".crp").scrollTop = 0;
  }));
  host().querySelector("[data-back]")?.addEventListener("click", () => { phoneTeam = null; render(); });
  host().querySelectorAll("[data-player]").forEach((b) => b.addEventListener("click", () => {
    phonePlayer = phonePlayer === b.dataset.player ? null : b.dataset.player;
    render();
  }));
  wireNotes();
}

const phoneStyle = document.createElement("style");
phoneStyle.textContent = `
  #view-current[data-phone] #current-content { display: block; }
  .crp { height: 100%; overflow-y: auto; padding: 12px 12px 40px; display: flex; flex-direction: column; gap: 10px; }
  .crp-head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 10px; }
  .crp-head h1, .crp-card h1 { font-family: var(--serif); font-weight: 500; font-size: 21px; margin: 0; }
  .crp-head span, .crp-rec, .crp-hint { font-size: 12px; color: var(--dim); }
  .crp-hint { margin: 0; color: var(--faint); }
  .crp-list { border: 1px solid var(--line); border-radius: 7px; background: var(--surface); flex: none; }
  .crp-team + .crp-team { border-top: 1px solid var(--line); }
  button.crp-row { display: flex; align-items: center; gap: 10px; width: 100%; padding: 11px 12px; background: none; border: 0; color: var(--text);
    font: inherit; text-align: left; cursor: pointer; }
  .crp-team.open > button.crp-row { background: var(--raised); }
  .crp-id { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 1px; }
  .crp-nm { flex: 1; min-width: 0; font-weight: 600; font-size: 14.5px; }
  .crp-id .crp-nm { flex: none; }
  .crp-r { display: flex; flex-direction: column; align-items: flex-end; gap: 1px; font-variant-numeric: tabular-nums; }
  .crp-left { font-variant-numeric: tabular-nums; font-size: 13px; }
  .crp-left.ok { color: var(--ok); } .crp-left.tight { color: var(--warn); } .crp-left.over { color: var(--crit); }
  .crp-chev { color: var(--faint); width: 10px; text-align: center; flex: none; }
  .crp-num { font-variant-numeric: tabular-nums; color: var(--dim); font-size: 13px; white-space: nowrap; }
  .crp-num small { font-size: 9.5px; color: var(--faint); }
  .crp-num.strong { color: var(--text); min-width: 38px; text-align: right; }
  .crp-dot { display: inline-block; width: 6px; height: 6px; border-radius: 50%; background: var(--accent); margin-left: 6px; vertical-align: middle; }
  .crp-body { padding: 4px 12px 12px; display: flex; flex-direction: column; gap: 8px; background: var(--raised); }
  .crp-mini { display: grid; grid-template-columns: 1fr auto auto; gap: 5px 14px; font-size: 13px; font-variant-numeric: tabular-nums; }
  .crp-mini .h { font-size: 9.5px; letter-spacing: .08em; color: var(--faint); text-align: right; }
  .crp-mini span:nth-child(3n+2), .crp-mini span:nth-child(3n) { text-align: right; color: var(--dim); }
  .crp-foot, .crp-line { display: flex; align-items: baseline; justify-content: space-between; gap: 10px; font-size: 13px; color: var(--dim); font-variant-numeric: tabular-nums; }
  .crp-foot b, .crp-line b { color: var(--text); }
  button.crp-go { background: none; border: 0; padding: 4px 0; color: var(--accent); font: inherit; font-size: 13px; cursor: pointer; align-self: flex-start; }
  button.crp-back { align-self: flex-start; background: none; border: 1px solid var(--line); border-radius: 5px; color: var(--dim); font: inherit; font-size: 13px; padding: 6px 12px; cursor: pointer; }
  .crp-card { border: 1px solid var(--line); border-radius: 7px; background: var(--surface); padding: 11px 12px; display: flex; flex-direction: column; gap: 6px; flex: none; }
  .crp-cap { height: 6px; border-radius: 3px; background: var(--raised); overflow: hidden; }
  .crp-cap i { display: block; height: 100%; background: var(--ok); }
  .crp-cap.tight i { background: var(--warn); } .crp-cap.over i { background: var(--crit); }
  .crp-stats { display: grid; grid-template-columns: repeat(4, 1fr); gap: 5px; }
  .crp-stats div { background: var(--surface); border-radius: 4px; padding: 5px 0; text-align: center; font-variant-numeric: tabular-nums; font-size: 13px; }
  .crp-stats small { display: block; font-size: 9px; letter-spacing: .05em; color: var(--faint); }
  .crp-body textarea { width: 100%; box-sizing: border-box; background: var(--bg); border: 1px solid var(--line); border-radius: 4px; color: var(--text);
    font: inherit; font-size: 14px; padding: 7px 9px; resize: none; overflow: hidden; }
  .crp-body textarea.unsaved { border-color: var(--crit); }
  .crp button:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }`;
document.head.appendChild(phoneStyle);
