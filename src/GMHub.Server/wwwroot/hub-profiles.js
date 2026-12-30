// Choosing what a player's profile shows — a browser-version addition to the hub.
//
// In Settings > Player profiles, each of the profile's four sections can be switched off,
// and inside a section each stat can be switched on or off. Beside that: filling in the
// seasons a player missed, whether the Discord ID and its copy button show, and a Tracker
// Network link. A real player's profile, drawn by the hub's own code, is the preview.
//
// The layout is each person's own, kept on the server. Tracker links come from RSC's tracker
// links sheet, which the server reads; a link the GM or an AGM adds is the franchise's and is
// there for all of them.
//
// The profile itself is the hub's (players.js). This file only tells it what to show,
// through the functions it exports for that.

let hub = null;       // the hub's players module, once loaded
let bridge = null;    // the hub's bridge, for asking the server for a profile
let block = null;     // the Settings section to draw into, once it exists
let prefs = { off: [], stats: {}, order: {}, bold: {}, fillSeasons: false, discord: true, tracker: false };
let lastStat = null;   // the stat button last clicked, to tell a double-click from two clicks
let fillTo = null;    // the league's current season number
let sample = null;    // a real profile to preview with; "none" when there is nobody to show
let expiring = new Map();   // player id -> their expiring contract, in the off season
let sampleWanted = false, sampleAsked = false;
let said = "", bad = false;

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const json = (url) => fetch(url).then((r) => (r.ok ? r.json() : null)).catch(() => null);
const send = (url, body) => fetch(url, {
  method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(body),
});

// ---- loading, applying, saving ----

async function start() {
  // Fetched here rather than imported at the top: this file is loaded as part of the hub's
  // bridge, before the hub's own screens exist.
  const [playersModule, bridgeModule, saved, ending] = await Promise.all([
    import("./players.js"), import("./bridge.js"), json("/api/prefs/player-profile"), json("/api/expiring-contracts"),
  ]);
  hub = playersModule;
  bridge = bridgeModule;

  const v = saved?.value;
  if (v && typeof v === "object") {
    prefs = {
      off: Array.isArray(v.off) ? v.off.filter((k) => typeof k === "string") : [],
      stats: v.stats && typeof v.stats === "object" ? v.stats : {},
      fillSeasons: v.fillSeasons === true,
      discord: v.discord !== false,
      tracker: v.tracker === true,
      order: v.order && typeof v.order === "object" ? v.order : {},
      bold: v.bold && typeof v.bold === "object" ? v.bold : {},
    };
  }

  // The off season: who was on the franchise with a contract that has now run out. Asked
  // again after every sync, which is when it changes (checking or unchecking the box starts one).
  takeExpiring(ending);
  bridge.on?.("sync.finished", () => json("/api/expiring-contracts").then((d) => { if (d) { takeExpiring(d); apply(); } }));

  hub.setProfileHeaderExtra((p) => expiringPart(p) + trackerPart(p) + tryoutPart(p));
  apply();
  draw();

  // "Fill blank seasons" runs up to the league's current season, which the hub knows.
  bridge.call("season.get", {}).then((s) => {
    const n = Number(String(s?.currentSeason ?? "").replace(/\D/g, ""));
    if (n > 0) { fillTo = n; apply(); draw(); }
  }).catch(() => {});

  if (sampleWanted) loadSample();
}

/** Hands the hub the layout as it now stands. Every open profile redraws itself. */
function apply() {
  hub.setProfileLayout({ off: prefs.off, stats: prefs.stats, order: prefs.order, bold: prefs.bold,
    fillSeasons: prefs.fillSeasons, fillTo, discord: prefs.discord });
}

function changed() {
  apply();
  send("/api/prefs/player-profile", prefs).then((r) => { if (!r.ok) throw new Error(); })
    .catch(() => { said = "That could not be saved to the server. It will be lost when you reload."; bad = true; draw(); });
  draw();
}

// ---- an expiring contract, in a profile's header ----

/** In the off season, a player who was on the franchise and whose contract has run out. The
 *  off season has already made them a free agent, so this is the only place that says where
 *  they were. Always shown: it is not one of the header's options. */
function takeExpiring(ending) {
  expiring = new Map(ending?.offSeason ? (ending.players ?? []).map((x) => [x.rscId, x]) : []);
}

function expiringPart(p) {
  const x = p?.rscId ? expiring.get(p.rscId) : null;
  if (!x) return "";
  const was = x.teamName ? ` · was on ${x.teamName}` : "";
  const title = `Their contract runs out with the season just ended${x.formerStatus ? ` (was ${x.formerStatus})` : ""}. `
    + (x.returning ? "A free agent next season." : "Not in the Tier Maker, so not playing next season.");
  return `<span class="wp-exp" title="${esc(title)}">Contract expiring${esc(was)}</span>`;
}

// ---- the Tracker Network links in a profile's header ----
//
// Each player's profiles from RSC's tracker links sheet, plus the one link the GM or an AGM
// may have saved. Asked for one player at a time, as their profile is drawn: the sheet holds
// thousands of players and a profile needs only its own.

const PLATFORMS = { steam: "Steam", epic: "Epic", psn: "PlayStation", xbl: "Xbox", switch: "Switch" };
const trk = new Map();   // player id -> { saved, profiles }, "asking", or { failedAt }
const RETRY_AFTER = 30_000;

function askTracker(id) {
  if (trk.has(id)) return;
  trk.set(id, "asking");
  json(`/api/tracker-links/${encodeURIComponent(id)}`).then((d) => {
    // A failed answer is not "no links": it is asked again the next time the profile is drawn,
    // once a little while has passed. Not redrawn now, which would ask again straight away.
    if (!d) { trk.set(id, { failedAt: Date.now() }); return; }
    trk.set(id, { saved: d.saved ?? null, profiles: Array.isArray(d.profiles) ? d.profiles : [] });
    redrawTracker(id);
  });
}

/** The player's links once they have been read, or null while they are being asked for. */
function trackerHeld(id) {
  const held = trk.get(id);
  if (held?.failedAt && Date.now() - held.failedAt > RETRY_AFTER) trk.delete(id);
  const now = trk.get(id);
  if (!now) { askTracker(id); return null; }
  return now === "asking" || now.failedAt ? null : now;
}

/** Wherever this player's profile is open: the Players page, an overlay, the preview. */
function redrawTracker(id) {
  document.querySelectorAll(`.wp-trk[data-trk-for="${CSS.escape(id)}"]`).forEach((el) => {
    el.outerHTML = trackerPart({ rscId: id, playerName: el.dataset.name });
  });
}

/** The sheet's profiles, then the saved link unless the sheet already has that profile. */
function trackerList(held) {
  const list = held.profiles.map((x) => ({ ...x, own: false }));
  const s = held.saved;
  const same = (x) => s.platform && x.platform === s.platform && x.handle.toLowerCase() === (s.handle ?? "").toLowerCase();
  if (s && !list.some((x) => x.url === s.url || same(x))) list.push({ ...s, own: true });
  return list;
}

const platformOf = (x) => PLATFORMS[x.platform] ?? "Tracker";

/** The links, or a way to add one, for the profile being drawn. Empty when switched off. */
function trackerPart(p) {
  if (!prefs.tracker || !p?.rscId) return "";
  const id = p.rscId;
  const open = `<span class="wp-trk" data-trk-for="${esc(id)}" data-name="${esc(p.playerName)}">`;
  const held = trackerHeld(id);
  if (!held) return `${open}</span>`;

  const list = trackerList(held);
  const who = `data-trk="${esc(id)}" data-name="${esc(p.playerName)}"`;
  const tool = held.saved
    ? `<button class="wp-trk-edit" ${who} title="Change or remove the link you added">edit</button>`
    : list.length
      ? `<button class="wp-trk-edit" ${who} title="Add a Tracker Network link of your own for this player">+ add</button>`
      : `<button class="wp-trk-add" ${who} title="Paste this player's Tracker Network profile link">+ Tracker link</button>`;
  const go = (x) => `href="${esc(x.url)}" target="_blank" rel="noopener noreferrer"`;

  if (list.length === 0) return `${open}${tool}</span>`;
  if (list.length === 1) {
    const x = list[0];
    return `${open}<a class="wp-trk-open" ${go(x)} title="Open their ${esc(platformOf(x))} profile on Tracker Network${x.handle ? ` (${esc(x.handle)})` : ""}">Tracker · ${esc(platformOf(x))} ↗</a>${tool}</span>`;
  }
  return `${open}<span class="wp-trk-menu">
      <button class="wp-trk-open wp-trk-pick" aria-haspopup="true" aria-expanded="false" title="Their Tracker Network profiles">Tracker (${list.length}) ▾</button>
      <span class="wp-trk-list" role="menu" hidden>${list.map((x) => `
        <a role="menuitem" ${go(x)}><b>${esc(platformOf(x))}</b><span>${esc(x.handle ?? x.url)}${x.own ? ` <i title="Added by you or an AGM">added</i>` : ""}</span><em>↗</em></a>`).join("")}
      </span>
    </span>${tool}</span>`;
}

function closeTrackerMenus(except) {
  document.querySelectorAll(".wp-trk-menu").forEach((m) => {
    if (m === except) return;
    m.querySelector(".wp-trk-list").hidden = true;
    m.querySelector(".wp-trk-pick").setAttribute("aria-expanded", "false");
  });
}

document.addEventListener("click", async (e) => {
  const pick = e.target.closest(".wp-trk-pick");
  if (pick) {
    const menu = pick.closest(".wp-trk-menu"), list = menu.querySelector(".wp-trk-list");
    closeTrackerMenus(menu);
    list.hidden = !list.hidden;
    pick.setAttribute("aria-expanded", String(!list.hidden));
    return;
  }
  // Choosing a profile opens it in a new tab and closes the list; a click anywhere else closes it too.
  closeTrackerMenus(null);

  const b = e.target.closest("button[data-trk]");
  if (!b) return;
  const id = b.dataset.trk, name = b.dataset.name || "this player";
  // Only once the links have been read: until then an empty box could mean "remove" for a link
  // that is there but not yet shown.
  const held = trk.get(id);
  if (!held || held === "asking" || held.failedAt) return;
  const pasted = window.prompt(
    `Paste the address of ${name}'s profile on rocketleague.tracker.network.\nLeave it empty to remove the link you added.`,
    held.saved?.url || "");
  if (pasted === null) return;   // cancelled

  const res = await send("/api/tracker-link", { rscId: id, url: pasted.trim() });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) { window.alert(data.error ?? "That link could not be saved."); return; }

  // Asked for again, so the saved link comes back with its platform worked out.
  trk.delete(id);
  askTracker(id);
});

// Escape closes an open list of profiles, and only that: the profile it is in stays open.
document.addEventListener("keydown", (e) => {
  if (e.key !== "Escape" || !document.querySelector(".wp-trk-list:not([hidden])")) return;
  e.preventDefault();
  e.stopImmediatePropagation();
  closeTrackerMenus(null);
}, true);

// ---- inviting a player to a tryout still to come, from a profile's header ----
//
// A list of the franchise's tryouts that are on the Scheduler for today or later. Choosing one
// adds the player to that session, as adding them on the Tryouts page would. The list is asked
// for each time it is opened, so it is never out of date.

function tryoutPart(p) {
  if (!p?.rscId) return "";
  // Someone without the Tryouts page (an elevated scout not given it) has no tryouts to invite to.
  if (document.querySelector('meta[name="gmhub-access"]') && !document.querySelector('#main-nav button[data-view="tryout"]')) return "";
  return `<span class="wp-ty-menu">
      <button class="wp-trk-open wp-ty-pick" data-ty="${esc(p.rscId)}" data-name="${esc(p.playerName)}" aria-haspopup="true" aria-expanded="false"
              title="Add them to one of your tryouts still to come">Invite to tryout ▾</button>
      <span class="wp-ty-list" role="menu" hidden></span>
    </span>`;
}

const dayOf = (date) => {
  const d = new Date(`${date}T12:00:00`);
  return isNaN(d) ? date : d.toLocaleDateString(undefined, { weekday: "short", month: "short", day: "numeric" });
};
const hourOf = (time) => {
  const m = /^(\d{1,2}):(\d{2})/.exec(time ?? "");
  if (!m) return "";
  const h = Number(m[1]);
  return ` · ${h % 12 || 12}${m[2] === "00" ? "" : `:${m[2]}`} ${h < 12 ? "AM" : "PM"} ET`;
};

function closeTryoutMenus(except) {
  document.querySelectorAll(".wp-ty-menu").forEach((m) => {
    if (m === except) return;
    m.querySelector(".wp-ty-list").hidden = true;
    m.querySelector(".wp-ty-pick").setAttribute("aria-expanded", "false");
  });
}

// Opened near the right edge of the page (the profile's header), the list hangs from the button's
// right side, so none of it is off the screen.
function placeTryouts(list) {
  list.classList.remove("wp-ty-end");
  if (list.getBoundingClientRect().right > window.innerWidth - 8) list.classList.add("wp-ty-end");
}

async function fillTryouts(pick, list) {
  await readTryouts(pick, list);
  if (!list.hidden) placeTryouts(list);
}

async function readTryouts(pick, list) {
  list.innerHTML = `<button class="wp-ty-say" disabled>loading…</button>`;
  placeTryouts(list);
  const d = await json(`/api/tryouts/upcoming?rscId=${encodeURIComponent(pick.dataset.ty ?? "")}&name=${encodeURIComponent(pick.dataset.name ?? "")}`);
  if (list.hidden) return;
  if (!d) { list.innerHTML = `<button class="wp-ty-say" disabled>The tryouts could not be read. Try again.</button>`; return; }
  if (d.dnd) { list.innerHTML = `<button class="wp-ty-say" disabled>${esc(pick.dataset.name)} is on the DND list.</button>`; return; }
  if (!d.sessions.length) {
    list.innerHTML = `<button class="wp-ty-say" disabled>No tryouts coming up. Start one with a day in Tryouts and it is listed here.</button>`;
    return;
  }
  list.innerHTML = d.sessions.map((s) => `
    <button role="menuitem" class="wp-ty-row" data-ty-session="${s.sessionId}" ${s.in ? "disabled" : ""}>
      <b>${esc(s.name)}</b><span>${esc(dayOf(s.date))}${esc(hourOf(s.start))}${s.tier ? ` · ${esc(s.tier)}` : ""}</span><em>${s.in ? "in ✓" : "invite"}</em>
    </button>`).join("");
}

document.addEventListener("click", async (e) => {
  const pick = e.target.closest(".wp-ty-pick");
  if (pick) {
    const menu = pick.closest(".wp-ty-menu"), list = menu.querySelector(".wp-ty-list");
    closeTryoutMenus(menu);
    list.hidden = !list.hidden;
    pick.setAttribute("aria-expanded", String(!list.hidden));
    if (!list.hidden) fillTryouts(pick, list);
    return;
  }

  const row = e.target.closest(".wp-ty-row");
  if (!row) { closeTryoutMenus(null); return; }
  // The list stays open, to show what happened and to invite them to another.
  const from = row.closest(".wp-ty-menu").querySelector(".wp-ty-pick"), mark = row.querySelector("em");
  row.disabled = true;
  mark.textContent = "…";
  try {
    // A longlist card typed in by hand has no RSC ID: the hub then links the name itself, if it can.
    const res = await bridge.call("tryout.addPlayer", { sessionId: Number(row.dataset.tySession), name: from.dataset.name, ...(from.dataset.ty ? { rscId: from.dataset.ty } : {}) });
    if (res?.ok === false) throw new Error("They could not be added.");
    mark.textContent = "invited ✓";
  } catch (err) {
    // Already in it (added on another page since the list was read) is not a failure to show as one.
    const said = String(err?.message ?? "");
    mark.textContent = /already in/i.test(said) ? "in ✓" : "not added";
    if (!/already in/i.test(said)) { row.disabled = false; row.title = said || "They could not be added. Try again."; }
  }
});

document.addEventListener("keydown", (e) => {
  if (e.key !== "Escape" || !document.querySelector(".wp-ty-list:not([hidden])")) return;
  e.preventDefault();
  e.stopImmediatePropagation();
  closeTryoutMenus(null);
}, true);

// ---- the preview ----

/** A real player with a good few seasons, from the GM's own franchise if there is one. */
async function loadSample() {
  sampleWanted = true;
  if (sampleAsked || !hub || !bridge) return;
  sampleAsked = true;
  try {
    const table = await bridge.call("players.table");
    const seasoned = table.rows.filter((r) => (r.seasonsPlayed ?? 0) >= 5);
    const pick = seasoned.find((r) => r.franchise && r.franchise === table.ownFranchise) ?? seasoned[0] ?? table.rows[0];
    const res = pick ? await bridge.call("players.profile", { rscId: pick.rscId }) : null;
    sample = res?.found ? res.profile : "none";
  } catch {
    sample = "none";
  }
  draw();
}

function preview() {
  if (sample == null) return `<p class="wp-hint">loading a player to show…</p>`;
  if (sample === "none") return `<p class="wp-hint">There is no player to show yet. Run a sync first.</p>`;
  return hub.profileCard(sample);
}

// ---- Settings > Player profiles ----

/** Called by the bridge once the Settings section exists. */
export function mountProfileSettings(el) {
  block = el;
  if (el.parentElement) el.parentElement.style.maxWidth = "none";   // room for the preview
  new IntersectionObserver((seen, watch) => { if (seen.some((s) => s.isIntersecting)) { watch.disconnect(); loadSample(); } }).observe(el);
  draw();
}

const partOn = (part) => !prefs.off.includes(part);
const kept = (part, all) => (Array.isArray(prefs.stats[part]) ? prefs.stats[part] : all);

function draw() {
  if (!block || !hub) return;
  const parts = hub.profileParts();
  const scrolled = block.querySelector(".wp-preview")?.scrollTop ?? 0;
  const tick = (attr, on, label, note = "") => `<label class="wp-tick"><input type="checkbox" ${attr} ${on ? "checked" : ""}><span>${label}${note ? `<i>${note}</i>` : ""}</span></label>`;

  block.innerHTML = `
    <div class="wp">
      <div class="wp-controls">
        ${parts.map((part) => { const all = part.stats.map((s) => s.key), on = partOn(part.key), shown = kept(part.key, all); return `
          <div class="wp-part">
            ${tick(`data-part="${esc(part.key)}"`, on, `<b>${esc(part.name)}</b>`)}
            ${on ? `<div class="wp-chips">${part.stats.map((s) =>
              `<button class="wp-chip ${shown.includes(s.key) ? "on" : ""} ${shown.includes(s.key) && part.key === "seasons" && (prefs.bold.seasons ?? []).includes(s.key) ? "strong" : ""}" data-stat="${esc(part.key)}:${esc(s.key)}" aria-pressed="${shown.includes(s.key)}">${esc(s.label)}</button>`).join("")}</div>` : ""}
            ${on && part.key === "seasons" ? `<p class="wp-hint">Double-click a stat to make it <b>bold</b> in the table: it turns green here. Drag a heading in the preview to move its column.</p>` : ""}
            ${on && part.key === "seasons" ? tick("data-flag=\"fillSeasons\"", prefs.fillSeasons, "Fill blank seasons",
              "Adds a row for every season the player missed after their first in the league.") : ""}
          </div>`; }).join("")}
        <div class="wp-part">
          <span class="wp-lbl">Header</span>
          ${tick("data-flag=\"discord\"", prefs.discord, "Discord ID, with a copy button")}
          ${tick("data-flag=\"tracker\"", prefs.tracker, "Tracker Network link",
            "From RSC's tracker links sheet, as a list when a player has more than one. You can add a link yourself too; it is there for you and your AGMs.")}
        </div>
        <div class="wp-row"><button data-reset>Show everything</button><span class="wp-said ${bad ? "bad" : ""}" role="status">${esc(said)}</span></div>
      </div>
      <div class="wp-side">
        <span class="wp-lbl">Preview — a real player, as their profile will look</span>
        <div class="wp-preview">${preview()}</div>
      </div>
    </div>`;

  const now = block.querySelector(".wp-preview");
  if (now) now.scrollTop = scrolled;
}

document.addEventListener("click", (e) => {
  if (!block || !hub) return;
  const el = e.target.closest("button, input[type=checkbox]");
  if (!el || !block.contains(el) || el.closest(".wp-preview")) return;
  const d = el.dataset;
  said = ""; bad = false;

  if (d.part) prefs.off = partOn(d.part) ? [...prefs.off, d.part] : prefs.off.filter((k) => k !== d.part);
  else if (d.stat) {
    const [part, stat] = d.stat.split(":");
    const all = hub.profileParts().find((p) => p.key === part).stats.map((s) => s.key);
    const setKept = (list) => { if (list.length === all.length) delete prefs.stats[part]; else prefs.stats[part] = list; };

    // A second click on the same season stat, straight after the first, is a double-click:
    // it makes the stat bold (green here) or plain again. The first click had already
    // switched the stat on or off, so that is put back first — a double-click is about
    // emphasis, and always leaves the stat showing.
    const twice = part === "seasons" && lastStat?.key === d.stat && Date.now() - lastStat.at < 400;
    if (twice) {
      setKept(all.filter((k) => k === stat || lastStat.before.includes(k)));
      const strong = prefs.bold.seasons ?? [];
      prefs.bold = { ...prefs.bold, seasons: strong.includes(stat) ? strong.filter((k) => k !== stat) : [...strong, stat] };
      lastStat = null;
    } else {
      const now = kept(part, all);
      lastStat = { key: d.stat, at: Date.now(), before: now };
      // Kept in the profile's own order, whatever order they were clicked in.
      setKept(all.filter((k) => (k === stat ? !now.includes(k) : now.includes(k))));
    }
  }
  else if (d.flag) prefs[d.flag] = !prefs[d.flag];
  else if ("reset" in d) { prefs = { ...prefs, off: [], stats: {}, order: {}, bold: {} }; said = "Every section and stat is showing, in the usual order."; }
  else return;
  changed();
});

// ---- dragging a season-table heading in the preview ----
//
// Only in this preview. On a real profile the table's headings stay put: a slip of the
// mouse while reading someone's seasons should not rearrange them.

let drag = null;
const seasonHeads = (table) => [...table.querySelectorAll("thead th[data-col]")];

document.addEventListener("pointerdown", (e) => {
  if (!block || !hub || e.button > 0) return;
  const th = e.target.closest(".wp-preview .pv-seasons th[data-col]");
  if (!th) return;
  drag = { th, table: th.closest("table"), x: e.clientX, y: e.clientY, live: false, at: null, line: null, ghost: null };
});

document.addEventListener("pointermove", (e) => {
  if (!drag) return;
  if (!drag.live) {
    if (Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < 6) return;
    drag.live = true;
    document.body.classList.add("wp-dragging");
    drag.th.classList.add("wp-moving");
    drag.ghost = Object.assign(document.createElement("div"), { className: "wp-ghost", textContent: drag.th.textContent.trim() });
    document.body.appendChild(drag.ghost);
    // The line is drawn inside the table's own section, so it scrolls with the preview.
    drag.holder = drag.table.parentElement;
    drag.holder.style.position = "relative";
    drag.line = Object.assign(document.createElement("div"), { className: "wp-drop" });
    drag.holder.appendChild(drag.line);
  }
  drag.ghost.style.left = `${e.clientX}px`;
  drag.ghost.style.top = `${e.clientY}px`;

  // The slot the pointer is over: before the first heading whose middle it has not passed.
  const heads = seasonHeads(drag.table);
  let at = heads.length;
  for (let i = 0; i < heads.length; i++) {
    const r = heads[i].getBoundingClientRect();
    if (e.clientX < r.left + r.width / 2) { at = i; break; }
  }
  drag.at = at;

  const outer = drag.holder.getBoundingClientRect();
  const tableBox = drag.table.getBoundingClientRect();
  const edge = at < heads.length ? heads[at].getBoundingClientRect().left : heads[heads.length - 1].getBoundingClientRect().right;
  drag.line.style.left = `${edge - outer.left - 1.5}px`;
  drag.line.style.top = `${tableBox.top - outer.top}px`;
  drag.line.style.height = `${tableBox.height}px`;
});

function finishDrag(drop) {
  if (!drag) return;
  const { th, table, at, live } = drag;
  drag.ghost?.remove();
  drag.line?.remove();
  th.classList.remove("wp-moving");
  document.body.classList.remove("wp-dragging");
  drag = null;
  if (!live || !drop || at == null) return;

  const shown = seasonHeads(table).map((h) => h.dataset.col);
  const from = shown.indexOf(th.dataset.col);
  const to = at > from ? at - 1 : at;   // taking it out shifts the ones after it left
  if (from < 0 || to === from) return;
  shown.splice(from, 1);
  shown.splice(to, 0, th.dataset.col);

  // The whole order is kept, not only the columns on screen: a stat that is switched off
  // now comes back where it used to be, after the ones just arranged.
  const all = hub.profileParts().find((p) => p.key === "seasons").stats.map((s) => s.key);
  const before = Array.isArray(prefs.order.seasons) ? prefs.order.seasons : all;
  const rest = [...before, ...all].filter((k, i, list) => !shown.includes(k) && list.indexOf(k) === i);
  prefs.order = { ...prefs.order, seasons: [...shown, ...rest] };
  said = ""; bad = false;
  changed();
}

document.addEventListener("pointerup", () => finishDrag(true));
document.addEventListener("pointercancel", () => finishDrag(false));
document.addEventListener("keydown", (e) => { if (e.key === "Escape") finishDrag(false); });

// ---- styles ----

const style = document.createElement("style");
style.textContent = `
  .wp { display: grid; grid-template-columns: minmax(300px, 400px) minmax(0, 1fr); gap: 22px; align-items: start; }
  .wp-controls { display: flex; flex-direction: column; gap: 14px; min-width: 0; }
  .wp-part { display: flex; flex-direction: column; gap: 8px; padding-bottom: 12px; border-bottom: 1px solid var(--line); }
  .wp-tick { display: flex; align-items: flex-start; gap: 9px; margin: 0; font-size: .84rem; color: var(--text-2); cursor: pointer; }
  .wp-tick input { accent-color: var(--accent); width: 15px; height: 15px; margin: 2px 0 0; flex: none; }
  .wp-tick i { display: block; font-style: normal; font-size: .74rem; color: var(--faint); margin-top: 2px; }
  .wp-chips { display: flex; flex-wrap: wrap; gap: 6px; }
  .wp-chip { display: inline-flex; align-items: center; height: 26px; border-radius: 99px; padding: 0 11px; font-size: .74rem; background: rgba(var(--tint), .03);
    border: 1px solid var(--line); color: var(--dim); white-space: nowrap; }
  .wp-chip:hover { color: var(--text-2); border-color: var(--line-strong); background: rgba(var(--tint), .04); }
  .wp-chip.on { background: var(--accent-bg); border-color: var(--accent-ln); color: var(--accent-soft); }
  .wp-chip.on.strong { background: var(--ok-bg); border-color: var(--ok-ln); color: var(--ok); font-weight: 700; }
  .wp-hint b { color: var(--dim); }
  .wp-preview .pv-seasons th[data-col] { cursor: grab; touch-action: none; user-select: none; }
  .wp-preview .pv-seasons th.wp-moving { opacity: .35; }
  .wp-drop { position: absolute; z-index: 6; width: 2px; border-radius: 99px; background: var(--accent); pointer-events: none;
    box-shadow: 0 0 0 1px var(--accent-ln), var(--glow); }
  .wp-ghost { position: fixed; z-index: 30; pointer-events: none; transform: translate(12px, 12px); padding: 0 11px; height: 28px; display: inline-flex; align-items: center;
    border-radius: 8px; background: var(--accent-bg); border: 1px solid var(--accent-ln); color: var(--accent-soft); font-size: .72rem; font-weight: 600;
    white-space: nowrap; box-shadow: var(--shadow-pop); backdrop-filter: blur(8px); }
  body.wp-dragging, body.wp-dragging * { cursor: grabbing !important; }
  .wp-lbl { font-size: .66rem; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); }
  .wp-row { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; }
  .wp-said, .wp-hint { font-size: .8rem; color: var(--dim); margin: 0; }
  .wp-said.bad { color: var(--crit); }
  .wp-side { display: flex; flex-direction: column; gap: 8px; min-width: 0; }
  .wp-preview { border: 1px solid var(--line); border-radius: var(--radius); max-height: 620px; overflow: auto; background: var(--inset); }
  .wp-preview .pv-main { overflow: visible; padding: 14px 16px 20px; }
  .wp-preview .pv-top { grid-template-columns: 1fr; }
  .wp-preview .pv-tb { white-space: nowrap; }
  .wp-preview .wp-hint { padding: 18px 16px; }
  .wp-exp { display: inline-flex; align-items: center; height: 18px; padding: 0 6px; border: 0; border-radius: 4px;
    color: var(--warn); background: var(--warn-bg); font-size: .62rem; font-weight: 700; letter-spacing: .06em; text-transform: uppercase; white-space: nowrap; }
  .wp-trk { display: inline-flex; align-items: center; gap: 6px; }
  .wp-trk-open { display: inline-flex; align-items: center; height: 24px; padding: 0 8px; color: var(--text-2); font-size: .7rem; font-weight: 550; text-decoration: none;
    border: 1px solid var(--line-strong); background: rgba(var(--tint), .04); border-radius: 7px; white-space: nowrap; }
  .wp-trk-open:hover { border-color: rgba(var(--tint), .16); background: rgba(var(--tint), .08); color: var(--text); text-decoration: none; }
  .wp-trk-edit, .wp-trk-add { background: none; border: none; border-radius: 0; padding: 0; font-size: .72rem; color: var(--faint); text-decoration: underline; text-underline-offset: 2px; cursor: pointer; }
  .wp-trk-edit:hover, .wp-trk-add:hover { color: var(--text); background: none; border-color: transparent; }
  .wp-trk-open { cursor: pointer; font-family: inherit; }
  .wp-trk-menu { position: relative; display: inline-flex; }
  .wp-trk-list { position: absolute; z-index: 20; top: calc(100% + 4px); left: 0; width: max-content; min-width: 220px; max-width: min(440px, 90vw);
    display: flex; flex-direction: column; padding: 4px; border-radius: 10px; background: var(--inset); border: 1px solid var(--line-strong);
    max-height: 320px; overflow-y: auto; box-shadow: var(--shadow-pop); }
  /* By day the near-black menu would be a dark block on a white page: it becomes a white card,
     which also lets the light hover colour show on it. */
  :root[data-theme="light"] .wp-trk-list { background: var(--surface); }
  .wp-trk-list[hidden] { display: none; }
  .wp-trk-list a { display: grid; grid-template-columns: 84px minmax(0, 1fr) auto; align-items: baseline; gap: 8px;
    padding: 8px 10px; border-radius: 7px; color: var(--text-2); text-decoration: none; font-size: .8rem; }
  .wp-trk-list a:hover, .wp-trk-list a:focus-visible { background: var(--hover); outline: none; text-decoration: none; }
  .wp-trk-list b { font-weight: 600; color: var(--text); }
  .wp-trk-list span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; color: var(--dim); font-variant-numeric: tabular-nums; }
  .wp-trk-list i { margin-left: 4px; font-style: normal; font-size: .62rem; letter-spacing: .04em; color: var(--faint); border: 1px solid var(--line); border-radius: 4px; padding: 0 5px; }
  .wp-trk-list em { font-style: normal; color: var(--faint); }
  /* Invite to tryout: the same button and list as the Tracker links, with rows that are buttons. */
  .wp-ty-menu { position: relative; display: inline-flex; }
  .wp-ty-list { position: absolute; z-index: 20; top: calc(100% + 4px); left: 0; width: max-content; min-width: 260px; max-width: min(440px, 90vw);
    display: flex; flex-direction: column; padding: 4px; border-radius: 10px; background: var(--inset); border: 1px solid var(--line-strong);
    max-height: 320px; overflow-y: auto; box-shadow: var(--shadow-pop); }
  :root[data-theme="light"] .wp-ty-list { background: var(--surface); }
  .wp-ty-list[hidden] { display: none; }
  .wp-ty-list.wp-ty-end { left: auto; right: 0; }
  button.wp-ty-say { padding: 10px; border: 0; background: none; font: inherit; font-size: .8rem; color: var(--dim); max-width: 280px; white-space: normal; text-align: left; opacity: 1; cursor: default; }
  button.wp-ty-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; grid-template-areas: "n m" "w m"; align-items: center; gap: 1px 12px; text-align: left;
    padding: 8px 10px; border: 0; border-radius: 7px; background: none; color: var(--text-2); font: inherit; font-size: .8rem; cursor: pointer; }
  button.wp-ty-row:hover:not(:disabled), button.wp-ty-row:focus-visible { background: var(--hover); outline: none; }
  button.wp-ty-row b { grid-area: n; font-weight: 600; color: var(--text); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  button.wp-ty-row span { grid-area: w; font-size: .72rem; color: var(--dim); }
  button.wp-ty-row em { grid-area: m; font-style: normal; font-size: .72rem; font-weight: 600; color: var(--accent-soft); white-space: nowrap; }
  button.wp-ty-row:disabled { cursor: default; opacity: 1; }
  button.wp-ty-row:disabled em { color: var(--ok); }
  @media (max-width: 900px) { .wp { grid-template-columns: 1fr; } }
  /* On a phone the list is as wide as the profile's head, not hung from wherever the button wrapped to: from a
     button near the right edge it ran off the screen with every account name cut short. */
  @media (max-width: 760px) {
    .pv-head { position: relative; }
    .wp-trk-menu { position: static; }
    .wp-trk-list { left: 0; right: 0; top: auto; width: auto; min-width: 0; max-width: none; margin-top: 30px; }
    .wp-trk-list a { grid-template-columns: 64px minmax(0, 1fr) auto; padding: 11px 10px; }
    .wp-ty-menu { position: static; }
    .wp-ty-list { left: 0; right: 0; top: auto; width: auto; min-width: 0; max-width: none; margin-top: 30px; }
    button.wp-ty-row { padding: 11px 10px; }
  }`;
document.head.appendChild(style);

// After the hub's own scripts have run.
setTimeout(() => start().catch(() => {}), 0);
