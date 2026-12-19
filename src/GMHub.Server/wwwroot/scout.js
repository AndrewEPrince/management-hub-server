/**
 * The scouting page: this person's own list of players, and their own ratings of them.
 *
 * The list starts empty. A player is on it when this person added them with the search, when
 * the GM or an AGM assigned them (marked "Assigned to you"), or when this person has already
 * rated or written about them. The search finds players by name and never lists anyone
 * unasked. A player they added themselves and have entered nothing on can be taken off again;
 * an assigned one cannot.
 *
 * Wide screens: filters across the top, the player list down the left with the search
 * directly above it, and the rating sheet on the right with ten buttons per
 * category and the player's past seasons. Phones: the list first, then a rating screen with
 * a slider per category, each of which can be undone.
 *
 * The page is sent only what this person may see — their own players and their own
 * numbers, and never a player's tier or MMR. It has no other scouts' ratings or combined scores to show, and never shows the
 * scout their own averages or habits.
 */

// The phone's slider: moved only by its circle, so scrolling past a row of them rates nobody.
import { RatingSlider } from "./rating-slider.js";

const LABEL = { new: "not started", part: "in progress", done: "done" };

export async function scoutPage({ root, top, esc, get, post, live, gone }) {
  let data = null;
  let filter = "all";        // "all" | "new" | "part" | "done"
  let selected = null;       // entry id
  let screen = "list";       // phones only: "list" | "rate"
  // Where this person was before a refresh: the filter, the player, and on a phone whether
  // the rating screen was open. Kept for this browser tab only, and only ever what the page
  // itself chose; a player who has since been taken away simply is not found.
  const STAY_KEY = "gmhub.scout";
  try {
    const before = JSON.parse(sessionStorage.getItem(STAY_KEY) ?? "null");
    if (["all", "new", "part", "done"].includes(before?.filter)) filter = before.filter;
    if (Number.isInteger(before?.selected)) selected = before.selected;
    if (before?.screen === "rate" && selected != null) screen = "rate";
  } catch { /* private mode, or nothing kept */ }
  const remember = () => {
    try { sessionStorage.setItem(STAY_KEY, JSON.stringify({ filter, selected, screen })); } catch { /* private mode */ }
  };
  let flash = "", bad = false;
  let query = "", hits = null, searchTimer = null;
  let noteTimer = null, noteFor = null;
  const history = new Map(); // entry id -> { all, seasons } | "loading" | "failed"

  const phone = window.matchMedia("(max-width: 760px)");
  phone.onchange = () => render();

  // What there is to rate: the GM's scouting criteria ({ key, label }), sent with the players,
  // whose rows of ratings are in the same order. Everything on the page is tied to a criterion
  // by its key, never by its place in the row, so a change of the criteria while the page is
  // open can never put a rating under the wrong one.
  const crits = () => data?.criteria ?? [];
  const at = (key) => crits().findIndex((c) => c.key === key);
  const by = (attr, key) => [...root.querySelectorAll(`[${attr}]`)].find((x) => x.getAttribute(attr) === key);
  const stateOf = (p) => { const n = p.ratings.filter((r) => r != null).length; return n === 0 ? "new" : n >= crits().length ? "done" : "part"; };
  const chip = (p) => { const s = stateOf(p); return `<span class="st ${s === "new" ? "" : s}">${LABEL[s]}</span>`; };
  const shown = () => data.players.filter((p) => filter === "all" || stateOf(p) === filter);
  const byId = (id) => (id == null ? null : data.players.find((p) => p.id === id) ?? null);
  // The player shown: the one picked, or the first on the list when nobody is. Nobody at all
  // just after the one on screen left the list (see lost), until this person picks again.
  let nobody = false;
  const current = () => (nobody ? null : shown().find((p) => p.id === selected) ?? shown()[0] ?? null);
  // The player whose rating sheet is on screen. Everything entered on it — a note, a rating,
  // an undo — is theirs and nobody else's: it is looked up by this id, never by "the player
  // shown", which is somebody else once this one has been taken away.
  let drawnFor = null, drawnName = "";
  const drawn = () => byId(drawnFor);
  // Something changed that could not be drawn while this person was typing or dragging.
  let stale = false, pressing = false;
  // The last "was assigned to you" message, so it can be taken down when it stops being true.
  let announced = "";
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
      lost();
      render();
    }
  }

  /**
   * True when the player whose sheet is on screen is no longer on this person's list (taken
   * off them by the GM or an AGM, marked DND, off the longlist, out of their tiers). Their
   * sheet is put away and the page says so: never somebody else's sheet in its place, where
   * the next thing typed or rated would land on the wrong player. The caller draws the page.
   */
  function lost() {
    if (drawnFor == null || byId(drawnFor)) return false;
    clearTimeout(noteTimer);
    noteFor = null;
    selected = null; nobody = true; screen = "list";
    say(`${drawnName} is no longer on your list.`);
    drawnFor = null;
    return true;
  }

  const rate = (p, key, value) => {
    const i = at(key);
    if (i >= 0) p.ratings[i] = value;
    // Sent even for a criterion this page no longer has: the server says why not, and the
    // page then shows what there is to rate now.
    return save(() => post("/api/scout/rating", { entryId: p.id, category: key, value }));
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

  /** The search sits directly above the player list, since adding someone puts them in it.
   *  It is the only way to find a player: nobody is listed until a name is typed. */
  const search = () => `<div class="add"><input id="q" type="text" placeholder="search for a player to add…" value="${esc(query)}"
      autocomplete="off" spellcheck="false" aria-label="Search for a player to add to your list"><div id="results">${results()}</div></div>`;

  // A result is a name and nothing else. One already on this person's own list says so; the
  // search never says who else the franchise is looking at.
  function results() {
    if (hits == null) return "";
    if (!hits.length) return `<div class="results"><div class="res"><span class="dim">No player you can add by that name.</span></div></div>`;
    return `<div class="results">${hits.map((h) => `
      <div class="res ${h.state === "ok" ? "" : "have"}"><span class="nm">${esc(h.name)}</span>
        <span class="sp"></span>
        ${h.state === "ok" ? `<button class="go" data-add="${esc(h.rscId)}" data-name="${esc(h.name)}">Add</button>`
          : `<span class="meta">on your list</span>`}</div>`).join("")}</div>`;
  }

  // A player the GM or an AGM gave this person says so, here and on their rating screen.
  const tag = (p) => (p.assigned ? `<small class="asg">Assigned to you</small>` : "");

  const listRows = () => shown().length
    ? shown().map((p) => `<button class="li ${!phone.matches && current() === p ? "sel" : ""}" data-pick="${p.id}">
        <span><span class="nm">${esc(p.name)}</span>${tag(p)}</span><span class="sp"></span>${chip(p)}</button>`).join("")
    : `<p class="empty">${data.players.length ? "No players match this filter."
      : "Nobody on your list yet. Search above to add a player. Players your GM assigns you show up here by themselves."}</p>`;

  // Taking a player off the list: only one this person added themselves and has entered
  // nothing on (the server holds the same rule). Nothing is lost; the search puts them back.
  const canDrop = (p) => p.canRemove && !p.ratings.some((r) => r != null) && !(p.note ?? "").trim();
  const drop = (p) => (canDrop(p) ? `<div class="row dropline"><button class="quiet" data-drop="${p.id}">Take off my list</button>
      <span class="meta">You added ${esc(p.name)} yourself. Search puts them back.</span></div>` : "");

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
  const desktopRating = (p) => `<div class="row"><h2>${esc(p.name)}</h2>${tag(p)}<span class="sp"></span>${chip(p)}</div>
    ${crits().map((c, i) => `<div class="cat"><span>${esc(c.label)}</span><div class="keys">${[1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map((n) =>
      `<button class="${p.ratings[i] === n ? "on" : ""}" data-cat="${esc(c.key)}" data-n="${n}" aria-pressed="${p.ratings[i] === n}">${n}</button>`).join("")}</div></div>`).join("")}
    ${notes(p)}<span class="h5">Past seasons</span><div id="hist">${historyTable(p.id)}</div>${drop(p)}${nav(p)}`;

  // Phones: one slider per category. A slider always sits somewhere, so an unrated category
  // is greyed and shows a dash until it is touched — otherwise "not rated" would look like 5.
  // Only the slider's circle moves it (rating-slider.js), so the page scrolls from anywhere
  // else, the line included, and the notes under the sliders can be reached without rating.
  const phoneRating = (p) => `<button class="back" data-back>◂ all players</button>
    <div class="row"><div class="pname"><h2>${esc(p.name)}</h2>${tag(p)}</div><span class="sp"></span>${chip(p)}</div>
    ${crits().map((c, i) => { const v = p.ratings[i]; return `<div class="slide"><div class="row"><span class="what">${esc(c.label)}</span>
        <span class="row"><button class="undo" data-undo="${esc(c.key)}" ${v == null ? "hidden" : ""} aria-label="Undo the ${esc(c.label)} rating">undo</button>
          <output data-out="${esc(c.key)}" class="${v == null ? "unset" : ""}">${v ?? "–"}</output></span></div>
      <rating-slider min="1" max="10" value="${v ?? ""}" data-slide="${esc(c.key)}" label="${esc(c.label)}, 1 to 10"></rating-slider>
      <div class="ticks"><span>1</span><span>10</span></div></div>`; }).join("")}
    ${notes(p)}
    ${p.ratings.some((r) => r != null) ? `<div class="row"><button data-undoall>Undo all ratings for ${esc(p.name)}</button></div>` : ""}${drop(p)}${nav(p)}`;

  const pane = (p) => (p ? desktopRating(p) : `<p class="empty">Pick a player on the left.</p>`);
  const sheet = (p) => { drawnFor = p?.id ?? null; drawnName = p?.name ?? ""; };

  function render() {
    stale = false;
    const p = current();
    if (p) selected = p.id;
    sheet(null);
    // A slider being worked with the keyboard keeps the cursor through the redraw.
    const held = root.contains(document.activeElement) ? document.activeElement.closest("rating-slider")?.dataset.slide : null;
    const flashLine = `<p class="flash ${bad ? "bad" : ""}" role="status">${esc(flash)}</p>`;
    let body;
    if (!data.canScout) {
      // Nothing to filter, list or search: a scout given nobody has nothing they can do yet.
      screen = "list";
      body = `${bar()}<div class="blank"><p>Nothing to scout yet :(</p>
        <span>Ask your GM or an AGM to give you a tier to scout. This page will update by itself when they do.</span></div>`;
    } else if (!phone.matches) {
      body = `${bar()}${filters()}<div class="split"><div class="list">${search()}${listRows()}</div>
        <div class="pane">${pane(p)}</div></div>`;
      sheet(p);
      if (p) loadHistory(p.id);
    } else if (screen === "rate" && p) {
      body = `${bar()}<div class="pane">${phoneRating(p)}</div>`;
      sheet(p);
    } else {
      screen = "list";
      body = `${bar()}${filters()}<div>${search()}${listRows()}</div>`;
    }
    root.innerHTML = `${top()}<div class="scoutapp">${body}</div>${flashLine}`;
    if (held != null) by("data-slide", held)?.querySelector('[role="slider"]')?.focus({ preventScroll: true });
    remember();
  }

  const showFlash = () => {
    const line = root.querySelector(".flash");
    if (line) { line.textContent = flash; line.classList.toggle("bad", bad); }
  };

  /**
   * Draws everything but the search box, which is left exactly as it is: the cursor is in it.
   * The count, the list under the search, the message, and on a wide screen the sheet beside
   * the list (nothing is being typed there while the cursor is in the search).
   */
  function renderAroundSearch() {
    const add = root.querySelector(".add"), count = root.querySelector(".sbar");
    if (!data.canScout || !add || !count) return render();
    const p = current();
    if (p) selected = p.id;
    count.outerHTML = bar();
    while (add.nextSibling) add.nextSibling.remove();
    add.insertAdjacentHTML("afterend", listRows());
    const side = phone.matches ? null : root.querySelector(".pane");
    if (side) { side.innerHTML = pane(p); sheet(p); if (p) loadHistory(p.id); }
    showFlash();
    stale = false;
    remember();
  }

  const typingIn = () => {
    const a = document.activeElement;
    return a && root.contains(a) && ["INPUT", "TEXTAREA"].includes(a.tagName) ? a : null;
  };

  // A change that came while a note was being typed is drawn once the note is left — but not
  // under a finger or a mouse button that is down: the button it is on would be replaced
  // before the press became a click. (A click draws the page itself.)
  root.addEventListener("pointerdown", () => { pressing = true; }, true);
  for (const up of ["pointerup", "pointercancel"]) window.addEventListener(up, () => { pressing = false; }, true);
  function settle() {
    setTimeout(() => {
      if (!stale || !data) return;
      if (pressing) return settle();
      if (RatingSlider.dragging || typingIn()?.id === "note") return;
      if (typingIn()?.id === "q") renderAroundSearch(); else render();
    }, 300);
  }

  // ---- what the person does ----

  root.addEventListener("click", async (e) => {
    const b = e.target.closest("button");
    if (!b || !data) return;
    // Ratings and undo are for the player whose sheet this is, if they are still on the list.
    const d = b.dataset, p = drawn();
    const mine = ["filter", "pick", "back", "add", "drop", "undo", "undoall", "cat", "step"].some((k) => k in d);
    if (!mine) return;
    flushNote();
    say("");
    nobody = false;

    if (d.filter) filter = d.filter;
    else if (d.pick) { selected = Number(d.pick); if (phone.matches) screen = "rate"; }
    else if ("back" in d) screen = "list";
    else if (d.add) {
      try {
        const res = await post("/api/scout/add", { rscId: d.add });
        await load();
        if (data.players.some((x) => x.id === res.id)) selected = res.id;
        query = ""; hits = null; filter = "all";
        say(res.added ? `${d.name} added to your list.` : `${d.name} is already on your list.`);
      } catch (err) { say(err.message, true); }
    }
    else if (d.drop) {
      // The server decides (it refuses a player who was assigned, or has anything entered,
      // and says which); either way the list is read again and shown as it really is.
      const id = Number(d.drop), who = data.players.find((x) => x.id === id), name = who?.name ?? "That player";
      // Something typed since the button was drawn (a note, say) is work: they stay.
      let refused = who && !canDrop(who) ? "You have rated or written about them, so they stay on your list." : null;
      if (!refused) { try { await post("/api/scout/remove", { entryId: id }); } catch (err) { refused = err.message; } }
      try { await load(); } catch { return gone(); }
      if (refused) say(refused, true);
      else { history.delete(id); selected = null; screen = "list"; say(`${name} taken off your list.`); }
    }
    else if (d.undo != null && p) rate(p, d.undo, null);
    else if ("undoall" in d && p) crits().forEach((c, i) => { if (p.ratings[i] != null) rate(p, c.key, null); });
    else if (d.cat != null && p) { const n = Number(d.n); rate(p, d.cat, p.ratings[at(d.cat)] === n ? null : n); }
    else if (d.step) {
      const list = shown(), next = list[list.findIndex((x) => x.id === drawnFor) + Number(d.step)];
      if (next) selected = next.id;
    }
    render();
    // On a phone a player's rating screen opens at its top, not as far down as the list (or
    // the last player's screen) had been scrolled.
    if (phone.matches && (d.pick || d.step)) window.scrollTo(0, 0);
  });

  root.addEventListener("input", (e) => {
    // What is typed or slid on a sheet is for the player it was drawn for. If they have left
    // the list since, it is for nobody: never for whoever is shown next.
    const t = e.target, p = drawn();
    if (t.id === "q") {
      query = t.value;
      clearTimeout(searchTimer);
      // Only the result box is redrawn, so the search box keeps its cursor while typing.
      const show = () => { const box = root.querySelector("#results"); if (box) box.innerHTML = results(); };
      const asked = query, letters = asked.trim().length;
      // A search wants two letters. One letter is asked about too, since a player's whole name
      // can be one letter, but it finds only that player, and says nothing when there is none.
      if (letters < 2) { hits = null; show(); }
      if (!letters) return;
      searchTimer = setTimeout(async () => {
        try {
          const found = (await get(`/api/scout/search?q=${encodeURIComponent(asked)}`)).results;
          if (asked === query) { hits = letters < 2 && !found.length ? null : found; show(); }
        }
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
      // The value is null when the rating was cleared with the keyboard. Only what is shown
      // changes here: the rating itself is set when the finger lifts ("change", below), so a
      // drag that is cancelled, or redrawn away, leaves nothing behind that was never saved.
      const key = t.dataset.slide, v = t.value;
      const o = by("data-out", key);
      if (o) { o.textContent = v ?? "–"; o.classList.toggle("unset", v == null); }
      const u = by("data-undo", key);
      if (u) u.hidden = v == null;
    }
  });

  // Saved when the finger lifts from the slider's circle (or per key). A press and release on
  // an untouched circle gives the value it rests on.
  root.addEventListener("change", (e) => {
    const t = e.target, p = drawn();
    if (t.dataset?.slide == null || !p) return;
    rate(p, t.dataset.slide, t.value);
    // Not redrawn while another slider is still held: that would take it from under the finger.
    if (!RatingSlider.dragging) render();
  });

  root.addEventListener("focusout", (e) => { if (e.target.id === "note") { flushNote(); if (stale) settle(); } });

  // Told by the server that something changed — players given or taken away, a player added
  // by someone else. Not redrawn while this person is in the middle of typing a note, or has a
  // finger on a slider: the redraw would replace the slider under it and the drag would be
  // lost. While the cursor is in the search box, everything around the box is drawn.
  live(async () => {
    const before = data?.criteriaRev;
    // What is in the note box this moment: newer than anything the server could send back.
    const box = root.querySelector("#note");
    const noteOf = box ? drawnFor : null, typed = box?.value, caret = box?.selectionStart;
    const inNote = box != null && document.activeElement === box;
    // Who was assigned to this person before, so a player given to them just now is announced.
    const had = new Set((data?.players ?? []).filter((p) => p.assigned).map((p) => p.id));
    try { await load(); } catch { return gone(); }
    const given = data.players.filter((p) => p.assigned && !had.has(p.id));
    // A message about players given earlier is not left up once one has been taken back.
    const still = new Set(data.players.filter((p) => p.assigned).map((p) => p.id));
    if (flash && flash === announced && [...had].some((id) => !still.has(id))) say("");
    if (given.length) say(given.length === 1 ? `${given[0].name} was assigned to you.` : `${given.length} players were assigned to you.`);
    announced = given.length ? flash : announced;
    // The player whose sheet is open was taken away: the sheet goes, whatever is being done
    // on it, since nothing entered there can be saved any more.
    const taken = lost();
    if (before != null && data.criteriaRev !== before) {
      // The GM changed what there is to rate. The rows on screen are the old ones, so the page
      // is drawn again whatever the person is doing, with what they typed in the note kept. A
      // slider's circle being held is let go first.
      const kept = noteOf != null ? data.players.find((p) => p.id === noteOf) : null;
      if (kept && typed != null) kept.note = typed;
      say("Your GM changed the scouting criteria.");
      const redraw = () => {
        if (RatingSlider.dragging) { setTimeout(redraw, 300); return; }
        render();
        const again = root.querySelector("#note");
        if (inNote && again && current()?.id === noteOf) { again.focus({ preventScroll: true }); again.setSelectionRange(caret, caret); }
      };
      redraw();
      return;
    }
    const typing = typingIn();
    if (taken) {
      // The search box, if the cursor was in it, has it again.
      const caretQ = typing?.id === "q" ? typing.selectionStart : null;
      render();
      if (caretQ != null) { const q = root.querySelector("#q"); q?.focus({ preventScroll: true }); q?.setSelectionRange(caretQ, caretQ); }
      return;
    }
    // In the search box: everything around it is drawn, and the box is left alone.
    if (typing?.id === "q" && !RatingSlider.dragging) { renderAroundSearch(); return; }
    if (!typing && !RatingSlider.dragging) { render(); return; }
    // Typing a note, or a finger on a slider: only the message is shown now. The rest is
    // drawn when the note is left or the slider let go.
    stale = true;
    showFlash();
  });

  try { await load(); } catch (err) {
    root.innerHTML = `${top()}<section class="card"><h1>Scouting</h1><p class="bad">${esc(err.message)}</p></section>`;
    return;
  }
  // The rating screen opens again only for the very player it was open on. If they are no
  // longer this person's to scout, the list is shown, not somebody else's rating screen.
  if (screen === "rate" && !shown().some((p) => p.id === selected)) screen = "list";
  render();
}
