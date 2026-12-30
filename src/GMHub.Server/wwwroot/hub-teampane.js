// The server's own copy of the hub's Team Builder pane (served in place of scripts/teampane.js;
// the desktop hub's code is left as it is). One thing differs: the scouting line on a player's
// row. The hub names five fixed categories there; here the scouting criteria are the GM's to
// choose (Settings > Scouting), so their names come with the shortlist (data.criteria), in the
// order of each player's scores, and are escaped as the typed text they are. Everything else
// is the hub's, unchanged. (And the open team is read again when the GM changes the criteria.)
//
// For an elevated scout (see hub-access.js) there is one more difference. While the "Off
// season" box is checked they are sent no MMR, keeper round or cap, so a row has no figure
// for them and the header has no used-over-cap sum, with nothing standing in its place. In
// season they are shown what an AGM is.
import { call, on } from "./bridge.js";
import { ELEVATED, hidesMmr } from "./web-access.js";
import { whenQuiet } from "./web-drafts.js";
import { fmt, escapeHtml, capState, refreshRailCounts, PLANNED_SLOTS } from "./roster.js";
import { openScouting } from "./scouting.js";

let host = null;
let tierId = null;
let signedTier = null;   // the live signed roster for this tier, for the seed action
let sbvSeason = null;
let data = null;         // { tierName, cap, entries, ... }

export async function renderTeamPane(hostEl, id, tier, season) {
  const switchingTeam = tierId !== id;
  host = hostEl;
  tierId = id;
  signedTier = tier;
  sbvSeason = season;
  await refresh();
  // Switching teams should start at the top rather than inheriting the previous
  // team's scroll position.
  if (switchingTeam) host.scrollTop = 0;
}

async function refresh() {
  try {
    data = await call("shortlist.get", { tierId });
  } catch (err) {
    host.innerHTML = `<p class="hint error">could not load this team — ${escapeHtml(err.message)}</p>`;
    return;
  }
  render();
}

// The season is per player: whoever is missing from the newest season falls back to the
// last season they appear in, so the label has to travel with the value.
function seasonTag(entry) {
  const s = entry?.sbvSeason ?? sbvSeason;
  if (!s) return "";
  const stale = sbvSeason && s !== sbvSeason;
  return ` <span class="sn${stale ? " stale" : ""}"${
    stale ? ` title="No ${escapeHtml(sbvSeason)} data — this is their most recent season"` : ""
  }>(${escapeHtml(s)})</span>`;
}

/**
 * Keeping a player costs a pick from their own keeper round — so the question isn't just
 * "do I hold one", it's whether the picks I hold cover everyone I'm planning to keep at
 * that round. Demand is counted from the ROSTER only: those are the players you've actually
 * committed to keeping.
 */
function keeperDemand() {
  const demand = new Map();
  for (const e of data.entries) {
    if (!e.rosterSlot || !e.keeperRound) continue;
    const r = Number(e.keeperRound);
    demand.set(r, (demand.get(r) ?? 0) + 1);
  }
  return demand;
}

function keeperChip(entry) {
  if (!entry.keeperRound) return `<span class="pl-keep none">—</span>`;

  const round = Number(entry.keeperRound);
  const supply = Number((data.ownedRoundCounts ?? {})[String(round)] ?? 0);
  const demand = keeperDemand().get(round) ?? 0;

  let state, title;
  if (supply === 0) {
    state = "missing";
    title = `No round ${round} pick in this tier — you'd need one to keep ${entry.playerName}`;
  } else if (demand > supply) {
    state = "contested";
    // Picks trade, so this is a shopping-list item rather than a verdict.
    title = `${demand} round ${round} keepers planned but you hold ${supply} round ${round} pick${supply === 1 ? "" : "s"} — trade for ${demand - supply} more, or drop one`;
  } else {
    state = "have";
    title = `You hold ${supply} round ${round} pick${supply === 1 ? "" : "s"} in this tier — ${entry.playerName} can be kept`;
  }

  return `<span class="pl-keep ${state}" title="${escapeHtml(title)}">R${round}</span>`;
}

/**
 * The franchise's pick holdings for this tier, after trades — the Draft Board's "Pick Owner"
 * column is post-trade, which is why a tier can show more than one pick in the same round.
 * Rounds where planned keepers outnumber picks are flagged as things to trade for.
 */
function picksLine() {
  const counts = data.ownedRoundCounts ?? {};
  const rounds = Object.keys(counts).map(Number).sort((a, b) => a - b);
  const demand = keeperDemand();
  const shortfalls = [...demand.entries()]
    .map(([round, want]) => ({ round, short: want - Number(counts[String(round)] ?? 0) }))
    .filter((x) => x.short > 0)
    .sort((a, b) => a.round - b.round);

  const chips = rounds.length
    ? rounds.map((r) => {
        const have = Number(counts[String(r)]);
        const want = demand.get(r) ?? 0;
        const short = want > have;
        return `<span class="pk-chip ${short ? "short" : ""}" title="${
          escapeHtml(`${have} round ${r} pick${have === 1 ? "" : "s"}${want ? ` · ${want} keeper${want === 1 ? "" : "s"} planned` : ""}`)
        }">R${r}${have > 1 ? `<i>×${have}</i>` : ""}</span>`;
      }).join("")
    : `<span class="pk-none">no picks held in this tier</span>`;

  const need = shortfalls.length
    ? `<span class="pk-need">need ${shortfalls.map((s) => `${s.short}× R${s.round}`).join(", ")}</span>`
    : "";

  return `
    <section class="picks-line">
      <span class="pk-label">Picks</span>
      ${chips}
      ${need}
    </section>`;
}

function playerFacts(entry) {
  const sbv = entry.sbv === null || entry.sbv === undefined
    ? `<span class="pl-sbv none">no SBV</span>`
    : `<span class="pl-sbv">SBV ${fmt(entry.sbv, 1)}${seasonTag(entry)}</span>`;
  const prior = entry.priorTier
    ? `<span class="pl-prior">was ${escapeHtml(entry.priorTier)}${seasonTag(entry)}</span>`
    : `<span class="pl-prior none">—</span>`;

  const keeper = keeperChip(entry);

  // Only a player matched to the pool can open a scouting card — without an rsc_id there is
  // no history to show, so the name stays plain text rather than a button that does nothing.
  const name = entry.rscId
    ? `<button class="pl-name scout" data-scout="${escapeHtml(entry.rscId)}"
         title="Scouting card">${escapeHtml(entry.playerName)}</button>`
    : `<span class="pl-name">${escapeHtml(entry.playerName)}</span>`;

  return `
    ${name}
    <span class="pl-tier">${escapeHtml(entry.tier ?? (ELEVATED ? "no tier" : "unrostered"))}</span>
    ${hidesMmr() ? "" : `<span class="pl-mmr">${fmt(entry.currentMmr)}</span>
    ${keeper}`}
    ${sbv}
    ${prior}
    <span class="pl-status">${escapeHtml(entry.contractStatus ?? entry.franchiseName ?? "unsigned")}</span>`;
}

const DESIGNATION_LABEL = { draft: "Draft", sign: "Sign", dnd: "DND" };

/**
 * What the longlist holds on this player, shown on their row: the round you'd take them at,
 * the overall and category scores, and each scout's note. It is read-only here — the
 * longlist is where it is decided — and absent entirely for someone who was never on it or
 * has nothing filled in, so an unscouted row stays as compact as it was.
 */
function scouting(entry) {
  const s = data.scouting?.[entry.entryId];
  if (!s) return "";
  const criteria = data.criteria ?? [];
  const scored = criteria.length > 0 && s.scores.some((v) => v != null);
  if (!scored && !s.targetRound && !s.designation && !s.priority && !s.notes.length) return "";

  return `
    <div class="pl-scout">
      <div class="pl-scline">
        ${s.targetRound ? `<span class="pl-take r${s.targetRound}" title="The earliest round you'd spend on them">take at R${s.targetRound}</span>` : ""}
        ${s.priority ? `<span class="pl-des v-priority">Priority</span>` : ""}
        ${s.designation ? `<span class="pl-des v-${s.designation}">${DESIGNATION_LABEL[s.designation] ?? escapeHtml(s.designation)}</span>` : ""}
        ${scored ? `
          <span class="pl-ovr" title="Overall — the average of the scores, from ${s.scoutCount} scout${s.scoutCount === 1 ? "" : "s"}"><b>${fmt(s.overall, 1)}</b> overall</span>
          ${criteria.map((c, i) =>
            `<span class="pl-sub" title="${escapeHtml(c.label)}">${escapeHtml(c.short)} <b>${s.scores[i] == null ? "–" : fmt(s.scores[i], 1)}</b></span>`).join("")}` : ""}
      </div>
      ${s.notes.map((n) => `<p class="pl-scnote"><b>${escapeHtml(n.scout)}</b> · ${escapeHtml(n.note)}</p>`).join("")}
    </div>`;
}

// A filled roster slot.
function rosterFilled(entry, slot) {
  return `
    <li class="pl-row rostered" data-entry="${entry.entryId}">
      <span class="pl-slot">${slot}</span>
      <div class="pl-body">
        <div class="pl-line">${playerFacts(entry)}</div>
        ${scouting(entry)}
        <textarea class="pl-notes" rows="1" placeholder="notes…" data-entry="${entry.entryId}">${escapeHtml(entry.notes ?? "")}</textarea>
      </div>
      <div class="pl-ctl">
        <button data-act="unplace" data-entry="${entry.entryId}" title="Back to shortlist">↓ shortlist</button>
      </div>
    </li>`;
}

// A deliberately empty slot — this is a statement, not missing data.
function rosterEmpty(slot) {
  return `
    <li class="pl-row undecided" data-slot="${slot}">
      <span class="pl-slot">${slot}</span>
      <div class="pl-body"><div class="pl-line">
        <span class="pl-name">undecided</span>
        <span class="pl-hintline">promote someone from the shortlist, or leave it open</span>
      </div></div>
    </li>`;
}

// A shortlist row. Everyone stays here, including players already in the roster — the
// shortlist is the full candidate list, and roster placement is a state on top of it.
function shortlistRow(entry, rank, total, rosterFull) {
  const inRoster = !!entry.rosterSlot;
  const action = inRoster
    ? `<button class="placed" data-act="unplace" data-entry="${entry.entryId}"
               title="Remove from roster slot ${entry.rosterSlot} (stays on the shortlist)">in roster ${entry.rosterSlot} ×</button>`
    : `<button class="promote" data-act="place" data-entry="${entry.entryId}"
               title="${rosterFull ? "Roster is full — free a slot first" : "Add to roster"}"
               ${rosterFull ? "disabled" : ""}>↑ roster</button>`;

  return `
    <li class="pl-row cand ${inRoster ? "is-rostered" : ""}" data-entry="${entry.entryId}">
      <span class="pl-rank">${rank}</span>
      <div class="pl-body">
        <div class="pl-line">${playerFacts(entry)}</div>
        ${scouting(entry)}
        <textarea class="pl-notes" rows="1" placeholder="notes…" data-entry="${entry.entryId}">${escapeHtml(entry.notes ?? "")}</textarea>
      </div>
      <div class="pl-ctl">
        ${action}
        <button data-act="top" data-entry="${entry.entryId}" title="Move to top" ${rank === 1 ? "disabled" : ""}>⤒</button>
        <button data-act="up" data-entry="${entry.entryId}" title="Move up" ${rank === 1 ? "disabled" : ""}>↑</button>
        <button data-act="down" data-entry="${entry.entryId}" title="Move down" ${rank === total ? "disabled" : ""}>↓</button>
        <button data-act="remove" data-entry="${entry.entryId}" title="Remove from shortlist entirely">×</button>
      </div>
    </li>`;
}

/**
 * A player waiting to be positioned. The control is a rank picker rather than the up/down
 * arrows the ranked list uses: nudging from the bottom of a long list is a lot of clicks, and
 * the decision being made here is "where does this person belong", not "one place better".
 */
function unplacedRow(entry, rankedCount) {
  const slots = rankedCount + 1;
  const last = slots;   // one past the current bottom of the ranked list

  // The dropdown opens on a placeholder rather than on "1", so that choosing any number is a
  // real change. Without it the first option was already selected, and a select whose value
  // never changes fires no change event — so with nothing yet ranked, where "1" is the only
  // option, a player could not be placed at all.
  const positions = [`<option value="" selected>…</option>`]
    .concat(Array.from({ length: slots }, (_, i) => `<option value="${i + 1}">${i + 1}</option>`))
    .join("");

  return `
    <li class="pl-row cand unplaced-row" data-entry="${entry.entryId}">
      <span class="pl-rank none">–</span>
      <div class="pl-body">
        <div class="pl-line">${playerFacts(entry)}</div>
        ${scouting(entry)}
        <textarea class="pl-notes" rows="1" placeholder="notes…" data-entry="${entry.entryId}">${escapeHtml(entry.notes ?? "")}</textarea>
      </div>
      <div class="pl-ctl place-ctl">
        <button class="promote" data-act="place-last" data-entry="${entry.entryId}" data-rank="${last}"
                title="Put on the shortlist at ${last}${rankedCount ? " (the bottom)" : ""}">↑ place</button>
        <label class="place-lbl">at
          <select class="place-at" data-entry="${entry.entryId}">${positions}</select>
        </label>
        <button data-act="remove" data-entry="${entry.entryId}" title="Remove from shortlist entirely">×</button>
      </div>
    </li>`;
}

function render() {
  const entries = data.entries;
  const rostered = entries.filter((e) => e.rosterSlot);
  // Everyone stays on the shortlist; being in the roster is a state, not a removal.
  // The split is between players given a deliberate position and those still queued: an
  // unplaced entry appended to the bottom of a ranked list is indistinguishable from one
  // judged to be worst, which is exactly the distinction the queue exists to keep.
  const ranked = entries.filter((e) => e.placed);
  const unplaced = entries.filter((e) => !e.placed);
  const candidates = entries;
  const bySlot = new Map(rostered.map((e) => [Number(e.rosterSlot), e]));

  // Only players actually placed in the roster count against the cap.
  const plannedMmr = rostered.reduce((s, e) => s + (e.currentMmr ?? 0), 0);
  const cap = data.cap ?? 0;
  const left = cap - plannedMmr;
  const state = capState(cap, plannedMmr);
  const rosterFull = rostered.length >= PLANNED_SLOTS;
  const openSlots = PLANNED_SLOTS - rostered.length;

  const signedCount = signedTier?.roster.length ?? 0;
  const canSeed = entries.length === 0 && signedCount > 0;

  host.innerHTML = `
    <header class="pane-head">
      <div class="ph-who">
        <h2>${escapeHtml(data.tierName)}</h2>
        <span class="ph-team">${escapeHtml(signedTier?.teamName ?? "")}</span>
      </div>
      ${hidesMmr() ? "" : `<div class="ph-cap ${state}">
        <span class="pc-used">${fmt(plannedMmr)}</span><span class="pc-sl">/</span><span class="pc-cap">${cap ? fmt(cap) : "—"}</span>
        ${cap ? `<span class="pc-left ${state}">${left < 0 ? `${fmt(-left)} over` : state === "full" ? "at cap" : `${fmt(left)} left`}</span>` : ""}
      </div>`}
    </header>

    ${picksLine()}

    <section class="plan">
      <h3 class="sec-h">Plan <span class="sec-n">what you're trying to do with this team</span></h3>
      <textarea id="plan-notes" rows="3"
        placeholder="${hidesMmr() ? "e.g. keep Andrew, let Czelco go, look for a third who plays back…" : "e.g. keep Andrew (R1), let Czelco go, chase a 1400+ from Rival with the 1430 of room…"}">${escapeHtml(data.plan ?? "")}</textarea>
    </section>

    <div class="pane-search">
      <input id="pl-search" type="text" autocomplete="off"
             placeholder="Search players to add to the shortlist…" />
      <div id="pl-results" class="pl-results"></div>
    </div>
    <div class="pane-flash" id="pane-flash"></div>

    <section class="squad">
      <h3 class="sec-h">Roster
        <span class="sec-n">${rostered.length} of ${PLANNED_SLOTS} placed${openSlots ? ` · ${openSlots} still open` : ""}</span>
      </h3>
      ${canSeed
        ? `<p class="seed">Empty roster.
             <button id="seed-btn">Start from the ${signedCount} signed player${signedCount === 1 ? "" : "s"}</button></p>`
        : ""}
      <ol class="pl-list roster-list">
        ${Array.from({ length: PLANNED_SLOTS }, (_, i) => {
          const slot = i + 1;
          const entry = bySlot.get(slot);
          return entry ? rosterFilled(entry, slot) : rosterEmpty(slot);
        }).join("")}
      </ol>
    </section>

    <section class="depth">
      <h3 class="sec-h">Shortlist
        <span class="sec-n">${ranked.length
          ? `${ranked.length} ranked${rostered.length ? ` · ${rostered.length} in the roster` : ""}`
          : "players you're considering"}</span>
      </h3>
      ${ranked.length === 0
        ? `<p class="hint quiet">Nothing ranked yet.${unplaced.length ? " Place someone from below." : " Search above to add candidates."}</p>`
        : `<ol class="pl-list cand-list">${ranked.map((e, i) =>
             shortlistRow(e, i + 1, ranked.length, rosterFull)).join("")}</ol>`}
    </section>

    ${unplaced.length ? `
    <section class="depth unplaced">
      <h3 class="sec-h">Not placed
        <span class="sec-n">${unplaced.length} still to go through — give each one a position so you know you've seen everyone</span>
      </h3>
      <ol class="pl-list cand-list">${unplaced.map((e) =>
        unplacedRow(e, ranked.length)).join("")}</ol>
    </section>` : ""}`;

  wire();
}

function flash(message) {
  const el = host.querySelector("#pane-flash");
  el.textContent = message;
  el.classList.add("show");
  clearTimeout(flash._t);
  flash._t = setTimeout(() => el.classList.remove("show"), 2600);
}

function wire() {
  // A name opens the scouting card: tryout notes, the round you'd spend, playstyle and season
  // history in one place, at the moment the roster decision is being made.
  host.querySelectorAll("[data-scout]").forEach((b) =>
    b.addEventListener("click", () => openScouting(b.dataset.scout)));

  // Plan saves on blur — one write per edit rather than per keystroke.
  const plan = host.querySelector("#plan-notes");
  plan.addEventListener("blur", async () => {
    if ((data.plan ?? "") === plan.value) return;
    await call("plan.set", { tierId, notes: plan.value });
    data.plan = plan.value;
  });

  const seed = host.querySelector("#seed-btn");
  if (seed) {
    seed.addEventListener("click", async () => {
      seed.disabled = true;
      // Signed players come back MMR-descending, which is a sensible starting order.
      for (const p of signedTier.roster) {
        await call("shortlist.add", { tierId, rscId: p.rscId, playerName: p.name });
      }
      await afterChange();
    });
  }

  host.querySelectorAll(".pl-ctl button").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const entryId = Number(btn.dataset.entry);
      const act = btn.dataset.act;

      if (act === "place") {
        const res = await call("roster.place", { entryId });
        if (!res.ok) { flash("No free roster slot — send someone back to the shortlist first"); return; }
      }
      if (act === "unplace") await call("roster.unplace", { entryId });
      if (act === "remove") await call("shortlist.remove", { entryId });

      // Straight onto the bottom of the shortlist. The dropdown beside it is for putting
      // someone at a particular position; this is the common case of "yes, keep them, in the
      // order I'm working through these".
      if (act === "place-last")
        await call("shortlist.place", { entryId, rank: Number(btn.dataset.rank) });

      // Reorder is relative to the whole ranked list, so use the absolute index there
      // rather than the candidate-only position shown in the UI.
      if (act === "top" || act === "up" || act === "down") {
        const index = data.entries.findIndex((e) => e.entryId === entryId);
        const newRank = act === "top" ? 1 : act === "up" ? index : index + 2;
        await call("shortlist.reorder", { entryId, newRank });
      }

      await afterChange();
    });
  });

  // Choosing a position is the whole action — no separate confirm, because picking a rank
  // and then having to press something else is the step people forget.
  host.querySelectorAll(".place-at").forEach((sel) => {
    sel.addEventListener("change", async () => {
      if (!sel.value) return;   // back on the placeholder — nothing chosen
      await call("shortlist.place", {
        entryId: Number(sel.dataset.entry), rank: Number(sel.value),
      });
      await afterChange();
    });
  });

  host.querySelectorAll(".pl-notes").forEach((box) => {
    box.addEventListener("blur", async () => {
      const entryId = Number(box.dataset.entry);
      const entry = data.entries.find((e) => e.entryId === entryId);
      if (entry && (entry.notes ?? "") === box.value) return;
      await call("shortlist.setNotes", { entryId, notes: box.value });
      if (entry) entry.notes = box.value;
    });
  });

  const search = host.querySelector("#pl-search");
  const results = host.querySelector("#pl-results");
  let seq = 0;

  const clearSearch = () => {
    search.value = "";
    results.innerHTML = "";
    results.classList.remove("open");
  };

  search.addEventListener("input", async () => {
    const q = search.value.trim();
    const mine = ++seq;
    if (q.length < 2) { results.innerHTML = ""; results.classList.remove("open"); return; }

    const { results: found } = await call("shortlist.search", { query: q, tierId });
    if (mine !== seq) return; // a newer keystroke already answered

    if (found.length === 0) {
      const onList = data.entries.some((e) => e.playerName.toLowerCase().includes(q.toLowerCase()));
      results.innerHTML = onList
        ? `<div class="pl-none">already on this shortlist</div>`
        : `<div class="pl-none">no match for “${escapeHtml(q)}” — press Enter to add as a free-text target</div>`;
      results.classList.add("open");
      return;
    }

    results.innerHTML =
      `<div class="pl-legend">
         <span class="h-name">player</span><span class="h-tier">tier</span>
         ${hidesMmr() ? "" : `<span class="h-mmr">mmr</span>`}<span class="h-sbv">sbv${sbvSeason ? ` ${escapeHtml(sbvSeason)}` : ""}</span>
         <span class="h-where">franchise</span>
       </div>` +
      found.map((p) => `
        <button class="pl-hit" data-rsc="${escapeHtml(p.rscId)}" data-name="${escapeHtml(p.playerName)}">
          <span class="h-name">${escapeHtml(p.playerName)}</span>
          <span class="h-tier">${escapeHtml(p.tier ?? "—")}</span>
          ${hidesMmr() ? "" : `<span class="h-mmr">${fmt(p.currentMmr)}</span>`}
          <span class="h-sbv">${fmt(p.sbv, 1)}</span>
          <span class="h-where">${escapeHtml(p.franchiseName ?? p.contractStatus ?? "Free Agent")}</span>
        </button>`).join("");
    results.classList.add("open");

    results.querySelectorAll(".pl-hit").forEach((hit) => {
      hit.addEventListener("click", async () => {
        const res = await call("shortlist.add", {
          tierId, rscId: hit.dataset.rsc, playerName: hit.dataset.name
        });
        clearSearch();
        if (!res.added) { flash(`${res.playerName} is already on this shortlist`); return; }
        await afterChange();
      });
    });
  });

  search.addEventListener("keydown", async (e) => {
    if (e.key !== "Enter") return;
    const name = search.value.trim();
    if (!name) return;
    const res = await call("shortlist.add", { tierId, playerName: name });
    clearSearch();
    if (!res.added) { flash(`${res.playerName} is already on this shortlist`); return; }
    await afterChange();
  });
}

async function afterChange() {
  await refresh();
  await refreshRailCounts();
}

// The GM changed the scouting criteria while this team is on screen: its scouting lines are
// read again, so they name the criteria in use now. (The word waits while someone is typing.)
setTimeout(() => on("criteria.saved", () => {
  const shown = document.getElementById("view-roster")?.classList.contains("active");
  if (host?.isConnected && tierId != null && shown && !window.matchMedia("(max-width: 760px)").matches) refresh();
}), 0);

// An elevated scout is told that a note was saved somewhere, and not which or what it says
// (it may be another tier's). So the open team is read again, once nobody here is typing.
if (ELEVATED) setTimeout(() => on("note.saved", ({ key } = {}) => {
  if (key !== undefined) return;
  whenQuiet("teampane", () => {
    const shown = document.getElementById("view-roster")?.classList.contains("active");
    if (host?.isConnected && tierId != null && shown && !window.matchMedia("(max-width: 760px)").matches) refresh();
  });
}), 0);
