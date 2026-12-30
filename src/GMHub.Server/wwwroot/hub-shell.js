// The hub's shell on the server — the sidebar, the topbar and the phone drawer.
//
// The server's hub page (hub-page.html) lays every screen out as a direct item in a sidebar.
// The hub's own navigation code (app.js) still drives it: a click on any #main-nav button
// shows that button's screen. What app.js cannot do is mark the sidebar's item for a screen
// that belongs to one of its groups (Teams and Longlist, the Off season pages), because it
// marks those by the group's button, and the sidebar has no group buttons. So the open
// screen is read from the page itself — the .view that is active — and the sidebar, the
// breadcrumb and the tab title follow it, however the screen was changed.
//
// Also here: the icons for the items other scripts add (Current Rosters, Scheduler, Team),
// the brand block's name, the live dot's title, the profile footer, and the drawer the
// sidebar becomes on a phone.

import { onBrand } from "./web-brand.js";
import { homeView } from "./web-access.js";

const DRAWER = window.matchMedia("(max-width: 1100px)");   // hub-shell.css section 6

const TITLES = {
  current: "Current Rosters", roster: "Team Builder", players: "Players", season: "Season", scheduler: "Scheduler",
  longlist: "Longlist", trade: "Trade", board: "Trade Board", tryout: "Tryouts", draft: "Draft", invites: "Invites",
  settings: "Settings",
};
// Which symbol (hub-page.html's <svg hidden>) each item carries. Items without one get none.
const ICONS = {
  current: "i-current", roster: "i-roster", players: "i-players", season: "i-season", scheduler: "i-scheduler",
  longlist: "i-longlist", trade: "i-trade", board: "i-board", tryout: "i-tryout", draft: "i-draft", invites: "i-invites",
  settings: "i-settings", team: "i-team",
};

const nav = document.getElementById("main-nav");
const content = document.getElementById("content");
const crumbPage = document.getElementById("crumb-page");
const crumbFranchise = document.getElementById("crumb-franchise");

const svgNS = "http://www.w3.org/2000/svg";
function icon(id) {
  const svg = document.createElementNS(svgNS, "svg");
  svg.setAttribute("aria-hidden", "true");
  const use = document.createElementNS(svgNS, "use");
  use.setAttribute("href", `#${id}`);
  svg.append(use);
  return svg;
}

// ---- items other scripts add: given the sidebar's look ----

/** A button or link put into #main-nav by another script: dressed as a sidebar item. */
function dress(item) {
  if (item.classList.contains("nav-item") || item.dataset.dressed) return;
  item.dataset.dressed = "1";
  const key = item.dataset.view ?? (item.classList.contains("web-team") ? "team" : null);
  if (!item.classList.contains("web-team")) item.classList.add("nav-item");
  if (item.querySelector(".nav-text")) return;
  const text = document.createElement("span");
  text.className = "nav-text";
  text.textContent = item.textContent;
  item.textContent = "";
  if (ICONS[key]) item.append(icon(ICONS[key]));
  item.append(text);
}

function dressAll() {
  if (!nav) return;
  for (const item of nav.querySelectorAll("button[data-view], a.web-team")) dress(item);
  // Anything left at the top level of the nav (appended rather than placed) goes under Manage.
  const manage = nav.querySelector('.nav-group[data-nav-group="manage"]');
  if (manage) for (const stray of [...nav.children].filter((c) => c.matches("button, a"))) manage.append(stray);
}

if (nav) {
  dressAll();
  new MutationObserver(dressAll).observe(nav, { childList: true, subtree: true });
}

// ---- the open screen: sidebar item, breadcrumb, title ----

let franchise = "";
let currentView = null;

function pageTitle() {
  let page = TITLES[currentView] ?? "";
  // While a player's profile is open the tab names it too, as the breadcrumb does (below).
  if (page && !crumbSub.hidden) page = `${crumbSub.textContent} · ${page}`;
  // The tab's title is the brand script's when there is a logo; the page's name goes in front.
  const base = franchise ? `${franchise} · GM Hub` : "GM Hub";
  document.title = page ? `${page} · ${base}` : base;
}

// A third crumb for a screen within a screen: a player's profile, opened from the Players
// spreadsheet, reads "<franchise> / Players / Player profile" as the mock has it. The page
// (hub-page.html) carries only the first two, so the third is made here and stays hidden
// until it is wanted. While it shows it is the .current crumb, so a phone, which shows only
// the current one, names the profile; and the "Players" crumb before it becomes a way back
// to the spreadsheet, beside the profile's own "‹ Spreadsheet" button.
const crumbSep = document.createElement("span");
crumbSep.textContent = "/";
const crumbSub = document.createElement("strong");
crumbSub.id = "crumb-sub";
crumbSub.textContent = "Player profile";
crumbSep.hidden = crumbSub.hidden = true;
crumbPage?.after(crumbSep, crumbSub);

// players.js shows its back button only while a profile is open, so the button says which.
const profileBack = () => content?.querySelector("#view-players .pv-back") ?? null;

function crumbBack() { profileBack()?.click(); }
crumbPage?.addEventListener("click", () => { if (!crumbSub.hidden) crumbBack(); });
crumbPage?.addEventListener("keydown", (e) => {
  if (crumbSub.hidden || (e.key !== "Enter" && e.key !== " ")) return;
  e.preventDefault();
  crumbBack();
});

function subCrumb(view) {
  const profile = view === "players" && !!profileBack();
  if (profile === !crumbSub.hidden) return;
  crumbSep.hidden = crumbSub.hidden = !profile;
  crumbSub.classList.toggle("current", profile);
  pageTitle();
  if (!crumbPage) return;
  crumbPage.classList.toggle("current", !profile);
  // Only while it leads somewhere is the "Players" crumb something to press.
  if (profile) {
    crumbPage.setAttribute("role", "button");
    crumbPage.tabIndex = 0;
    crumbPage.title = "Back to the spreadsheet";
    crumbPage.style.cursor = "pointer";
  } else {
    crumbPage.removeAttribute("role");
    crumbPage.removeAttribute("tabindex");
    crumbPage.removeAttribute("title");
    crumbPage.style.cursor = "";
  }
}

function mark() {
  const view = content?.querySelector(":scope > .view.active")?.id?.replace(/^view-/, "") ?? null;
  // The items are marked every time, not only on a change of screen: app.js clears them all
  // whenever a grouped screen is shown, even the one already open.
  if (nav) for (const b of nav.querySelectorAll("button[data-view]")) b.classList.toggle("active", b.dataset.view === view);
  // So is the third crumb: a profile opens and closes inside Players, with no change of screen.
  subCrumb(view);
  if (view === currentView) return;
  currentView = view;
  if (crumbPage) crumbPage.textContent = TITLES[view] ?? "";
  pageTitle();
}

if (content) {
  new MutationObserver(mark).observe(content, { attributes: true, attributeFilter: ["class"], subtree: true, childList: true });
  mark();
}

// ---- the brand block and the breadcrumb's first part ----

const initials = (name) => {
  const words = String(name ?? "").trim().split(/\s+/).filter(Boolean);
  if (!words.length) return "GM";
  return words.length === 1 ? words[0].slice(0, 3).toUpperCase() : words.slice(0, 3).map((w) => w[0]).join("").toUpperCase();
};

// A person's avatar takes the first letter of the first and last words, so a one-word name like
// "Andrew" reads "A" (as the Team page draws it) rather than a three-letter word such as "AND".
const personInitials = (name) => {
  const words = String(name ?? "").trim().split(/\s+/).filter(Boolean);
  if (!words.length) return "?";
  return (words.length === 1 ? words[0][0] : words[0][0] + words[words.length - 1][0]).toUpperCase();
};

// The version under the brand's name, as the mock has it ("GM HUB · v0.3.0"). It is read from
// the hub's own #app-version (app.js writes it after its first ping), so the two agree.
const versionLine = () => document.getElementById("app-version")?.textContent.trim() ?? "";

function brandWords() {
  const name = document.getElementById("brand-name");
  const sub = document.getElementById("brand-sub");
  const mark = document.getElementById("brand-mark");
  const version = versionLine();
  if (name) name.textContent = franchise || "GM Hub";
  if (sub) sub.textContent = (franchise ? "GM HUB" : "MANAGEMENT HUB") + (version ? ` · ${version}` : "");
  if (mark) {
    // The initials stand in for a logo; web-brand.js puts them back when a logo is removed.
    mark.dataset.initials = initials(franchise);
    if (!mark.querySelector("img")) mark.textContent = mark.dataset.initials;
  }
  if (crumbFranchise) crumbFranchise.textContent = franchise || "GM Hub";
  pageTitle();
}

document.getElementById("brand")?.addEventListener("click", () => {
  // Teams is the hub's home. Its tab in the hub's own (hidden) row still opens it. Someone
  // who has no Team Builder (an elevated scout not given it) goes to their first page.
  const home = homeView() ?? "roster";
  (document.querySelector(`#main-nav button[data-view="${home}"]`) ?? document.querySelector(`#sub-nav button[data-view="${home}"]`))?.click();
});
// Once every script has loaded, so the sidebar holds exactly this person's pages.
queueMicrotask(() => {
  const home = homeView();
  const brand = document.getElementById("brand");
  if (brand && home && home !== "roster") brand.title = `Go to ${TITLES[home] ?? "your first page"}`;
});

// The franchise's name comes with the logo (web-brand.js) or, without one, from who is
// signed in. Either is enough; the later one wins only if it says more.
onBrand((b) => { if (b.franchise) { franchise = b.franchise; brandWords(); } });
brandWords();

// ---- who is signed in: the profile footer ----

fetch("/api/me").then((res) => (res.ok ? res.json() : null)).then((me) => {
  if (!me) return;
  if (me.franchise && !franchise) { franchise = me.franchise; brandWords(); }
  const avatar = document.getElementById("avatar");
  if (avatar) avatar.textContent = personInitials(me.name);
  const role = document.getElementById("profile-role");
  if (role) {
    role.textContent = "";
    const label = me.role === "gm" ? "GM" : me.role === "agm" ? "AGM" : me.role === "elevated" ? "Elevated scout" : me.role === "scout" ? "Scout" : "";
    if (label) {
      const badge = document.createElement("span");
      badge.className = `badge role sm ${me.role}`;
      badge.textContent = label;
      // "Elevated scout" fills the line by itself.
      role.append(badge, me.role === "elevated" ? "" : " Discord");
    }
  }
}).catch(() => {});

// ---- the live dot: its words become its title ----

const bridge = document.getElementById("bridge-status");
if (bridge) {
  const say = () => { bridge.title = bridge.textContent; };
  new MutationObserver(say).observe(bridge, { childList: true, characterData: true, subtree: true });
  say();
}
const sync = document.getElementById("sync-status");
const pill = document.getElementById("sync-pill");
if (sync && pill) {
  const look = () => { pill.classList.toggle("syncing", /^syncing/.test(sync.textContent)); pill.title = sync.textContent; };
  new MutationObserver(look).observe(sync, { childList: true, characterData: true, subtree: true });
  look();
}
const version = document.getElementById("app-version");
if (version) new MutationObserver(brandWords).observe(version, { childList: true, characterData: true, subtree: true });

// ---- the update button: its words say its state (updates.js and hub-bridge.js write them) ----
// "starting…", a stage, "… — restarting…" → busy; "update failed …" → failed; else the offer.

const notice = document.getElementById("update-notice");
if (notice) {
  const state = () => {
    const words = notice.textContent.trim();
    const failed = /failed/i.test(words);
    notice.classList.toggle("failed", failed);
    notice.classList.toggle("busy", !failed && (/…$/.test(words) || /restarting|installing|starting|download/i.test(words)));
  };
  new MutationObserver(state).observe(notice, { childList: true, characterData: true, subtree: true });
  state();
}

// ---- the drawer, on a phone ----

const menuButton = document.getElementById("menu-button");
const scrim = document.getElementById("drawer-scrim");
const html = document.documentElement;

function openDrawer(on) {
  if (!menuButton) return;
  if (on === html.classList.contains("menu-open")) return;
  html.classList.toggle("menu-open", on);
  menuButton.setAttribute("aria-expanded", String(on));
  if (on) (nav?.querySelector("button.active") ?? nav?.querySelector("button"))?.focus();
  else menuButton.focus();
}

if (menuButton) {
  menuButton.addEventListener("click", () => openDrawer(!html.classList.contains("menu-open")));
  scrim?.addEventListener("click", () => openDrawer(false));
  document.addEventListener("keydown", (e) => { if (e.key === "Escape" && html.classList.contains("menu-open")) openDrawer(false); });
  // Choosing a page closes the drawer; so does turning to a wide screen, where it has no place.
  nav?.addEventListener("click", (e) => { if (e.target.closest("button, a") && DRAWER.matches) openDrawer(false); });
  document.getElementById("brand")?.addEventListener("click", () => { if (DRAWER.matches) openDrawer(false); });
  DRAWER.addEventListener("change", (e) => { if (!e.matches) openDrawer(false); });
}
