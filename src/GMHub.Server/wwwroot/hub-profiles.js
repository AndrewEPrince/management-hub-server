// Choosing what a player's profile shows — a browser-version addition to the hub.
//
// In Settings > Player profiles, each of the profile's four sections can be switched off,
// and inside a section each stat can be switched on or off. Beside that: filling in the
// seasons a player missed, whether the Discord ID and its copy button show, and a Tracker
// Network link. A real player's profile, drawn by the hub's own code, is the preview.
//
// The layout is each person's own, kept on the server. Tracker links are the franchise's:
// the league's sheets do not carry them, so one is pasted in for a player and is then there
// for the GM and every AGM.
//
// The profile itself is the hub's (players.js). This file only tells it what to show,
// through the functions it exports for that.

let hub = null;       // the hub's players module, once loaded
let bridge = null;    // the hub's bridge, for asking the server for a profile
let block = null;     // the Settings section to draw into, once it exists
let prefs = { off: [], stats: {}, order: {}, bold: {}, fillSeasons: false, discord: true, tracker: false };
let lastStat = null;   // the stat button last clicked, to tell a double-click from two clicks
let fillTo = null;    // the league's current season number
let links = {};       // player id -> Tracker Network link
let sample = null;    // a real profile to preview with; "none" when there is nobody to show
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
  const [playersModule, bridgeModule, saved, held] = await Promise.all([
    import("./players.js"), import("./bridge.js"), json("/api/prefs/player-profile"), json("/api/tracker-links"),
  ]);
  hub = playersModule;
  bridge = bridgeModule;
  links = held?.links ?? {};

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

  hub.setProfileHeaderExtra(trackerPart);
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

// ---- the Tracker Network link in a profile's header ----

/** The link, or a way to add one, for the profile being drawn. Empty when switched off. */
function trackerPart(p) {
  if (!prefs.tracker || !p?.rscId) return "";
  const url = links[p.rscId];
  const who = `data-trk="${esc(p.rscId)}" data-name="${esc(p.playerName)}"`;
  return `<span class="wp-trk" data-trk-for="${esc(p.rscId)}">${url
    ? `<a class="wp-trk-open" href="${esc(url)}" target="_blank" rel="noopener noreferrer" title="Open their Tracker Network profile in a new tab">Tracker ↗</a><button class="wp-trk-edit" ${who} title="Change or remove the link">edit</button>`
    : `<button class="wp-trk-add" ${who} title="Paste this player's Tracker Network profile link">+ Tracker link</button>`}</span>`;
}

document.addEventListener("click", async (e) => {
  const b = e.target.closest("button[data-trk]");
  if (!b) return;
  const id = b.dataset.trk, name = b.dataset.name || "this player";
  const pasted = window.prompt(
    `Paste the address of ${name}'s profile on rocketleague.tracker.network.\nLeave it empty to remove the link.`, links[id] ?? "");
  if (pasted === null) return;   // cancelled

  const res = await send("/api/tracker-link", { rscId: id, url: pasted.trim() });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) { window.alert(data.error ?? "That link could not be saved."); return; }
  if (data.url) links[id] = data.url; else delete links[id];

  // Shown wherever this player's profile is open: the Players page, an overlay, the preview.
  const now = trackerPart({ rscId: id, playerName: name });
  document.querySelectorAll(`.wp-trk[data-trk-for="${CSS.escape(id)}"]`).forEach((el) => { el.outerHTML = now; });
});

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
            "The league's sheets hold no tracker links, so you paste one in per player. Once saved it is there for you and your AGMs.")}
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
  .wp-part { display: flex; flex-direction: column; gap: 8px; padding-bottom: 12px; border-bottom: 1px solid var(--line-soft); }
  .wp-tick { display: flex; align-items: flex-start; gap: 9px; margin: 0; font-size: 13.5px; color: var(--text); cursor: pointer; }
  .wp-tick input { accent-color: var(--accent); width: 15px; height: 15px; margin: 2px 0 0; flex: none; }
  .wp-tick i { display: block; font-style: normal; font-size: 12px; color: var(--faint); margin-top: 2px; }
  .wp-chips { display: flex; flex-wrap: wrap; gap: 6px; }
  .wp-chip { border-radius: 99px; padding: 3px 11px; font-size: 12.5px; background: none; border: 1px solid var(--line); color: var(--faint); }
  .wp-chip:hover { color: var(--text); }
  .wp-chip.on { background: #1b2740; border-color: #35507f; color: #bcd0f5; }
  .wp-chip.on.strong { background: #16221b; border-color: #2e5741; color: #7fc79b; font-weight: 700; }
  .wp-hint b { color: var(--dim); }
  .wp-preview .pv-seasons th[data-col] { cursor: grab; touch-action: none; user-select: none; }
  .wp-preview .pv-seasons th.wp-moving { opacity: .35; }
  .wp-drop { position: absolute; z-index: 6; width: 3px; border-radius: 2px; background: var(--accent); pointer-events: none;
    box-shadow: 0 0 0 1px rgba(91, 140, 255, .35), 0 0 10px rgba(91, 140, 255, .6); }
  .wp-ghost { position: fixed; z-index: 30; pointer-events: none; transform: translate(12px, 12px); padding: 5px 11px; border-radius: 4px;
    background: #1b2740; border: 1px solid #35507f; color: #bcd0f5; font-size: 11px; font-weight: 600; letter-spacing: .06em;
    text-transform: uppercase; white-space: nowrap; box-shadow: 0 8px 22px rgba(0, 0, 0, .5); }
  body.wp-dragging, body.wp-dragging * { cursor: grabbing !important; }
  .wp-lbl { font-size: 10.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); }
  .wp-row { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; }
  .wp-said, .wp-hint { font-size: 12.5px; color: var(--dim); margin: 0; }
  .wp-said.bad { color: var(--crit); }
  .wp-side { display: flex; flex-direction: column; gap: 8px; min-width: 0; }
  .wp-preview { border: 1px solid var(--line); border-radius: 6px; max-height: 620px; overflow: auto; background: var(--bg); }
  .wp-preview .pv-main { overflow: visible; padding: 14px 16px 20px; }
  .wp-preview .wp-hint { padding: 18px 16px; }
  .wp-trk { display: inline-flex; align-items: baseline; gap: 6px; }
  .wp-trk-open { color: #bcd0f5; font-size: 12px; text-decoration: none; border: 1px solid #35507f; background: #1b2740; border-radius: 3px; padding: 1px 8px; }
  .wp-trk-open:hover { border-color: #bcd0f5; }
  .wp-trk-edit, .wp-trk-add { background: none; border: none; padding: 0; font-size: 11.5px; color: var(--faint); text-decoration: underline; text-underline-offset: 2px; cursor: pointer; }
  .wp-trk-edit:hover, .wp-trk-add:hover { color: var(--text); }
  @media (max-width: 900px) { .wp { grid-template-columns: 1fr; } }`;
document.head.appendChild(style);

// After the hub's own scripts have run.
setTimeout(() => start().catch(() => {}), 0);
