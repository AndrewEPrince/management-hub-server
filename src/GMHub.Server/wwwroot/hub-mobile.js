// The hub on a phone — a browser-version addition.
//
// Below a phone's width the two rows of tabs across the top give way to one bar: a menu
// button, the name of the page you are on, and when the server last synced. The menu slides
// in from the left and lists every page. Above that width nothing here shows, and the hub
// is exactly as it is on a computer.
//
// The hub's own navigation is not replaced. Choosing a page in the menu presses the hub's
// own (hidden) tab for it, so the hub loads and remembers pages exactly as it always has.
//
// Pages are given their phone layouts one at a time. Until a page has one, it keeps its
// computer layout at a readable width and is panned sideways, rather than being crushed
// into a phone's width. A page that has been done marks itself with data-phone.

import { onBrand } from "./web-brand.js";
// Pop-ups on a phone: kept clear of the on-screen keyboard, wide tables given a faded edge.
import "./web-sheets.js";

const PHONE = "(max-width: 760px)";

// Every page, in the order of the menu. `group` puts a heading above the first of a run.
const PAGES = [
  { view: "current", label: "Current Rosters" },
  { view: "roster", label: "Team Builder" },
  { view: "longlist", label: "Longlist" },
  { view: "trade", label: "Trade", group: "Off Season" },
  { view: "board", label: "Trade Board", group: "Off Season" },
  { view: "tryout", label: "Tryouts", group: "Off Season" },
  { view: "draft", label: "Draft", group: "Off Season" },
  { view: "invites", label: "Invites", group: "Off Season" },
  { view: "players", label: "Players" },
  { view: "season", label: "Season" },
  { view: "scheduler", label: "Scheduler" },
  { view: "settings", label: "Settings" },
];

const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
};

/** The hub's own tab for a page: in the second row if it has one there, else the top row. */
const tabFor = (view) =>
  document.querySelector(`#sub-nav button[data-view="${view}"]`)
  ?? document.querySelector(`#main-nav button[data-view="${view}"]`);

// The server's own page (hub-page.html) has a sidebar that becomes the drawer by itself, with
// a menu button of its own (hub-shell.js): this bar and menu are for the hub's desktop page.
const sidebarPage = () => Boolean(document.getElementById("menu-button"));

function start() {
  const bar = document.getElementById("status-bar");
  const content = document.getElementById("content");
  if (sidebarPage() || !bar || !content || document.getElementById("mh-menu")) return;

  // ---- the bar ----
  const burger = el("button", "mh-burger", "☰");
  burger.id = "mh-burger";
  burger.setAttribute("aria-label", "Menu");
  burger.setAttribute("aria-expanded", "false");
  burger.setAttribute("aria-controls", "mh-menu");
  const title = el("span", "mh-title");
  // The franchise's logo, between the menu button and the page's name, once there is one.
  const logo = el("img", "mh-logo");
  logo.alt = "";
  logo.hidden = true;
  bar.prepend(burger, logo, title);

  // ---- the menu ----
  const scrim = el("div", "mh-scrim");
  scrim.hidden = true;
  const menu = el("nav", "mh-menu");
  menu.id = "mh-menu";
  menu.hidden = true;
  menu.setAttribute("aria-label", "Pages");

  const list = el("div", "mh-list");
  let lastGroup = null;
  for (const page of PAGES) {
    if (page.group && page.group !== lastGroup) list.append(el("span", "mh-group", page.group));
    lastGroup = page.group ?? null;
    const item = el("button", `mh-item${page.group ? " sub" : ""}`, page.label);
    item.dataset.go = page.view;
    list.append(item);
  }
  // The Team page lives on the server rather than in the hub, so it is a link.
  const team = el("a", "mh-item", "Team");
  team.href = "/?team";
  list.append(team);

  const foot = el("div", "mh-foot");
  // At the top of the menu: the logo, the franchise's name, and "GM Hub" under it.
  const head = el("div", "mh-brand");
  head.hidden = true;
  const headLogo = el("img");
  headLogo.alt = "";
  const headName = el("span", "mh-bname");
  const headWords = el("span", "mh-bwords");
  headWords.append(headName, el("small", null, "GM Hub"));
  head.append(headLogo, headWords);
  menu.append(head, list, foot);
  document.body.append(scrim, menu);

  onBrand((b) => {
    logo.hidden = head.hidden = !b.hasLogo;
    if (!b.hasLogo) return;
    const src = `/branding/logo?v=${encodeURIComponent(b.version)}`;
    if (logo.getAttribute("src") !== src) logo.src = headLogo.src = src;
    headName.textContent = b.franchise ?? "";
  });

  const open = (on) => {
    menu.hidden = scrim.hidden = !on;
    burger.setAttribute("aria-expanded", String(on));
    document.documentElement.classList.toggle("mh-open", on);
    if (on) (menu.querySelector(".mh-item.on") ?? menu.querySelector(".mh-item"))?.focus();
    else burger.focus();
  };
  burger.addEventListener("click", () => open(menu.hidden));
  scrim.addEventListener("click", () => open(false));
  document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !menu.hidden) open(false); });
  // Turned to a wide screen with the menu open: it has no place there.
  window.matchMedia(PHONE).addEventListener("change", (e) => { if (!e.matches && !menu.hidden) open(false); });

  list.addEventListener("click", (e) => {
    const item = e.target.closest("button[data-go]");
    if (!item) return;
    open(false);
    tabFor(item.dataset.go)?.click();
  });

  // ---- which page is open ----
  // Read from the hub rather than remembered here, so it is right however the page changed:
  // from this menu, from a link inside a page, or from the hub itself.
  const mark = () => {
    const view = document.querySelector("#content > .view.active")?.id?.replace(/^view-/, "");
    const page = PAGES.find((p) => p.view === view);
    title.textContent = page?.label ?? "GM Hub";
    for (const item of list.querySelectorAll("[data-go]")) item.classList.toggle("on", item.dataset.go === view);
  };
  new MutationObserver(mark).observe(content, { attributes: true, attributeFilter: ["class"], subtree: true });
  mark();

  // ---- who is signed in, and what only they are offered ----
  fetch("/api/me").then((res) => (res.ok ? res.json() : null)).then((me) => {
    if (!me) return;
    const post = (url, body) => fetch(url, {
      method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(body),
    });

    // "View as" is on the Team page, under Server, on a phone.

    const who = el("div", "mh-who");
    who.append(el("span", null, me.name ?? ""), el("span", "mh-role", me.role === "gm" ? "GM" : me.role === "agm" ? "AGM" : me.role === "elevated" ? "Elevated scout" : ""));
    const out = el("button", "mh-out", "Log out");
    out.addEventListener("click", async () => {
      await post("/api/rpc", { method: "auth.logout", params: {} }).catch(() => {});
      window.location.replace("/");
    });
    foot.append(who, out);
  }).catch(() => {});
}

const style = document.createElement("style");
style.textContent = `
  /* Not on a computer. */
  .mh-burger, .mh-title, .mh-logo { display: none; }
  .mh-menu, .mh-scrim { display: none; }

  @media ${PHONE} {
    /* One bar in place of the status line and both rows of tabs. */
    #main-nav, #sub-nav { display: none !important; }
    #status-bar { display: flex; align-items: center; gap: 10px; padding: 9px 12px;
      padding-left: max(12px, env(safe-area-inset-left, 0px)); padding-right: max(12px, env(safe-area-inset-right, 0px));
      background: var(--surface); border-bottom: 1px solid var(--line); flex: none; }
    #status-bar #app-version, #status-bar #bridge-status, #status-bar .web-viewas, #status-bar #auth-box { display: none; }
    #status-bar .status-sp { display: none; }
    #status-bar #sync-status { font-size: 11px; white-space: nowrap; flex: 0 1 auto; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
    #status-bar #update-notice { font-size: 11px; padding: 3px 8px; }
    .mh-burger { display: grid; place-items: center; width: 34px; height: 34px; margin: -4px 0 -4px -6px; flex: none;
      background: none; border: 0; border-radius: 6px; color: var(--dim); font-size: 19px; line-height: 1; cursor: pointer; }
    .mh-burger:focus-visible, .mh-item:focus-visible, .mh-out:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
    .mh-title { display: block; flex: 1 0 auto; max-width: 70%; min-width: 0; font-family: var(--font); font-weight: 650; font-size: .95rem; letter-spacing: -.02em; line-height: 1.1;
      color: var(--text); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }

    .mh-logo:not([hidden]) { display: block; flex: none; height: 24px; width: auto; max-width: 72px; object-fit: contain; }
    .mh-brand { flex: none; display: flex; align-items: center; gap: 10px; padding: 16px 18px 14px; border-bottom: 1px solid var(--line); }
    .mh-brand[hidden] { display: none; }
    .mh-brand img { display: block; flex: none; height: 40px; width: auto; max-width: 120px; object-fit: contain; }
    .mh-bwords { display: flex; flex-direction: column; min-width: 0; }
    .mh-bname { font: 650 .95rem/1.1 var(--font); letter-spacing: -.03em; color: var(--text); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .mh-bwords small { font-size: 11px; color: var(--faint); }

    .mh-scrim { display: block; position: fixed; inset: 0; z-index: 40; background: rgba(0, 0, 0, .55); }
    /* Near-black over a white page reads as a blackout, so the light theme dims it more gently. */
    :root[data-theme="light"] .mh-scrim { background: rgba(16, 24, 32, .32); }
    .mh-menu { display: flex; flex-direction: column; position: fixed; z-index: 41; top: 0; bottom: 0; left: 0; width: min(80vw, 300px);
      background: var(--surface); border-right: 1px solid var(--line);
      padding-top: env(safe-area-inset-top, 0px); padding-bottom: env(safe-area-inset-bottom, 0px); padding-left: env(safe-area-inset-left, 0px); }
    .mh-menu[hidden], .mh-scrim[hidden] { display: none; }
    .mh-list { flex: 1; min-height: 0; overflow-y: auto; display: flex; flex-direction: column; padding: 10px 0; }
    .mh-item { display: block; width: 100%; text-align: left; padding: 12px 18px; background: none; border: 0; border-left: 3px solid transparent;
      color: var(--dim); font: inherit; font-size: 15px; text-decoration: none; cursor: pointer; }
    .mh-item.sub { padding-left: 32px; font-size: 14px; }
    .mh-item.on { color: var(--text); background: linear-gradient(90deg, rgba(67,214,231,.14), rgba(var(--tint), .055)); border-left-color: var(--accent); }
    /* The dark theme's cyan is too pale to see on white, so the light theme uses its deeper cyan. */
    :root[data-theme="light"] .mh-item.on { background: linear-gradient(90deg, rgba(8,151,170,.12), rgba(var(--tint), .035)); }
    .mh-group { padding: 12px 18px 4px; font-size: 10.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); font-weight: 600; }
    .mh-foot { flex: none; display: flex; flex-direction: column; gap: 10px; padding: 14px 18px; border-top: 1px solid var(--line); font-size: 13px; color: var(--dim); }
    .mh-who { display: flex; align-items: baseline; gap: 8px; color: var(--text); }
    .mh-role { font-size: 11px; color: var(--faint); }
    .mh-viewas { display: flex; align-items: center; gap: 8px; color: var(--faint); }
    .mh-viewas select { font: inherit; flex: 1; color: var(--dim); }
    .mh-out { align-self: flex-start; background: rgba(var(--tint), .04); border: 1px solid var(--line-strong); border-radius: 8px; color: var(--text-2); font: inherit; font-size: .76rem; font-weight: 550; padding: 0 10px; height: 30px; cursor: pointer; }
    html.mh-open, html.mh-open body { overflow: hidden; }
  }`;
// The bar and menu's styles would hide the sidebar page's nav, so they are only for the
// desktop page. The panning rule below is for both.
if (!sidebarPage()) document.head.appendChild(style);

const panStyle = document.createElement("style");
panStyle.textContent = `
  @media ${PHONE} {
    /* A page without a phone layout yet keeps its computer layout and is panned sideways. */
    #content { overflow: auto; -webkit-overflow-scrolling: touch; }
    #content > .view:not([data-phone]) { min-width: 820px; }
  }`;
document.head.appendChild(panStyle);

// After the hub's own scripts have run, so its tabs exist to be pressed.
setTimeout(start, 0);

// ---- Players on a phone ----
//
// The spreadsheet stays a spreadsheet: it slides sideways with the player's name held in
// place, in whichever column preset is chosen. Across the top are three buttons — Preset,
// Filters, Pinned. The filters, a column down the side on a computer, open as a panel.
// Pinned players are not mixed into the list here: Pinned shows them on their own.
//
// The hub draws this page again whenever anything on it changes, so nothing is kept inside
// what it draws. The buttons are put back after each redraw, and what is open is remembered
// on the page's own outer element, which the hub never touches.
function players() {
  const view = document.getElementById("view-players");
  const host = document.getElementById("players-content");
  if (!view || !host) return;
  const phone = window.matchMedia(PHONE);
  let coloured = false;   // the colour scale is switched on once, the first time the list shows

  const done = el("button", "mhp-done", "Done");
  done.hidden = true;
  view.append(done);
  const filters = (on) => { view.classList.toggle("mhp-filters", on); done.hidden = !on; };
  done.addEventListener("click", () => filters(false));

  const say = (node, text) => { if (node.textContent !== text) node.textContent = text; };

  function sync() {
    view.toggleAttribute("data-phone", phone.matches);
    if (!phone.matches) { view.classList.remove("mhp-filters", "mhp-pinsonly"); done.hidden = true; return; }

    const bar = host.querySelector(".tb-bar");
    if (!bar) { filters(false); return; }   // a profile is open: it has no list bar

    const heat = bar.querySelector("#tb-heat");
    if (heat && !coloured) {
      coloured = true;
      if (!heat.classList.contains("on")) { heat.click(); return; }   // the hub redraws, and this runs again
    }

    let box = bar.querySelector(".mhp-btns");
    if (!box) {
      box = el("span", "mhp-btns");
      const f = el("button", "mhp-btn", "Filters");
      f.dataset.mhp = "filters";
      const p = el("button", "mhp-btn", "Pinned");
      p.dataset.mhp = "pinned";
      f.addEventListener("click", () => filters(true));
      p.addEventListener("click", () => { view.classList.toggle("mhp-pinsonly"); sync(); });
      box.append(f, p);
      bar.append(box);
    }
    const on = host.querySelectorAll(".pv-side .pv-chip.on").length;
    const pins = host.querySelectorAll(".tb-td.pin.on").length;
    const pinsOnly = view.classList.contains("mhp-pinsonly");
    say(box.querySelector('[data-mhp="filters"]'), `Filters${on ? ` · ${on}` : ""}`);
    const pinned = box.querySelector('[data-mhp="pinned"]');
    say(pinned, `Pinned${pins ? ` · ${pins}` : ""}`);
    pinned.classList.toggle("on", pinsOnly);
    pinned.setAttribute("aria-pressed", String(pinsOnly));

    // Said in place of an empty table when Pinned is open and nobody is pinned.
    let none = host.querySelector(".mhp-none");
    const wanted = pinsOnly && pins === 0;
    if (wanted && !none) {
      none = el("p", "mhp-none", "Nobody is pinned. Tap ☆ beside a player to pin them; they then show here instead of in the list.");
      bar.after(none);
    } else if (!wanted && none) none.remove();
  }

  new MutationObserver(sync).observe(host, { childList: true, subtree: true });
  phone.addEventListener("change", sync);
  sync();
}

const playersStyle = document.createElement("style");
playersStyle.textContent = `
  .mhp-btns, .mhp-done, .mhp-none { display: none; }
  @media ${PHONE} {
    #view-players[data-phone] .pv-shell { display: block; height: 100%; }
    #view-players[data-phone] .pv-side { display: none; }
    #view-players[data-phone] .pv-main.tb-main { height: 100%; }
    #view-players[data-phone] .tb-wrap { padding: 0; }

    /* The bar: Preset, Filters, Pinned; then find, the colour scale and the count. */
    #view-players[data-phone] .tb-bar { flex-wrap: wrap; gap: 7px 8px; padding: 9px 10px; }
    #view-players[data-phone] .tb-bar .wc-pick { order: 1; flex: 1 1 130px; min-width: 120px; display: flex; align-items: center; gap: 6px; }
    /* 16px, as every box on a phone is: an iPhone zooms the page in on a smaller one and leaves it zoomed. */
    #view-players[data-phone] .tb-bar .wc-pick select { flex: 1; min-width: 0; font: inherit; font-size: 16px; padding: 6px 6px; }
    #view-players[data-phone] .mhp-btns { order: 2; display: flex; gap: 6px; }
    .mhp-btn { font: inherit; font-size: .76rem; font-weight: 550; padding: 0 10px; height: 30px; border-radius: 8px; border: 1px solid var(--line-strong); background: rgba(var(--tint), .04); color: var(--text-2); white-space: nowrap; cursor: pointer; }
    .mhp-btn.on { background: var(--accent-bg); border-color: var(--accent-ln); color: var(--accent-soft); }
    #view-players[data-phone] .tb-bar .tb-find { order: 3; flex: 1 1 100px; min-width: 0; }
    #view-players[data-phone] .tb-bar .tb-heat { order: 4; }
    #view-players[data-phone] .tb-bar .tb-count { order: 5; margin-left: auto; font-size: 11px; white-space: nowrap; }
    #view-players[data-phone] .tb-bar .tb-hint { display: none; }
    #view-players[data-phone] .tb-scroll { border-left: 0; border-right: 0; border-radius: 0; }
    .mhp-none { display: block; margin: 0; padding: 14px 12px; font-size: .84rem; color: var(--dim); }

    /* The pin and the name stay put while the stats slide under them. */
    #view-players[data-phone] .tb-th:nth-child(1), #view-players[data-phone] .tb-td.pin { position: sticky; left: 0; }
    #view-players[data-phone] .tb-th:nth-child(2), #view-players[data-phone] .tb-td.name { position: sticky; left: 26px; box-shadow: 1px 0 0 var(--line); }
    #view-players[data-phone] .tb-th:nth-child(1), #view-players[data-phone] .tb-th:nth-child(2) { z-index: 3; }
    /* No colour here: the held cells take their solid ground from hub-players.css (the panel's
       surface, --pv-odd-solid and --pv-pin-solid), so on the phone they match the rest of the row
       and the stripes and pinned wash carry on through them, in both themes. */
    #view-players[data-phone] .tb-td.pin, #view-players[data-phone] .tb-td.name { z-index: 1; }

    /* Pinned players are out of the list, and on their own under Pinned. */
    #view-players[data-phone]:not(.mhp-pinsonly) .tb-td.pinned { display: none; }
    #view-players[data-phone].mhp-pinsonly .tb-td:not(.pinned) { display: none; }

    /* The filters, as a panel over the page. */
    #view-players[data-phone].mhp-filters .pv-side { display: flex; position: fixed; inset: 0; z-index: 30; background: var(--bg); border: 0; overflow-y: auto;
      padding: env(safe-area-inset-top, 0px) 0 calc(76px + env(safe-area-inset-bottom, 0px)); }
    #view-players[data-phone].mhp-filters .pv-side .pv-pins, #view-players[data-phone].mhp-filters .pv-side .pv-more { display: none; }
    #view-players[data-phone] .pv-chip { padding-top: 6px; padding-bottom: 6px; }
    .mhp-done { display: block; position: fixed; z-index: 31; left: 12px; right: 12px; bottom: calc(12px + env(safe-area-inset-bottom, 0px));
      padding: 13px; border-radius: 10px; border: 1px solid transparent; background: linear-gradient(135deg, var(--accent-soft), var(--accent)); color: var(--accent-ink); box-shadow: 0 0 20px rgba(67,214,231,.25); font: inherit; font-size: 15px; font-weight: 650; cursor: pointer; }
    /* A glow suits a dark page; on a light one it becomes a soft shadow in the deeper cyan. */
    :root[data-theme="light"] .mhp-done { box-shadow: 0 4px 14px rgba(8,151,170,.22); }
    .mhp-done[hidden] { display: none; }

    /* A profile: one page, top to bottom. */
    #view-players[data-phone] .pv-right { height: 100%; }
    #view-players[data-phone] .pv-mode { padding: 10px 12px 0; }
    #view-players[data-phone] .pv-right .pv-main { padding: 12px 12px 44px; }
    #view-players[data-phone] .pv-top { grid-template-columns: 1fr; gap: 14px; }
    #view-players[data-phone] .pv-block { overflow-x: auto; }
  }`;
document.head.appendChild(playersStyle);
setTimeout(players, 0);

// The Roster Planner and the Longlist have phone pages of their own, in their own file.
// Fetched after everything else: it uses the bridge, which is the file that loads this one.
setTimeout(() => import("./web-lists.js").catch(() => {}), 0);

// The Off Season pages are rearranged rather than redrawn; that lives in its own file too.
setTimeout(() => import("./web-offseason.js").catch(() => {}), 0);

// Season and Settings, the last of the pages, in their own file.
setTimeout(() => import("./web-more.js").catch(() => {}), 0);
