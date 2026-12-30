// Who the hub is being drawn for — a browser-version addition.
//
// The GM and AGMs get the whole hub. An elevated scout gets the tabs the GM has left on for
// the role (Settings > Elevated scouts), each one showing only the tiers they hold. While the
// "Off season" box is checked they are also shown no MMR, and nothing worked out from one;
// in season their pages are an AGM's, less the other tiers. The server decides all of that
// at every request; this file is only about what to draw, so that nothing is offered that would be refused: the sidebar has no item for a page
// they cannot open, the hub opens on their first page rather than on Team Builder, and the
// pages leave out the columns and figures they are sent nothing for.
//
// The server writes who the page is for into the page itself (a <meta name="gmhub-access">),
// so it is known here at once, before the hub's own scripts wire the sidebar and open a page.
// For the GM and AGMs there is no such line and this file changes nothing.

const meta = document.querySelector('meta[name="gmhub-access"]');

/** True when the page is being drawn for an elevated scout. */
export const ELEVATED = meta?.content === "elevated";

const tabs = new Set((meta?.dataset.tabs ?? "").split(",").filter(Boolean));
// No page at all is theirs: the page says so (the bar below), under no heading and with nothing loading.
if (ELEVATED && !tabs.size) document.documentElement.dataset.nopages = "";

/** Whether this person has the page with this name (the sidebar's data-view). */
export const mayOpen = (view) => !ELEVATED || tabs.has(view);

// Whether MMR is kept from this person just now: the server says so on the page, and it is so
// only for an elevated scout while the "Off season" box is checked. The page is marked as well
// (html[data-nommr]), for the layout rules that close the gaps (hub-elevated.css). It is as the
// page was written: when the box changes, a page left open loads itself again once the sync
// that follows has finished (see reloadWhenLeft below; the server's replies are always by the
// new answer, whatever the page was drawn with).
const HIDES_MMR = ELEVATED && meta?.dataset.hidesMmr === "true";
if (HIDES_MMR) document.documentElement.dataset.nommr = "";

/** True while this person is shown no MMR, cap, keeper round or count round. For the GM and AGMs, never. */
export const hidesMmr = () => HIDES_MMR;

/** The sidebar's pages this person has, top to bottom. */
const theirs = () => [...document.querySelectorAll("#main-nav button[data-view]")].map((b) => b.dataset.view);

/** The page the hub opens on: Team Builder, or for someone without it, their first page. */
export function homeView() {
  const views = theirs();
  return views.includes("roster") ? "roster" : views[0] ?? null;
}

// Which tab each of the hub's requests belongs to, by the first part of its name. A request
// for a page this person does not have is not sent at all (see hub-bridge.js): the hub's own
// code opens Team Builder before anything else, whoever is looking.
const TAB_OF = { roster: "roster", shortlist: "roster", plan: "roster", players: "players", longlist: "longlist", tryout: "tryout", draft: "draft", invites: "draft" };
// These three serve two pages each, so they are left to the server.
const SHARED = new Set(["scouting.get", "longlist.history", "tryout.search"]);

/** True for a request the server would only refuse: one for a page this person does not have. */
export function notTheirs(method) {
  if (!ELEVATED || SHARED.has(method)) return false;
  const tab = TAB_OF[String(method).split(".")[0]];
  return tab != null && !tabs.has(tab);
}

// ---- the sidebar ----

/**
 * Takes out of the sidebar every page this person does not have, and the headings left with
 * nothing under them. The hub's hidden second row of tabs is gone through too, because other
 * scripts press its buttons. With its button gone a page cannot be reached: not from the
 * address, not from what the tab remembered, not by Back (see hub-stay.js).
 */
export function prune() {
  if (!ELEVATED) return;
  for (const b of document.querySelectorAll("#main-nav button[data-view], #sub-nav button[data-view]"))
    if (!tabs.has(b.dataset.view)) b.remove();
  const nav = document.getElementById("main-nav");
  if (!nav) return;
  // The Team page is the GM's and AGMs'.
  for (const a of nav.querySelectorAll("a.web-team")) a.remove();
  for (const group of nav.querySelectorAll(".nav-group")) {
    const empty = !group.querySelector("button, a");
    group.hidden = empty;
    const label = group.previousElementSibling;
    if (label?.classList.contains("nav-label")) label.hidden = empty;
  }
  nav.dataset.pruned = "1";
}

if (ELEVATED) {
  const nav = document.getElementById("main-nav");
  // Other scripts add their own items as they load (the Scheduler's, for one), so the sidebar
  // is gone through again whenever something is put into it.
  if (nav) new MutationObserver(prune).observe(nav, { childList: true, subtree: true });

  // Said above the page, like the "View as" bar: why a page is empty, when it is for a reason
  // the scout cannot see. Read again after each sync, since a sync is what reads the Rolling
  // Tier List.
  const notice = document.createElement("div");
  notice.className = "web-elevated-note";
  notice.hidden = true;
  notice.setAttribute("role", "status");
  const say = (me) => {
    const words = !me ? ""
      : !tabs.size ? "Your GM has not opened any pages for elevated scouts yet."
      : !(me.tiers ?? []).length ? "You have not been given a tier yet, so there is nothing to show. Your GM or an AGM gives you one on the Team page."
      : me.rollingTiers && !me.rollingTiersRead ? "The Rolling Tier List has not been read yet, so there are no players to show. It is read at the next sync."
      : "";
    notice.textContent = words;
    notice.hidden = !words;
  };
  // The page was drawn with or without MMR, by what the server said as it wrote it. When the
  // GM checks or unchecks "Off season" that answer changes (and a sync follows, which is when
  // this is asked again): the page is then loaded afresh, so it is laid out for what it is now
  // sent. Never under someone's hands: while the cursor is in a box that can be typed in, it
  // waits until that box is left.
  const typingIn = () => {
    const el = document.activeElement;
    return !!el && (el.tagName === "TEXTAREA" || el.tagName === "SELECT" || el.isContentEditable
      || (el.tagName === "INPUT" && !["button", "checkbox", "radio", "submit", "reset", "range", "color", "file"].includes(el.type)));
  };
  let reloading = false;
  const reloadWhenLeft = () => {
    if (reloading) return;
    if (!typingIn()) { reloading = true; window.location.reload(); return; }
    // Asked again once the box is left (its own save has been sent by then).
    document.addEventListener("focusout", () => setTimeout(reloadWhenLeft, 400), { once: true });
  };
  const drawnAsBefore = (me) => {
    if (me && me.role === "elevated" && typeof me.hidesMmr === "boolean" && me.hidesMmr !== HIDES_MMR) reloadWhenLeft();
    return me;
  };
  const ask = () => fetch("/api/me").then((r) => (r.ok ? r.json() : null)).then(drawnAsBefore).then(say).catch(() => {});
  const place = () => (document.getElementById("app-main") ?? document.getElementById("app-shell"))?.prepend(notice);
  place();
  ask();
  // The bridge loads this file, so it is asked for only once it has finished loading itself.
  setTimeout(() => import("./bridge.js").then((bridge) => {
    bridge.on("sync.finished", ask);
    bridge.on("live.reconnected", ask);
  }).catch(() => {}), 0);
}
