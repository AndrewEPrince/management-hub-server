import { call } from "./bridge.js";
import { fmt, escapeHtml } from "./roster.js";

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
 * App-local throughout. A tryout is the GM's own scouting log, so no sync ever touches it.
 */

let host = null;
let data = null;
let round = 1;
let searchResults = [];
let searching = false;

export async function loadTryoutView() {
  host = document.getElementById("tryout-content");
  if (!host) return;
  await load({ sessionId: data?.sessionId });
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
  round = clampRound(round);
  render();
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
  return JSON.stringify((data.rotations ?? []).filter((r) => r.rotationNumber === n).map((r) => [r.lobby, r.blue, r.orange]));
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
  const benched = (data.bench?.[round] ?? []).map(seatName);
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

function lobbyCard(r) {
  // An always-in player is marked in the lineup, so who is beside them is plain to see.
  const person = (seat) => `<div class="ty-p${isAlways(seat) ? " a" : ""}"${isAlways(seat) ? ` title="Always in"` : ""}>${escapeHtml(seatName(seat))}</div>`;
  return `
    <div class="ty-lobby">
      ${(data.rotations.filter((x) => x.rotationNumber === round).length > 1)
        ? `<div class="ty-lname">Lobby ${r.lobby}</div>` : ""}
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
    </div>`;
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
        <div class="ty-add">
          <input type="text" id="ty-q" class="ty-qin" placeholder="add a player…"
                 autocomplete="off" spellcheck="false" />
          ${searchPanel()}
        </div>
      </div>

      ${everyone.length === 0
        ? `<p class="hint quiet">Nobody yet. Search above — a name that matches the pool brings its
           MMR and keeper round with it.</p>`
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
    <div class="ty-card out">
      <div class="ty-ctop">
        <span class="ty-nm">${escapeHtml(p.playerName)}</span>
        <span class="ty-sp"></span>
        <span class="ty-w">${p.wins}<span class="ty-l">–${p.losses}</span></span>
        ${p.hasPlayed ? "" : `<button class="ty-x" data-remove="${p.seat}" title="Remove from the session">×</button>`}
      </div>
      <div class="ty-meta">${p.alwaysIn ? "always in once back" : "left out"}<span class="ty-played">${playedLabel(p.played)}</span></div>
      ${playButtons(p)}
    </div>`;
}

function searchPanel() {
  if (!searching || !searchResults.length) return "";
  return `<div class="ty-results">
    ${searchResults.map((r) => `
      <button class="ty-result" data-rsc="${escapeHtml(r.rscId)}" data-name="${escapeHtml(r.playerName)}">
        <span class="nm">${escapeHtml(r.playerName)}</span>
        <span class="mm">${fmt(r.mmr, 0)}</span>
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

function playedLabel(played) {
  return played ? ` · ${played} rotation${played === 1 ? "" : "s"}` : "";
}

function card(p) {
  const linked = p.mmr != null || p.poolTier;
  return `
    <div class="ty-card">
      <div class="ty-ctop">
        <span class="ty-nm">${escapeHtml(p.playerName)}</span>
        ${linked ? `<span class="ty-mm">${fmt(p.mmr, 0)}</span>` : `<span class="ty-unl" title="No pool match — MMR and keeper round unknown">unlinked</span>`}
        <span class="ty-sp"></span>
        <span class="ty-w">${p.wins}<span class="ty-l">–${p.losses}</span></span>
        ${p.hasPlayed ? "" : `<button class="ty-x" data-remove="${p.seat}" title="Remove from the session">×</button>`}
      </div>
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
        ${cardStyle.list === "longlist"
          ? `<button class="ty-sl" data-longlist="${p.seat}"
                title="Add to the longlist in Player Scouting">+ longlist</button>`
          : `<button class="ty-sl" data-shortlist="${p.seat}"
                title="Add to the shortlist — lands in Not placed for you to rank">+ shortlist</button>`}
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
      <textarea class="ty-note" data-seat="${p.seat}" rows="2"
                placeholder="notes…">${escapeHtml(p.note ?? "")}</textarea>
    </div>`;
}

// ---- wiring ----

function wire() {
  host.querySelectorAll(".ty-sess").forEach((b) =>
    b.addEventListener("click", () => {
      round = 1;
      renaming = false;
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
  runnerNow.querySelector("#ty-prev")?.addEventListener("click", () => { round = clampRound(round - 1); render(); });
  runnerNow.querySelector("#ty-next")?.addEventListener("click", () => { round = clampRound(round + 1); render(); });

  runnerNow.querySelectorAll(".ty-dot").forEach((b) =>
    b.addEventListener("click", () => { round = Number(b.dataset.round); render(); }));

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

  host.querySelectorAll(".ty-sl").forEach((b) =>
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
      b.textContent = !res.ok ? (res.reason ?? "couldn't add") : res.added ? "added to longlist" : "already on it";
      b.classList.toggle("ok", Boolean(res.ok && res.added));
      setTimeout(() => { b.textContent = "+ longlist"; b.classList.remove("ok"); }, 2200);
    }));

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

  host.querySelectorAll(".ty-result").forEach((b) =>
    b.addEventListener("click", () => addPlayer(b.dataset.name, b.dataset.rsc)));
}

/**
 * Re-reads the session and repaints only the derived parts — the win tallies and the round
 * dots. The score inputs and the note boxes keep their DOM, so whatever is half-typed in one
 * of them survives.
 */
async function refreshTallies() {
  const shown = lineup(round);
  const removable = cardsState();
  try {
    data = await call("tryout.get", { sessionId: data.sessionId });
  } catch {
    return;
  }

  // A score deals the games still to come again (the server balances teams by results). The
  // round on screen only changes when its score was cleared, or the tryout got shorter than it;
  // then the runner is drawn afresh. Otherwise only its round count, dots and last-game label.
  if (lineup(round) !== shown || clampRound(round) !== round || runnerStale) redrawRunner();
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
    const card = host.querySelector(`.ty-leave[data-leftout="${p.seat}"]`)?.closest(".ty-card");
    const w = card?.querySelector(".ty-w");
    if (w) w.innerHTML = `${p.wins}<span class="ty-l">–${p.losses}</span>`;
    const played = card?.querySelector(".ty-played");
    if (played) played.textContent = playedLabel(p.played);
    if (p.hasPlayed) card?.querySelector(".ty-x")?.remove();
  });
}

/** What decides how the cards are drawn, besides their records. */
function cardsState() {
  return JSON.stringify(data.participants.map((p) => [p.seat, p.hasPlayed, p.leftOut, p.alwaysIn]));
}

// The runner is not drawn again while someone is in one of its score boxes (it would take
// the box away mid-typing): it is marked out of date, and drawn once they leave it.
let runnerStale = false;

function redrawRunner() {
  round = clampRound(round);
  const runnerNow = host.querySelector(".ty-runner");
  if (!runnerNow) return;
  if (runnerNow.contains(document.activeElement)) {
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
  const tag = runnerNow.querySelector(".ty-final");
  if (data.finalRound === round && !tag) runnerNow.querySelector(".ty-rhead h2")?.insertAdjacentHTML("afterend", FINAL_TAG);
  else if (data.finalRound !== round) tag?.remove();
  const row = runnerNow.querySelector(".ty-dots");
  if (row) {
    row.innerHTML = dots();
    row.querySelectorAll(".ty-dot").forEach((b) =>
      b.addEventListener("click", () => { round = Number(b.dataset.round); render(); }));
  }
}

async function addPlayer(name, rscId) {
  await call("tryout.addPlayer", {
    sessionId: data.sessionId, name, ...(rscId ? { rscId } : {}),
  });
  searching = false;
  searchResults = [];
  await load({ sessionId: data.sessionId });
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
