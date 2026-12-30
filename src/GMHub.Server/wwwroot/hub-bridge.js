// The hub's bridge, for a browser.
//
// The hub's pages ask for everything through two functions, call() and on(). In the desktop
// app those talk to the window the pages sit in. Here they talk to the GM Hub Server, and
// the pages themselves are the desktop app's own, unchanged. The server serves this file in
// place of the hub's scripts/bridge.js.
// Who the page is for, first of all: an elevated scout has only some of the hub (hub-access.js).
import { ELEVATED, notTheirs, prune } from "./web-access.js";
// The one screen the browser version adds. Imported here, first, so its tab is in the top
// row before the hub's own code wires that row up.
import "./web-rosters.js";
// Text being typed is not lost to a refresh: refreshes wait for it, and unsaved notes are kept.
import { whenQuiet } from "./web-drafts.js";
// The franchise's logo at the top left, once the GM has put one up, and its Settings section.
import { mountBrandSettings } from "./web-brand.js";
// Settings > Scouting: the criteria scouts rate a player on, which the GM chooses (see hub-criteria.js).
import { mountCriteriaSettings } from "./web-criteria.js";
import { mountPlayerSettings } from "./web-columns.js";
import { mountProfileSettings } from "./web-profiles.js";
import "./web-notelocks.js";
import "./web-mobile.js";
// Each tier's name in its own colour.
import "./web-tiers.js";
// The Scheduler: a top tab, so imported before the hub wires the top row, like Current Rosters.
import "./web-scheduler.js";
// The server's shell around the hub's screens: the sidebar's active item, the breadcrumb,
// the phone drawer (see hub-shell.js).
import "./web-shell.js";
// A refresh, or the reload after an update, opens the page you were on (see hub-stay.js).
import { keep, kept } from "./web-stay.js";
// The DND list: players the franchise will not draft, with why. It is a choice under Show on
// the Longlist (see hub-dnd.js).
import "./web-dnd.js";
// Every scout's rating of a longlist player, opened by clicking the player's card, and
// leaving one out (see hub-ratings.js).
import "./web-ratings.js";
// The Trade Board's Trade Up and Trade Down lanes ask what kind of trade first: to a round, or
// a pick as before (see hub-trade-kind.js).
import "./web-tradekind.js";
// The "What's new" card a GM or AGM sees once, the first time they open the server after it
// has moved to a new release (see hub-whatsnew.js).
import { mountWhatsNewSetting } from "./web-whatsnew.js";
// Settings > Elevated scouts: the role's switch and the tabs it has (see hub-elevated.js).
import { mountElevatedSettings } from "./web-elevated.js";
// Each person's light or dark theme and the franchise's backdrop (see appearance.js, served
// here as web-appearance.js): the switch in the top bar and Settings > Appearance.
import { themeToggle, mountAppearanceSettings, refreshBackdrop } from "./web-appearance.js";

// Tryouts asks for a day and times for a new session, and shows them (see hub-tryout-times.js).
setTimeout(() => import("./web-tryouts.js").catch(() => {}), 0);

// Tryout player cards are pared down here: no "Take at" rounds, no Priority or Offer, and
// the add button files someone on the longlist rather than the shortlist. Asked for after
// the hub's own scripts have run, since this file is one of the things they load.
setTimeout(() => import("./tryout.js")
  .then((m) => m.setTryoutCard?.({ rounds: false, verdicts: ["dnd"], list: "longlist" }))
  .catch(() => {}), 0);

// Every script above has put its own item into the sidebar by now, and the hub has not yet
// wired the sidebar up: the items an elevated scout has no page for are taken out here.
prune();

const listeners = new Map();
let source = null;
// The live connection. The browser tries again by itself after a dropped connection, but it
// gives up for good on a refused one (a tunnel's error page while the server restarts, say),
// so then it is made again here, after a wait that grows to half a minute. Whatever was sent
// while it was down is missed, so each time it opens again after the first, the pages are
// told ("live.reconnected") and read again what they show.
let openedOnce = false;
let retryIn = 3000;
let retryTimer = null;

const deliver = (name, payload) => { for (const fn of listeners.get(name) ?? []) fn(payload); };
// What makes the pages draw themselves again waits while someone is typing (see hub-drafts.js).
const HELD = new Set(["sync.finished", "live.reconnected", "criteria.saved"]);
const tell = (name, payload) => {
  if (HELD.has(name)) whenQuiet(name, () => deliver(name, payload));
  else deliver(name, payload);
};

function listen() {
  if (source || retryTimer || typeof EventSource === "undefined") return;
  const mine = source = new EventSource("/api/events");
  mine.addEventListener("open", () => {
    retryIn = 3000;
    if (openedOnce) tell("live.reconnected", {});
    openedOnce = true;
  });
  mine.addEventListener("error", () => {
    if (mine.readyState !== EventSource.CLOSED || source !== mine) return;   // still trying by itself
    mine.close();
    source = null;
    retryTimer = setTimeout(() => { retryTimer = null; listen(); }, retryIn);
    retryIn = Math.min(retryIn * 2, 30000);
  });
  // The hub's own events: a sync starting, moving along, finishing.
  mine.addEventListener("hub", (e) => {
    const { event: name, payload } = JSON.parse(e.data);
    // An elevated scout is sent only that a sync started or finished, with nothing about it.
    // The hub expects a little more than that, so it is told the plainest thing that is true:
    // a sync that ran, with nothing to report. How far along one is, is not said at all.
    if (ELEVATED && name === "sync.progress") return;
    if (ELEVATED && name === "sync.started") { tell(name, { trigger: "manual" }); return; }
    if (ELEVATED && name === "sync.finished") { tell(name, { ran: true, tabsSynced: [], warnings: [], errors: [] }); return; }
    tell(name, payload);
  });
}

/** Subscribes to an event the server sends without being asked. Returns an unsubscribe function. */
export function on(name, fn) {
  const set = listeners.get(name) ?? new Set();
  set.add(fn);
  listeners.set(name, set);
  listen();
  return () => set.delete(fn);
}

// A session to open the next time Tryouts loads, set by openTryoutSession.
let nextTryoutSession = null;

/** Opens Off Season > Tryouts on one session (from the Scheduler). */
export function openTryoutSession(sessionId) {
  nextTryoutSession = Number(sessionId);
  document.querySelector(`#sub-nav button[data-view="tryout"]`)?.click();
}

// Players' names by longlist card ("l:<entryId>") and tryout seat ("t:<session>:<seat>"),
// from what the hub was last sent, so the DND question can name who it is about.
const dndNames = new Map();

export async function call(method, params = {}) {
  // A request for a page this person does not have is never answered, so it is not asked.
  // (The hub opens Team Builder by itself before any other page, whoever is looking.)
  if (notTheirs(method)) return new Promise(() => {});
  // Reading the draft off the league's sheets is a sync, and a sync is never an elevated
  // scout's to run: the server refuses both of these. The Draft page's "Refresh" and "Watch
  // draft" ask for one and then read the board again, so for them it is answered here, as
  // done, and the board is read again from what the server already has.
  if (ELEVATED && (method === "invites.poll" || method === "invites.pullBoard")) return { ok: true };
  // Marking someone DND (on the longlist or at a tryout) asks why first, and the reason goes
  // with the request: the server puts them on the DND list with it. Cancelling changes
  // nothing, and the page simply draws itself as it was.
  const markingDnd = (method === "longlist.setDesignation" && params?.designation === "dnd")
    || (method === "tryout.setVerdict" && params?.verdict === "dnd");
  const dndName = markingDnd
    ? dndNames.get(method === "longlist.setDesignation" ? `l:${params.entryId}` : `t:${params.sessionId}:${params.seat}`)
    : null;
  if (markingDnd && params.reason == null) {
    const { askDndReason } = await import("./web-dnd.js");
    const reason = await askDndReason({ name: dndName });
    if (reason == null) return {};
    params = { ...params, reason };
  }
  // A new tryout session is given its day and times before it is made, so it goes straight
  // onto the Scheduler. The dialog stays open while it is made, so a refusal is shown there
  // with what was typed; the hub is given the made session as usual. Cancelling the dialog
  // makes nothing; Tryouts simply goes on waiting.
  if (method === "tryout.createSession" && params?.date == null) {
    const { askTryoutTime } = await import("./web-tryouts.js");
    let made = null;
    const picked = await askTryoutTime({
      tierId: params?.tierId ?? null,
      submit: async (time) => { made = await call(method, { ...params, ...time }); },
    });
    if (!picked) return new Promise(() => {});
    return made;
  }
  if (method === "tryout.get" && nextTryoutSession != null) {
    params = { ...params, sessionId: nextTryoutSession };
    nextTryoutSession = null;
  }
  // Opening someone's Discord profile is the browser's own job here: a new tab. Only an id
  // made of digits is turned into a link.
  if (method === "shell.openDiscordUser") {
    const id = String(params.discordId ?? "");
    if (!/^\d{5,25}$/.test(id)) return { opened: false };
    window.open(`https://discord.com/users/${id}`, "_blank", "noopener");
    return { opened: true };
  }

  const res = await fetch("/api/rpc", {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify({ method, params }),
  });
  const data = await res.json().catch(() => ({}));

  // Not signed in, or not someone the hub is for: back to the server's front page, which
  // shows whatever this person should be seeing.
  if (res.status === 401 || data.home) {
    window.location.replace("/");
    return new Promise(() => {});
  }
  // The hub's Settings page has nowhere to show a refused sheet link, so it is said beside
  // the box it was typed in.
  if (method === "settings.setSheet") {
    const row = document.getElementById(`sk-${params.key}`)?.closest(".sheet-row");
    if (row) {
      let said = row.querySelector(".web-sheet-problem");
      if (!said) { said = document.createElement("p"); said.className = "web-sheet-problem"; said.style.cssText = "margin:4px 0 0;font-size:12px;color:var(--crit,#d95f68)"; row.appendChild(said); }
      said.textContent = res.ok ? "" : (data.error ?? "That could not be saved.");
    }
  }
  if (!res.ok) throw new Error(data.error ?? `The server said no (${res.status}).`);

  if (method === "auth.logout") window.location.replace("/");
  // The sessions with their days and times, for the Tryouts page to show beside each.
  if (method === "tryout.get") window.dispatchEvent(new CustomEvent("gmhub:tryouts", { detail: data.result }));

  // Who is who, for the DND question; and word that a player marked DND has moved.
  const cards = data.result?.entries ?? data.result?.state?.entries;
  if (method.startsWith("longlist.") && Array.isArray(cards)) for (const e of cards) dndNames.set(`l:${e.entryId}`, e.playerName);
  // Each card's left-out ratings, for the cards the Longlist is about to draw (hub-ratings.js).
  // Told before the page has the reply, so the marks are ready when the cards are drawn.
  if (method.startsWith("longlist.") && Array.isArray(cards)) window.dispatchEvent(new CustomEvent("gmhub:longlist", { detail: cards }));
  if (method === "tryout.get") for (const p of data.result?.participants ?? []) dndNames.set(`t:${data.result.sessionId}:${p.seat}`, p.playerName);
  // A tryout's DND call can put someone on the list or take them off, so the list is read again.
  if (markingDnd || method === "tryout.setVerdict") {
    import("./web-dnd.js").then((m) => {
      if (markingDnd) m.toast(`${dndName ?? "They are"}${dndName ? " is" : ""} on the DND list now (Longlist › Show › DND).`);
      // This page drew its longlist from the reply already, so it need not read it again.
      m.refreshDnd({ fresh: true });
    }).catch(() => {});
  }

  // Sheets are shown, and given, as their Google links here rather than the id inside one.
  // The server keeps the id; a link is rebuilt around it for the box.
  if (method === "settings.getSheets") {
    for (const s of data.result.sheets) {
      if (!s.value) continue;
      s.value = s.key.endsWith("_folder")
        ? `https://drive.google.com/drive/folders/${s.value}`
        : `https://docs.google.com/spreadsheets/d/${s.value}`;
      s.hint = s.hint.replace(/\s*Paste the folder ID from its Drive URL\.?/i, "");
    }
  }
  return data.result;
}

// ---- the two things the browser version adds to the hub's own page ----

// A way to the Team page, which lives on the server rather than in the hub. It is a link,
// not one of the hub's own tabs, so the hub's navigation code leaves it alone.
const nav = document.getElementById("main-nav");
if (nav && !ELEVATED && !nav.querySelector(".web-team")) {
  const style = document.createElement("style");
  style.textContent = `#main-nav a.web-team { color: var(--dim); padding: 9px 15px; font-size: .88rem; text-decoration: none; }
    #main-nav a.web-team:hover { color: var(--text); }`;
  document.head.appendChild(style);
  const team = document.createElement("a");
  team.className = "web-team";
  team.href = "/?team";
  team.textContent = "Team";
  // Under Manage in the sidebar (hub-page.html), else at the end of the top row.
  (nav.querySelector('.nav-group[data-nav-group="manage"]') ?? nav).appendChild(team);
}

// "View as", for the GM: look at the hub the way an AGM does, or go to the scouting page as
// a scout. The switch only asks; it is the server that then treats this login as the lower
// role and refuses what that role is refused. While it is on, a bar across the top says so
// and offers the way back.
async function viewAs(role) {
  await fetch("/api/view-as", {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify({ role }),
  });
  // A scout has no hub: their view is the scouting page on the server's front page.
  if (role === "scout") window.location.assign("/");
  else window.location.reload();
}

fetch("/api/me").then((res) => (res.ok ? res.json() : null)).then((me) => {
  if (!me) return;
  // An elevated scout has no Settings page, so none of its sections are built; only the
  // "View as" bar further down is theirs, when it is the GM looking.
  const staff = me.role === "gm" || me.role === "agm";

  // Settings that belong to whoever runs the server. An AGM is not shown them (and the
  // server refuses them from an AGM in any case). The key-file picker opens a file dialog on
  // the desktop and can do nothing in a browser, so nobody is shown it here.

  // The Source sheets section asks for links here, so its own line says so.
  const sheetsHint = document.getElementById("sheet-settings")?.parentElement?.querySelector(".set-hint");
  if (sheetsHint) sheetsHint.textContent = "Each dataset comes from its own sheet. Paste the sheet's Google link (or the folder's link, where it asks for a folder) and press Save.";
  const gone = (el) => { if (el) el.style.display = "none"; };
  gone(document.getElementById("cred-pick"));

  // Two Settings sections the browser version adds: Players, where each person chooses the
  // columns of their own Players spreadsheet, and Player profiles, where they choose what a
  // profile shows.
  if (staff && !document.getElementById("web-set-players")) {
    const section = (id, title, hint, empty) => {
      const block = document.createElement("div");
      block.className = "set-block";
      block.id = id;
      const h = document.createElement("h2");
      h.textContent = title;
      const p = document.createElement("p");
      p.className = "set-hint";
      p.textContent = hint;
      const body = document.createElement("div");
      if (empty) { body.className = "web-set-soon"; body.textContent = empty; }
      block.append(h, p, body);
      return block;
    };
    const sheets = document.getElementById("sheet-settings")?.closest(".set-block");
    const added = [];

    // Franchise logo: the GM's alone. Drawn and run by web-brand.js.
    if (me.role === "gm") {
      const logo = section("web-set-brand", "Franchise logo",
        "Shown at the top of every page, on the sign-in page and on the browser tab. Everyone on the team sees it.", null);
      added.push(logo);
      mountBrandSettings(logo.lastElementChild);

      // Scouting: what scouts rate a player on. The GM's alone, like the logo. Drawn and run
      // by web-criteria.js.
      const scouting = section("web-set-scouting", "Scouting",
        "What your scouts rate each player on. Everyone who scouts sees the same list, in this order.", null);
      added.push(scouting);
      mountCriteriaSettings(scouting.lastElementChild);

      // Elevated scouts: whether the role exists, and which tabs it has. The GM's alone.
      // Drawn and run by web-elevated.js.
      const elevated = section("web-set-elevated", "Elevated scouts",
        "A scout you trust with more of the hub. An elevated scout uses these pages in place of the scouts' page, sees only the tiers you give them on the Team page, and is shown no MMR while Off season is checked.", null);
      added.push(elevated);
      mountElevatedSettings(elevated.lastElementChild);
    }

    // Players: which columns your own Players spreadsheet shows. Drawn and run by
    // web-columns.js, which is handed the empty space under the heading.
    const players = section("web-set-players", "Players",
      "Which stats your Players spreadsheet shows. This is your own view: it does not change anyone else's.", null);
    players.style.maxWidth = "760px";
    added.push(players);
    mountPlayerSettings(players.lastElementChild);

    // Player profiles: which sections and stats a profile shows. Drawn and run by
    // web-profiles.js, like the Players section above.
    const profiles = section("web-set-profiles", "Player profiles",
      "Which sections and stats a player's profile shows. This is your own view: it does not change anyone else's.", null);
    added.push(profiles);
    mountProfileSettings(profiles.lastElementChild);

    // Appearance: the theme (each person's own) and the backdrop (the GM's choice for everyone).
    // Drawn and run by web-appearance.js.
    const theme = section("web-set-theme", "Theme",
      "Light or dark. This is your own: it follows you to every device you sign in on, and changes nobody else's.", null);
    const backdrop = section("web-set-backdrop", "Backdrop",
      me.role === "gm" ? "What sits behind the panels on every page, for everyone on the team." : "What sits behind the panels on every page. The GM chooses it for the team.", null);
    added.unshift(theme, backdrop);
    mountAppearanceSettings(theme.lastElementChild, backdrop.lastElementChild, me.role === "gm");

    // Above the sheet links, which are long and rarely changed.
    if (sheets) sheets.before(...added);
    else document.getElementById("view-settings")?.append(...added);
  }

  // Settings as tabs rather than one long page. Each of the page's sections is put under
  // a tab; only the open tab's sections show. The sections themselves are the hub's own and
  // are not moved or rebuilt, so the hub goes on filling them in exactly as before.
  const settings = document.getElementById("view-settings");
  if (settings && !settings.querySelector(".web-settabs")) {
    // Sync sits with the general settings: its tick and button are things a GM reaches for
    // as often as anything else there, and its log is folded away so it takes little room.
    const tabOf = (block) =>
      block.querySelector("#sheet-settings") ? "sheets"
      : block.id === "web-set-players" ? "players"
      : block.id === "web-set-profiles" ? "profiles"
      : block.id === "web-set-brand" ? "brand"
      : block.id === "web-set-scouting" ? "scouting"
      : block.id === "web-set-elevated" ? "elevated"
      : block.id === "web-set-theme" || block.id === "web-set-backdrop" ? "appearance"
      : "general";
    const blocks = [...settings.querySelectorAll(".set-block")];
    blocks.forEach((b) => { b.dataset.tab = tabOf(b); });

    const names = [["general", "General"], ["appearance", "Appearance"], ["brand", "Franchise logo"], ["scouting", "Scouting"], ["elevated", "Elevated scouts"],["players", "Players"], ["profiles", "Player profiles"], ["sheets", "Source sheets"]]
      .filter(([key]) => blocks.some((b) => b.dataset.tab === key));
    const bar = document.createElement("nav");
    bar.className = "web-settabs";
    for (const [key, label] of names) {
      const b = document.createElement("button");
      b.dataset.settab = key;
      b.textContent = label;
      bar.appendChild(b);
    }
    (settings.querySelector("h1") ?? settings.firstElementChild)?.after(bar);

    const open = (key) => {
      settings.dataset.webtab = key;
      bar.querySelectorAll("button").forEach((b) => b.classList.toggle("active", b.dataset.settab === key));
      keep("settings", key);
    };
    bar.addEventListener("click", (e) => { const b = e.target.closest("button[data-settab]"); if (b) open(b.dataset.settab); });
    // The tab that was open before a reload, if this person still has it (an AGM has fewer).
    const before = kept("settings");
    open(names.some(([key]) => key === before) ? before : "general");

    const tabStyle = document.createElement("style");
    tabStyle.textContent = `
      .web-settabs { display: flex; gap: 2px; margin: 0 0 22px; border-bottom: 1px solid var(--line); overflow-x: auto; }
      .web-settabs button { position: relative; background: none; border: 0; border-radius: 0; color: var(--dim); padding: 10px 14px; font-size: .84rem; font-weight: 500; white-space: nowrap; }
      .web-settabs button:hover:not(:disabled) { color: var(--text-2); background: none; }
      .web-settabs button.active { color: var(--text); }
      .web-settabs button.active::after { content: ""; position: absolute; left: 10px; right: 10px; bottom: -1px; height: 2px; border-radius: 99px; background: var(--accent); box-shadow: var(--glow); }
      ${names.map(([key]) => `#view-settings[data-webtab="${key}"] .set-block:not([data-tab="${key}"]) { display: none; }`).join("\n      ")}`;
    document.head.appendChild(tabStyle);
  }
  if (me.role !== "gm") {
    gone(document.getElementById("sync-auto")?.closest("label"));
    gone(document.getElementById("sync-auto-note"));
    gone(document.getElementById("franchise-select")?.closest(".set-block"));
  } else {
    mountUpdateSetting().catch(() => {});
  }
  if (staff) {
    // After the GM's updates section has been built, so this one sits under it.
    fetch("/api/whatsnew/notes").then((r) => (r.ok ? r.json() : null))
      .then((state) => { if (state) mountWhatsNewSetting(state.version); }).catch(() => {});
  }
  const style = document.createElement("style");
  style.textContent = `
    .web-set-soon { font-size: .82rem; color: var(--faint); padding: 18px; border: 1px dashed var(--line-strong); border-radius: 12px; text-align: center; }
    .web-viewas { display: inline-flex; align-items: center; gap: 8px; color: var(--faint); font-size: .76rem; }
    .web-viewas select { font: inherit; font-size: .76rem; font-weight: 600; color: var(--text-2); }
    .web-viewing { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 10px;
      padding: 9px 34px; font-size: .8rem; color: var(--warn); background: var(--warn-bg); border-bottom: 1px solid var(--warn-ln); }
    .web-viewing button { font: inherit; font-size: .76rem; font-weight: 600; cursor: pointer; background: none; color: var(--warn);
      border: 1px solid var(--warn-ln); border-radius: 8px; padding: 0 10px; height: 30px; }
    .web-viewing button:hover { border-color: var(--warn); background: var(--warn-bg); }`;
  document.head.appendChild(style);

  if (me.viewingAs) {
    const bar = document.createElement("div");
    bar.className = "web-viewing";
    const said = document.createElement("span");
    said.textContent = `You are looking at this the way ${me.viewingAs === "agm" ? "an AGM" : me.viewingAs === "elevated" ? "an elevated scout" : "a scout"} sees it.`;
    const back = document.createElement("button");
    back.textContent = "Back to GM view";
    back.addEventListener("click", () => viewAs(null));
    bar.append(said, back);
    // Above the page: in the sidebar layout that is the main column, not the whole shell.
    (document.getElementById("app-main") ?? document.getElementById("app-shell"))?.prepend(bar);
    return;
  }

  if (!me.canViewAs) return;
  const label = document.createElement("label");
  label.className = "web-viewas";
  label.append("View as ");
  const pick = document.createElement("select");
  pick.setAttribute("aria-label", "View as");
  // An elevated scout is offered only while the GM has the role switched on.
  const roles = [["", "GM"], ["agm", "AGM"], ...(me.elevatedScouts ? [["elevated", "Elevated scout"]] : []), ["scout", "Scout"]];
  for (const [value, text] of roles) pick.add(new Option(text, value));
  pick.addEventListener("change", () => { if (pick.value) viewAs(pick.value); });
  label.append(pick);
  // In the topbar (hub-page.html), else beside the sign-in on the status line.
  const slot = document.getElementById("top-actions");
  if (slot) slot.prepend(label); else document.getElementById("auth-box")?.before(label);
}).catch(() => {});

// The sync log, folded away. After a sync the hub writes a line per sheet and per warning
// under the Sync button; here that sits behind one line that says how it went, to open when
// wanted. The hub's own element is moved inside, not replaced, so the hub keeps writing to it.
const syncLog = document.getElementById("sync-result");
if (syncLog && !syncLog.closest("details")) {
  const fold = document.createElement("details");
  fold.className = "web-synclog";
  const summary = document.createElement("summary");
  fold.appendChild(summary);
  syncLog.before(fold);
  fold.appendChild(syncLog);

  const style = document.createElement("style");
  style.textContent = `
    .web-synclog { margin-top: 14px; border: 1px solid var(--line); border-radius: var(--radius, 14px); background: var(--surface); }
    .web-synclog summary { list-style: none; display: flex; align-items: center; gap: 10px; padding: 12px 16px; cursor: pointer; font-size: .86rem; font-weight: 600; color: var(--text-2); }
    .web-synclog summary::-webkit-details-marker { display: none; }
    .web-synclog summary::before { content: "›"; color: var(--faint); transition: transform .15s; }
    .web-synclog[open] summary::before { transform: rotate(90deg); }
    .web-synclog summary:hover { color: var(--text); }
    .web-synclog summary.problem { color: var(--crit); }
    .web-synclog #sync-result { margin: 0 16px 16px; padding: 12px 14px; border: 1px solid var(--line); border-radius: 10px; background: var(--inset); color: var(--dim); font-family: var(--mono); font-size: .74rem; line-height: 1.55; white-space: pre-wrap; }
    .web-synclog #sync-result.error { color: var(--crit); }
    /* On a phone a second frame inside the card costs the log about 60px a line, so there the
       log fills the card under a rule instead, and its lines wrap far less. */
    @media (max-width: 760px) {
      .web-synclog #sync-result { margin: 0; padding: 12px 16px 14px; border: 0; border-top: 1px solid var(--line); border-radius: 0 0 var(--radius, 14px) var(--radius, 14px); }
    }`;
  document.head.appendChild(style);

  const describe = () => {
    const lines = syncLog.textContent.split("\n").filter((l) => l.trim());
    fold.hidden = lines.length === 0;
    const warnings = lines.filter((l) => l.startsWith("warning:")).length;
    const errors = lines.filter((l) => l.startsWith("error:") || l.startsWith("sync failed")).length;
    const parts = [];
    if (errors) parts.push(`${errors} error${errors === 1 ? "" : "s"}`);
    if (warnings) parts.push(`${warnings} warning${warnings === 1 ? "" : "s"}`);
    summary.textContent = `Sync log${parts.length ? ` — ${parts.join(", ")}` : ""}`;
    summary.classList.toggle("problem", errors > 0);
  };
  new MutationObserver(describe).observe(syncLog, { childList: true, characterData: true, subtree: true });
  describe();
}

// ---- updates to the server itself ----

/**
 * The GM's switch for whether the server installs new releases by itself, under General in
 * Settings. Built here because it is about the server, which the desktop hub knows nothing of.
 */
async function mountUpdateSetting() {
  const sync = document.getElementById("sync-run")?.closest(".set-block");
  if (!sync || document.getElementById("web-set-updates")) return;
  const res = await fetch("/api/updates");
  if (!res.ok) return;
  const state = await res.json();

  const block = document.createElement("div");
  block.className = "set-block";
  block.id = "web-set-updates";
  block.dataset.tab = "general";
  const h = document.createElement("h2");
  h.textContent = "Server updates";
  const hint = document.createElement("p");
  hint.className = "set-hint";
  hint.textContent = `This server is on v${state.current}. A new release replaces the program and its pages; your data and Google key are left untouched.`;
  const label = document.createElement("label");
  label.className = "checkline";
  const box = document.createElement("input");
  box.type = "checkbox";
  box.checked = state.automatic;
  const text = document.createElement("span");
  text.textContent = "Install updates automatically";
  label.append(box, text);
  const note = document.createElement("p");
  note.className = "set-hint";
  const describe = () => {
    note.textContent = state.unavailable
      ? state.unavailable
      : box.checked
        ? "Checked every hour. The server restarts itself onto a new release, which takes about ten seconds; open pages reload when it is back."
        : "Off. When a release is ready you are shown a notice at the top of the page and install it with one click.";
  };
  box.disabled = Boolean(state.unavailable);
  box.addEventListener("change", async () => {
    const saved = await fetch("/api/updates/automatic", {
      method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
      body: JSON.stringify({ on: box.checked }),
    }).catch(() => null);
    if (!saved?.ok) box.checked = !box.checked;   // not saved: show what the server still has
    describe();
  });
  describe();

  // The button: first press asks GitHub whether there is a newer release; if there is one
  // this server can install, the button becomes the way to install it.
  const button = document.createElement("button");
  button.textContent = "Check for updates";
  const said = document.createElement("p");
  said.className = "set-hint";
  said.setAttribute("role", "status");
  let ready = null;   // the version waiting to be installed, once a check has found one
  const post = (url, body) => fetch(url, {
    method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(body ?? {}),
  });
  button.addEventListener("click", async () => {
    button.disabled = true;
    try {
      if (ready) {
        said.textContent = `Installing v${ready}…`;
        const res = await call("updates.apply");
        if (res.ok) { said.textContent = `v${res.version} installed. The server is restarting; this page reloads when it is back.`; reloadWhenBack(res.version); return; }
        said.textContent = res.problem ?? "The update could not be installed.";
        return;
      }
      said.textContent = "Checking…";
      const res = await post("/api/updates/check");
      const found = res.ok ? await res.json() : null;
      if (!found) said.textContent = "Could not check for updates.";
      else if (found.problem) said.textContent = `Could not check for updates: ${found.problem}`;
      else if (!found.available) said.textContent = `You are up to date (v${found.current}).`;
      else if (found.canInstall) { ready = found.latest; button.textContent = `Update to v${found.latest}`; said.textContent = `v${found.latest} is ready. Installing it restarts the server, which takes about ten seconds.`; }
      else said.textContent = `v${found.latest} is available. ${found.unavailable ?? "That release has no package to install."}`;
    } catch (err) {
      said.textContent = err.message ?? "Something went wrong.";
    } finally {
      button.disabled = false;
    }
  });

  block.append(h, hint, label, note, button, said);
  sync.after(block);
}

// ---- the update bar ----
//
// While the server installs a release, a bar across the top of every staff page says how far
// it has got: the download filling up, then unpacking, checking the signature, installing,
// restarting. When the server is back the page reloads onto the new release and says so for
// a moment. If an update fails, the bar turns red and says why until it is closed.

const UPDATED_KEY = "gmhub.updatedTo";
// How far along the bar is at each step. The download is most of the wait.
const STEP_AT = { downloading: 0, unpacking: 0.72, verifying: 0.82, installing: 0.9, restarting: 1 };
const STEP_SAYS = {
  downloading: "Downloading",
  unpacking: "Unpacking",
  verifying: "Checking the signature",
  installing: "Installing",
  restarting: "Restarting — this page reloads when the server is back",
};

let bar = null;
function updateBar() {
  if (bar) return bar;
  const style = document.createElement("style");
  style.textContent = `
    .web-update { position: relative; display: flex; flex-wrap: wrap; align-items: center; gap: 6px 12px;
      padding: 9px 34px; font-size: .8rem; color: var(--accent-soft); background: var(--accent-bg);
      border-bottom: 1px solid var(--accent-ln); }
    .web-update[hidden] { display: none; }
    .web-update .web-update-said { flex: 1 1 auto; min-width: 0; }
    .web-update .web-update-pct { font-variant-numeric: tabular-nums; opacity: .8; }
    .web-update .web-update-pct:empty { display: none; }
    .web-update .web-update-track { position: absolute; left: 0; right: 0; bottom: -1px; height: 3px;
      background: rgba(var(--tint), .06); overflow: hidden; }
    .web-update .web-update-fill { height: 100%; width: 0; background: var(--accent); box-shadow: var(--glow); transition: width .3s ease; }
    .web-update.waiting .web-update-fill { width: 30% !important; animation: web-update-slide 1.4s linear infinite; }
    .web-update.done { color: var(--ok); background: var(--ok-bg); border-color: var(--ok-ln); }
    .web-update.done .web-update-fill { background: var(--ok); box-shadow: none; }
    .web-update.failed { color: var(--crit); background: var(--crit-bg); border-color: var(--crit-ln); }
    .web-update.failed .web-update-track { display: none; }
    .web-update button { font: inherit; font-size: .76rem; font-weight: 600; cursor: pointer; background: none; color: inherit;
      border: 1px solid currentColor; border-radius: 8px; padding: 0 10px; height: 30px; opacity: .85; }
    .web-update button:hover, .web-update button:focus-visible { opacity: 1; background: rgba(var(--tint), .06); }
    @keyframes web-update-slide { from { transform: translateX(-100%); } to { transform: translateX(340%); } }
    @media (prefers-reduced-motion: reduce) {
      .web-update.waiting .web-update-fill { animation: none; width: 100% !important; opacity: .5; }
      .web-update .web-update-fill { transition: none; }
    }
    @media (max-width: 760px) { .web-update { font-size: .76rem; padding: 8px 14px; } }`;
  document.head.appendChild(style);

  bar = document.createElement("div");
  bar.className = "web-update";
  bar.hidden = true;
  bar.setAttribute("role", "status");
  const said = document.createElement("span");
  said.className = "web-update-said";
  const pct = document.createElement("span");
  pct.className = "web-update-pct";
  const close = document.createElement("button");
  close.type = "button";
  close.textContent = "Close";
  close.hidden = true;
  close.addEventListener("click", () => { bar.hidden = true; });
  const track = document.createElement("div");
  track.className = "web-update-track";
  const fill = document.createElement("div");
  fill.className = "web-update-fill";
  track.appendChild(fill);
  bar.append(said, pct, close, track);
  bar.parts = { said, pct, close, fill };
  (document.getElementById("app-main") ?? document.getElementById("app-shell") ?? document.body).prepend(bar);
  return bar;
}

/** Shows where an update has got to: { step, fraction, version, problem }. */
function showUpdate({ step, fraction, version, problem }) {
  const b = updateBar();
  const { said, pct, close, fill } = b.parts;
  const to = version ? ` v${version}` : "";
  b.hidden = false;
  b.classList.toggle("failed", step === "failed");
  b.classList.toggle("done", step === "done");
  b.classList.toggle("waiting", step === "restarting" || (step === "downloading" && fraction == null));
  close.hidden = step !== "failed" && step !== "done";
  pct.textContent = "";

  if (step === "failed") {
    // A restart that failed ends the wait for the server to come back: it is not going away.
    if (waitingForRestart) {
      waitingForRestart = false;
      restartTry++;
      const notice = document.getElementById("update-notice");
      if (notice?.textContent.includes("restarting")) notice.textContent = "update failed";
    }
    said.textContent = `${version ? `The update to v${version}` : "The update"} did not finish. ${problem ?? "Check for updates in Settings to try again."}`;
    return;
  }
  if (step === "done") {
    said.textContent = `Updated to${to}.`;
    fill.style.width = "100%";
    setTimeout(() => { if (b.classList.contains("done")) b.hidden = true; }, 6000);
    return;
  }
  const at = step === "downloading" && fraction != null ? fraction * STEP_AT.unpacking : STEP_AT[step] ?? 0;
  fill.style.width = `${Math.round(at * 100)}%`;
  if (step === "downloading" && fraction != null) pct.textContent = `${Math.round(fraction * 100)}%`;
  said.textContent = `Updating the server to${to || " a new release"}: ${STEP_SAYS[step] ?? step}…`;
  if (step === "restarting") reloadWhenBack(version);
}

/**
 * The server is about to restart into a new release. Waits until it has gone away and come
 * back, then reloads so the page is the new release's too. Asked of every open staff page.
 */
let waitingForRestart = false;
let restartTry = 0;   // moved on when a wait is given up, which stops that wait's timer
function reloadWhenBack(version) {
  if (waitingForRestart) return;
  waitingForRestart = true;
  const mine = ++restartTry;
  if (!bar || bar.hidden || !bar.classList.contains("waiting")) showUpdate({ step: "restarting", version });
  const notice = document.getElementById("update-notice");
  if (notice) { notice.hidden = false; notice.onclick = null; notice.textContent = `updating${version ? ` to v${version}` : ""} — restarting…`; }
  const startedAt = Date.now();
  let wentAway = false;
  const look = async () => {
    if (mine !== restartTry) return;
    let status = null;
    try { const r = await fetch("/api/status", { cache: "no-store" }); if (r.ok) status = await r.json(); } catch { /* down */ }
    if (mine !== restartTry) return;
    if (!status) wentAway = true;
    // Back after being away, or already answering as the new release.
    const back = status && (wentAway || (version && status.version === version));
    // Given up on after two minutes: the page is reloaded anyway, and shows whatever is true.
    if (back || Date.now() - startedAt > 120000) {
      try { if (version) sessionStorage.setItem(UPDATED_KEY, version); } catch { /* private mode */ }
      // Not in the middle of a sentence: the reload waits until the box is left and saved.
      whenQuiet("reload", () => window.location.reload());
      return;
    }
    setTimeout(look, 1500);
  };
  setTimeout(look, 2500);
}
on("server.restarting", ({ version }) => reloadWhenBack(version));
// The GM saved a new backdrop: every open page shows it.
on("backdrop.saved", () => refreshBackdrop());

// The light/dark switch, in the top bar beside the sync status.
{
  const pill = document.getElementById("sync-pill");
  if (pill && !document.querySelector("#top-actions .gm-theme-toggle")) pill.before(themeToggle());
}
on("updates.progress", (p) => showUpdate(p));

// On opening a page: an update already under way (or one that just failed) is shown, and a
// page reloaded after an update says that it worked, or that the server is still on the old
// release if it came back without it.
(async () => {
  let wanted = null;
  try { wanted = sessionStorage.getItem(UPDATED_KEY); sessionStorage.removeItem(UPDATED_KEY); } catch { /* private mode */ }
  let status = null;
  try { const r = await fetch("/api/status", { cache: "no-store" }); if (r.ok) status = await r.json(); } catch { /* down */ }
  if (!status) return;
  if (status.updating) { showUpdate(status.updating); return; }
  if (wanted && status.version === wanted) showUpdate({ step: "done", version: wanted });
  else if (wanted) showUpdate({ step: "failed", version: wanted,
    problem: `The server came back on v${status.version}. Check for updates in Settings to try again.` });
})();
