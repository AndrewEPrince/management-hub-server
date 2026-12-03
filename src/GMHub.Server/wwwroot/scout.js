/**
 * The scouting page: the longlist players this person has been given, and their own ratings.
 *
 * Wide screens: filters across the top, the player list down the left with the "add a
 * player" search directly above it, and the rating sheet on the right with ten buttons per
 * category and the player's past seasons. Phones: the list first, then a rating screen with
 * a slider per category, each of which can be undone.
 *
 * The page is sent only what this person may see — their own players and their own
 * numbers, and never a player's tier or MMR. It has no other scouts' ratings or combined scores to show, and never shows the
 * scout their own averages or habits.
 */

const CATS = [
  ["possession", "Possession"],
  ["defRotations", "Defensive rotations"],
  ["offRotations", "Offensive rotations"],
  ["personality", "Personality"],
  ["decisionMaking", "Decision making"],
];
const LABEL = { new: "not started", part: "in progress", done: "done" };

export async function scoutPage({ root, top, esc, get, post, live, gone }) {
  let data = null;
  let filter = "all";        // "all" | "new" | "part" | "done"
  let selected = null;       // entry id
  let screen = "list";       // phones only: "list" | "rate"
  let flash = "", bad = false;
  let query = "", hits = null, searchTimer = null;
  let noteTimer = null, noteFor = null;
  const history = new Map(); // entry id -> { all, seasons } | "loading" | "failed"

  const phone = window.matchMedia("(max-width: 720px)");
  phone.onchange = () => render();

  const stateOf = (p) => { const n = p.ratings.filter((r) => r != null).length; return n === 0 ? "new" : n === CATS.length ? "done" : "part"; };
  const chip = (p) => { const s = stateOf(p); return `<span class="st ${s === "new" ? "" : s}">${LABEL[s]}</span>`; };
  const shown = () => data.players.filter((p) => filter === "all" || stateOf(p) === filter);
  const current = () => shown().find((p) => p.id === selected) ?? shown()[0] ?? null;
  const say = (message, isBad = false) => { flash = message; bad = isBad; };

  // ---- talking to the server ----

  async function load() {
    const fresh = await get("/api/scout");
    // A note being typed right now is newer than anything the server has.
    const typing = noteFor != null ? data?.players.find((p) => p.id === noteFor) : null;
    if (typing) { const same = fresh.players.find((p) => p.id === typing.id); if (same) same.note = typing.note; }
    data = fresh;
  }

  /** Saves, and if the server refuses, says so and shows what the server really has. */
  async function save(doIt) {
    try { await doIt(); }
    catch (err) {
      say(err.message, true);
      try { await load(); } catch { return gone(); }
      render();
    }
  }

  const rate = (p, i, value) => {
    p.ratings[i] = value;
    return save(() => post("/api/scout/rating", { entryId: p.id, category: CATS[i][0], value }));
  };

  function flushNote() {
    clearTimeout(noteTimer);
    const p = noteFor != null ? data.players.find((x) => x.id === noteFor) : null;
    noteFor = null;
    if (p) save(() => post("/api/scout/note", { entryId: p.id, note: p.note }));
  }

  async function loadHistory(id) {
    if (history.has(id)) return;
    history.set(id, "loading");
    try { history.set(id, await get(`/api/scout/history/${id}`)); } catch { history.set(id, "failed"); }
    const box = root.querySelector("#hist");
    if (box && current()?.id === id) box.innerHTML = historyTable(id);
  }

  // ---- pieces of the page ----

  function bar() {
    const all = data.players, done = all.filter((p) => stateOf(p) === "done").length;
    return `<div class="sbar"><b>Scouting${data.franchise ? ` for ${esc(data.franchise)}` : ""}</b><span class="sp"></span>
      <span class="meta">${done} of ${all.length} scouted</span>
      <span class="prog"><i style="width:${all.length ? done / all.length * 100 : 0}%"></i></span></div>`;
  }

  function filters() {
    const f = (k, label) => `<button class="${filter === k ? "on" : ""}" data-filter="${esc(k)}">${esc(label)}</button>`;
    return `<div class="filters">${f("all", "All")}<span class="sep"></span>${f("new", "Not started")}${f("part", "In progress")}${f("done", "Done")}</div>`;
  }

  /** The search sits directly above the player list, since adding someone puts them in it. */
  const search = () => `<div class="add"><input id="q" type="text" placeholder="add a player…" value="${esc(query)}"
      autocomplete="off" spellcheck="false" aria-label="Search for a player to add"><div id="results">${results()}</div></div>`;

  function results() {
    if (hits == null) return "";
    if (!hits.length) return `<div class="results"><div class="res"><span class="dim">No player by that name.</span></div></div>`;
    return `<div class="results">${hits.map((h) => `
      <div class="res ${h.state === "ok" ? "" : "no"}"><span class="nm">${esc(h.name)}</span>
        <span class="sp"></span>
        ${h.state === "ok" ? `<button class="go" data-add="${esc(h.rscId)}" data-name="${esc(h.name)}">Add</button>`
          : `<span class="meta">${h.state === "listed" ? "already listed" : "not yours to add"}</span>`}</div>`).join("")}</div>`;
  }

  const listRows = () => shown().length
    ? shown().map((p) => `<button class="li ${!phone.matches && current() === p ? "sel" : ""}" data-pick="${p.id}">
        <span><span class="nm">${esc(p.name)}</span></span><span class="sp"></span>${chip(p)}</button>`).join("")
    : `<p class="empty">${data.players.length ? "No players match this filter." : "Nobody on your list yet. Add a player with the search above."}</p>`;

  const num = (v, digits) => v == null ? "–" : Number(v).toFixed(digits);
  const seasonRow = (s, cls = "") => `<tr class="${cls}"><td>${esc(s.season)}</td>
    <td>${s.gp ?? "–"}</td><td>${s.wins ?? "–"}–${s.losses ?? "–"}</td><td>${s.winPct == null ? "–" : `${(s.winPct * 100).toFixed(1)}%`}</td>
    <td>${num(s.sbv, 1)}</td><td>${num(s.goals, 2)}</td><td>${num(s.assists, 2)}</td><td>${num(s.saves, 2)}</td></tr>`;

  function historyTable(id) {
    const h = history.get(id);
    if (!h || h === "loading") return `<p class="meta">loading past seasons…</p>`;
    if (h === "failed") return `<p class="meta">Past seasons could not be loaded.</p>`;
    if (!h.seasons.length) return `<p class="meta">No past seasons on record.</p>`;
    return `<div class="tbl"><table><thead><tr><th>Season</th><th>GP</th><th>W–L</th><th>Win%</th><th>SBV</th><th>G</th><th>A</th><th>Sv</th></tr></thead>
      <tbody>${h.all ? seasonRow(h.all, "avg") : ""}${h.seasons.map((s) => seasonRow(s)).join("")}</tbody></table></div>
      <span class="meta">${h.seasons.length} season${h.seasons.length === 1 ? "" : "s"}.${h.seasons.length > 3 ? " Scroll the table to see them all." : ""}</span>`;
  }

  function nav(p) {
    const list = shown(), at = list.indexOf(p);
    return `<div class="row"><button data-step="-1" ${at <= 0 ? "disabled" : ""}>◂ previous</button><span class="sp"></span>
      <span class="meta">${at + 1} of ${list.length}</span><span class="sp"></span>
      <button class="go" data-step="1" ${at >= list.length - 1 ? "disabled" : ""}>next player ▸</button></div>`;
  }

  const notes = (p) => `<textarea id="note" placeholder="notes…" aria-label="Notes on ${esc(p.name)}" maxlength="4000">${esc(p.note)}</textarea>`;

  // Wide screens: ten buttons per category. Pressing the lit one again clears it.
  const desktopRating = (p) => `<div class="row"><h2>${esc(p.name)}</h2><span class="sp"></span>${chip(p)}</div>
    ${CATS.map(([, label], i) => `<div class="cat"><span>${label}</span><div class="keys">${[1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map((n) =>
      `<button class="${p.ratings[i] === n ? "on" : ""}" data-cat="${i}" data-n="${n}" aria-pressed="${p.ratings[i] === n}">${n}</button>`).join("")}</div></div>`).join("")}
    ${notes(p)}<span class="h5">Past seasons</span><div id="hist">${historyTable(p.id)}</div>${nav(p)}`;

  // Phones: one slider per category. A slider always sits somewhere, so an unrated category
  // is greyed and shows a dash until it is touched — otherwise "not rated" would look like 5.
  const phoneRating = (p) => `<button class="back" data-back>◂ all players</button>
    <div class="row"><h2>${esc(p.name)}</h2><span class="sp"></span>${chip(p)}</div>
    ${CATS.map(([, label], i) => { const v = p.ratings[i]; return `<div class="slide"><div class="row"><span>${label}</span>
        <span class="row"><button class="undo" id="u${i}" data-undo="${i}" ${v == null ? "hidden" : ""} aria-label="Undo the ${label} rating">undo</button>
          <output id="o${i}" class="${v == null ? "unset" : ""}">${v ?? "–"}</output></span></div>
      <input type="range" min="1" max="10" step="1" value="${v ?? 5}" class="${v == null ? "unset" : ""}" data-slide="${i}" aria-label="${label}, 1 to 10">
      <div class="ticks"><span>1</span><span>10</span></div></div>`; }).join("")}
    ${notes(p)}
    ${p.ratings.some((r) => r != null) ? `<div class="row"><button data-undoall>Undo all ratings for ${esc(p.name)}</button></div>` : ""}${nav(p)}`;

  function render() {
    const p = current();
    if (p) selected = p.id;
    const flashLine = `<p class="flash ${bad ? "bad" : ""}" role="status">${esc(flash)}</p>`;
    let body;
    if (!data.canScout) {
      // Nothing to filter, list or search: a scout given nobody has nothing they can do yet.
      screen = "list";
      body = `${bar()}<div class="blank"><p>No players assigned :(</p>
        <span>Ask your GM or an AGM to give you players to scout. This page will update by itself when they do.</span></div>`;
    } else if (!phone.matches) {
      body = `${bar()}${filters()}<div class="split"><div class="list">${search()}${listRows()}</div>
        <div class="pane">${p ? desktopRating(p) : `<p class="empty">Pick a player on the left.</p>`}</div></div>`;
      if (p) loadHistory(p.id);
    } else if (screen === "rate" && p) {
      body = `${bar()}<div class="pane">${phoneRating(p)}</div>`;
    } else {
      screen = "list";
      body = `${bar()}${filters()}<div>${search()}${listRows()}</div>`;
    }
    root.innerHTML = `${top()}<div class="scoutapp">${body}</div>${flashLine}`;
  }

  // ---- what the person does ----

  root.addEventListener("click", async (e) => {
    const b = e.target.closest("button");
    if (!b || !data) return;
    const d = b.dataset, p = current();
    const mine = ["filter", "pick", "back", "add", "undo", "undoall", "cat", "step"].some((k) => k in d);
    if (!mine) return;
    flushNote();
    say("");

    if (d.filter) filter = d.filter;
    else if (d.pick) { selected = Number(d.pick); if (phone.matches) screen = "rate"; }
    else if ("back" in d) screen = "list";
    else if (d.add) {
      try {
        await post("/api/scout/add", { rscId: d.add });
        await load();
        const added = data.players.find((x) => x.name === d.name);
        if (added) selected = added.id;
        query = ""; hits = null; filter = "all";
        say(`${d.name} added to the longlist.`);
      } catch (err) { say(err.message, true); }
    }
    else if (d.undo != null && p) rate(p, Number(d.undo), null);
    else if ("undoall" in d && p) p.ratings.forEach((r, i) => { if (r != null) rate(p, i, null); });
    else if (d.cat != null && p) { const i = Number(d.cat), n = Number(d.n); rate(p, i, p.ratings[i] === n ? null : n); }
    else if (d.step && p) { const list = shown(); selected = list[list.indexOf(p) + Number(d.step)].id; }
    render();
  });

  root.addEventListener("input", (e) => {
    const t = e.target, p = current();
    if (t.id === "q") {
      query = t.value;
      clearTimeout(searchTimer);
      // Only the result box is redrawn, so the search box keeps its cursor while typing.
      const show = () => { const box = root.querySelector("#results"); if (box) box.innerHTML = results(); };
      if (query.trim().length < 2) { hits = null; show(); return; }
      searchTimer = setTimeout(async () => {
        const asked = query;
        try { const found = (await get(`/api/scout/search?q=${encodeURIComponent(asked)}`)).results; if (asked === query) { hits = found; show(); } }
        catch { /* the next keystroke tries again */ }
      }, 200);
    }
    else if (t.id === "note" && p) {
      p.note = t.value;
      noteFor = p.id;
      clearTimeout(noteTimer);
      noteTimer = setTimeout(flushNote, 700);
    }
    else if (t.dataset.slide != null && p) {
      // Updated in place rather than redrawn, so the thumb is not pulled out from under a finger.
      const i = Number(t.dataset.slide);
      p.ratings[i] = Number(t.value);
      t.classList.remove("unset");
      const o = root.querySelector(`#o${i}`); o.textContent = t.value; o.classList.remove("unset");
      root.querySelector(`#u${i}`).hidden = false;
    }
  });

  // Saved when the finger lifts. This also catches a tap on an untouched slider that lands on
  // its resting value, which moves nothing and so fires no "input".
  root.addEventListener("change", (e) => {
    const t = e.target, p = current();
    if (t.dataset?.slide == null || !p) return;
    rate(p, Number(t.dataset.slide), Number(t.value));
    render();
  });

  root.addEventListener("focusout", (e) => { if (e.target.id === "note") flushNote(); });

  // Told by the server that something changed — players given or taken away, a player added
  // by someone else. Not redrawn while this person is in the middle of typing.
  live(async () => {
    try { await load(); } catch { return gone(); }
    const typing = ["INPUT", "TEXTAREA"].includes(document.activeElement?.tagName) && root.contains(document.activeElement);
    if (!typing) render();
  });

  try { await load(); } catch (err) {
    root.innerHTML = `${top()}<section class="card"><h1>Scouting</h1><p class="bad">${esc(err.message)}</p></section>`;
    return;
  }
  render();
}
