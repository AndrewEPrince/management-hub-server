// Settings > Scouting — a browser-version addition (served as /hub/scripts/web-criteria.js).
//
// The scouting criteria are what scouts rate a player on. There used to be five, fixed. Here
// the GM renames them, adds more (eight at most), removes some, and puts them in order. Only
// the GM is shown this section, and the server refuses these changes from anyone else.
//
// What each change does to ratings already made is said on the page in plain words, because
// that is the question a GM has before pressing anything:
//   - renaming and reordering change no rating;
//   - removing takes a criterion off every page and out of every score, and keeps its ratings,
//     so it can be brought back whole from the list of removed ones;
//   - "delete for good" is the only thing that destroys ratings. It is offered only on a
//     criterion already removed, and says how many ratings will go before it does anything.
//
// The server keeps all of it (see ScoutCriteria.cs); this file shows it. Every name here is
// typed by the GM, so it is escaped wherever it is printed.

import { on } from "./bridge.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;
const ET_DAY = new Intl.DateTimeFormat("en-GB", { timeZone: "America/New_York", day: "numeric", month: "short" });
const dayOf = (iso) => { const d = new Date(iso ?? ""); return Number.isNaN(d.getTime()) ? "" : ET_DAY.format(d); };

/** "12 ratings from 3 scouts", or "no ratings yet". */
const held = (c) => (c.ratings ? `${plural(c.ratings, "rating", "ratings")} from ${plural(c.scouts, "scout", "scouts")}` : "no ratings yet");

/**
 * A short name from the full one, as the server will give it when the box is left empty (see
 * ScoutCriteria.SuggestShort, which this follows step for step): its first three letters or
 * digits; if a criterion in use has that, the first letter of each word; failing that, two
 * letters and a digit. Empty while there is no name.
 */
function shortFrom(label, taken, minShort = 2, maxShort = 4) {
  const text = String(label ?? "").trim();
  if (!text) return "";
  const used = new Set(taken.map((s) => String(s).toUpperCase()));
  const isLetter = (ch) => /[\p{L}\p{N}]/u.test(ch);
  let letters = [...text].filter(isLetter).join("").toUpperCase();
  if (letters.length < 2) letters = (letters + "CR").slice(0, 2);
  const first = letters.slice(0, 3);
  if (!used.has(first)) return first;
  const initials = text.split(" ").filter(Boolean).map((w) => [...w].find(isLetter) ?? "").join("").slice(0, maxShort).toUpperCase();
  if (initials.length >= minShort && !used.has(initials)) return initials;
  for (let n = 2; n < 100; n++) {
    const numbered = letters.slice(0, 2) + n;
    if (numbered.length <= maxShort && !used.has(numbered)) return numbered;
  }
  return first;
}

async function ask(url, body) {
  const res = await fetch(url, body === undefined ? { cache: "no-store" } : {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  const out = await res.json().catch(() => ({}));
  if (res.status === 401) { window.location.replace("/"); return new Promise(() => {}); }
  if (!res.ok) {
    const err = new Error(out.error ?? `The server said no (${res.status}).`);
    err.state = out.state;
    throw err;
  }
  return out;
}

/**
 * The Scouting section, drawn into `host`: the space under the section's heading.
 */
export function mountCriteriaSettings(host) {
  host.classList.add("wcr");
  host.innerHTML = `<p class="set-hint">loading…</p>`;

  let state = null;       // { criteria, removed, rev, max, maxLabel, minShort, maxShort }
  let asking = null;      // the question open now: { kind: "remove" | "delete" | "match", key, … }
  let busy = false;
  let stale = false;      // changed elsewhere while something here was being typed
  let said = "", bad = false;

  const section = () => host.closest(".set-block");
  const say = (text, isBad = false) => {
    said = text; bad = isBad;
    const line = host.querySelector(".wcr-said");
    if (line) { line.textContent = text; line.classList.toggle("bad", isBad); }
  };

  // ---- drawing ----

  function row(c, i, n) {
    const sure = asking?.kind === "remove" && asking.key === c.key;
    return `<li class="wcr-row" data-key="${esc(c.key)}">
      <span class="wcr-at" aria-hidden="true">${i + 1}</span>
      <span class="wcr-move">
        <button type="button" data-wcr="up" ${i === 0 ? "disabled" : ""} aria-label="Move ${esc(c.label)} up" title="Move up">↑</button>
        <button type="button" data-wcr="down" ${i === n - 1 ? "disabled" : ""} aria-label="Move ${esc(c.label)} down" title="Move down">↓</button>
      </span>
      <input type="text" class="wcr-label" value="${esc(c.label)}" data-was="${esc(c.label)}" maxlength="${state.maxLabel}"
             autocomplete="off" spellcheck="true" aria-label="Name of criterion ${i + 1}">
      <input type="text" class="wcr-short" value="${esc(c.short)}" data-was="${esc(c.short)}" maxlength="${state.maxShort}"
             autocomplete="off" spellcheck="false" autocapitalize="characters" aria-label="Short name of ${esc(c.label)}, ${state.minShort} to ${state.maxShort} letters"
             title="The short name the cards show">
      <span class="wcr-n">${esc(held(c))}</span>
      <span class="wcr-acts">
        <button type="button" class="wcr-go" data-wcr="save" hidden>Save name</button>
        <button type="button" data-wcr="undo" hidden>Cancel</button>
        <button type="button" data-wcr="remove" ${n <= 1 ? `disabled title="Scouts need at least one criterion. Add another first."` : `title="Take ${esc(c.label)} off every page. Its ratings are kept."`}>Remove</button>
      </span>
      ${sure ? `<div class="wcr-ask" role="alertdialog" aria-label="Remove ${esc(c.label)}?">
        <span><b>Remove ${esc(c.label)}?</b> It leaves every page and every score.
          ${c.ratings ? `Its ${esc(held(c))} are kept` : "Nobody has rated it"}, and you can bring it back from “Removed criteria” below.</span>
        <button type="button" class="wcr-warn" data-wcr="remove-yes">Remove</button><button type="button" data-wcr="ask-no">Keep it</button>
      </div>` : ""}
    </li>`;
  }

  function removedRow(c) {
    const sure = asking?.kind === "delete" && asking.key === c.key;
    const when = dayOf(c.removedAt);
    return `<li class="wcr-gone" data-key="${esc(c.key)}">
      <span class="wcr-gname"><b>${esc(c.label)}</b> <i>${esc(c.short)}</i></span>
      <span class="wcr-n">${esc(held(c))}${when ? ` · removed ${esc(when)}${c.removedBy ? ` by ${esc(c.removedBy)}` : ""}` : ""}</span>
      <span class="wcr-acts">
        <button type="button" class="wcr-go" data-wcr="restore" title="Put ${esc(c.label)} back in use, at the end, with its ratings">Bring back</button>
        <button type="button" class="wcr-bad" data-wcr="delete">Delete for good…</button>
      </span>
      ${sure ? `<div class="wcr-ask bad" role="alertdialog" aria-label="Delete ${esc(c.label)} for good?">
        <span><b>Delete ${esc(c.label)} for good?</b>
          ${c.ratings ? `This destroys ${esc(held(c))}. They cannot be brought back.` : "Nobody has rated it, so no ratings are lost. It cannot be brought back."}</span>
        <button type="button" class="wcr-bad solid" data-wcr="delete-yes">${c.ratings ? `Delete ${esc(plural(c.ratings, "rating", "ratings"))}` : "Delete for good"}</button><button type="button" data-wcr="ask-no">Keep it</button>
      </div>` : ""}
    </li>`;
  }

  /** The short name an added criterion would be given: what the empty Short name box shows. */
  const suggested = (label) => shortFrom(label, state.criteria.map((c) => c.short), state.minShort, state.maxShort) || "auto";

  /**
   * Draws the section from what the server has. Whatever is half typed is carried over: a
   * name being changed on a row, and the Add boxes. Only a row just saved (`saved`, its key)
   * and the Add boxes after an add (`added`) are shown as the server has them.
   */
  function draw({ saved = null, added = false } = {}) {
    if (!state) return;
    const typed = new Map();
    for (const li of host.querySelectorAll(".wcr-row")) {
      if (li.dataset.key !== saved && dirty(li))
        typed.set(li.dataset.key, [li.querySelector(".wcr-label").value, li.querySelector(".wcr-short").value]);
    }
    const newName = added ? "" : host.querySelector("#wcr-new")?.value ?? "";
    const newShort = added ? "" : host.querySelector("#wcr-new-short")?.value ?? "";

    const n = state.criteria.length, full = n >= state.max;
    const block = section();
    if (block) block.dataset.criteria = plural(n, "criterion", "criteria");
    const match = asking?.kind === "match" ? asking : null;

    host.innerHTML = `
      <ol class="wcr-list" aria-label="Scouting criteria in use">${state.criteria.map((c, i) => row(c, i, n)).join("")}</ol>
      <p class="wcr-said${bad ? " bad" : ""}" role="status">${esc(said)}</p>

      <div class="wcr-add">
        <label class="wcr-f"><span>Add a criterion</span>
          <input type="text" id="wcr-new" maxlength="${state.maxLabel}" placeholder="${full ? `${state.max} is the most there can be` : "e.g. Mechanics"}" autocomplete="off" ${full ? "disabled" : ""}></label>
        <label class="wcr-f wcr-fs"><span>Short name</span>
          <input type="text" id="wcr-new-short" maxlength="${state.maxShort}" placeholder="auto" autocomplete="off" spellcheck="false" autocapitalize="characters" ${full ? "disabled" : ""}></label>
        <button type="button" class="wcr-go" data-wcr="add" ${full ? "disabled" : ""}>Add</button>
        <span class="wcr-count">${n} of ${state.max} in use</span>
      </div>
      ${match ? `<div class="wcr-ask" role="alertdialog" aria-label="Bring back ${esc(match.label)}?">
        <span><b>You removed a criterion called ${esc(match.label)} before.</b>
          ${match.ratings ? `It still has ${esc(plural(match.ratings, "rating", "ratings"))} from ${esc(plural(match.scouts, "scout", "scouts"))}.` : "Nobody had rated it."}
          Bring that one back, or start a new one with no ratings?</span>
        <button type="button" class="wcr-go" data-wcr="match-restore">Bring it back${match.ratings ? " with its ratings" : ""}</button>
        <button type="button" data-wcr="match-fresh">Start a new one</button>
        <button type="button" data-wcr="ask-no">Cancel</button>
      </div>` : ""}

      <ul class="wcr-what">
        <li><b>Renaming</b> or <b>moving</b> a criterion changes no rating. The new name and order show on every page straight away, for you, your AGMs and your scouts.</li>
        <li><b>Adding</b> one gives everyone a new thing to rate. Nobody has rated it yet, so each scout's finished players go back to “in progress” and their “scouted” count drops until they rate it. It does not pull a player's overall down: an overall is the average of the criteria that have been rated.</li>
        <li><b>Removing</b> one takes it off every page and out of every score. Its ratings are kept, and you can bring it back with them. A scout who rated a player only in that criterion stops counting as having scouted them until then.</li>
      </ul>

      ${state.removed.length ? `
      <h3 class="wcr-h">Removed criteria</h3>
      <p class="set-hint">Not shown anywhere and not counted. Their ratings are kept until you delete one for good.</p>
      <ul class="wcr-list gone" aria-label="Removed criteria">${state.removed.map(removedRow).join("")}</ul>` : ""}`;

    for (const li of host.querySelectorAll(".wcr-row")) {
      const was = typed.get(li.dataset.key);
      if (!was) continue;
      li.querySelector(".wcr-label").value = was[0];
      li.querySelector(".wcr-short").value = was[1];
      mark(li);
    }
    const box = host.querySelector("#wcr-new"), code = host.querySelector("#wcr-new-short");
    if (box && code && !box.disabled) {
      box.value = newName;
      code.value = newShort;
      code.placeholder = suggested(newName);
    }
    stale = false;
  }

  // ---- what is being typed ----

  const dirty = (li) => {
    const a = li.querySelector(".wcr-label"), b = li.querySelector(".wcr-short");
    return a.value.trim() !== a.dataset.was || b.value.trim().toUpperCase() !== b.dataset.was;
  };
  const anyDirty = () => [...host.querySelectorAll(".wcr-row")].some(dirty)
    || Boolean(host.querySelector("#wcr-new")?.value.trim());
  const mark = (li) => {
    const changed = dirty(li);
    li.classList.toggle("dirty", changed);
    li.querySelector('[data-wcr="save"]').hidden = !changed;
    li.querySelector('[data-wcr="undo"]').hidden = !changed;
    li.querySelector('[data-wcr="remove"]').hidden = changed;
  };

  // ---- talking to the server ----

  async function load() {
    try { state = await ask("/api/scout-criteria"); draw(); }
    catch (err) { host.innerHTML = `<p class="set-hint wcr-said bad">${esc(err.message)}</p>`; }
  }

  /** Sends one change, shows the list the server answers with, and says what happened. */
  async function change(url, body, done) {
    if (busy) return null;
    busy = true;
    host.classList.add("busy");
    try {
      const out = await ask(url, body ?? {});
      if (out.state) state = out.state;
      asking = out.archivedMatch ? { kind: "match", key: out.archivedMatch, label: out.label, ratings: out.ratings, scouts: out.scouts, typed: body } : null;
      said = out.archivedMatch ? "" : (typeof done === "function" ? done(out) : done) ?? ""; bad = false;
      return out;
    } catch (err) {
      // Refused: the list is shown as the server has it, with the reason.
      if (err.state) state = err.state;
      asking = null;
      said = err.message; bad = true;
      return null;
    } finally {
      busy = false;
      host.classList.remove("busy");
    }
  }

  const find = (key) => state.criteria.find((c) => c.key === key) ?? state.removed.find((c) => c.key === key);
  const urlOf = (key, what = "") => `/api/scout-criteria/${encodeURIComponent(key)}${what ? `/${what}` : ""}`;

  async function saveRow(li) {
    const key = li.dataset.key, label = li.querySelector(".wcr-label").value, short = li.querySelector(".wcr-short").value;
    const out = await change(urlOf(key), { label, short }, "Saved. Every rating made under the old name is still there.");
    if (out) { draw({ saved: key }); return; }
    // Refused: what was typed stays in the boxes, so it can be put right rather than typed again.
    const line = host.querySelector(".wcr-said");
    if (line) { line.textContent = said; line.classList.add("bad"); }
  }

  async function add(fresh = false, typed = null) {
    const label = typed?.label ?? host.querySelector("#wcr-new").value;
    const short = typed?.short ?? host.querySelector("#wcr-new-short").value;
    if (!String(label).trim()) { say("Give the new criterion a name first.", true); host.querySelector("#wcr-new")?.focus(); return; }
    const out = await change("/api/scout-criteria", { label, short, fresh },
      "Added, at the end. Scouts will see it straight away; nobody has rated it yet.");
    if (!out) {
      // Refused: the name stays in the box.
      const line = host.querySelector(".wcr-said");
      if (line) { line.textContent = said; line.classList.add("bad"); }
      return;
    }
    // Added: the boxes are emptied for the next one. Asked about a removed criterion of that
    // name instead: the question is about the name typed, so it stays in the box behind it.
    draw({ added: !out.archivedMatch });
    if (out.archivedMatch) host.querySelector('[data-wcr="match-restore"]')?.focus();
    else host.querySelector("#wcr-new")?.focus();
  }

  async function move(li, by) {
    const keys = state.criteria.map((c) => c.key);
    const from = keys.indexOf(li.dataset.key), to = from + by;
    if (from < 0 || to < 0 || to >= keys.length) return;
    keys.splice(to, 0, ...keys.splice(from, 1));
    const out = await change("/api/scout-criteria/order", { keys }, "");
    draw();
    // The button pressed keeps the focus, on the row that moved, so it can be pressed again.
    if (out) {
      const row = [...host.querySelectorAll(".wcr-row")].find((r) => r.dataset.key === li.dataset.key);
      const again = row?.querySelector(`[data-wcr="${by < 0 ? "up" : "down"}"]`);
      (again && !again.disabled ? again : row?.querySelector(`[data-wcr="${by < 0 ? "down" : "up"}"]`))?.focus();
    }
  }

  host.addEventListener("click", async (e) => {
    const b = e.target.closest("button[data-wcr]");
    if (!b || b.disabled || !state || busy) return;
    const li = b.closest("li[data-key]"), key = li?.dataset.key, c = key ? find(key) : null;
    switch (b.dataset.wcr) {
      case "up": await move(li, -1); break;
      case "down": await move(li, 1); break;
      case "save": await saveRow(li); break;
      case "undo":
        for (const box of li.querySelectorAll("input")) box.value = box.dataset.was;
        mark(li); say("");
        break;
      case "remove": asking = { kind: "remove", key }; said = ""; draw(); host.querySelector('[data-wcr="ask-no"]')?.focus(); break;
      case "remove-yes":
        await change(urlOf(key, "archive"), {}, `${c?.label ?? "It"} is removed. Its ratings are kept: bring it back from “Removed criteria” below whenever you like.`);
        draw();
        break;
      case "restore":
        await change(urlOf(key, "restore"), {}, `${c?.label ?? "It"} is back in use, at the end of the list${c?.ratings ? `, with its ${held(c)}` : ""}.`);
        draw();
        break;
      case "delete": asking = { kind: "delete", key }; said = ""; draw(); host.querySelector('[data-wcr="ask-no"]')?.focus(); break;
      case "delete-yes":
        await change(urlOf(key, "delete"), {}, (out) => `${c?.label ?? "It"} is deleted for good${out.deletedRatings ? `, with ${plural(out.deletedRatings, "rating", "ratings")}` : ""}.`);
        draw();
        break;
      case "add": await add(false); break;
      case "match-restore": {
        const match = asking;
        const back = await change(urlOf(match.key, "restore"), {}, `${match.label} is back in use, at the end of the list${match.ratings ? `, with its ${plural(match.ratings, "rating", "ratings")}` : ""}.`);
        // Brought back: the name typed to add it has done its work.
        draw({ added: Boolean(back) });
        break;
      }
      case "match-fresh": await add(true, asking?.typed); break;
      case "ask-no": asking = null; draw(); break;
    }
  });

  host.addEventListener("input", (e) => {
    const t = e.target;
    if (t.classList.contains("wcr-short") || t.id === "wcr-new-short") {
      const at = t.selectionStart;
      t.value = t.value.toUpperCase();
      t.setSelectionRange(at, at);
    }
    const li = t.closest(".wcr-row");
    if (li) mark(li);
    // The short name that will be given if the box is left empty, shown as it would be.
    if (t.id === "wcr-new") {
      const code = host.querySelector("#wcr-new-short");
      if (code) code.placeholder = suggested(t.value);
    }
  });

  host.addEventListener("keydown", (e) => {
    const t = e.target;
    if (e.key === "Enter" && t.matches?.(".wcr-label, .wcr-short")) {
      e.preventDefault();
      const li = t.closest(".wcr-row");
      if (li && dirty(li)) saveRow(li);
    } else if (e.key === "Enter" && (t.id === "wcr-new" || t.id === "wcr-new-short")) {
      e.preventDefault();
      add(false);
    } else if (e.key === "Escape" && t.matches?.(".wcr-label, .wcr-short")) {
      const li = t.closest(".wcr-row");
      if (li && dirty(li)) { e.stopPropagation(); for (const box of li.querySelectorAll("input")) box.value = box.dataset.was; mark(li); }
    } else if (e.key === "Escape" && asking) {
      e.stopPropagation();
      asking = null; draw();
    }
  });

  // Changed from another window of the GM's: shown here too, but never over a name being
  // typed or a question being answered. That is caught up with once the typing is done.
  host.addEventListener("focusout", () => setTimeout(() => {
    if (stale && !busy && !asking && !anyDirty()) load();
  }, 80));
  setTimeout(() => on("criteria.saved", ({ rev } = {}) => {
    if (!state || rev === state.rev) return;   // word of this page's own change
    if (busy || asking || anyDirty()) { stale = true; return; }
    load();
  }), 0);

  load();
}
