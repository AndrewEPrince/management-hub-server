// Choosing the Players spreadsheet's columns — a browser-version addition to the hub.
//
// Two halves, which is how it was asked for:
//   * In the preview in Settings > Players, a column is moved by dragging its heading. A line shows where it
//     will land.
//   * In Settings > Players, a preset is picked and then fine-tuned: stats switched on or
//     off. There is one preset to begin with, Default — the league's own tier-hub layout —
//     and a person saves their own from whatever they have arranged.
//
// The layout and presets are each person's own, kept on the server, so they follow them to
// another browser and nobody else's screen is rearranged.
//
// The table itself is the hub's (playertable.js). This file only tells it which columns to
// draw, through the functions it exports for that, and is told nothing about how it draws.

const DEFAULT = "Default";
const MAX_PRESETS = 12;
const FIXED = 2;   // the pin and the name: always first, never moved

let table = null;                  // the hub's playertable module, once loaded
let block = null;                  // the Settings section to draw into, once it exists
let prefs = { active: DEFAULT, columns: null, presets: [], widths: {} };
let said = "", bad = false;
let loaded = false;                // the saved choices were read from the server (or it has none)

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const same = (a, b) => a.length === b.length && a.every((k, i) => k === b[i]);

// ---- loading and saving ----

async function start() {
  // Fetched here rather than imported at the top: this file is loaded as part of the hub's
  // bridge, before the hub's own screens exist.
  const [module, saved] = await Promise.all([
    import("./playertable.js"),
    fetch("/api/prefs/players-columns").then((r) => { if (!r.ok) return null; loaded = true; return r.json(); }).catch(() => null),
  ]);
  table = module;

  const v = saved?.value;
  if (v && typeof v === "object") {
    prefs = {
      active: typeof v.active === "string" ? v.active : DEFAULT,
      columns: Array.isArray(v.columns) ? v.columns : null,
      presets: (Array.isArray(v.presets) ? v.presets : [])
        .filter((p) => p && typeof p.name === "string" && Array.isArray(p.columns))
        .slice(0, MAX_PRESETS),
      widths: cleanWidths(v.widths),
    };
  }
  if (prefs.columns) table.setTableColumns(prefs.columns);
  if (sampleWanted) loadSample();

  // The Players page redraws its bar and table often (a sort, a search, a pin), so the picker
  // and the column widths are put back each time.
  const players = document.getElementById("players-content");
  if (players) new MutationObserver(() => { showPicker(); sizeColumns(players); }).observe(players, { childList: true, subtree: true });
  showPicker();
  sizeColumns(players);
  draw();
}

function save() {
  // Saving is the whole set — presets, columns and widths — so it is never done over what is
  // stored without having read it first (a page opened while the server was restarting).
  if (!loaded) {
    said = "Your saved columns could not be loaded, so this change is not saved. Reload the page to try again.";
    bad = true;
    draw();
    return;
  }
  fetch("/api/prefs/players-columns", {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify(prefs),
  }).then((r) => { if (!r.ok) throw new Error(); })
    .catch(() => { said = "That could not be saved to the server. It will be lost when you reload."; bad = true; draw(); });
}

/** Shows these columns, in this order, and remembers it. */
function use(columns, active = prefs.active) {
  table.setTableColumns(columns);
  prefs.columns = table.tableColumns();
  prefs.active = active;
  save();
  draw();
}

const presetColumns = (name) =>
  name === DEFAULT ? table.defaultColumns() : prefs.presets.find((p) => p.name === name)?.columns ?? null;

// ---- the preview ----
//
// The hub's own table, drawn by the hub's own code from a handful of real players, so it is
// exactly what the Players page will show. Its headings are dragged the same way.

let sample = null;        // a few real players to show, once fetched
let sampleAsked = false;
let sampleWanted = false;   // the section has been looked at; fetch as soon as the table code is here

/** A few well-known players with three seasons behind them, so every column has something in it. */
async function loadSample() {
  sampleWanted = true;
  if (sampleAsked || !table) return;
  sampleAsked = true;
  try {
    const rows = await table.loadTable();
    const seasoned = rows.filter((r) => (r.seasonsPlayed ?? 0) >= 3);
    sample = (seasoned.length >= 6 ? seasoned : rows).slice(0, 6);
  } catch {
    sample = [];
  }
  draw();
}

function preview() {
  if (sample == null) return `<p class="wc-hint">loading a few players to show…</p>`;
  if (!sample.length) return `<p class="wc-hint">There are no players to show yet. Run a sync first.</p>`;
  const staged = document.createElement("div");
  staged.innerHTML = table.renderTable(sample);
  return staged.querySelector(".tb-scroll")?.outerHTML ?? "";
}

// ---- Settings > Players ----

/** Called by the bridge once the Settings section exists. */
export function mountPlayerSettings(el) {
  block = el;
  // Wide enough for the preview table, unlike the other Settings sections.
  if (el.parentElement) el.parentElement.style.maxWidth = "none";
  // The sample players are fetched when the section is first looked at, not on every page load.
  new IntersectionObserver((seen, watch) => { if (seen.some((s) => s.isIntersecting)) { watch.disconnect(); loadSample(); } }).observe(el);
  draw();
}

function draw() {
  showPicker();   // the presets may have changed; the picker on the Players page lists them too
  if (!block || !table) return;
  const shown = table.tableColumns();
  const base = presetColumns(prefs.active) ?? table.defaultColumns();
  const changed = !same(shown, base);
  const mine = prefs.active !== DEFAULT && prefs.presets.some((p) => p.name === prefs.active);
  const names = [DEFAULT, ...prefs.presets.map((p) => p.name)];
  const choices = table.columnChoices();
  // Redrawing must not throw the preview back to its left edge mid-arrangement.
  const scrolled = block.querySelector(".wc-preview .tb-scroll")?.scrollLeft ?? 0;

  block.innerHTML = `
    <div class="wc">
      <div class="wc-row">
        ${names.map((n) => `<span class="wc-preset ${n === prefs.active ? "on" : ""}">
            <button data-preset="${esc(n)}" title="Use ${esc(n)}">${esc(n)}</button>${
            n === DEFAULT ? "" : `<button class="wc-x" data-delete="${esc(n)}" title="Delete the preset ${esc(n)}" aria-label="Delete ${esc(n)}">✕</button>`}</span>`).join("")}
      </div>
      <p class="wc-state">${changed
        ? `Changed from <b>${esc(prefs.active)}</b>.${mine ? ` <button class="wc-link" data-update>Save the changes to ${esc(prefs.active)}</button>` : ""}
           <button class="wc-link" data-preset="${esc(prefs.active)}">Undo the changes</button>`
        : `Using <b>${esc(prefs.active)}</b>.`}</p>

      <div class="wc-row">
        <input type="text" class="wc-name" maxlength="30" placeholder="name for a new preset" aria-label="Name for a new preset" />
        <button data-savenew>Save as a new preset</button>
      </div>

      <h3 class="wc-h">Preview <span>what your Players table will look like · drag a heading left or right to move its column ·
        drag a heading's right edge to make it wider or narrower${Object.keys(prefs.widths).length
          ? ` <button class="wc-link" data-widths>Put every column back to its own width</button>` : ""}</span></h3>
      <div class="wc-preview">${preview()}</div>

      <h3 class="wc-h">Stats shown <span>${shown.length} of ${choices.length}</span></h3>
      ${[...new Set(choices.map((c) => c.set))].map((set) => `
        <div class="wc-set"><span>${esc(set)}</span><div class="wc-chips">${choices.filter((c) => c.set === set).map((c) =>
          `<button class="wc-chip ${shown.includes(c.key) ? "on" : ""}" data-toggle="${esc(c.key)}" aria-pressed="${shown.includes(c.key)}">${esc(c.label)}</button>`).join("")}</div></div>`).join("")}
      <p class="wc-hint">Name is always shown. A stat you switch on is added at the right-hand end; drag its heading in the preview above to put it where you want.</p>
      <p class="wc-said ${bad ? "bad" : ""}" role="status">${esc(said)}</p>
    </div>`;

  sizeColumns(block);
  const now = block.querySelector(".wc-preview .tb-scroll");
  if (now) now.scrollLeft = scrolled;
}

document.addEventListener("click", (e) => {
  if (!block || !table) return;
  const b = e.target.closest("button");
  if (!b || !block.contains(b)) return;
  const d = b.dataset;
  said = ""; bad = false;

  if (d.preset) {
    const columns = presetColumns(d.preset);
    if (columns) use(columns, d.preset);
  }
  else if (d.toggle) {
    const shown = table.tableColumns();
    // A stat switched on goes on the end; where it sits after that is a drag on the Players page.
    use(shown.includes(d.toggle) ? shown.filter((k) => k !== d.toggle) : [...shown, d.toggle]);
  }
  else if ("update" in d) {
    const p = prefs.presets.find((x) => x.name === prefs.active);
    if (p) { p.columns = table.tableColumns(); said = `Saved to ${p.name}.`; save(); draw(); }
  }
  else if ("savenew" in d) {
    const name = block.querySelector(".wc-name").value.trim();
    if (!name) { said = "Give the preset a name first."; bad = true; }
    else if (name.toLowerCase() === DEFAULT.toLowerCase() || prefs.presets.some((p) => p.name.toLowerCase() === name.toLowerCase())) {
      said = `There is already a preset called ${name}.`; bad = true;
    }
    else if (prefs.presets.length >= MAX_PRESETS) { said = `That is the most presets you can keep (${MAX_PRESETS}). Delete one first.`; bad = true; }
    else {
      prefs.presets.push({ name, columns: table.tableColumns() });
      prefs.active = name;
      said = `Saved as ${name}.`;
      save();
    }
    draw();
  }
  else if ("widths" in d) {
    prefs.widths = {};
    said = "Every column is back to its own width.";
    save();
    sizeColumns(document);
    draw();
  }
  else if (d.delete) {
    prefs.presets = prefs.presets.filter((p) => p.name !== d.delete);
    // The columns on screen stay as they are; they are just no longer a saved preset.
    if (prefs.active === d.delete) prefs.active = DEFAULT;
    said = `Deleted ${d.delete}.`;
    save();
    draw();
  }
});

// ---- choosing a preset on the Players page ----
//
// A small picker in the bar above the Players table, so switching between saved layouts does
// not mean a trip to Settings. Making and changing presets stays in Settings; this only
// chooses one.

function pickerOptions() {
  const shown = table.tableColumns();
  const base = presetColumns(prefs.active) ?? table.defaultColumns();
  const names = [DEFAULT, ...prefs.presets.map((p) => p.name)];
  // Arranged differently from every saved preset: say so, rather than name one it is not.
  const custom = same(shown, base) ? "" : `<option value="" selected>${esc(prefs.active)} (changed)</option>`;
  return custom + names.map((n) => `<option value="${esc(n)}" ${!custom && n === prefs.active ? "selected" : ""}>${esc(n)}</option>`).join("");
}

/** Puts the picker in the Players bar if it is not there, and keeps its list up to date. */
function showPicker() {
  if (!table) return;
  const bar = document.querySelector("#players-content .tb-bar");
  if (!bar) return;
  let pick = bar.querySelector(".wc-pick select");
  if (!pick) {
    const label = document.createElement("label");
    label.className = "wc-pick";
    label.append("Preset ");
    pick = document.createElement("select");
    pick.setAttribute("aria-label", "Column preset");
    pick.title = "Which saved set of columns to show. Make and change presets in Settings > Players.";
    pick.addEventListener("change", () => {
      const columns = pick.value ? presetColumns(pick.value) : null;
      if (columns) { said = ""; bad = false; use(columns, pick.value); }
    });
    label.append(pick);
    (bar.querySelector("#tb-heat") ?? bar.firstElementChild)?.after(label);
  }
  const options = pickerOptions();
  if (pick.dataset.shown !== options) { pick.innerHTML = options; pick.dataset.shown = options; }
}

// ---- dragging a heading in the preview ----

let drag = null;

const headings = (grid) => [...grid.children].filter((el) => el.classList.contains("tb-th"));

document.addEventListener("pointerdown", (e) => {
  if (!table || e.button > 0) return;
  // Only in the Settings preview. On the Players page itself a heading is for sorting, and a
  // slip of the mouse there should not rearrange the table.
  const th = e.target.closest(".wc-preview .tb-grid > button.tb-th");
  if (!th || e.target.closest(".wc-size")) return;   // its right edge resizes it instead
  const grid = th.parentElement;
  if (headings(grid).indexOf(th) < FIXED) return;   // the pin and the name stay put
  drag = { th, grid, x: e.clientX, y: e.clientY, live: false, at: null, line: null, ghost: null };
});

document.addEventListener("pointermove", (e) => {
  if (!drag) return;
  // A few pixels of slack: a click that wobbles is a click, and still sorts the column.
  if (!drag.live) {
    if (Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < 6) return;
    drag.live = true;
    document.body.classList.add("wc-dragging");
    drag.th.classList.add("wc-moving");
    drag.ghost = Object.assign(document.createElement("div"), { className: "wc-ghost", textContent: drag.th.textContent.replace(/[▾▴]/g, "").trim() });
    document.body.appendChild(drag.ghost);
    drag.line = Object.assign(document.createElement("div"), { className: "wc-drop" });
    drag.grid.style.position = "relative";
    drag.grid.appendChild(drag.line);
  }
  drag.ghost.style.left = `${e.clientX}px`;
  drag.ghost.style.top = `${e.clientY}px`;

  // Near either edge of the table, it scrolls, so a column can be taken past what is on screen.
  const scroller = drag.grid.closest(".tb-scroll");
  if (scroller) {
    const box = scroller.getBoundingClientRect();
    if (e.clientX > box.right - 50) scroller.scrollLeft += 18;
    else if (e.clientX < box.left + 50) scroller.scrollLeft -= 18;
  }

  // The slot the pointer is over: before the first heading whose middle it has not passed.
  const heads = headings(drag.grid);
  let at = heads.length;
  for (let i = 0; i < heads.length; i++) {
    const r = heads[i].getBoundingClientRect();
    if (e.clientX < r.left + r.width / 2) { at = i; break; }
  }
  drag.at = Math.max(FIXED, at);

  const gridLeft = drag.grid.getBoundingClientRect().left;
  const edge = drag.at < heads.length ? heads[drag.at].getBoundingClientRect().left : heads[heads.length - 1].getBoundingClientRect().right;
  drag.line.style.left = `${edge - gridLeft - 1.5}px`;
  // Down what can be seen of the table, not its whole length: the table is thousands of rows.
  drag.line.style.top = `${scroller ? scroller.scrollTop : 0}px`;
  drag.line.style.height = `${scroller ? scroller.clientHeight : drag.grid.offsetHeight}px`;
});

function finish(drop) {
  if (!drag) return;
  const { th, grid, at, live } = drag;
  drag.ghost?.remove();
  drag.line?.remove();
  th.classList.remove("wc-moving");
  document.body.classList.remove("wc-dragging");
  drag = null;
  if (!live) return;

  // The press that ended the drag must not also count as a click on a heading and sort by it.
  const swallow = (ev) => { ev.stopPropagation(); ev.preventDefault(); };
  window.addEventListener("click", swallow, { capture: true, once: true });
  setTimeout(() => window.removeEventListener("click", swallow, { capture: true }), 0);

  if (!drop || at == null) return;
  const keys = headings(grid).slice(FIXED).map((h) => h.dataset.sort);
  const from = keys.indexOf(th.dataset.sort);
  const slot = at - FIXED;
  const to = slot > from ? slot - 1 : slot;   // taking it out shifts the ones after it left
  if (from < 0 || to === from) return;
  keys.splice(from, 1);
  keys.splice(to, 0, th.dataset.sort);
  said = ""; bad = false;
  use(keys);
}

document.addEventListener("pointerup", () => finish(true));
document.addEventListener("pointercancel", () => finish(false));
document.addEventListener("keydown", (e) => { if (e.key === "Escape") finish(false); });

// ---- column widths ----
//
// Each column's right edge, in its heading, is dragged to make it wider or narrower, on the
// Players page and in the preview. A double-click on the edge puts it back to its own width.
// Widths belong to the column, not to a preset: a column is as wide in every layout. They
// are kept with the rest of the column choices, so they follow the person to another browser.
//
// The table is the hub's, a grid whose column widths it writes on the grid itself; that is
// put back each time the hub redraws, with the widths chosen here in place of its own.

const MIN_W = 32, MAX_W = 700;

function cleanWidths(w) {
  const out = {};
  if (w && typeof w === "object") {
    for (const [k, v] of Object.entries(w)) {
      if (k.length <= 40 && Number.isFinite(v)) out[k] = Math.round(Math.min(MAX_W, Math.max(MIN_W, v)));
    }
  }
  return out;
}

/** The hub's own column widths, one per column: "26px minmax(130px, 1.4fr) …" split at the top level. */
function tracks(template) {
  const out = [];
  let depth = 0, at = "";
  for (const ch of template.trim()) {
    if (ch === "(") depth++;
    if (ch === ")") depth--;
    if (/\s/.test(ch) && depth === 0) { if (at) out.push(at); at = ""; }
    else at += ch;
  }
  if (at) out.push(at);
  return out;
}

/** Applies the chosen widths to every player table inside root, and gives its headings an edge to drag. */
function sizeColumns(root) {
  if (!root) return;
  for (const grid of root.querySelectorAll(".tb-grid")) {
    const heads = headings(grid);
    // The hub's widths, kept from when it drew this grid; a grid it has redrawn is a new one.
    if (grid.dataset.hubTracks == null) grid.dataset.hubTracks = grid.style.gridTemplateColumns;
    const own = tracks(grid.dataset.hubTracks);
    if (own.length !== heads.length) continue;   // not a layout this understands: left as the hub drew it
    const template = heads.map((h, i) => {
      const w = prefs.widths[h.dataset.sort];
      if (!w) return own[i];
      // On a phone the name stays on screen while the rest scrolls past it, so a width chosen
      // on a big screen must not cover the phone's: it is held to under half of it.
      return i === 1 ? `min(${w}px, 45vw)` : `${w}px`;
    }).join(" ");
    if (grid.style.gridTemplateColumns !== template) grid.style.gridTemplateColumns = template;
    // The pin column stays as it is: on a phone the name is pinned to the left just past it.
    for (const h of heads.slice(1)) {
      if (h.querySelector(".wc-size")) continue;
      const edge = document.createElement("span");
      edge.className = "wc-size";
      edge.title = "Drag to make this column wider or narrower · double-click to put it back";
      edge.setAttribute("aria-hidden", "true");
      h.appendChild(edge);
    }
  }
}

let sizing = null;

// Pressing an edge never also counts as a click on its heading, which would sort by it.
function swallowNextClick() {
  const swallow = (ev) => { ev.stopPropagation(); ev.preventDefault(); };
  window.addEventListener("click", swallow, { capture: true, once: true });
  setTimeout(() => window.removeEventListener("click", swallow, { capture: true }), 0);
}

document.addEventListener("pointerdown", (e) => {
  const edge = e.target.closest?.(".tb-grid > button.tb-th > .wc-size");
  if (!edge || !table || e.button > 0) return;
  e.preventDefault();
  const th = edge.parentElement;
  const key = th.dataset.sort;
  // Where in the edge it was taken hold of, so the edge stays under the pointer; and what the
  // width was, to put back if the resize is called off.
  sizing = { th, grid: th.parentElement, key, x: e.clientX, grab: th.getBoundingClientRect().right - e.clientX, moved: false,
             had: key in prefs.widths, old: prefs.widths[key] };
  edge.setPointerCapture?.(e.pointerId);
  document.body.classList.add("wc-sizing");
}, { capture: true });

document.addEventListener("pointermove", (e) => {
  if (!sizing) return;
  const dx = e.clientX - sizing.x;
  if (!sizing.moved && Math.abs(dx) < 2) return;
  sizing.moved = true;
  // Measured from where the column starts now, not where it started: the stretchy columns
  // (Name, Franchise, Contract) give and take room as this one changes, which moves it.
  if (!sizing.th.isConnected) return;   // the hub redrew the table mid-drag
  // A few rounds, since each change moves the column's start a little again.
  for (let round = 0; round < 4; round++) {
    const left = sizing.th.getBoundingClientRect().left;
    const w = Math.round(Math.min(MAX_W, Math.max(MIN_W, e.clientX + sizing.grab - left)));
    if (w === prefs.widths[sizing.key]) break;
    prefs.widths[sizing.key] = w;
    sizeColumns(sizing.grid.parentElement);
  }
});

function endSizing() {
  if (!sizing) return;
  const { moved } = sizing;
  sizing = null;
  document.body.classList.remove("wc-sizing");
  swallowNextClick();
  if (moved) { save(); sizeColumns(document); draw(); }
}

/** Calls a resize off (Escape, or the browser taking the touch back): the old width stays. */
function cancelSizing() {
  if (!sizing) return;
  const { key, had, old, moved } = sizing;
  sizing = null;
  document.body.classList.remove("wc-sizing");
  swallowNextClick();
  if (!moved) return;
  if (had) prefs.widths[key] = old; else delete prefs.widths[key];
  sizeColumns(document);
}
document.addEventListener("pointerup", endSizing);
document.addEventListener("pointercancel", cancelSizing);
document.addEventListener("keydown", (e) => { if (e.key === "Escape") cancelSizing(); });

document.addEventListener("dblclick", (e) => {
  const edge = e.target.closest?.(".tb-grid > button.tb-th > .wc-size");
  if (!edge || !table) return;
  e.preventDefault();
  e.stopPropagation();
  const key = edge.parentElement.dataset.sort;
  if (!(key in prefs.widths)) return;
  delete prefs.widths[key];
  save();
  sizeColumns(document);
  draw();
}, { capture: true });

// ---- styles ----

const style = document.createElement("style");
style.textContent = `
  .wc { display: flex; flex-direction: column; gap: 12px; }
  .wc-row { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
  .wc-preset { display: inline-flex; border: 1px solid var(--line-strong); border-radius: 8px; overflow: hidden; background: rgba(255, 255, 255, .04); }
  .wc-preset button { border: none; border-radius: 0; background: none; color: var(--dim); padding: 0 12px; height: 30px; font-size: .76rem; font-weight: 550; }
  .wc-preset button:hover { color: var(--text); background: rgba(255, 255, 255, .05); border-color: transparent; }
  .wc-preset.on { border-color: var(--accent-ln); background: var(--accent-bg); }
  .wc-preset.on button { color: var(--accent-soft); }
  .wc-preset .wc-x { padding: 0 8px; color: var(--faint); border-left: 1px solid var(--line); font-size: .66rem; }
  .wc-preset .wc-x:hover { color: var(--crit); background: var(--crit-bg); }
  .wc-state { margin: 0; font-size: .8rem; color: var(--dim); }
  .wc-state b { color: var(--text); }
  .wc-link { background: none; border: none; border-radius: 0; padding: 0 0 0 8px; color: var(--accent); font-size: .8rem; }
  .wc-link:hover { background: none; border-color: transparent; color: var(--accent-soft); text-decoration: underline; text-underline-offset: 2px; }
  input.wc-name { width: 220px; min-height: 0; height: 30px; font-size: .76rem; padding: 4px 9px; border-radius: 8px; }
  .wc-h { margin: 6px 0 0; font-size: .88rem; font-weight: 650; letter-spacing: -.025em; }
  .wc-h span { font-weight: 400; color: var(--faint); font-size: .72rem; letter-spacing: 0; margin-left: 6px; }
  .wc-chips { display: flex; flex-wrap: wrap; gap: 6px; }
  .wc-pick { display: inline-flex; align-items: center; gap: 7px; margin: 0; font-size: .76rem; color: var(--faint); white-space: nowrap; }
  .wc-pick select { font: inherit; font-size: .76rem; min-height: 30px; padding: 4px 28px 4px 9px; background-color: #111417; color: var(--text-2);
    border: 1px solid var(--line-strong); border-radius: 8px; max-width: 180px; }
  .wc-set { display: grid; grid-template-columns: 110px 1fr; gap: 8px 12px; align-items: start; }
  .wc-set > span { font-size: .66rem; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); padding-top: 7px; }
  .wc-preview .tb-scroll { max-height: 250px; border: 1px solid var(--line); border-radius: 10px; }
  .wc-preview .tb-td.name { cursor: default; }
  @media (max-width: 700px) { .wc-set { grid-template-columns: 1fr; } }
  .wc-chip { display: inline-flex; align-items: center; height: 26px; border-radius: 99px; padding: 0 11px; font-size: .74rem; background: rgba(255, 255, 255, .03);
    border: 1px solid var(--line); color: var(--dim); white-space: nowrap; }
  .wc-chip:hover { color: var(--text-2); border-color: var(--line-strong); background: rgba(255, 255, 255, .04); }
  .wc-chip.on { background: var(--accent-bg); border-color: var(--accent-ln); color: var(--accent-soft); }
  .wc-hint { margin: 0; font-size: .78rem; color: var(--faint); }
  .wc-hint b { color: var(--dim); }
  .wc-said { margin: 0; min-height: 1.3em; font-size: .8rem; color: var(--dim); }
  .wc-said.bad { color: var(--crit); }

  /* Movable headings say so; the pin and the name, first two, do not. */
  .wc-preview .tb-grid > button.tb-th:nth-child(n+3) { cursor: grab; touch-action: none; user-select: none; }
  .wc-preview .tb-grid > button.tb-th:nth-child(-n+2) { cursor: default; }
  .tb-grid > button.tb-th.wc-moving { opacity: .35; }
  .wc-drop { position: absolute; z-index: 6; width: 2px; border-radius: 99px; background: var(--accent); pointer-events: none;
    box-shadow: 0 0 0 1px rgba(67, 214, 231, .3), var(--glow); }
  .wc-ghost { position: fixed; z-index: 30; pointer-events: none; transform: translate(12px, 12px); padding: 0 11px; height: 28px; display: inline-flex; align-items: center;
    border-radius: 8px; background: var(--accent-bg); border: 1px solid var(--accent-ln); color: var(--accent-soft); font-size: .72rem; font-weight: 600;
    white-space: nowrap; box-shadow: var(--shadow-pop); backdrop-filter: blur(8px); }
  body.wc-dragging, body.wc-dragging * { cursor: grabbing !important; }

  /* A column's right edge, to drag for its width: a faint line on hovering the heading. */
  .tb-grid > button.tb-th .wc-size { position: absolute; top: 0; right: 0; bottom: 0; width: 7px; cursor: col-resize;
    touch-action: none; z-index: 1; }
  .tb-grid > button.tb-th .wc-size::after { content: ""; position: absolute; top: 5px; bottom: 5px; right: 2px; width: 1px;
    background: var(--line-strong); opacity: 0; transition: opacity .12s; }
  .tb-grid > button.tb-th:hover .wc-size::after { opacity: 1; }
  .tb-grid > button.tb-th .wc-size:hover::after { background: var(--accent); box-shadow: var(--glow); }
  body.wc-sizing, body.wc-sizing * { cursor: col-resize !important; user-select: none; }
  @media (prefers-reduced-motion: reduce) { .tb-grid > button.tb-th .wc-size::after { transition: none; } }`;
document.head.appendChild(style);

// After the hub's own scripts have run.
setTimeout(() => start().catch(() => {}), 0);
