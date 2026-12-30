// Staying on the page you were looking at — a browser-version addition.
//
// The hub always opens on Team Builder (app.js ends with show("roster")), which is right for a
// desktop app opened once a day and wrong for a browser page: a refresh, the reload after a
// server update, "View as AGM" and a phone waking a tab it had put away all load the page
// again, and each used to drop you back on Team Builder.
//
// So the open page is written into the address, as "/hub/#/tryout", and when the page loads
// with one there, that page is opened in place of the default. The address is the first
// choice because it survives every kind of reload, makes a link to a page something that can
// be saved or sent, and gives the browser's Back and Forward buttons pages to move between.
// The same name is also kept in this tab's sessionStorage, for the ways back into the hub
// that arrive at a bare "/hub/": signing in again, the Team page's link, "Back to GM view".
//
// The hub's own navigation is not replaced. A page is opened by pressing its own sidebar
// button, exactly as a person would, so the hub loads it the way it always has. And the open
// page is read from the page itself (the .view that is active) rather than from clicks, so it
// is right however the page was changed: the sidebar, the brand, a link inside another page.
//
// A page this person has no button for (a name nobody knows, or one their role is not given)
// is simply not opened: they get the default page, with nothing said.
//
// Also here: keep() and kept(), for the pages to remember small things about themselves
// through a reload (which tryout session, which tab on a phone). Those stay in this tab only.

// The page someone without Team Builder opens on (an elevated scout the GM has not given it).
import { homeView } from "./web-access.js";

const KEY = "gmhub.view";    // the open page's name, for arriving without one in the address
const SUB = "gmhub.stay";    // what the pages keep about themselves, as one JSON object
const DEFAULT = "roster";    // the page app.js opens by itself

const content = document.getElementById("content");

/** The sidebar's button for a page, or null when this person has none for it. */
const tab = (view) => document.querySelector(`#main-nav button[data-view="${CSS.escape(view)}"]`);
/** The page that is open, by the hub's own name for it. */
const active = () => content?.querySelector(":scope > .view.active")?.id?.replace(/^view-/, "") ?? null;
/** The page the address names, if it names one. */
const fromHash = () => /^#\/([a-z]+)$/.exec(window.location.hash)?.[1] ?? null;
// Always the whole path: the page has a <base> for its scripts, and a bare "#/tryout" given
// to the history would be resolved against that and move the address off "/hub/".
const urlFor = (view) => `${window.location.pathname}${window.location.search}#/${view}`;

let restoring = true;   // until the remembered page has been opened, nothing is written down
let last = null;        // the page last written down

function wanted() {
  let view = fromHash();
  if (!view) { try { view = sessionStorage.getItem(KEY); } catch { /* private mode */ } }
  if (view && /^[a-z]+$/.test(view) && tab(view)) return view;
  // Nothing asked for, or nothing of theirs. The hub has opened Team Builder; someone who has
  // no Team Builder is taken to the first page they do have instead.
  return tab(DEFAULT) ? null : homeView();
}

function go(view) { if (view && view !== active()) tab(view)?.click(); }

function restore(tries = 0) {
  const view = wanted();
  go(view);
  // This runs straight after app.js has wired the sidebar and shown its default page. Were
  // that ever to happen later (a script that waits before it finishes loading), the press
  // would have landed on nothing, so it is tried again for a moment before giving up.
  if (view && active() !== view && tries < 40) { setTimeout(() => restore(tries + 1), 25); return; }
  restoring = false;
  record(true);
}

/** Writes the open page down. A change of page adds a step to the browser's history. */
function record(replace = false) {
  if (restoring) return;
  const view = active();
  // A page this person has no button for is never written down (only someone with no pages
  // at all is ever left on one).
  if (!view || !tab(view) || (view === last && !replace)) return;
  last = view;
  try { sessionStorage.setItem(KEY, view); } catch { /* private mode */ }
  if (fromHash() === view) return;
  try {
    if (replace) window.history.replaceState(null, "", urlFor(view));
    else window.history.pushState(null, "", urlFor(view));
  } catch { /* the page still works without its address */ }
}

if (content) {
  new MutationObserver(() => record()).observe(content, { attributes: true, attributeFilter: ["class"], subtree: true });
  // A microtask, so it runs as soon as the hub's scripts have finished their first pass and
  // before the browser draws anything: the default page is never seen on the way.
  queueMicrotask(restore);
  // Back and Forward, and an address typed by hand. The page is marked as written down first,
  // so that opening it does not add a step of its own to the history.
  window.addEventListener("popstate", () => {
    if (restoring) return;
    // No name at all is the hub's front door, which is the default page.
    const view = window.location.hash.length > 1 ? fromHash() : homeView();
    if (!view || !tab(view)) {
      // A name that is no page of this person's: the page stays, and the address is put back
      // to say where they really are, so a refresh does not act on the wrong name.
      const here = active();
      try { if (here) window.history.replaceState(null, "", urlFor(here)); } catch { /* left as typed */ }
      return;
    }
    last = view;
    try { sessionStorage.setItem(KEY, view); } catch { /* private mode */ }
    go(view);
  });
}

// ---- small things the pages keep about themselves ----

function all() {
  try {
    const read = JSON.parse(sessionStorage.getItem(SUB) ?? "{}");
    return read && typeof read === "object" && !Array.isArray(read) ? read : {};
  } catch { return {}; }
}

/** What was kept under a name, or null. Whoever asks checks it still means something. */
export function kept(name) {
  return all()[name] ?? null;
}

/** Keeps a small value (an id, a tab's name) under a name for this tab; null forgets it. */
export function keep(name, value) {
  try {
    const now = all();
    if (value == null) delete now[name]; else now[name] = value;
    sessionStorage.setItem(SUB, JSON.stringify(now));
  } catch { /* private mode: nothing is kept, and nothing breaks */ }
}
