import { call } from "./bridge.js";
import { fmt, escapeHtml } from "./roster.js";
// The session and round that are open are kept through a reload (see hub-stay.js).
import { keep, kept } from "./web-stay.js";
// In the off season an elevated scout is sent no MMR or keeper round (see hub-access.js), so
// for them a card and a search result then carry neither, and a player counts as in the pool
// by their id alone.
import { hidesMmr } from "./web-access.js";

/**
 * Tryout Hub — one screen, two halves. (The server's copy of the hub's scripts/tryout.js,
 * served in its place.)
 *
 * The RUNNER on top is what you keep open while the tryout is happening: the current round's
 * lobbies, and one place to type the series score. The ROSTER below is where you add people and
 * write scouting notes, and it is what feeds the runner — the rotations are dealt from whoever
 * is in that list, never typed in.
 *
 * What the server adds (see Tryouts.cs and TryoutDeal.cs): a player can be LEFT OUT for now,
 * which takes them out of the games still to come but keeps every game they have a score in,
 * and brought back the same way; and a player can be ALWAYS IN, which puts them in every round
 * and gives everyone else turns on their team, ending with a last game beside the player they
 * have won most with. Games with a score never change; the server deals the rest again after
 * every change. Someone who has played a scored game can be left out but not removed.
 *
 * Beside the search box, LONGLIST lists everyone on the longlist who is not in the session yet,
 * each with how many of the franchise's tryouts they have been to: one press adds them. A card's
 * INVITE TO NEXT marks its player for the next tryout, which puts them at the top of that list
 * (see TryoutInvites.cs); someone who has not played a scored game here is taken off this
 * session by it, someone who has keeps their card.
 *
 * CARD SETTINGS, beside the search box, is each person's own choice of what a card's record
 * shows: points for and against (all a card showed before), games won and lost, each game's
 * score, the points difference. It changes nothing about how the teams are dealt. A linked
 * player's name opens their profile, in front of the page.
 *
 * EDIT on a game changes one of its players for another by hand: someone sitting the round out,
 * someone on the other team, or someone in another lobby. A game set by hand is kept by the
 * server, as a game with a score is, and so is the rest of its round (see Tryouts.Swap); DEAL
 * AGAIN hands the round back. A game with a score can be put right the same way: the score
 * stays, and each record follows the lineup.
 *
 * App-local throughout. A tryout is the GM's own scouting log, so no sync ever touches it.
 */

let host = null;
let data = null;
let round = 1;
let searchResults = [];
let searching = false;

// The longlist's list beside the search box: whether it is open, what is typed in its filter,
// and the people being added right now (their rows wait: an add pressed twice would seat them
// twice). After an add the list stays open where it was, for adding several people in a row.
let picking = false;
let pickFilter = "";
const pickBusy = new Set();
let pickBack = null;   // { scroll, index } to go back to once the page is drawn again
// A filter box is only worth its room on a list longer than this.
const PICK_FILTER_FROM = 8;

// What was open before the page was loaded again: { sessionId, round }. Looked up once, the
// first time Tryouts opens, and used by the first answer from the server.
let before = null;
let lookedBefore = false;

export async function loadTryoutView() {
  host = document.getElementById("tryout-content");
  if (!host) return;
  // What this person has their cards show, asked for once and waited for, so the cards are
  // not drawn one way and then another.
  await (shownAsked ??= readShown());
  if (!lookedBefore) {
    lookedBefore = true;
    const was = kept("tryout");
    if (Number.isInteger(was?.sessionId) && was.sessionId > 0) before = was;
  }
  // A session that has since been deleted is not an error: the server opens the first one.
  await load({ sessionId: data?.sessionId ?? before?.sessionId });
}

async function load({ sessionId } = {}) {
  try {
    data = await call("tryout.get", sessionId ? { sessionId } : {});
  } catch (err) {
    host.innerHTML = `<p class="hint error">could not load tryouts — ${escapeHtml(err.message)}</p>`;
    return;
  }
  if (!data.franchiseName) {
    host.innerHTML = `<p class="hint">Set your franchise in <strong>Settings</strong> first.</p>`;
    return;
  }
  // The round goes with its session: if another session opened instead (the old one is gone,
  // or the Scheduler asked for a particular one), it starts at its first round as usual.
  if (before) {
    if (data.sessionId === before.sessionId && Number.isInteger(before.round)) round = before.round;
    before = null;
  }
  round = clampRound(round);
  render();
}

/** Keeps which session and round are open, for the next time the page is loaded. */
function remember() {
  if (data?.sessionId) keep("tryout", { sessionId: data.sessionId, round });
  else keep("tryout", null);
}

function clampRound(n) {
  const max = rounds();
  if (max === 0) return 1;
  return Math.min(max, Math.max(1, n));
}

function rounds() {
  return (data?.rotations ?? []).reduce((m, r) => Math.max(m, r.rotationNumber), 0);
}

function seatName(seat) {
  return data.participants.find((p) => p.seat === seat)?.playerName ?? `seat ${seat}`;
}

function thisRound() {
  return (data.rotations ?? []).filter((r) => r.rotationNumber === round);
}

/** The people the games are dealt from: everyone not left out. */
function playing() {
  return data.participants.filter((p) => !p.leftOut);
}

function isAlways(seat) {
  return data.participants.some((p) => p.seat === seat && p.alwaysIn && !p.leftOut);
}

/** What the runner shows of a round, to tell when the server has dealt it differently. */
function lineup(n) {
  return JSON.stringify((data.rotations ?? []).filter((r) => r.rotationNumber === n)
    .map((r) => [r.lobby, r.blue, r.orange, Boolean(r.byHand)]));
}

// ---- what a card's record shows ----

// Each person's own choice, kept with their login (/api/prefs/tryout-cards) and so the same on
// their computer and their phone. Only what is shown: the teams are dealt from the scores, the
// same way whatever is chosen here. Points alone is all a card showed before there was a choice.
const SHOWN = [
  ["points", "Points for – against", "Everything their teams scored, against everything their opponents scored"],
  ["games", "Games won – lost", "How many of their games their team won and lost. A level score counts for neither"],
  ["scores", "Each game's score", "Every game they have a score in, in round order: their team's score first"],
  ["diff", "Points difference", "Points for, less points against"],
];
let shown = { points: true, games: false, scores: false, diff: false };
let shownAsked = null;
let choosing = false;   // the Card settings list is open

async function readShown() {
  try {
    const res = await fetch("/api/prefs/tryout-cards", { headers: { "X-GMHub-Request": "1" } });
    const saved = res.ok ? (await res.json()).value : null;
    if (saved && typeof saved === "object") for (const [key] of SHOWN) if (typeof saved[key] === "boolean") shown[key] = saved[key];
  } catch { /* as it comes: points only */ }
}

function saveShown() {
  fetch("/api/prefs/tryout-cards", {
    method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(shown),
  }).catch(() => { /* kept for this visit all the same */ });
}

/** Points alone: the card is drawn as it always was, the two numbers beside the name. */
const pointsOnly = () => shown.points && !shown.games && !shown.scores && !shown.diff;

/** A player's games with a score, in round order: their team's score and the other's. */
function gamesOf(seat) {
  return (data.rotations ?? [])
    .filter((r) => r.played && (r.blue.includes(seat) || r.orange.includes(seat)))
    .sort((a, b) => a.rotationNumber - b.rotationNumber || a.lobby - b.lobby)
    .map((r) => {
      const blue = r.blue.includes(seat);
      return { round: r.rotationNumber, mine: (blue ? r.blueWins : r.orangeWins) ?? 0, theirs: (blue ? r.orangeWins : r.blueWins) ?? 0 };
    });
}

/** Beside the name: the points, when they are all that is shown. */
function recordTop(p) {
  return pointsOnly() ? `${p.wins}<span class="ty-l">–${p.losses}</span>` : "";
}

/** Under the name: each figure that is shown, saying what it is. Nothing when it is points alone, or nothing at all. */
function recordRow(p) {
  if (pointsOnly()) return "";
  const games = gamesOf(p.seat);
  const made = games.reduce((n, g) => n + g.mine, 0);
  const against = games.reduce((n, g) => n + g.theirs, 0);
  const figure = (label, value, title) => `<span class="ty-fig" title="${title}"><span class="ty-fl">${label}</span>${value}</span>`;
  const parts = [];
  if (shown.points) parts.push(figure("Points", `<b>${made}</b><span class="ty-l">–${against}</span>`, "Points for – against"));
  if (shown.games) {
    const won = games.filter((g) => g.mine > g.theirs).length;
    const lost = games.filter((g) => g.mine < g.theirs).length;
    const level = games.length - won - lost;
    parts.push(figure("Games", `<b>${won}</b><span class="ty-l">–${lost}</span>`,
      `Games won – lost${level ? `, and ${level} level` : ""}`));
  }
  if (shown.diff) {
    const by = made - against;
    parts.push(figure("Diff", `<b>${by > 0 ? "+" : by < 0 ? "−" : ""}${Math.abs(by)}</b>`, "Points for, less points against"));
  }
  if (shown.scores) {
    // W, L or D in words as well as in colour.
    const each = games.map((g) => {
      const how = g.mine > g.theirs ? ["w", "W", "won"] : g.mine < g.theirs ? ["l", "L", "lost"] : ["d", "D", "level"];
      return `<span class="ty-g ${how[0]}" title="Round ${g.round}: ${how[2]} ${g.mine}–${g.theirs}"><i>${how[1]}</i>${g.mine}–${g.theirs}</span>`;
    }).join("");
    parts.push(`<span class="ty-fig ty-gs" title="Each game's score, their team's first"><span class="ty-fl">Scores</span>${each || `<span class="ty-l">none yet</span>`}</span>`);
  }
  return parts.join("");
}

/** A card's record, brought up to date where it is: the card is not drawn again. */
function paintRecord(card, p) {
  const top = card?.querySelector(".ty-w");
  if (top) { top.innerHTML = recordTop(p); top.hidden = !pointsOnly(); }
  const row = card?.querySelector(".ty-rec");
  if (row) { const html = recordRow(p); row.innerHTML = html; row.hidden = !html; }
}

function cardOf(seat) {
  return host.querySelector(`.ty-card[data-card="${seat}"]`);
}

function setButton() {
  return `<div class="ty-set">
    <button class="ty-setbtn${choosing ? " on" : ""}" id="ty-set" aria-haspopup="true" aria-expanded="${choosing ? "true" : "false"}"
            title="Choose what each card's record shows">Card settings<span class="cv" aria-hidden="true">▾</span></button>
    ${choosing ? setPanel() : ""}
  </div>`;
}

function setPanel() {
  return `<div class="ty-setpanel" id="ty-setpanel" role="group" aria-label="What each card shows">
    <div class="ty-pickhead">Each card shows</div>
    ${SHOWN.map(([key, label, hint]) => `
      <label class="ty-setrow" title="${hint}">
        <input type="checkbox" data-show="${key}" ${shown[key] ? "checked" : ""} />
        <span>${label}</span>
      </label>`).join("")}
    <p class="ty-setnote">Only how your cards look. Teams are dealt the same way whatever is shown.</p>
  </div>`;
}

/** The Card settings button and its list, opened or closed where they are: no card is drawn again. */
function repaintSet() {
  const box = host?.querySelector(".ty-set");
  if (!box) return;
  const button = box.querySelector("#ty-set");
  button?.classList.toggle("on", choosing);
  button?.setAttribute("aria-expanded", choosing ? "true" : "false");
  box.querySelector("#ty-setpanel")?.remove();
  if (!choosing) return;
  box.insertAdjacentHTML("beforeend", setPanel());
  wireSetPanel(box.querySelector("#ty-setpanel"));
}

function wireSetPanel(panel) {
  panel?.addEventListener("change", (e) => {
    const key = e.target.dataset?.show;
    if (!key) return;
    shown[key] = e.target.checked;
    // Every card's record, where it is: nobody's note box or score box is drawn again.
    data.participants.forEach((p) => paintRecord(cardOf(p.seat), p));
    saveShown();
  });
  panel?.addEventListener("keydown", (e) => {
    if (e.key !== "Escape") return;
    e.preventDefault();
    choosing = false;
    repaintSet();
    host.querySelector("#ty-set")?.focus();
  });
}

function wireSet() {
  host.querySelector("#ty-set")?.addEventListener("click", () => {
    choosing = !choosing;
    if (choosing && picking) closePick();
    repaintSet();
  });
  wireSetPanel(host.querySelector("#ty-setpanel"));
}

/** A linked player's profile, in front of the page (the hub's own pop-up). */
async function openProfile(rscId) {
  // A refusal (an elevated scout, and a player outside their tiers) is said in the pop-up itself.
  try { await (await import("./playercard.js")).openPlayerCard(rscId); } catch { return; }
  // The pop-up has its ✕ only on a profile. With a refusal in it, or "no profile", it fills a
  // phone's screen with no way out but Escape, so it is given one.
  const panel = document.querySelector(".pc-scrim:not([hidden]) > .pc-panel");
  if (!panel || panel.querySelector(".pc-close")) return;
  const close = document.createElement("button");
  close.type = "button";
  close.className = "pc-close ty-pcx";
  close.title = "Close (Esc)";
  close.textContent = "✕";
  close.addEventListener("click", () => { const scrim = panel.parentElement; scrim.hidden = true; scrim.innerHTML = ""; });
  panel.prepend(close);
  close.focus();
}

/** A card's top row: the name, which opens the profile of a player who has one. */
function nameOf(p) {
  const name = escapeHtml(p.playerName);
  return p.rscId
    ? `<button type="button" class="ty-nm ty-open" data-profile="${escapeHtml(String(p.rscId))}" title="Open ${name}'s profile">${name}</button>`
    : `<span class="ty-nm">${name}</span>`;
}

// ---- render ----

let renaming = false;

// What a player's card carries. The desktop app shows all of it; the browser version asks
// for less through setTryoutCard.
let cardStyle = { rounds: true, verdicts: ["priority", "offer", "dnd"], list: "shortlist" };

/** Changes what the player cards carry: the "Take at" rounds, which verdicts, and which list
 *  the add button files someone on ("shortlist" or "longlist"). */
export function setTryoutCard(style) {
  cardStyle = { ...cardStyle, ...style };
  if (host && data?.franchiseName) render();
}

function render() {
  runnerStale = false;
  remember();
  const session = data.sessions.find((s) => s.sessionId === data.sessionId);
  host.innerHTML = `
    <div class="ty-wrap">
      ${tierList()}
      <div class="ty-main">
        ${session ? `${sessionBar(session)}${runner()}${roster()}` : empty()}
      </div>
    </div>`;
  wire();
  const box = host.querySelector("#ty-name");
  if (box) { box.focus(); box.select(); }
}

function empty() {
  return `<p class="hint">No tryout sessions yet — press <strong>+ New</strong> beside a tier to start one.</p>`;
}

/**
 * The left side: the franchise's tiers, each with its own tryout sessions and its own button
 * for starting another. A session belongs to the tier it was started under.
 */
function tierList() {
  const groups = data.tiers.map((t) => ({
    tierId: t.tierId, name: t.name, sessions: data.sessions.filter((s) => s.tierId === t.tierId),
  }));
  // Sessions from before tiers were here, or from a tier the franchise no longer plays in.
  const loose = data.sessions.filter((s) => !data.tiers.some((t) => t.tierId === s.tierId));
  if (loose.length || !groups.length) groups.push({ tierId: null, name: "No tier", sessions: loose });

  return `<aside class="ty-tiers">
    ${groups.map((g) => `
      <div class="ty-tier">
        <div class="ty-thead"><span>${escapeHtml(g.name)}</span>
          <button class="ty-newbtn" data-new="${g.tierId ?? ""}"
                  title="Start a new ${escapeHtml(g.name)} tryout session">+ New</button></div>
        ${g.sessions.length
          ? g.sessions.map((s) => `<button class="ty-sess${s.sessionId === data.sessionId ? " on" : ""}"
                data-session="${s.sessionId}" title="${escapeHtml(s.name)}">${escapeHtml(s.name)}</button>`).join("")
          : `<span class="ty-none">no sessions</span>`}
      </div>`).join("")}
  </aside>`;
}

/** The open session's name, which can be changed, and the way to delete it. */
function sessionBar(session) {
  return `<div class="ty-bar">
    ${renaming
      ? `<input type="text" id="ty-name" class="ty-namein" maxlength="80" value="${escapeHtml(session.name)}"
                autocomplete="off" spellcheck="false" aria-label="Session name" />
         <button class="pv-tab" id="ty-name-save">Save</button>
         <button class="pv-tab" id="ty-name-cancel">Cancel</button>`
      : `<h2 class="ty-title" id="ty-title" title="Double-click to rename">${escapeHtml(session.name)}</h2>
         ${session.tier ? `<span class="ty-tag">${escapeHtml(session.tier)}</span>` : ""}
         <button class="pv-tab" id="ty-rename">Rename</button>`}
    <span class="ty-sp"></span>
    <button class="pv-tab" id="ty-del">Delete session</button>
  </div>`;
}

/** Top half: the current round, one card per lobby. */
function runner() {
  const n = playing().length;
  const out = data.participants.length - n;
  const max = rounds();

  if (n < data.minPlayers && max === 0) {
    return `<section class="ty-runner">
      <p class="hint quiet">${out ? "Add or bring back" : "Add"} ${data.minPlayers - n} more player${data.minPlayers - n === 1 ? "" : "s"}
      to deal a schedule — a tryout needs ${data.minPlayers} to field two teams of three.</p>
    </section>`;
  }

  const lobbies = thisRound();
  // A game being edited that is no longer on screen (another round, or dealt away) is let go.
  if (editing && !lobbies.some(isEditing)) editing = null;
  const benched =(data.bench?.[round] ?? []).map(seatName);
  const final = data.finalRound === round;

  return `
    <section class="ty-runner">
      <div class="ty-rhead">
        <h2>Round ${round}<span class="ty-of"> of ${max}</span></h2>
        ${final ? FINAL_TAG : ""}
        ${lobbies.length > 1 ? `<span class="ty-tag">${lobbies.length} lobbies</span>` : ""}
        ${benched.length ? `<span class="ty-bench">sitting: ${escapeHtml(benched.join(", "))}</span>` : ""}
        ${n < data.minPlayers ? `<span class="ty-bench">only ${n} playing — ${data.minPlayers - n} more to deal the next games</span>` : ""}
        <span class="ty-sp"></span>
        <button class="pv-tab" id="ty-prev" ${round <= 1 ? "disabled" : ""}>‹</button>
        <button class="pv-tab" id="ty-next" ${round >= max ? "disabled" : ""}>›</button>
      </div>

      <div class="ty-lobbies">
        ${lobbies.map(lobbyCard).join("")}
      </div>

      <div class="ty-dots">${dots()}</div>
    </section>`;
}

const FINAL_TAG = `<span class="ty-final" title="The always-in players on one team with the player they have won most with">Last game</span>`;

/** One button per round, lit once a game in it has a score. */
function dots() {
  return Array.from({ length: rounds() }, (_, i) => i + 1).map((r) => {
    const done = data.rotations.some((x) => x.rotationNumber === r && x.played);
    return `<button class="ty-dot${done ? " done" : ""}${r === round ? " now" : ""}"
              data-round="${r}" title="Round ${r}">${r}</button>`;
  }).join("");
}

// The game whose lineup is being changed by hand: { rotation, lobby, seat, busy }. `seat` is
// the player picked to come out, once one is.
let editing = null;

const isEditing = (r) => Boolean(editing) && editing.rotation === r.rotationNumber && editing.lobby === r.lobby;

function lobbyCard(r) {
  const mine = isEditing(r);
  // Picked, and then dealt out of this game by someone else: nobody is picked.
  if (mine && editing.seat != null && !r.blue.includes(editing.seat) && !r.orange.includes(editing.seat)) editing.seat = null;
  // An always-in player is marked in the lineup, so who is beside them is plain to see.
  const person = (seat) => mine
    ? `<button type="button" class="ty-p ty-pk${isAlways(seat) ? " a" : ""}${editing.seat === seat ? " on" : ""}" data-out="${seat}"
              aria-pressed="${editing.seat === seat ? "true" : "false"}" title="Change ${escapeHtml(seatName(seat))} for someone else">${escapeHtml(seatName(seat))}</button>`
    : `<div class="ty-p${isAlways(seat) ? " a" : ""}"${isAlways(seat) ? ` title="Always in"` : ""}>${escapeHtml(seatName(seat))}</div>`;
  const games = thisRound();
  // Dealing again only does anything while the round has no score: with one, its games stand.
  const again = r.byHand && !r.played && !games.some((x) => x.played);
  return `
    <div class="ty-lobby${mine ? " editing" : ""}${r.byHand ? " hand" : ""}">
      <div class="ty-lhead">
        ${games.length > 1 ? `<div class="ty-lname">Lobby ${r.lobby}</div>` : ""}
        ${r.byHand ? `<span class="ty-hand" title="This round was set by hand, so the server keeps it as it is">Set by hand</span>` : ""}
        <span class="ty-sp"></span>
        ${again && !mine ? `<button type="button" class="ty-again" data-again="${r.rotationNumber}"
              title="Hand this round back to the server, to deal like any other">Deal again</button>` : ""}
        <button type="button" class="ty-editbtn${mine ? " on" : ""}" data-edit="${r.lobby}" aria-pressed="${mine ? "true" : "false"}"
              title="${mine ? "Finish changing this lineup" : "Change a player in this game for someone else"}">${mine ? "Done" : "Edit"}</button>
      </div>
      <div class="ty-vs">
        <div class="ty-side b">
          <span class="ty-slbl">Blue</span>
          ${r.blue.map(person).join("")}
        </div>
        <div class="ty-score">
          <input type="number" min="0" class="ty-in" data-side="blue"
                 data-rotation="${r.rotationNumber}" data-lobby="${r.lobby}"
                 value="${r.blueWins ?? ""}" placeholder="–" />
          <span class="ty-colon">:</span>
          <input type="number" min="0" class="ty-in" data-side="orange"
                 data-rotation="${r.rotationNumber}" data-lobby="${r.lobby}"
                 value="${r.orangeWins ?? ""}" placeholder="–" />
          <div class="ty-cap">series</div>
        </div>
        <div class="ty-side o">
          <span class="ty-slbl">Orange</span>
          ${r.orange.map(person).join("")}
        </div>
      </div>
      ${mine ? editPanel(r) : ""}
    </div>`;
}

/** Everyone in the tryout who is in no game of the round on screen. */
function sittingOut() {
  const on = new Set(thisRound().flatMap((r) => [...r.blue, ...r.orange]));
  return [...data.participants].sort((a, b) => a.seat - b.seat).filter((p) => !on.has(p.seat));
}

/**
 * Under a game being edited: first who is sitting the round out, and once a player is picked,
 * everyone they can be changed for. One press on a name there makes the change.
 */
function editPanel(r) {
  const sitting = sittingOut().filter((p) => !p.leftOut);
  const kept = r.played ? `<p class="ty-enote">This game has a score. The score stays, and each player's record follows the lineup.</p>` : "";
  if (editing.seat == null) {
    return `<div class="ty-edit" role="group" aria-label="Change this lineup">
      <p class="ty-ehint">Pick the player to change.</p>
      <p class="ty-esit">${sitting.length
        ? `Sitting out this round: <b>${escapeHtml(sitting.map((p) => p.playerName).join(", "))}</b>`
        : "Nobody is sitting out this round."}</p>
      ${kept}
    </div>`;
  }

  const out = editing.seat;
  const choice = (seat) => `<button type="button" class="ty-ech" data-with="${seat}" ${editing.busy ? "disabled" : ""}>${escapeHtml(seatName(seat))}</button>`;
  const group = (label, seats, none = "") => seats.length || none
    ? `<div class="ty-egrp"><span class="ty-elbl">${label}</span><div class="ty-echs">${seats.length ? seats.map(choice).join("") : `<span class="ty-enone">${none}</span>`}</div></div>`
    : "";
  const blue = r.blue.includes(out);
  // Someone left out is not in the games still to come, so only a game with a score takes them,
  // and they go into no other game that has none.
  const outLeft = data.participants.some((p) => p.seat === out && p.leftOut);
  const others = thisRound().filter((x) => x.lobby !== r.lobby && !(outLeft && !x.played));
  return `<div class="ty-edit" role="group" aria-label="Change this lineup">
    <p class="ty-ehint">Change <b>${escapeHtml(seatName(out))}</b> for:</p>
    ${group("Sitting out this round", sitting.map((p) => p.seat), "nobody")}
    ${group(blue ? "Orange, in this game" : "Blue, in this game", blue ? r.orange : r.blue)}
    ${others.map((x) => group(`Lobby ${x.lobby}`, [...x.blue, ...x.orange])).join("")}
    ${r.played ? group("Left out", sittingOut().filter((p) => p.leftOut).map((p) => p.seat)) : ""}
    ${kept}
    <button type="button" class="ty-ecancel">Pick someone else</button>
  </div>`;
}

/** Changes the picked player for another, and shows the round as the server has it now. */
async function swapFor(withSeat) {
  const now = editing;
  if (!now || now.seat == null || now.busy) return;
  now.busy = true;
  let refused = null;
  try {
    await call("tryout.swap", { sessionId: data.sessionId, rotation: now.rotation, lobby: now.lobby, seat: now.seat, with: withSeat });
  } catch (err) { refused = err.message; }
  now.busy = false;
  now.seat = null;
  await refreshTallies({ force: true });
  host.querySelector(".ty-lobby.editing .ty-editbtn")?.focus({ preventScroll: true });
  if (refused) window.alert(refused);
}

/** "Deal again": the round goes back to the server. */
async function dealAgain(rotation, button) {
  button.disabled = true;
  let refused = null;
  try { await call("tryout.dealAgain", { sessionId: data.sessionId, rotation }); }
  catch (err) { refused = err.message; }
  await refreshTallies({ force: true });
  if (refused) window.alert(refused);
}

/**
 * The three calls a GM actually makes at a tryout. The earlier set had "Depth" and "Pass",
 * which were invented rather than drawn from how the league talks — Pass meant the same thing
 * as DND, and Depth meant nothing at all.
 *
 * Offer only applies to a free agent: you cannot offer to someone already under contract.
 * It stays visible but disabled for anyone else rather than hidden, so the reason a button is
 * unavailable is legible instead of the button simply not being there.
 */
const VERDICTS = [
  ["priority", "Priority", "Focus on this player"],
  ["offer", "Offer", "Extend an offer — free agents only"],
  ["dnd", "DND", "Do not draft"],
];

/** Contract statuses that can actually receive an offer. */
function isFreeAgent(p) {
  const s = (p.contractStatus ?? "").toLowerCase();
  return s.includes("free agent") || s.includes("perm fa") || s.includes("waiting");
}

/** Bottom half: who is here, what you think of them. This list feeds the runner. */
function roster() {
  // Seat order — the order they were added — and deliberately NOT by wins. Ranking the cards
  // makes them jump every time a score is entered, so you reach for someone's note box and it
  // moves out from under you mid-session. The record is on each card anyway.
  const everyone = [...data.participants].sort((a, b) => a.seat - b.seat);
  // Left out: kept on the session, below everyone playing, until they are brought back.
  const people = everyone.filter((p) => !p.leftOut);
  const out = everyone.filter((p) => p.leftOut);

  return `
    <section class="ty-roster">
      <div class="ty-rhead">
        <h2>Players<span class="ty-of"> ${people.length}${out.length ? ` · ${out.length} left out` : ""}</span></h2>
        <span class="ty-hint">the runner deals its rotations from this list</span>
        <span class="ty-sp"></span>
        ${setButton()}
        <div class="ty-add">
          ${pickButton()}
          <input type="text" id="ty-q" class="ty-qin" placeholder="add a player…"
                 autocomplete="off" spellcheck="false" />
          ${picking ? pickPanel() : searchPanel()}
        </div>
      </div>

      ${everyone.length === 0
        ? (hidesMmr()
          ? `<p class="hint quiet">Nobody yet. Search above for a player in your tiers, or type a name and press Enter.</p>`
          : `<p class="hint quiet">Nobody yet. Search above — a name that matches the pool brings its
           MMR and keeper round with it.</p>`)
        : people.length === 0
          ? `<p class="hint quiet">Everyone is left out. Bring someone back below.</p>`
          : `<div class="ty-cards">${people.map(card).join("")}</div>`}
      ${out.length ? `
      <div class="ty-outhead">Left out<span class="ty-hint">not in the games still to come · games they played keep them</span></div>
      <div class="ty-cards ty-outcards">${out.map(outCard).join("")}</div>` : ""}
    </section>`;
}

/** Leave out / bring back, and always in, on a player's card. */
function playButtons(p, inline = false) {
  const most = data.maxAlwaysIn ?? 2;
  const full = !p.alwaysIn && data.participants.filter((x) => x.alwaysIn).length >= most;
  const pinTitle = p.alwaysIn ? "Stop always putting them in"
    : full ? `${most} players at most can be always in`
    : "Put them in every round, and give everyone else turns on their team";
  const buttons = `
    <button class="ty-pin${p.alwaysIn ? " on" : ""}" data-always="${p.seat}" ${(p.leftOut && !p.alwaysIn) || full ? "disabled" : ""}
            title="${pinTitle}">${p.alwaysIn ? "Always in ✓" : "Always in"}</button>
    <button class="ty-leave" data-leftout="${p.seat}"
            title="${p.leftOut ? "Deal them into the games still to come" : "Take them out of the games still to come; the games they played keep them"}">${p.leftOut ? "Bring back" : "Leave out"}</button>`;
  // On the row with the list button when the card has no "Take at" rounds; a row of their own otherwise.
  return inline ? buttons : `<div class="ty-play">${buttons}</div>`;
}

/** A left-out player: who they are, their record, and the way back. */
function outCard(p) {
  return `
    <div class="ty-card out" data-card="${p.seat}">
      <div class="ty-ctop${p.rscId ? " opens" : ""}">
        ${nameOf(p)}
        <span class="ty-sp"></span>
        <span class="ty-w"${pointsOnly() ? "" : " hidden"}>${recordTop(p)}</span>
        ${p.hasPlayed ? "" : `<button class="ty-x" data-remove="${p.seat}" title="Remove from the session">×</button>`}
      </div>
      ${recordLine(p)}
      <div class="ty-meta">${p.alwaysIn ? "always in once back" : "left out"}<span class="ty-played">${playedLabel(p.played)}</span></div>
      <div class="ty-play">${playButtons(p, true)}<span class="ty-sp"></span>${inviteButton(p)}</div>
    </div>`;
}

/**
 * "Invite to next" on a card. What it does depends on the card, so its title says which:
 * someone who has not played a scored game here is taken off this session, someone who has
 * keeps their card (those games keep them) and is only marked.
 */
function inviteButton(p) {
  return `<button class="ty-inv${p.invited ? " on" : ""}" data-invite="${p.seat}" aria-pressed="${p.invited ? "true" : "false"}"
            title="${inviteTitle(p)}">${p.invited ? "Invited ✓" : "Invite to next"}</button>`;
}

function inviteTitle(p) {
  return p.invited ? "Invited to the next tryout. Press to take the invite back"
    : p.hasPlayed ? "Invite to the next tryout: puts them at the top of the Longlist list. They have played here, so their card stays"
    : "Invite to the next tryout: takes them off this one and puts them at the top of the Longlist list";
}

/** An invite button brought up to date where it is, so its card is not drawn again. */
function paintInvite(b, p) {
  b.classList.toggle("on", Boolean(p.invited));
  b.setAttribute("aria-pressed", p.invited ? "true" : "false");
  b.title = inviteTitle(p);
  b.textContent = p.invited ? "Invited ✓" : "Invite to next";
}

// ---- the longlist, to add people from ----

function addable() {
  return data?.longlist ?? [];
}

function pickTitle() {
  return addable().length
    ? "Add someone from your longlist: invited players first, each with how many of your tryouts they have been to"
    : "Nobody on your longlist is left to add to this tryout";
}

function pickButton() {
  const n = addable().length;
  if (!n) picking = false;
  return `<button class="ty-llbtn${picking ? " on" : ""}" id="ty-ll" aria-haspopup="true" aria-expanded="${picking ? "true" : "false"}"
            ${n ? "" : "disabled"} title="${pickTitle()}">Longlist<span class="n">${n}</span><span class="cv" aria-hidden="true">▾</span></button>`;
}

/** A long list has a filter box, and a filter in force keeps its box however short the list gets. */
const pickHasFilter = () => addable().length > PICK_FILTER_FROM || pickFilter.trim() !== "";

function pickPanel() {
  return `<div class="ty-results pick" id="ty-pick" role="group" aria-label="Add from the longlist">
    ${pickHasFilter()
      ? `<input type="text" class="ty-llq" placeholder="filter…" value="${escapeHtml(pickFilter)}"
                autocomplete="off" spellcheck="false" aria-label="Filter the longlist" />` : ""}
    <div class="ty-pickrows">${pickRows()}</div>
  </div>`;
}

function pickRows() {
  const text = pickFilter.trim().toLowerCase();
  const shown = text ? addable().filter((r) => r.playerName.toLowerCase().includes(text)) : addable();
  if (!shown.length) return `<p class="ty-pickempty">nobody by that name</p>`;
  // The server sends the invited first, newest invite at the top, then everyone else by name.
  const invited = shown.filter((r) => r.invited);
  const rest = shown.filter((r) => !r.invited);
  return `${invited.length ? `<div class="ty-pickhead">Invited to the next tryout</div>${invited.map(pickRow).join("")}` : ""}
    ${invited.length && rest.length ? `<div class="ty-pickhead">Longlist</div>` : ""}${rest.map(pickRow).join("")}`;
}

function pickRow(r) {
  const name = escapeHtml(r.playerName);
  const been = r.tryouts ? `${r.tryouts} tryout${r.tryouts === 1 ? "" : "s"}` : "new";
  return `<div class="ty-pickrow${r.invited ? " inv" : ""}">
      <button class="ty-result" data-pick="${r.entryId}" ${pickBusy.has(r.entryId) ? "disabled" : ""}
              title="Add ${name} to this tryout">
        <span class="nm"><span class="pn">${name}</span>${r.invited ? `<span class="tg">invited</span>` : ""}</span>
        ${hidesMmr() ? "" : `<span class="mm">${r.mmr == null ? "" : fmt(r.mmr, 0)}</span>`}
        <span class="tr">${escapeHtml(r.tier ?? "—")}</span>
        <span class="tn${r.tryouts ? "" : " new"}">${been}</span>
      </button>
      ${r.invited ? `<button class="ty-unv" data-uninvite="${r.entryId}" title="Take the invite back"
              aria-label="Take back the invite for ${name}">×</button>` : ""}
    </div>`;
}

function searchPanel() {
  if (!searching || !searchResults.length) return "";
  return `<div class="ty-results">
    ${searchResults.map((r) => `
      <button class="ty-result" data-rsc="${escapeHtml(r.rscId)}" data-name="${escapeHtml(r.playerName)}">
        <span class="nm">${escapeHtml(r.playerName)}</span>
        ${hidesMmr() ? "" : `<span class="mm">${fmt(r.mmr, 0)}</span>`}
        <span class="tr">${escapeHtml(r.tier ?? "—")}</span>
        <span class="st">${escapeHtml(r.contractStatus ?? "")}</span>
      </button>`).join("")}
  </div>`;
}

/**
 * True when keeping them costs a dearer pick than you said you'd spend. Rounds count upward
 * from most expensive, so a keeper round LOWER than the target round is the bad case: you'd
 * part with a 4th, but holding them takes a 2nd. Only meaningful for a player matched to the
 * pool, since that is where the keeper round comes from.
 */
function overpay(p) {
  return p.targetRound != null && p.keeperRound != null && p.keeperRound < p.targetRound;
}

/** The row under the name for the figures that say what they are (see recordRow). */
function recordLine(p) {
  const row = recordRow(p);
  return `<div class="ty-rec"${row ? "" : " hidden"}>${row}</div>`;
}

function playedLabel(played) {
  return played ? ` · ${played} rotation${played === 1 ? "" : "s"}` : "";
}

function card(p) {
  const linked = p.mmr != null || p.poolTier || (hidesMmr() && p.rscId);
  return `
    <div class="ty-card" data-card="${p.seat}">
      <div class="ty-ctop${p.rscId ? " opens" : ""}">
        ${nameOf(p)}
        ${linked ? (hidesMmr() ? "" : `<span class="ty-mm">${fmt(p.mmr, 0)}</span>`)
          : `<span class="ty-unl" title="${hidesMmr() ? "A typed name that matches nobody in the player pool" : "No pool match — MMR and keeper round unknown"}">unlinked</span>`}
        <span class="ty-sp"></span>
        <span class="ty-w"${pointsOnly() ? "" : " hidden"}>${recordTop(p)}</span>
        ${p.hasPlayed ? "" : `<button class="ty-x" data-remove="${p.seat}" title="Remove from the session">×</button>`}
      </div>
      ${recordLine(p)}
      <div class="ty-meta">
        ${linked ? `${escapeHtml(p.poolTier ?? "—")}${p.keeperRound ? ` · R${p.keeperRound} keeper` : ""}${
          p.contractStatus ? ` · ${escapeHtml(p.contractStatus)}` : ""}` : "not in the player pool"}
        <span class="ty-played">${playedLabel(p.played)}</span>
      </div>
      ${cardStyle.rounds ? playButtons(p) : ""}
      <div class="ty-rounds">
        ${cardStyle.rounds ? "" : `${playButtons(p, true)}<span class="ty-sp"></span>`}
        ${cardStyle.rounds ? `
        <span class="ty-rlbl" title="The earliest round you'd spend on them">Take at</span>
        ${[1, 2, 3, 4, 5, 6].map((n) => `
          <button class="ty-r${p.targetRound === n ? " on" : ""}"
                  data-round="${n}" data-seat="${p.seat}"
                  title="Would spend a round ${n} pick">${n}</button>`).join("")}
        ${overpay(p) ? `<span class="ty-over" title="Keeping them costs a round ${p.keeperRound} pick, which is dearer than the round ${p.targetRound} you'd spend">costs R${p.keeperRound}</span>` : ""}
        <span class="ty-sp"></span>` : ""}
        <span class="ty-acts">
        <button class="ty-scout" data-scout="${p.seat}"
                title="Rate them as on the longlist — puts them on the longlist if they are not there yet">Scout</button>
        ${cardStyle.list === "longlist"
          ? `<button class="ty-sl" data-longlist="${p.seat}"
                title="Add to the longlist in Player Scouting">+ longlist</button>`
          : `<button class="ty-sl" data-shortlist="${p.seat}"
                title="Add to the shortlist — lands in Not placed for you to rank">+ shortlist</button>`}
        ${inviteButton(p)}
        </span>
      </div>

      <div class="ty-verdicts">
        ${VERDICTS.filter(([k]) => cardStyle.verdicts.includes(k)).map(([k, label, hint]) => {
          // Never block a verdict that is already set, or one recorded before the player
          // signed becomes impossible to clear — the button would be lit and inert.
          const blocked = k === "offer" && p.rscId && !isFreeAgent(p) && p.verdict !== k;
          return `<button class="ty-v v-${k}${p.verdict === k ? " on" : ""}${blocked ? " off" : ""}"
                  data-verdict="${k}" data-seat="${p.seat}" ${blocked ? "disabled" : ""}
                  title="${blocked ? `${escapeHtml(p.contractStatus ?? "under contract")} — not a free agent` : hint}">${label}</button>`;
        }).join("")}
      </div>
      <textarea class="ty-note" data-seat="${p.seat}" data-player="${escapeHtml(String(p.rscId ?? p.playerName ?? ""))}" rows="2"
                placeholder="notes…">${escapeHtml(p.note ?? "")}</textarea>
    </div>`;
}

// ---- wiring ----

function wire() {
  host.querySelectorAll(".ty-sess").forEach((b) =>
    b.addEventListener("click", () => {
      round = 1;
      renaming = false;
      editing = null;
      load({ sessionId: Number(b.dataset.session) });
    }));

  // A new session is started under the tier whose button was pressed.
  host.querySelectorAll(".ty-newbtn").forEach((b) =>
    b.addEventListener("click", async () => {
      const res = await call("tryout.createSession", b.dataset.new ? { tierId: Number(b.dataset.new) } : {});
      round = 1;
      renaming = false;
      await load({ sessionId: res.sessionId });
    }));

  const startRename = () => { renaming = true; render(); };
  host.querySelector("#ty-rename")?.addEventListener("click", startRename);
  host.querySelector("#ty-title")?.addEventListener("dblclick", startRename);

  const nameBox = host.querySelector("#ty-name");
  const saveName = async () => {
    if (!renaming) return;
    renaming = false;
    const name = nameBox.value.trim();
    const was = data.sessions.find((s) => s.sessionId === data.sessionId)?.name;
    // An emptied box is a change of mind, not a session with no name.
    if (name && name !== was) {
      try { await call("tryout.renameSession", { sessionId: data.sessionId, name }); } catch { /* left as it was */ }
    }
    await load({ sessionId: data.sessionId });
  };
  nameBox?.addEventListener("keydown", (e) => {
    if (e.key === "Enter") saveName();
    else if (e.key === "Escape") { renaming = false; render(); }
  });
  host.querySelector("#ty-name-save")?.addEventListener("click", saveName);
  host.querySelector("#ty-name-cancel")?.addEventListener("click", () => { renaming = false; render(); });

  host.querySelector("#ty-del")?.addEventListener("click", async () => {
    renaming = false;
    await call("tryout.deleteSession", { sessionId: data.sessionId });
    data = null;
    round = 1;
    await load();
  });

  wireRunner();
  wireRoster();
}

/** The runner's own controls, wired again whenever the runner alone is drawn afresh. */
function wireRunner() {
  const runnerNow = host.querySelector(".ty-runner");
  if (!runnerNow) return;
  runnerNow.querySelector("#ty-prev")?.addEventListener("click", () => { round = clampRound(round - 1); editing = null; render(); });
  runnerNow.querySelector("#ty-next")?.addEventListener("click", () => { round = clampRound(round + 1); editing = null; render(); });

  runnerNow.querySelectorAll(".ty-dot").forEach((b) =>
    b.addEventListener("click", () => { round = Number(b.dataset.round); editing = null; render(); }));

  // Changing a lineup by hand. One listener for the runner: its games are drawn again at each step.
  const redraw = (focus) => { redrawRunner(true); host.querySelector(focus)?.focus({ preventScroll: true }); };
  runnerNow.addEventListener("click", (e) => {
    if (!(e.target instanceof Element)) return;
    const edit = e.target.closest("[data-edit]");
    if (edit) {
      const lobby = Number(edit.dataset.edit);
      const open = editing && editing.rotation === round && editing.lobby === lobby;
      editing = open ? null : { rotation: round, lobby, seat: null, busy: false };
      redraw(open ? `.ty-editbtn[data-edit="${lobby}"]` : ".ty-lobby.editing .ty-pk");
      return;
    }
    const again = e.target.closest("[data-again]");
    if (again) { dealAgain(Number(again.dataset.again), again); return; }
    if (!editing || editing.busy) return;
    const out = e.target.closest("[data-out]");
    if (out) {
      const seat = Number(out.dataset.out);
      editing.seat = editing.seat === seat ? null : seat;
      redraw(editing.seat == null ? `.ty-pk[data-out="${seat}"]` : ".ty-edit .ty-ech, .ty-edit .ty-ecancel");
      return;
    }
    if (e.target.closest(".ty-ecancel")) { const was = editing.seat; editing.seat = null; redraw(`.ty-pk[data-out="${was}"]`); return; }
    const other = e.target.closest("[data-with]");
    if (other) swapFor(Number(other.dataset.with));
  });
  // Escape steps back: from the pick, then out of editing.
  runnerNow.addEventListener("keydown", (e) => {
    if (e.key !== "Escape" || !editing || editing.busy || e.target.matches?.(".ty-in")) return;
    e.preventDefault();
    const lobby = editing.lobby;
    if (editing.seat != null) { const was = editing.seat; editing.seat = null; redraw(`.ty-pk[data-out="${was}"]`); }
    else { editing = null; redraw(`.ty-editbtn[data-edit="${lobby}"]`); }
  });

  // Scores save on blur rather than per keystroke: typing "10" would otherwise store a 1 first.
  runnerNow.querySelectorAll(".ty-in").forEach((el) =>
    el.addEventListener("change", async () => {
      const card = el.closest(".ty-vs");
      const get = (side) => {
        const v = card.querySelector(`.ty-in[data-side="${side}"]`).value.trim();
        return v === "" ? null : Number(v);
      };
      await call("tryout.setResult", {
        sessionId: data.sessionId,
        rotation: Number(el.dataset.rotation),
        lobby: Number(el.dataset.lobby),
        blue: get("blue"),
        orange: get("orange"),
      });
      // Deliberately NOT a full re-render. Typing the Blue score fires this, and rebuilding
      // the runner would destroy the Orange box on the way to it — you would type the second
      // number into an element that no longer exists.
      await refreshTallies();
    }));
}

function wireRoster() {
  wireSet();
  // A linked player's name, or anywhere on their card's top row but its ×, opens their profile.
  host.querySelector(".ty-roster")?.addEventListener("click", (e) => {
    if (!(e.target instanceof Element)) return;
    const top = e.target.closest(".ty-ctop.opens");
    if (!top || e.target.closest("button:not(.ty-open)")) return;
    const rscId = top.querySelector(".ty-open")?.dataset.profile;
    if (rscId) openProfile(rscId);
  });
  host.querySelectorAll("[data-remove]").forEach((b) =>
    b.addEventListener("click", async () => {
      // Refused once they have played a scored game (another page may have scored one since
      // this was drawn): the reason goes on the button, and the card is drawn again.
      let refused = null;
      try {
        await call("tryout.removePlayer", { sessionId: data.sessionId, seat: Number(b.dataset.remove) });
      } catch (err) {
        refused = err.message;
      }
      await load({ sessionId: data.sessionId });
      if (refused) window.alert(refused);
    }));

  host.querySelectorAll("[data-leftout]").forEach((b) =>
    b.addEventListener("click", async () => {
      const seat = Number(b.dataset.leftout);
      const p = data.participants.find((x) => x.seat === seat);
      b.disabled = true;
      try { await call("tryout.setLeftOut", { sessionId: data.sessionId, seat, leftOut: !p?.leftOut }); } catch { /* drawn as it is */ }
      await load({ sessionId: data.sessionId });
    }));

  host.querySelectorAll("[data-always]").forEach((b) =>
    b.addEventListener("click", async () => {
      const seat = Number(b.dataset.always);
      const p = data.participants.find((x) => x.seat === seat);
      b.disabled = true;
      let refused = null;
      try { await call("tryout.setAlwaysIn", { sessionId: data.sessionId, seat, alwaysIn: !p?.alwaysIn }); } catch (err) { refused = err.message; }
      await load({ sessionId: data.sessionId });
      if (refused) window.alert(refused);
    }));

  host.querySelectorAll(".ty-r").forEach((b) =>
    b.addEventListener("click", async () => {
      const seat = Number(b.dataset.seat);
      const n = Number(b.dataset.round);
      const current = data.participants.find((p) => p.seat === seat)?.targetRound;
      // Pressing the round already set clears it, so "undecided" stays reachable.
      await call("tryout.setRound", {
        sessionId: data.sessionId, seat, ...(current === n ? {} : { round: n }),
      });
      await load({ sessionId: data.sessionId });
    }));

  // Scout: the longlist's own rating screen, in front of the tryout. Ratings belong to a
  // longlist card, so the player is put on the longlist first if they are not there.
  host.querySelectorAll("[data-scout]").forEach((b) =>
    b.addEventListener("click", async () => {
      const seat = Number(b.dataset.scout);
      const p = data.participants.find((x) => x.seat === seat);
      const say = (text) => { b.textContent = text; setTimeout(() => { b.textContent = "Scout"; }, 2200); };
      let res;
      try { res = await call("tryout.toLonglist", { sessionId: data.sessionId, seat }); }
      catch { res = { ok: false }; }
      if (!res.ok) { say(res.reason ?? "couldn't open"); return; }
      try {
        // On a phone it is the longlist's phone sheet, with a slider for each rating: the
        // overlay's ten small keys are made for a mouse.
        const opened = window.matchMedia("(max-width: 760px)").matches
          ? await (await import("./web-lists.js")).scoutOnPhone(p)
          : await (await import("./longlist.js")).scoutPlayer(p);
        if (!opened) say("couldn't open");
      } catch { say("couldn't open"); }
    }));

  host.querySelectorAll(".ty-sl[data-shortlist]").forEach((b) =>
    b.addEventListener("click", async () => {
      const res = await call("tryout.toShortlist", {
        sessionId: data.sessionId, seat: Number(b.dataset.shortlist),
      });
      // Says what happened rather than looking identical whether it worked or not: already
      // there, no tier to file them under, or added and waiting to be ranked.
      b.textContent = !res.ok ? (res.reason ?? "couldn't add")
        : res.added ? `added to ${res.tier}` : "already on it";
      b.classList.toggle("ok", res.ok && res.added);
      setTimeout(() => { b.textContent = "+ shortlist"; b.classList.remove("ok"); }, 2200);
    }));

  host.querySelectorAll("[data-longlist]").forEach((b) =>
    b.addEventListener("click", async () => {
      let res;
      try { res = await call("tryout.toLonglist", { sessionId: data.sessionId, seat: Number(b.dataset.longlist) }); }
      catch { res = { ok: false }; }
      // Kept short: the row has three buttons, and a long word here would squeeze the others.
      b.textContent = !res.ok ? (res.reason ?? "couldn't add") : res.added ? "added" : "already on it";
      b.classList.toggle("ok", Boolean(res.ok && res.added));
      setTimeout(() => { b.textContent = "+ longlist"; b.classList.remove("ok"); }, 2200);
    }));

  // Invite to next: marks them for the next tryout, and takes them off this one if they have
  // not played a scored game in it. Pressed again, it takes the invite back.
  host.querySelectorAll("[data-invite]").forEach((b) =>
    b.addEventListener("click", async () => {
      const seat = Number(b.dataset.invite);
      const p = data.participants.find((x) => x.seat === seat);
      if (!p || b.disabled) return;
      const sessionId = data.sessionId;
      b.disabled = true;
      let res;
      // Who the card is of goes with the seat: the server refuses if someone else sits there
      // now (a seat's number is given again once its player has gone).
      let stale = false;
      try {
        res = await call("tryout.inviteNext", {
          sessionId, seat, invited: !p.invited, name: p.playerName, ...(p.rscId ? { rscId: p.rscId } : {}),
        });
      }
      catch (err) { res = { ok: false, reason: err.message }; stale = /no longer in this tryout/.test(err.message); }
      if (data?.sessionId !== sessionId) return;
      // This card is from before another device changed the session: shown as it is now.
      if (stale) { await load({ sessionId }); window.alert(res.reason); return; }
      // Taken off the session: the games were dealt again without them, so all of it is drawn
      // afresh. Otherwise only this button changes, and no card moves or loses what is being
      // typed in it.
      if (res.ok && res.removed) { await load({ sessionId }); return; }
      b.disabled = false;
      const now = data.participants.find((x) => x.seat === seat);
      if (!now) { await load({ sessionId }); return; }
      if (res.ok) { now.invited = Boolean(res.invited); paintInvite(b, now); return; }
      // Refused (they are DND, or the card is from before they left): why, on the button.
      b.textContent = res.reason ?? "couldn't invite";
      b.title = b.textContent;
      setTimeout(() => {
        const still = data?.sessionId === sessionId && data.participants.find((x) => x.seat === seat);
        if (still && b.isConnected) paintInvite(b, still);
      }, 2200);
    }));

  wirePick();

  host.querySelectorAll(".ty-v").forEach((b) =>
    b.addEventListener("click", async () => {
      const seat = Number(b.dataset.seat);
      const current = data.participants.find((p) => p.seat === seat)?.verdict;
      await call("tryout.setVerdict", {
        sessionId: data.sessionId, seat,
        verdict: current === b.dataset.verdict ? null : b.dataset.verdict,
      });
      await load({ sessionId: data.sessionId });
    }));

  host.querySelectorAll(".ty-note").forEach((el) =>
    el.addEventListener("change", () =>
      call("tryout.setNote", {
        sessionId: data.sessionId, seat: Number(el.dataset.seat), note: el.value,
      })));

  const q = host.querySelector("#ty-q");
  q?.addEventListener("input", async () => {
    // Typing a name is the other way to add someone: the longlist's list gives way to it.
    if (picking) closePick();
    const text = q.value.trim();
    if (text.length < 2) { searching = false; searchResults = []; repaintResults(); return; }
    const res = await call("tryout.search", { query: text });
    searching = true;
    searchResults = res.results ?? [];
    repaintResults();
  });

  // Enter adds whatever was typed, so a tryout guest who isn't in the pool still gets in.
  q?.addEventListener("keydown", async (e) => {
    if (e.key !== "Enter" || !q.value.trim()) return;
    await addPlayer(q.value.trim(), null);
  });

  // (The longlist's rows look the same but are not search results: see wirePick.)
  host.querySelectorAll(".ty-result:not([data-pick])").forEach((b) =>
    b.addEventListener("click", () => addPlayer(b.dataset.name, b.dataset.rsc)));
}

/** The Longlist button, and its list when that is open. */
function wirePick() {
  const button = host.querySelector("#ty-ll");
  button?.addEventListener("click", () => {
    if (picking) { closePick(); return; }
    picking = true;
    pickFilter = "";
    searching = false;
    searchResults = [];
    repaintPick();
    // Straight to the filter with a keyboard; on a phone that would cover the list with keys.
    if (!window.matchMedia("(max-width: 760px)").matches) host.querySelector(".ty-llq")?.focus();
  });
  button?.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && picking) { e.preventDefault(); closePick(); }
    else if (e.key === "ArrowDown" && picking) { e.preventDefault(); pickRowsNow()[0]?.focus(); }
  });
  const panel = host.querySelector("#ty-pick");
  if (!panel) return;
  wirePickPanel(panel);
  // Drawn again after an add: back to where the list was, on the row that took the added one's place.
  if (pickBack) {
    const rows = panel.querySelector(".ty-pickrows");
    if (rows) rows.scrollTop = pickBack.scroll;
    if (pickBack.index != null) {
      const list = pickRowsNow();
      list[Math.min(pickBack.index, list.length - 1)]?.focus({ preventScroll: true });
    }
    pickBack = null;
  }
}

function pickRowsNow() {
  return [...host.querySelectorAll("#ty-pick [data-pick]:not(:disabled)")];
}

/** One listener for the whole list, so its rows can be drawn again without wiring each. */
function wirePickPanel(panel) {
  panel.addEventListener("click", (e) => {
    const off = e.target.closest("[data-uninvite]");
    if (off) { uninvite(Number(off.dataset.uninvite), off); return; }
    const row = e.target.closest("[data-pick]");
    if (row && !row.disabled) pick(Number(row.dataset.pick), row);
  });
  panel.addEventListener("input", (e) => {
    if (!e.target.matches(".ty-llq")) return;
    pickFilter = e.target.value;
    // Only the rows: the box being typed in stays as it is.
    const rows = panel.querySelector(".ty-pickrows");
    if (rows) { rows.innerHTML = pickRows(); rows.scrollTop = 0; }
  });
  panel.addEventListener("keydown", (e) => {
    if (e.key === "Escape") { e.preventDefault(); closePick(); host.querySelector("#ty-ll")?.focus(); return; }
    if (e.key !== "ArrowDown" && e.key !== "ArrowUp") return;
    const list = pickRowsNow();
    if (!list.length) return;
    e.preventDefault();
    const here = document.activeElement?.closest?.(".ty-pickrow")?.querySelector("[data-pick]");
    const at = here ? list.indexOf(here) : -1;
    const next = e.key === "ArrowDown" ? at + 1 : at - 1;
    // Up from the first row goes back to the filter, if there is one.
    if (next < 0) (panel.querySelector(".ty-llq") ?? list[0]).focus();
    else list[Math.min(next, list.length - 1)].focus();
  });
}

function closePick() {
  picking = false;
  pickFilter = "";
  repaintPick();
}

/**
 * The Longlist button and its list, brought up to date where they are. Never the whole
 * section: opening the list, or filtering it, must not move a card or take a note box away.
 */
function repaintPick() {
  const add = host?.querySelector(".ty-add");
  if (!add) return;
  const n = addable().length;
  if (!n) picking = false;
  const button = add.querySelector("#ty-ll");
  if (button) {
    button.classList.toggle("on", picking);
    button.setAttribute("aria-expanded", picking ? "true" : "false");
    button.disabled = !n;
    button.title = pickTitle();
    const count = button.querySelector(".n");
    if (count) count.textContent = String(n);
  }
  const panel = add.querySelector("#ty-pick");
  if (!picking) { panel?.remove(); return; }
  // Open already, and with or without its filter box as before: only the rows change.
  if (panel && Boolean(panel.querySelector(".ty-llq")) === pickHasFilter()) {
    const rows = panel.querySelector(".ty-pickrows");
    const scroll = rows.scrollTop;
    rows.innerHTML = pickRows();
    rows.scrollTop = scroll;
    return;
  }
  add.querySelector(".ty-results")?.remove();
  const staged = document.createElement("div");
  staged.innerHTML = pickPanel();
  const fresh = staged.firstElementChild;
  add.appendChild(fresh);
  wirePickPanel(fresh);
}

/** One press on a row adds that player, the same way the search box does. */
async function pick(entryId, row) {
  const who = addable().find((r) => r.entryId === entryId);
  if (!who || pickBusy.has(entryId)) return;
  pickBusy.add(entryId);
  row.disabled = true;
  // Their row goes once they are added, so the row after it will stand at the same place.
  pickBack = {
    scroll: host.querySelector("#ty-pick .ty-pickrows")?.scrollTop ?? 0,
    index: document.activeElement === row ? [...host.querySelectorAll("#ty-pick [data-pick]")].indexOf(row) : null,
  };
  // A refusal is shown, and the list drawn as it is now, by addPlayer itself.
  try { await addPlayer(who.playerName, who.rscId); }
  finally { pickBusy.delete(entryId); }
}

/** The × on an invited row: takes the invite back, for someone whose card is no longer here. */
async function uninvite(entryId, button) {
  const who = addable().find((r) => r.entryId === entryId);
  if (!who) return;
  button.disabled = true;
  try { await call("tryout.uninvite", { name: who.playerName, ...(who.rscId ? { rscId: who.rscId } : {}) }); }
  catch { /* shown as it is now, below */ }
  // The list is read again and drawn where it is; the cards are left alone.
  await refreshTallies();
}

// Pressing anywhere else closes the list. Listened for once, not once a drawing.
if (typeof document !== "undefined") {
  document.addEventListener("click", (e) => {
    if (!host?.isConnected) return;
    if (choosing && !(e.target instanceof Element && e.target.closest(".ty-set"))) { choosing = false; repaintSet(); }
    if (!picking) return;
    if (e.target instanceof Element && e.target.closest(".ty-add")) return;
    closePick();
  });
}

/**
 * Re-reads the session and repaints only the derived parts — the win tallies and the round
 * dots. The score inputs and the note boxes keep their DOM, so whatever is half-typed in one
 * of them survives.
 */
async function refreshTallies({ force = false } = {}) {
  const drawn = lineup(round);
  const removable = cardsState();
  try {
    data = await call("tryout.get", { sessionId: data.sessionId });
  } catch {
    return;
  }

  // A score deals the games still to come again (the server balances teams by results). The
  // round on screen only changes when its score was cleared, or the tryout got shorter than it;
  // then the runner is drawn afresh. Otherwise only its round count, dots and last-game label.
  // (After a change made by hand in the runner itself, it is drawn again whatever has the cursor.)
  if (force || lineup(round) !== drawn || clampRound(round) !== round || runnerStale) redrawRunner(force);
  else refreshRunnerBits();

  // Whether a card has its ×, or which list it is in, can change too (a score cleared gives the
  // × back): the cards are drawn again then, unless a note is being written in one.
  const rosterNow = host.querySelector(".ty-roster");
  if (rosterNow && cardsState() !== removable && !rosterNow.contains(document.activeElement)) {
    const staged = document.createElement("div");
    staged.innerHTML = roster();
    rosterNow.replaceWith(staged.firstElementChild);
    wireRoster();
    return;
  }

  // Only the summary lines change; the textarea is left in place so a part-written note
  // is not thrown away by someone entering a score.
  data.participants.forEach((p) => {
    const card = cardOf(p.seat);
    paintRecord(card, p);
    const played = card?.querySelector(".ty-played");
    if (played) played.textContent = playedLabel(p.played);
    if (p.hasPlayed) card?.querySelector(".ty-x")?.remove();
    // What Invite to next would do changes once they have played; so does its tick, if the
    // invite was made or taken back somewhere else. (Not while it is showing a refusal.)
    const invite = card?.querySelector(".ty-inv");
    if (invite && !invite.disabled && /^Invite/.test(invite.textContent)) paintInvite(invite, p);
  });
  // The longlist's list, if open, shows who can be added now.
  repaintPick();
}

/** What decides how the cards are drawn, besides their records. */
function cardsState() {
  return JSON.stringify(data.participants.map((p) => [p.seat, p.hasPlayed, p.leftOut, p.alwaysIn, p.invited]));
}

// The runner is not drawn again while someone is in one of its score boxes (it would take
// the box away mid-typing): it is marked out of date, and drawn once they leave it.
let runnerStale = false;

function redrawRunner(force = false) {
  round = clampRound(round);
  remember();
  const runnerNow = host.querySelector(".ty-runner");
  if (!runnerNow) return;
  // Never under a score being typed, even when asked to: the box would go with what is in it.
  if (runnerNow.contains(document.activeElement) && !(force && !document.activeElement.matches(".ty-in"))) {
    refreshRunnerBits();
    if (!runnerStale) {
      runnerStale = true;
      runnerNow.addEventListener("focusout", () => setTimeout(() => {
        if (runnerStale && !host.querySelector(".ty-runner")?.contains(document.activeElement)) redrawRunner();
      }, 0));
    }
    return;
  }
  runnerStale = false;
  const staged = document.createElement("div");
  staged.innerHTML = runner();
  runnerNow.replaceWith(staged.firstElementChild);
  wireRunner();
}

/** The runner's round count, last-game label and round dots, brought up to date in place. */
function refreshRunnerBits() {
  const runnerNow = host.querySelector(".ty-runner");
  if (!runnerNow) return;
  const max = rounds();
  const of = runnerNow.querySelector(".ty-rhead h2 .ty-of");
  if (of) of.textContent = ` of ${max}`;
  const next = runnerNow.querySelector("#ty-next");
  if (next) next.disabled = round >= max;
  // With a score in the round its games stand, so there is nothing to deal again.
  if (thisRound().some((x) => x.played)) runnerNow.querySelectorAll(".ty-again").forEach((b) => b.remove());
  const tag = runnerNow.querySelector(".ty-final");
  if (data.finalRound === round && !tag) runnerNow.querySelector(".ty-rhead h2")?.insertAdjacentHTML("afterend", FINAL_TAG);
  else if (data.finalRound !== round) tag?.remove();
  const row = runnerNow.querySelector(".ty-dots");
  if (row) {
    row.innerHTML = dots();
    row.querySelectorAll(".ty-dot").forEach((b) =>
      b.addEventListener("click", () => { round = Number(b.dataset.round); editing = null; render(); }));
  }
}

async function addPlayer(name, rscId) {
  const sessionId = data.sessionId;
  try { await call("tryout.addPlayer", { sessionId, name, ...(rscId ? { rscId } : {}) }); }
  catch (err) {
    // Refused: they are in this tryout already, added from another device since this page
    // was drawn. The session is shown as it is now, and why is said.
    if (data?.sessionId === sessionId) await load({ sessionId });
    window.alert(err.message);
    return false;
  }
  searching = false;
  searchResults = [];
  await load({ sessionId: data.sessionId });
  return true;
}

/**
 * Only the dropdown repaints while typing. Re-rendering the section would replace the input
 * and lose the caret, which is how a search box ends up reversing what you type.
 */
function repaintResults() {
  const add = host.querySelector(".ty-add");
  if (!add) return;
  add.querySelector(".ty-results")?.remove();
  const staged = document.createElement("div");
  staged.innerHTML = searchPanel();
  const panel = staged.firstElementChild;
  if (!panel) return;
  add.appendChild(panel);
  panel.querySelectorAll(".ty-result").forEach((b) =>
    b.addEventListener("click", () => addPlayer(b.dataset.name, b.dataset.rsc)));
}
