/**
 * What a signed-in person sees once the server is set up.
 *
 *   waiting to be accepted -> a waiting page that opens by itself when the GM accepts them
 *   scout                  -> the scouting page (scout.js)
 *   GM or AGM              -> sent on to the hub (/hub/); or, asked for by ?team, the Team page
 *
 * The page decides nothing about who may do what. It asks the server what this person is
 * and draws that; every button is checked again by the server when pressed. That is also
 * what makes the GM's "View as" honest: it changes what the server says, not what the page
 * chooses to hide.
 */

import { scoutPage } from "./scout.js";
// Each tier's button carries its tier's colour (see tier-colors.js).
import { tierColor } from "./tier-colors.js";
// The franchise's logo and name at the start of the top line, once the GM has put a logo up.
import { loadBrand, brandLine, refreshBrand } from "./brand.js";

const ROLE = { gm: "GM", agm: "AGM", elevated: "Elevated scout", scout: "Scout" };
// As the end of a sentence: "… is now an AGM", "… the way a scout sees it".
const A_ROLE = { agm: "an AGM", elevated: "an elevated scout", scout: "a scout" };
// "View as": an elevated scout is offered only while the GM has that role switched on (Settings).
const viewAsOptions = (me) => `<option value="">GM</option><option value="agm">AGM</option>${
  me.elevatedScouts ? `<option value="elevated">Elevated scout</option>` : ""}<option value="scout">Scout</option>`;


let timer = null;

// The server says the moment anything about the team changes, over one connection it keeps
// open, and the screen being shown looks again straight away. The timers further down are
// only a fallback for when that connection drops; on their own they are slow, and a browser
// slows them much further in a tab that is not in front.
let source = null;
let onLive = null;

function listen() {
  if (source || typeof EventSource === "undefined") return;
  source = new EventSource("/api/events");
  source.onmessage = () => onLive?.();
  // A new logo, or none: the top line is redrawn where it stands.
  source.addEventListener("branding", () => { refreshBrand(); });
}

// Coming back to the tab looks again too, in case anything was missed while it was hidden.
document.addEventListener("visibilitychange", () => { if (!document.hidden) onLive?.(); });

/** Stops whatever this page was waiting on, when the wizard takes the screen back. */
export function stop() {
  clearTimeout(timer);
  onLive = null;
  source?.close();
  source = null;
}

/** "4 minutes ago", "yesterday", "3 days ago". */
function ago(utc) {
  if (!utc) return "";
  const mins = Math.max(0, Math.round((Date.now() - new Date(utc).getTime()) / 60000));
  if (mins < 1) return "just now";
  if (mins < 60) return `${mins} minute${mins === 1 ? "" : "s"} ago`;
  const hours = Math.round(mins / 60);
  if (hours < 24) return `${hours} hour${hours === 1 ? "" : "s"} ago`;
  const days = Math.round(hours / 24);
  return days === 1 ? "yesterday" : `${days} days ago`;
}

/** "in 47 hours", "in 20 minutes". */
function until(utc) {
  const mins = Math.max(0, Math.round((new Date(utc).getTime() - Date.now()) / 60000));
  if (mins < 60) return `${mins} minute${mins === 1 ? "" : "s"}`;
  const hours = Math.round(mins / 60);
  return `${hours} hour${hours === 1 ? "" : "s"}`;
}

export async function home({ app, esc, get, post, reload }) {
  clearTimeout(timer);
  onLive = null;
  listen();
  const main = app;
  main.classList.remove("wide");

  let me;
  try {
    [me] = await Promise.all([get("/api/me"), loadBrand()]);
  } catch {
    // The login is gone: logged out elsewhere, or the GM removed or declined this person.
    reload();
    return;
  }

  // Everything is drawn inside one element made fresh each time, so the click handlers
  // belong to it and go when it goes.
  const root = document.createElement("div");
  root.className = "team";
  main.replaceChildren(root);

  const setViewAs = async (role) => { await post("/api/view-as", { role }); reload(); };

  const top = () => `
    ${me.viewingAs ? `<div class="note viewas"><span>You are looking at this the way ${A_ROLE[me.viewingAs] ?? "a scout"} sees it.</span>
        <button data-viewas="">Back to GM view</button></div>` : ""}
    <div class="who">${brandLine()}${me.status === "active" && me.role !== "scout" ? `<a class="hublink" href="/hub/">◂ GM Hub</a>` : ""}
      <span class="sp"></span>Signed in as ${esc(me.name)}
      ${me.canViewAs && !me.viewingAs ? `<label class="va">View as <select data-viewas-pick aria-label="View as">
          ${viewAsOptions(me)}</select></label>` : ""}
      <button data-logout>log out</button></div>`;

  root.addEventListener("click", async (e) => {
    const b = e.target.closest("button");
    if (!b) return;
    if ("logout" in b.dataset) { await post("/api/logout"); reload(); }
    else if ("viewas" in b.dataset) await setViewAs(b.dataset.viewas || null);
  });
  root.addEventListener("change", async (e) => {
    const pick = e.target.closest("select[data-viewas-pick]");
    if (pick && pick.value) await setViewAs(pick.value);
  });

  if (me.status !== "active") return waiting();
  // A scout has only the scouting page.
  if (me.role === "scout") return scout();

  // The GM and AGMs use the hub itself — the same screens as the desktop app, served by this
  // server under /hub/. They come here only for the Team page, by its link in the hub. An
  // elevated scout uses the hub too (the pages the GM has left on for them), and the Team
  // page is not theirs, so they are sent to the hub whatever the address asked for.
  if (me.role === "elevated" || !new URLSearchParams(window.location.search).has("team")) { window.location.replace("/hub/"); return; }
  return team();

  // ---- waiting to be accepted ----

  function waiting() {
    root.innerHTML = `${top()}<section class="card">
      <h1>Waiting for the GM</h1>
      <p class="dim">You have asked to join. The GM has to accept you first.</p>
      <p class="meta">Leave this page open. It opens by itself as soon as you are accepted.</p></section>`;
    const check = async () => {
      clearTimeout(timer);
      try {
        const now = await get("/api/me");
        if (now.status === "active") return home({ app, esc, get, post, reload });
      } catch { return reload(); }
      timer = setTimeout(check, 5000);
    };
    onLive = check;
    timer = setTimeout(check, 5000);
  }

  // ---- a scout ----

  function scout() {
    main.classList.add("wide");
    let pageLive = null;

    // On any change: first, is this person still what they were? Someone made an AGM, or
    // removed, needs a different screen altogether. Otherwise the scouting page looks again
    // for itself — tiers given or taken away, players added by someone else.
    const check = async () => {
      clearTimeout(timer);
      try {
        const now = await get("/api/me");
        if (now.role !== me.role || now.status !== me.status || now.viewingAs !== me.viewingAs)
          return home({ app, esc, get, post, reload });
      } catch { return reload(); }
      await pageLive?.();
      timer = setTimeout(check, 20000);
    };
    onLive = check;
    timer = setTimeout(check, 20000);

    scoutPage({ root, top, esc, get, post, live: (fn) => { pageLive = fn; }, gone: reload });
  }

  // ---- the Team page ----

  async function team() {
    main.classList.add("wide");
    let data = null, seen = "", tab = "members", armed = null, flash = "", bad = false;
    // The tab that was open before a refresh, kept for this browser tab only. One this person
    // is not given (an AGM has fewer) falls back to Members when the page is drawn.
    const TAB_KEY = "gmhub.team.tab";
    try { tab = sessionStorage.getItem(TAB_KEY) || tab; } catch { /* private mode */ }

    const say = (message, isBad = false) => { flash = message; bad = isBad; };

    const note = (m) => m.you ? "you" : m.online ? "active now"
      : m.lastSeenUtc ? `last seen ${ago(m.lastSeenUtc)}` : "has not signed in";

    // Each section is one panel: a lined head with its title, its rows, and its footnote in a
    // lined foot, so nothing is left loose on the page. On a phone the sections sit under
    // headings, in folds or in the waiting box that already name them, so there they have no
    // head of their own.
    const head = (phone, title, aside = "") => phone ? "" : `<div class="bhead"><h2>${title}</h2>${aside}</div>`;
    const foot = (text) => `<p class="meta bfoot">${text}</p>`;

    const VIEWS = {
      // The head counts who is around right now (the green dots); the page's own heading
      // already says how many members there are.
      members: (phone) => `<div class="block">${head(phone, "Members",
          `<span class="meta">${data.members.filter((m) => m.online).length} active now</span>`)}
        <div class="lines">${data.members.map((m) => `
        <div class="line"><span class="dot ${m.online ? "" : "off"}"></span><span class="av">${esc((m.name || "?")[0].toUpperCase())}</span>
          <span class="nm">${esc(m.name)}</span><span class="tag ${m.role}">${ROLE[m.role]}</span><span class="meta">${note(m)}</span><span class="sp"></span>
          ${m.role === "gm" || !data.canManage ? "" : `
            <select data-role="${esc(m.id)}" aria-label="Role for ${esc(m.name)}">
              <option value="agm" ${m.role === "agm" ? "selected" : ""}>AGM</option>
              ${data.elevatedScouts ? `<option value="elevated" ${m.role === "elevated" ? "selected" : ""}>Elevated scout</option>` : ""}
              <option value="scout" ${m.role === "scout" ? "selected" : ""}>Scout</option>
            </select>
            <button class="no" data-remove="${esc(m.id)}">${armed === m.id ? "Really remove?" : "Remove"}</button>`}
          ${m.role !== "scout" && m.role !== "elevated" ? "" : `
            <div class="tiers"><span class="meta tl">${m.role === "elevated" ? "Tiers" : "Scouts"}</span>
              ${data.tiers.map((t) => { const on = m.tiers.includes(t.id); const color = tierColor(t.name); return `<button class="tier ${on ? "on" : ""}"
                  ${color ? `style="--tierc:${color}"` : ""} data-tier="${t.id}" data-who="${esc(m.id)}" data-on="${on ? "" : "1"}" aria-pressed="${on}"
                  title="${m.role === "elevated" ? `${on ? "Take" : "Give"} ${esc(m.name)} ${esc(t.name)}${on ? " away" : ""}`
                    : `${on ? "Stop" : "Let"} ${esc(m.name)} scout${on ? "ing" : ""} ${esc(t.name)}`}">${esc(t.name)}</button>`; }).join("")}
              ${data.tiers.length ? "" : `<span class="warn">Your franchise's tiers have not been read yet. Run a sync first.</span>`}
              ${data.tiers.length && !m.tiers.some((id) => data.tiers.some((t) => t.id === id))
                ? `<span class="warn">No tiers assigned — ${esc(m.name)} sees ${m.role === "elevated" ? "empty pages" : "a blank page"}.</span>` : ""}
            </div>`}
        </div>`).join("")}</div>
        ${foot(`A scout can only find, add and be assigned players in the tiers lit up beside their name. Their page starts empty: they search for players to add, and you give them players with Assign scout on the longlist. ${
          data.elevatedScouts ? "An elevated scout uses the hub's own pages (the ones switched on in Settings), cut down to the tiers lit up beside their name, and is shown no MMR while Off season is checked. " : ""}AGMs and the GM see every tier.`)}</div>`,

      // On a phone this is only drawn inside the box for whoever is waiting, which says what
      // it is; the footnote is left to the desktop tab.
      confirm: (phone) => `<div class="block">${head(phone, "Invite confirmations",
          data.pending.length ? `<span class="count">${data.pending.length} waiting</span>` : "")}
        ${data.pending.length ? `<div class="lines">${data.pending.map((p) => `
        <div class="line"><span class="av">${esc((p.name || "?")[0].toUpperCase())}</span><span class="nm">${esc(p.name)}</span>
          <span class="dim">wants to join</span><span class="meta">asked ${ago(p.askedUtc)}</span><span class="sp"></span>
          <button class="yes" data-accept="${esc(p.id)}" data-name="${esc(p.name)}">Accept</button>
          <button class="no" data-decline="${esc(p.id)}" data-name="${esc(p.name)}">Decline</button>
        </div>`).join("")}</div>`
        : `<p class="empty">Nobody is waiting. When someone opens a scout link you sent them and logs in, they appear here.</p>`}
        ${phone ? "" : foot("Everyone you accept joins as a scout. Make someone an AGM from the Members tab. Until accepted they can see nothing.")}</div>`,

      // On a phone the big button above the folds makes new links, so the fold only lists them.
      invites: (phone) => `<div class="block">${head(phone, "Invites")}
        ${phone ? "" : `<div class="row"><button class="go" data-copy>Copy scout link</button>
          <span class="meta">Each click makes a new link for one person and copies it, ready to paste to them.</span></div>`}
        ${data.invites.length ? `<div class="lines">${data.invites.map((c) => `
          <div class="line"><span class="code">${esc(c.link)}</span>
            <span class="meta">made ${ago(c.createdUtc)} · not used yet · deletes itself in ${until(c.expiresUtc)}</span>
            <span class="sp"></span><button data-forget="${esc(c.code)}" title="Delete this link now">Delete</button></div>`).join("")}</div>`
          : `<p class="empty">No unused links. Links disappear from here once someone uses them or they run out.</p>`}
        ${foot(`A link works once. Whoever opens it logs in with Discord in their browser and joins as a scout once you accept them. A link nobody uses within ${data.inviteHours} hours is deleted by the server.`)}</div>`,

      server: (phone) => { const s = data.server.sync; return `<div class="block">${head(phone, "Server")}<div class="kv">
          <span>Web address</span>${data.canManageServer
            ? `<span class="row"><input type="text" id="address" class="addr" value="${esc(data.server.addressGiven ?? "")}"
                  placeholder="yourname.example.com" autocomplete="off" spellcheck="false" aria-label="This server's web address">
                <button data-address>Save</button></span>`
            : `<span class="code">${esc(data.server.address)}</span>`}
          <span></span><span class="${data.server.addressIsThisComputer ? "warn" : "meta"}">${data.server.addressIsThisComputer
            ? `Scout links currently start with ${esc(data.server.address)}, which only works on the computer the server is on. Enter the address your team opens this server at.`
            : `Scout links start with ${esc(data.server.address)}.`}</span>
          <span>Last sync</span><span class="row">${s.running ? esc(s.label ?? "syncing…")
              : s.errors?.length ? `<span class="bad">${esc(s.errors[0])}</span>`
              : s.lastFinishedUtc ? esc(new Date(s.lastFinishedUtc).toLocaleString()) : "not synced yet"}
            <span class="sp"></span><button data-sync ${s.running ? "disabled" : ""}>Sync now</button></span>
          <span>Server version</span><span>v${esc(data.server.version)} <span class="meta">${esc(data.server.stage)}</span></span>
        </div></div>
        ${s.running ? `<div class="bar"><i style="width:${Math.round(s.fraction * 100)}%"></i></div>` : ""}`; },
    };

    // On a phone the tabs give way to one page, with what needs doing at the top: whoever is
    // waiting to be let in, then the button for a new scout link, then the members. Links
    // not yet used, and the server's details, are folded away underneath. Someone who cannot
    // manage the team (an AGM) is shown the same page without the parts that are the GM's.
    const phone = window.matchMedia("(max-width: 760px)");
    const openFolds = new Set();   // which folds are open, kept across the page redrawing itself
    phone.addEventListener("change", () => { if (data) render(); });
    root.addEventListener("toggle", (e) => {
      const fold = e.target.closest?.("details[data-fold]");
      if (fold) { if (fold.open) openFolds.add(fold.dataset.fold); else openFolds.delete(fold.dataset.fold); }
    }, true);

    function renderPhone() {
      const fold = (key, summary, body) => `<details class="fold" data-fold="${key}" ${openFolds.has(key) ? "open" : ""}>
        <summary>${summary}</summary>${body}</details>`;
      const s = data.server.sync;
      const synced = s.running ? "syncing…" : s.lastFinishedUtc ? `synced ${ago(s.lastFinishedUtc)}` : "not synced yet";
      root.innerHTML = `${top()}
        <div class="row head"><h1>Team</h1><span class="meta">${esc(data.franchise ?? "")} · ${data.members.length} member${data.members.length === 1 ? "" : "s"}</span></div>
        <div class="phone-team">
          ${data.canManage && data.pending.length ? `<div class="waiting"><b>${data.pending.length === 1
              ? `${esc(data.pending[0].name)} wants to join` : `${data.pending.length} people want to join`}</b>${VIEWS.confirm(true)}</div>` : ""}
          ${data.canManage ? `<button class="go biglink" data-copy>Copy a new scout link</button>
            <p class="meta">Makes a link for one person and copies it, ready to paste to them.</p>` : ""}
          <h2 class="sub">Members</h2>
          ${VIEWS.members(true)}
          ${data.canManage ? fold("links", `Unused links <span class="meta">${data.invites.length}</span>`, VIEWS.invites(true)) : ""}
          ${fold("server", `Server <span class="meta">${esc(synced)} · v${esc(data.server.version)}</span>`, `${VIEWS.server(true)}
            ${me.canViewAs && !me.viewingAs ? `<label class="va-phone">View as <select data-viewas-pick aria-label="View as">
              ${viewAsOptions(me)}</select></label>` : ""}`)}
        </div>
        <p class="flash ${bad ? "bad" : ""}" role="status">${esc(flash)}</p>`;
    }

    function render() {
      if (phone.matches) { renderPhone(); return; }
      const tabs = [["members", "Members"]];
      if (data.canManage) tabs.push(["confirm", "Invite confirmations"], ["invites", "Invites"]);
      tabs.push(["server", "Server"]);
      if (!tabs.some(([k]) => k === tab)) tab = "members";

      root.innerHTML = `${top()}
        <div class="row head"><h1>Team</h1><span class="meta">${esc(data.franchise ?? "")} · ${data.members.length} member${data.members.length === 1 ? "" : "s"}</span></div>
        <div class="tabs">${tabs.map(([k, label]) => `<button class="${k === tab ? "on" : ""}" data-tab="${k}">${label}${
          k === "confirm" && data.pending.length ? `<span class="count">${data.pending.length}</span>` : ""}</button>`).join("")}</div>
        <div class="body">${VIEWS[tab](false)}</div>
        <p class="flash ${bad ? "bad" : ""}" role="status">${esc(flash)}</p>`;
    }

    /** Asks the server for the team again and redraws if anything is different. */
    async function refresh(force = false) {
      const fresh = await get("/api/team");
      const text = JSON.stringify(fresh);
      // An open dropdown is not redrawn out from under the person using it.
      const busy = root.contains(document.activeElement) && ["SELECT", "INPUT"].includes(document.activeElement.tagName);
      if (force || (text !== seen && !busy)) { data = fresh; seen = text; render(); }
    }

    // Told of a change by the server: look now, then carry on waiting as before.
    onLive = async () => {
      try { await refresh(); } catch { return home({ app, esc, get, post, reload }); }
      poll();
    };

    function poll() {
      clearTimeout(timer);
      // Someone asking to join, or a sync moving along, shows up without a reload.
      timer = setTimeout(async () => {
        try { await refresh(); } catch { return home({ app, esc, get, post, reload }); }
        poll();
      }, data?.server.sync.running ? 1500 : 5000);
    }

    /** Does something on the server, then shows the team as it now is. */
    async function act(doIt, done) {
      try { const result = await doIt(); say(typeof done === "function" ? done(result) : done); }
      catch (err) { say(err.message, true); }
      try { await refresh(true); } catch { return home({ app, esc, get, post, reload }); }
      poll();
    }

    root.addEventListener("click", async (e) => {
      const b = e.target.closest("button");
      if (!b || !data) return;
      const d = b.dataset;
      const member = (id) => data.members.find((m) => m.id === id);
      const wasArmed = armed;
      if (d.remove == null) armed = null;

      if (d.tab) { tab = d.tab; try { sessionStorage.setItem(TAB_KEY, tab); } catch { /* private mode */ } say(""); render(); }
      else if (d.accept != null) act(() => post(`/api/team/members/${d.accept}/accept`),
        `${d.name} joined as a scout with no tiers yet. Assign their tiers under Members.`);
      else if (d.decline != null) act(() => post(`/api/team/members/${d.decline}/remove`), `Declined ${d.name}.`);
      else if (d.tier != null) {
        const m = member(d.who);
        act(() => post(`/api/team/members/${d.who}/tiers`, { tierId: Number(d.tier), on: d.on === "1" }), (res) => {
          const names = data.tiers.filter((t) => res.tiers.includes(t.id)).map((t) => t.name);
          if (m.role === "elevated") return names.length ? `${m.name} has ${names.join(", ")}.` : `${m.name} has no tiers and will see empty pages.`;
          return names.length ? `${m.name} scouts ${names.join(", ")}.` : `${m.name} has no tiers and will see a blank page.`;
        });
      }
      else if (d.remove != null) {
        // Removing someone takes a second click on the same button.
        if (wasArmed !== d.remove) { armed = d.remove; render(); }
        else { armed = null; const m = member(d.remove); act(() => post(`/api/team/members/${d.remove}/remove`), `${m.name} was removed.`); }
      }
      else if ("address" in d) {
        const typed = root.querySelector("#address")?.value ?? "";
        act(() => post("/api/team/address", { address: typed }),
          (res) => typed.trim() ? `Scout links now start with ${res.address}.` : "Web address cleared.");
      }
      else if (d.forget != null) act(() => post("/api/team/invites/delete", { code: d.forget }), "Link deleted. It no longer works.");
      else if ("copy" in d) {
        // One click does both halves: the server remembers a brand-new link, and it lands on
        // the clipboard. There is no link to look at first, so an old one is never re-sent.
        act(async () => {
          const made = await post("/api/team/invites");
          try { await navigator.clipboard.writeText(made.link); return true; } catch { return false; }
        }, (copied) => copied ? "New scout link copied."
          : "New scout link made, but copying is blocked here. Select it below and copy it by hand.");
      }
      else if ("sync" in d) act(() => post("/api/sync/run"), "Sync started.");
      else if (wasArmed) render();
    });

    root.addEventListener("change", (e) => {
      const s = e.target.closest("select[data-role]");
      if (!s || !data) return;
      const m = data.members.find((x) => x.id === s.dataset.role);
      const role = s.value;
      s.blur();
      act(() => post(`/api/team/members/${s.dataset.role}/role`, { role }), `${m.name} is now ${A_ROLE[role] ?? "a scout"}.`);
    });

    try { await refresh(true); } catch (err) {
      root.innerHTML = `${top()}<section class="card"><h1>Team</h1><p class="bad">${esc(err.message)}</p></section>`;
      return;
    }
    poll();
  }
}
