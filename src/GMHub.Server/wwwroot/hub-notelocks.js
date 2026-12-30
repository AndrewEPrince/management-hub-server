// One person at a time in a shared note — a browser-version addition to the hub.
//
// The notes the GM and AGMs share are single pieces of text: a note on a player in Current
// Rosters, and a note on a shortlisted player in the Roster Planner. When someone starts
// writing in one, everyone else sees that box highlighted and cannot type in it until they
// have finished. What was written then appears for the others without a reload.
//
// Scouting notes on the longlist are left alone: each scout has their own, shown under
// their own name, so nobody can overwrite anybody else's.
//
// The server decides who holds a note and refuses a save from anyone else; this file is
// only how that is shown and asked for.

import { setRosterNote } from "./web-rosters.js";

// The boxes this applies to, and the name each note is known by on the server.
const BOXES = "#current-content textarea[data-note], #roster-content textarea.pl-notes[data-entry], .ph-sheet textarea.pl-notes[data-entry]";
const keyOf = (el) => (el.dataset.note ? `roster:${el.dataset.note}` : el.dataset.entry ? `shortlist:${el.dataset.entry}` : null);

let me = null;        // this person's id, as the server knows them
let locks = {};       // note -> { id, name } of whoever is writing in it
let holding = null;   // { key, el, beat } for the note this person is writing in

const send = (url, body, keepalive = false) => fetch(url, {
  method: "POST", keepalive, headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(body),
});

/** Marks every box someone else is writing in, and frees the ones they have left. */
function paint() {
  for (const el of document.querySelectorAll(BOXES)) {
    const lock = locks[keyOf(el)];
    const by = lock && lock.id !== me ? lock.name : "";
    // Only touched when something has changed: this runs every time the page redraws.
    if ((el.dataset.wnBy ?? "") === by) continue;
    el.dataset.wnBy = by;
    el.classList.toggle("wn-locked", Boolean(by));
    el.readOnly = Boolean(by);
    if (by) {
      if (!("wnTitle" in el.dataset)) el.dataset.wnTitle = el.title ?? "";
      el.title = `${by} is writing this note. You can write in it when they have finished.`;
      if (document.activeElement === el) el.blur();
    } else if ("wnTitle" in el.dataset) {
      el.title = el.dataset.wnTitle;
      delete el.dataset.wnTitle;
    }

    // In Current Rosters there is room under the box to say who. So there is in a phone's
    // sheet, where it has to be said: a phone never shows a box's title.
    if (el.dataset.note || el.closest(".ph-sheet")) {
      let who = el.parentElement.querySelector(".wn-who");
      if (by && !who) { who = document.createElement("span"); who.className = "wn-who"; el.after(who); }
      if (who) { if (by) who.textContent = `${by} is writing this note…`; else who.remove(); }
    }
  }
}

function letGo() {
  if (!holding) return;
  clearInterval(holding.beat);
  const { key } = holding;
  holding = null;
  send("/api/note-locks/release", { key }, true).catch(() => {});
}

document.addEventListener("focusin", async (e) => {
  const el = e.target;
  if (me == null || !(el instanceof HTMLTextAreaElement) || !el.matches(BOXES)) return;
  const key = keyOf(el);
  if (!key) return;
  // Someone else is in it: the cursor is not left sitting in a box that cannot be typed in.
  if (el.dataset.wnBy) { el.blur(); return; }
  if (holding?.key === key) return;
  letGo();

  // Taken at once, so the box is this person's before the server has even answered; if the
  // server says someone else got there first, it is handed back.
  holding = { key, el, beat: null };
  try {
    const res = await send("/api/note-locks/hold", { key });
    const answer = await res.json();
    if (!answer.held) {
      if (holding?.key === key) holding = null;
      locks = { ...locks, [key]: { id: "someone-else", name: answer.by ?? "Someone" } };
      paint();
      return;
    }
  } catch {
    return;   // offline: nothing to hold, and the save will say so itself
  }
  if (holding?.key !== key) return;
  // Renewed while the box is in use. If this stops — a closed laptop, a lost connection —
  // the server lets the note go by itself a little later.
  holding.beat = setInterval(() => {
    if (document.activeElement !== el || !document.contains(el)) return letGo();
    send("/api/note-locks/hold", { key }).catch(() => {});
  }, 6000);
});

document.addEventListener("focusout", (e) => {
  if (!holding || e.target !== holding.el) return;
  const { key } = holding;
  // A moment's grace, so the page's own save of what was just typed goes in first.
  setTimeout(() => { if (holding?.key === key && document.activeElement !== holding.el) letGo(); }, 500);
});

window.addEventListener("pagehide", letGo);

async function start() {
  // An elevated scout without Team Builder has no shared note to write in, so there is nothing to ask.
  const access = document.querySelector('meta[name="gmhub-access"]');
  if (access && !(access.dataset.tabs ?? "").split(",").includes("roster")) return;
  const res = await fetch("/api/note-locks");
  if (!res.ok) return;   // a scout, or not signed in: the shared notes are not theirs
  const data = await res.json();
  me = data.me;
  locks = data.locks ?? {};

  const bridge = await import("./bridge.js");
  // An elevated scout is told only that the holds changed, not what they are (other tiers'
  // notes are not theirs to hear about): with nothing sent, the page asks for its own again.
  const reread = async () => {
    const again = await fetch("/api/note-locks");
    if (again.ok) { locks = (await again.json()).locks ?? {}; paint(); }
  };
  bridge.on("note.locks", (payload) => { if (!payload?.locks) return reread(); locks = payload.locks; paint(); });

  // What someone else has just written, put into the box where it is on screen.
  bridge.on("note.saved", ({ key, note, by }) => {
    if (key === undefined || by === me) return;   // sent empty to an elevated scout: no text to put in a box
    if (key.startsWith("roster:")) setRosterNote(key.slice(7), note);
    for (const el of document.querySelectorAll(BOXES)) {
      if (keyOf(el) !== key || document.activeElement === el) continue;
      el.value = note;
      el.style.height = "auto";
      el.style.height = `${el.scrollHeight}px`;
    }
  });

  // The hub redraws these boxes whenever it redraws a team, so the marks are put back.
  const content = document.getElementById("content");
  let queued = false;
  if (content) new MutationObserver(() => {
    if (queued) return;
    queued = true;
    // A timer, not an animation frame: frames stop in a tab that is not in front, and the
    // marks should be right the moment someone comes back to it.
    setTimeout(() => { queued = false; paint(); }, 40);
  }).observe(content, { childList: true, subtree: true });

  // Coming back to the tab: ask again, in case something was missed while it was hidden.
  document.addEventListener("visibilitychange", async () => {
    if (document.hidden) return;
    const again = await fetch("/api/note-locks").then((r) => (r.ok ? r.json() : null)).catch(() => null);
    if (again) { locks = again.locks ?? {}; paint(); }
  });

  paint();
}

const style = document.createElement("style");
style.textContent = `
  textarea.wn-locked, textarea.wn-locked:hover, textarea.wn-locked:focus {
    border-color: var(--warn-ln) !important; background: var(--warn-bg) !important; color: var(--warn) !important;
    box-shadow: none !important; cursor: not-allowed; outline: none; }
  /* the planner's notes are a bare line: the held one gets a solid amber line and a little room */
  textarea.pl-notes.wn-locked { border-bottom-style: solid !important; border-radius: 6px 6px 0 0; padding-left: 6px; }
  .wn-who { display: block; margin: 4px 0 0 1px; font-size: .72rem; color: var(--warn); }`;
document.head.appendChild(style);

// After the hub's own scripts have run.
setTimeout(() => start().catch(() => {}), 0);
