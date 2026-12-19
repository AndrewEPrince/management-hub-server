// Text someone is part-way through typing is not lost to the page refreshing itself.
//
// The hub's pages draw themselves again when a sync finishes (one runs by itself every so
// often), when the connection comes back, and the whole page reloads when the server updates.
// A note is only saved when its box is left, so any of those landing mid-sentence threw the
// sentence away. Three things stop that, for every page at once:
//
//   1. While someone is typing, those refreshes wait (holdWhileTyping): they are delivered
//      once the box is left and its save has gone through.
//   2. The reload after an update waits the same way (whenQuiet).
//   3. What is typed into a note box is kept in this tab (sessionStorage) until the server has
//      taken it. If the box is ever drawn again without it — a refresh that got through, a
//      save that failed while the server was restarting, the page reloaded by hand — the text
//      is put back and saved. Only text that really is unsaved is kept (a box typed in and
//      put back as it was keeps nothing), and it is only put back over the text the typing
//      began from: a box drawn with anything else holds a newer note, from another device or
//      another person, and that one stands.
//
// Nothing here knows the pages' own code: it watches the document, and the requests going out.

const KEY = "gmhub.drafts";
const WHO = "gmhub.drafts.who";        // whose notes those are: nobody else is given them
const KEEP_FOR = 30 * 60 * 1000;       // an unsaved note older than this is let go
const TYPING_FOR = 3 * 60 * 1000;      // a box left untouched this long no longer holds refreshes up
const SHOWN_FOR = 5000;                // a note just saved is still shown in a box drawn from before the save
const TRIES = 3;                       // times a note is put back before it is given up on

// ---- is someone typing? ----

const isText = (el) => el instanceof HTMLTextAreaElement
  || (el instanceof HTMLInputElement && ["text", "search", ""].includes(el.getAttribute("type") ?? ""));

const atFocus = new WeakMap();   // a box's text when the cursor went into it
let lastKey = 0;                 // when something was last typed
let sending = 0;                 // changes on their way to the server

/** The cursor is in a text box whose text has changed since it went in, and recently. */
export function typing() {
  const el = document.activeElement;
  return isText(el) && !el.readOnly && atFocus.has(el) && el.value !== atFocus.get(el)
    && Date.now() - lastKey < TYPING_FOR;
}

const quiet = () => !typing() && sending === 0;

// ---- things that wait for the typing to stop ----

const waiting = new Map();   // name -> what to do; a later one of the same name replaces it
let watch = null;

function runWaiting() {
  if (!waiting.size) { clearInterval(watch); watch = null; return; }
  if (!quiet()) return;
  const due = [...waiting.values()];
  waiting.clear();
  clearInterval(watch); watch = null;
  for (const fn of due) { try { fn(); } catch (err) { console.error(err); } }
}

/** Runs fn now, or as soon as nobody is typing and nothing is being saved. */
export function whenQuiet(name, fn) {
  if (quiet() && !waiting.size) { fn(); return; }
  waiting.set(name, fn);
  // Looked at again when the box is left and when a save ends; the timer is for a box that
  // is simply left with the cursor in it.
  watch ??= setInterval(runWaiting, 5000);
}

// ---- unsaved notes, kept until the server has them ----

// Boxes whose own attributes do not say which note they are: what else is needed to tell.
// Without it the note is not kept, as it could be put back on the wrong team or session.
const CONTEXT = [
  ["textarea#plan-notes", () => document.querySelector("#view-roster .rail-item.sel")?.dataset.tier],
  ["textarea.ty-note", () => document.querySelector("#view-tryout .ty-sess.on")?.dataset.session],
];
// Boxes that are part of a form saved with its own button, which asks before it throws typing
// away. They are not notes saved as they are left, and every such form shares its boxes' names.
const FORMS = ".sch-form";
// Boxes whose page refuses to save them empty and puts the old text back itself.
const NEEDS_TEXT = "textarea.dnd-reason";

/** A name for a note box that is the same after the page draws it again, or null if it has none. */
function nameOf(el) {
  if (!(el instanceof HTMLTextAreaElement) || el.readOnly || el.disabled) return null;
  if (el.closest(FORMS)) return null;
  let context = "";
  for (const [selector, find] of CONTEXT) {
    if (!el.matches(selector)) continue;
    context = find() ?? "";
    if (!context) return null;
  }
  const own = Object.entries(el.dataset).filter(([, v]) => v).sort()
    .map(([k, v]) => `${k}=${v}`).join("&");
  if (!own && !context) return null;
  return [el.closest(".view")?.id ?? "", el.id || el.classList[0] || "", own, context].join("|");
}

function read() {
  try {
    const all = JSON.parse(sessionStorage.getItem(KEY) ?? "{}");
    const now = Date.now();
    for (const [name, d] of Object.entries(all)) {
      if (now - d.at > KEEP_FOR || (d.savedAt && now - d.savedAt > SHOWN_FOR)) delete all[name];
    }
    return all;
  } catch { return {}; }
}

function write(all) {
  try {
    if (Object.keys(all).length) sessionStorage.setItem(KEY, JSON.stringify(all));
    else sessionStorage.removeItem(KEY);
  } catch { /* private mode, or full: the note is then only as safe as it was before */ }
}

function keep(el) {
  const name = nameOf(el);
  if (!name) return;
  const all = read();
  // What the box held before the typing began, which is what the server is taken to hold. A
  // note already kept unsaved keeps the one it began from: the box may have been left and
  // come back to since, with the save still not through.
  const had = all[name];
  const base = had && !had.savedAt && typeof had.base === "string" ? had.base : atFocus.get(el) ?? el.defaultValue;
  // Back as it was, so nothing is unsaved (nor is a box emptied that cannot be saved empty).
  if (el.value === base || (!el.value.trim() && el.matches(NEEDS_TEXT))) delete all[name];
  else all[name] = { text: el.value, base, at: Date.now(), tries: 0 };
  write(all);
}

/**
 * The server has taken these texts: they are no longer unsaved. Each is remembered a few
 * seconds more as saved, for a box drawn in the meantime from what the page read before the
 * save landed: it is shown the saved text (and nothing is sent again).
 */
function taken(texts) {
  const all = read();
  let changed = false;
  for (const d of Object.values(all)) {
    // An emptied note is not matched this way: nearly every request has an empty text in it
    // somewhere. It is let go when its box is next drawn empty.
    if (!d.savedAt && d.text.trim() && texts.has(d.text.trim())) { d.savedAt = Date.now(); changed = true; }
  }
  if (!changed) return;
  write(all);
  setTimeout(putBack, 50);
}

/** Puts back any kept note whose box has been drawn again without it, and saves it. */
function putBack() {
  if (!whoKnown) return;
  const all = read();
  if (!Object.keys(all).length) return;
  let changed = false;
  for (const el of document.querySelectorAll("textarea")) {
    const name = nameOf(el);
    const draft = name && all[name];
    if (!draft || el === document.activeElement) continue;
    const shown = el.value.trim(), text = draft.text.trim();
    const began = typeof draft.base === "string" && shown === draft.base.trim();
    // Saved a moment ago: only shown, if this box was drawn from before the save.
    if (draft.savedAt) { if (shown !== text && began) el.value = draft.text; continue; }
    // Drawn with the same text: it was saved after all.
    if (el.defaultValue.trim() === text) { delete all[name]; changed = true; continue; }
    // Still showing what was typed (the same box, not yet drawn again): nothing to put back.
    if (shown === text) continue;
    // Drawn with something other than what the typing began from: a newer note, which stands.
    if (!began) { delete all[name]; changed = true; continue; }
    if (draft.tries >= TRIES) { delete all[name]; changed = true; continue; }
    draft.tries++;
    changed = true;
    el.value = draft.text;
    // The pages save a note when its box changes or is left; said to the box as if it had been.
    // (Leaving is two events, and each page listens for one of them, never both.)
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
    el.dispatchEvent(new FocusEvent("blur"));
    el.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
  }
  if (changed) write(all);
}

// ---- watching the document and the requests ----

let wired = false;
let whoKnown = false;   // nothing is put back until it is known whose notes are kept

function forget() {
  try { sessionStorage.removeItem(KEY); sessionStorage.removeItem(WHO); } catch { /* nothing was kept */ }
}

/**
 * Kept notes belong to whoever typed them. If somebody else is signed in on this tab now, or
 * nobody is, they are let go rather than put back, and saved, as that person's own.
 */
function checkWho(send, triesLeft = 3) {
  send("/api/me").then(async (res) => {
    if (!res.ok && res.status !== 401 && res.status !== 403) throw new Error(String(res.status));
    const name = res.ok ? (await res.json())?.name : null;
    try {
      if (typeof name !== "string" || !name) forget();
      else {
        if (sessionStorage.getItem(WHO) !== name) sessionStorage.removeItem(KEY);
        sessionStorage.setItem(WHO, name);
      }
    } catch { /* private mode: nothing was kept either */ }
    whoKnown = true;
    putBack();
  }).catch(() => { if (triesLeft > 1) setTimeout(() => checkWho(send, triesLeft - 1), 5000); });
}

function strings(value, into) {
  if (typeof value === "string") into.add(value.trim());
  else if (value && typeof value === "object") for (const v of Object.values(value)) strings(v, into);
  return into;
}

function wire() {
  if (wired) return;
  wired = true;

  document.addEventListener("focusin", (e) => { if (isText(e.target)) atFocus.set(e.target, e.target.value); }, true);
  document.addEventListener("input", (e) => {
    if (!isText(e.target) || !e.isTrusted) return;
    lastKey = Date.now();
    keep(e.target);
  }, true);
  // Left the box: its save starts on this same event, so what was waiting is looked at just after.
  document.addEventListener("focusout", () => setTimeout(runWaiting, 80), true);

  // Every change the page sends: counted while on its way, and once the server has said yes,
  // any note in it is no longer unsaved.
  const send = window.fetch.bind(window);
  window.fetch = async (input, init) => {
    const posting = (init?.method ?? "GET").toUpperCase() === "POST" && typeof init?.body === "string";
    if (!posting) return send(input, init);
    sending++;
    try {
      const res = await send(input, init);
      if (res.ok) {
        // Signed out: the next person at this tab is not given these notes.
        if (/\/api\/logout$/.test(String(input?.url ?? input)) || init.body.includes('"auth.logout"')) forget();
        try { taken(strings(JSON.parse(init.body), new Set())); } catch { /* not JSON */ }
      }
      return res;
    } finally {
      sending--;
      setTimeout(runWaiting, 0);
    }
  };

  // A box drawn again: looked at once the drawing has settled.
  let settle = null;
  new MutationObserver(() => {
    clearTimeout(settle);
    settle = setTimeout(putBack, 200);
  }).observe(document.body, { childList: true, subtree: true });

  checkWho(send);
}

if (typeof document !== "undefined") {
  if (document.body) wire(); else document.addEventListener("DOMContentLoaded", wire);
}
