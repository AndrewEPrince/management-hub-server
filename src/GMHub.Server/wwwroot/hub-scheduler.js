// "Scheduler" — a screen the browser version adds to the hub, after Season.
//
// One calendar for the franchise: its teams' match days (from the schedule sheets, never
// typed in), and what the GM and AGMs add by hand — scrims, tryouts, combines, anything else.
// Three ways to look at it (Month, Week, List) share one chosen day, the same filters and the
// same panel on the right, which shows that day and is where things are added and changed.
//
// Every time is Eastern (ET), for everyone: a time is written and read as the league's clock,
// not the reader's. "Today" and the red line across the week are Eastern too.
//
// A tryout is the Tryouts session's own entry: added here it makes the session, and the
// session's name and times show through. It is deleted in Tryouts, where its players are.

import * as bridge from "./bridge.js";
import { tierColor } from "./tier-colors.js";
// The day being looked at is kept through a reload (see hub-stay.js). Named "stay" here
// because drawing the page has a "keep" of its own (where the focus was).
import { keep as stay, kept } from "./web-stay.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

const PHONE = window.matchMedia("(max-width: 760px)");
// Matches the CSS breakpoint below which the day panel and its forms sit under the calendar.
const STACKED = window.matchMedia("(max-width: 1180px)");
const HOUR = 44;        // pixels per hour in the week view
const PHOUR = 56;       // and on a phone
const STAFF = "var(--accent-2-soft)";
const DAYS = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
const MONTHS = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
const MON = MONTHS.map((m) => m.slice(0, 3));
const KINDS = [
  { key: "md", label: "Match days" },
  { key: "scrim", label: "Scrims" },
  { key: "tryout", label: "Tryouts" },
  { key: "combine", label: "Combines" },
  { key: "other", label: "Other" },
];
const KIND_CLS = { md: "k-md", scrim: "k-scrim", tryout: "k-tryout", combine: "k-combine", other: "k-other" };
const KIND_NAME = { scrim: "Scrim", tryout: "Tryout", combine: "Combine", other: "Other" };

// ---- the tab and its section ----

const nav = document.getElementById("main-nav");
const content = document.getElementById("content");
let tab = null;
let section = null;

if (nav && content && !document.getElementById("view-scheduler")) {
  // A real tab: the hub's own navigation code finds it when it wires the top row, and
  // switches to the section below like any other. Only the loading is done here.
  tab = document.createElement("button");
  tab.type = "button";
  tab.dataset.view = "scheduler";
  tab.textContent = "Scheduler";
  // After Season in the sidebar's Franchise group (hub-page.html); before Settings on the
  // desktop page's top row.
  const season = nav.querySelector('button[data-view="season"]');
  const settings = nav.querySelector('button[data-view="settings"]');
  if (season) season.after(tab); else if (settings) settings.before(tab); else nav.appendChild(tab);

  section = document.createElement("section");
  section.id = "view-scheduler";
  section.className = "view";
  section.innerHTML = `<div id="sched-content"></div>`;
  content.appendChild(section);

  const style = document.createElement("style");
  style.textContent = CSS();
  document.head.appendChild(style);

  tab.addEventListener("click", open);
  wire(section.querySelector("#sched-content"));
  // Not subscribed until this turn is over: the bridge imports this file before its own code
  // has run, so calling into it now would find it not yet set up.
  setTimeout(() => {
    bridge.on("schedule.saved", reloadIfShown);
    bridge.on("sync.finished", reloadIfShown);
    // The live connection dropped and came back: anything saved in between was missed.
    bridge.on("live.reconnected", reloadIfShown);
  }, 0);
  // A phone waking up, or the network coming back, may have missed live updates too.
  document.addEventListener("visibilitychange", () => { if (document.visibilityState === "visible" && shown()) reloadIfShown(); });
  window.addEventListener("online", () => { if (shown()) reloadIfShown(); });
  PHONE.addEventListener("change", () => { if (S.data) render(); });
  // The red line moves with the clock; a new day (Eastern) draws everything again.
  setInterval(tick, 60 * 1000);
  // Another page asks for a day here (Tryouts' "On the Scheduler").
  window.addEventListener("gmhub:scheduler-open", (e) => {
    const date = e.detail?.date;
    if (isDate(date)) { S.sel = date; S.listFrom = date; }
    S.form = null; S.ghost = null;
    // A live update held back while a form was open is caught up with now.
    if (S.pending) { S.pending = false; S.stale = true; }
    tab?.click();
  });
  // Scouts never see the hub's pages, but if one ever did, this is not theirs either.
  fetch("/api/me").then((r) => (r.ok ? r.json() : null)).then((me) => {
    if (me?.role === "scout") { S.scout = true; tab?.remove(); section?.remove(); }
    // An elevated scout sees the whole calendar, but a tryout is theirs to make only for a
    // tier they hold, and only with the Tryouts page: the form offers just those (the server
    // refuses the rest in any case).
    if (me?.role === "elevated") {
      S.held = { tiers: (me.tiers ?? []).map((t) => t.name), tryouts: (me.tabs ?? []).includes("tryout") };
      if (S.form) render();
    }
  }).catch(() => {});
}

// ---- state ----

const S = {
  view: "month",                 // month | week | list
  team: "all",                   // all | staff | a tier's name
  kinds: { md: true, scrim: true, tryout: true, combine: true, other: true },
  sel: null,                     // the chosen day, kept across views
  listFrom: null,                // the first day the list shows
  today: null,                   // today, Eastern
  data: null,                    // the server's answer
  mdIndex: new Map(),            // match days by date
  range: null,                   // [from, to] the data covers
  error: null,
  loadedAt: 0,                   // when the server was last asked, to ask again when it is old
  seq: 0,
  held: null,                    // for an elevated scout: { tiers, tryouts }, what they may make a tryout for
  stale: false,                  // something changed while the screen was not showing
  pending: false,                // something changed while a form was open
  prefsTried: false,
  prefsLoaded: false,            // only then are changes saved, so they cannot overwrite blind
  form: null,                    // { type, id, linked, ev, d, error, saving }
  ghost: null,                   // { date, time } the slot clicked in the week
  scout: false,
};

const host = () => document.getElementById("sched-content");
const shown = () => !!section?.classList.contains("active");

// ---- dates and times (as strings, so no time zone can move them) ----

const pad = (n) => String(n).padStart(2, "0");
const isDate = (s) => typeof s === "string" && /^\d{4}-\d{2}-\d{2}$/.test(s);
const toD = (s) => { const [y, m, d] = s.split("-").map(Number); return new Date(Date.UTC(y, m - 1, d)); };
const toS = (dt) => `${dt.getUTCFullYear()}-${pad(dt.getUTCMonth() + 1)}-${pad(dt.getUTCDate())}`;
const addDays = (s, n) => { const d = toD(s); d.setUTCDate(d.getUTCDate() + n); return toS(d); };
const isoDow = (s) => ((toD(s).getUTCDay() + 6) % 7) + 1;
const monday = (s) => addDays(s, 1 - isoDow(s));
const dayNum = (s) => toD(s).getUTCDate();
const monthOf = (s) => toD(s).getUTCMonth();
const dayLabel = (s) => `${DAYS[isoDow(s) - 1]} ${dayNum(s)} ${MON[monthOf(s)]}`;
const firstOfMonth = (s) => `${s.slice(0, 8)}01`;
const lastOfMonth = (s) => addDays(firstOfMonth(addMonths(s, 1)), -1);
function addMonths(s, n) {
  const d = toD(s);
  const y = d.getUTCFullYear(), m = d.getUTCMonth() + n, day = d.getUTCDate();
  const last = new Date(Date.UTC(y, m + 1, 0)).getUTCDate();
  return toS(new Date(Date.UTC(y, m, Math.min(day, last))));
}

const ET = new Intl.DateTimeFormat("en-US", {
  timeZone: "America/New_York", year: "numeric", month: "2-digit", day: "2-digit",
  hour: "2-digit", minute: "2-digit", hourCycle: "h23",
});
/** Now, on the league's clock: the date and minutes past midnight, Eastern. */
function etNow() {
  const p = {};
  for (const x of ET.formatToParts(new Date())) p[x.type] = x.value;
  const h = Number(p.hour) % 24;
  return { date: `${p.year}-${p.month}-${p.day}`, mins: h * 60 + Number(p.minute) };
}

const mins = (t) => { if (!t) return null; const [h, m] = String(t).split(":").map(Number); return h * 60 + (m || 0); };
const hhmm = (m) => `${pad(Math.floor(m / 60) % 24)}:${pad(m % 60)}`;
const ampm = (m) => ((m % 1440) < 720 ? "AM" : "PM");
/** "21:30" → "9:30 PM". short drops ":00"; bare drops AM/PM. */
function t12(t, { short = false, bare = false } = {}) {
  const m = mins(t);
  if (m === null) return "";
  const h = Math.floor(m / 60) % 24, mi = m % 60;
  const core = short && mi === 0 ? `${h % 12 || 12}` : `${h % 12 || 12}:${pad(mi)}`;
  return bare ? core : `${core} ${ampm(m)}`;
}
/** "17:00"–"19:00" → "5:00 – 7:00 PM" (or "5–7 PM" short). */
function range12(s, e, short = false) {
  if (!e) return t12(s, { short });
  const dash = short ? "–" : " – ";
  return ampm(mins(s)) === ampm(mins(e))
    ? `${t12(s, { short, bare: true })}${dash}${t12(e, { short })}`
    : `${t12(s, { short })}${dash}${t12(e, { short })}`;
}
const hourLabel = (h) => (h % 24 === 0 ? "12 AM" : h < 12 ? `${h} AM` : h === 12 ? "12 PM" : `${h - 12} PM`);
const endMins = (t) => { const m = mins(t); return m === 0 ? 1440 : m; };   // "00:00" as an end is midnight

// ---- what is on, and what the filters let through ----

const sameTier = (a, b) => String(a ?? "").toLowerCase() === String(b ?? "").toLowerCase();
const tc = (name) => tierColor(name) || "var(--dim)";
const tierTag = (name) => (name ? `<span class="tc" style="--tc:${tc(name)}">${esc(name)}</span>` : "");
const isTierFilter = () => S.team !== "all" && S.team !== "staff";
const teamTier = (team) => S.data?.teams?.find((t) => sameTier(t.team, team))?.tier ?? null;
const scrimTier = (ev) => ev.tiers?.[0] || teamTier(ev.team);
const lastDay = (ev) => ev.lastDay || ev.firstDay;
const multi = (ev) => lastDay(ev) !== ev.firstDay;
const occurs = (ev, d) => d >= ev.firstDay && d <= lastDay(ev)
  && (!ev.weekdays || ev.weekdays.length === 0 || ev.weekdays.includes(isoDow(d)));

function passTeam(ev) {
  if (S.team === "all") return true;
  if (S.team === "staff") return ev.audience === "staff";
  if (ev.kind === "scrim") return sameTier(scrimTier(ev), S.team);
  return ev.audience === "all" || (ev.tiers || []).some((t) => sameTier(t, S.team));
}
// A phone has no kind filters to turn back on, so there every kind shows.
const kindOn = (k) => PHONE.matches || !!S.kinds[k];
const visible = (ev) => kindOn(ev.kind) && passTeam(ev);

/** The events on a day, all-day ones first, then by start. */
function eventsOn(d, all = false) {
  return (S.data?.events || [])
    .filter((ev) => occurs(ev, d) && (all || visible(ev)))
    .sort((a, b) => (a.start ? 1 : 0) - (b.start ? 1 : 0) || (mins(a.start) || 0) - (mins(b.start) || 0) || a.id - b.id);
}

/** A day's match day as the team filter sees it (kinds aside), or null. */
function mdFor(d) {
  const md = S.mdIndex.get(d);
  if (!md || S.team === "staff") return null;
  const games = isTierFilter() ? (md.games || []).filter((g) => sameTier(g.tier, S.team)) : (md.games || []);
  return games.length ? { ...md, games } : null;
}
const mdVisible = (d) => (kindOn("md") ? mdFor(d) : null);

function forText(ev) {
  if (ev.kind === "scrim") return scrimTier(ev) || "";
  if (ev.audience === "staff") return "Staff";
  if (ev.audience === "all") return "All tiers";
  return (ev.tiers || []).join(", ");
}
function forHtml(ev) {
  if (ev.kind === "scrim") return tierTag(scrimTier(ev));
  if (ev.audience === "staff") return `<span class="tc" style="--tc:${STAFF}">Staff</span>`;
  if (ev.audience === "all") return "All tiers";
  return (ev.tiers || []).map(tierTag).join(", ");
}
const evTitle = (ev) => (ev.kind === "scrim"
  ? `${ev.team || "Scrim"} vs ${ev.opponent || "TBD"}`
  : ev.title || KIND_NAME[ev.kind] || "Event");
function timeText(ev, short = false) {
  if (!ev.start) return "All day";
  return range12(ev.start, ev.kind === "scrim" ? null : ev.end, short);
}
function spanText(ev) {
  if (!multi(ev)) return "";
  const days = ev.weekdays?.length && ev.weekdays.length < 7 ? ` · ${ev.weekdays.map((n) => DAYS[n - 1]).join(", ")}` : "";
  return `${dayLabel(ev.firstDay)} – ${dayLabel(lastDay(ev))}${days}`;
}
const plainTitle = (ev) => `${timeText(ev)} · ${KIND_NAME[ev.kind]} · ${evTitle(ev)}${forText(ev) ? ` · ${forText(ev)}` : ""}`;

// ---- loading ----

async function getJson(url) {
  const r = await fetch(url);
  const j = await r.json().catch(() => null);
  if (r.status === 401) { window.location.replace("/"); throw new Error("Signed out."); }
  if (!r.ok) throw new Error(j?.error || `The server said no (${r.status}).`);
  return j;
}
async function post(url, body) {
  const r = await fetch(url, {
    method: "POST",
    headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify(body ?? {}),
  });
  const j = await r.json().catch(() => ({}));
  if (r.status === 401) { window.location.replace("/"); throw new Error("Signed out."); }
  if (!r.ok) throw Object.assign(new Error(j.error || `The server said no (${r.status}).`), { status: r.status });
  return j;
}

function neededRange() {
  if (S.view === "month") { const s = monday(firstOfMonth(S.sel)); return [s, addDays(s, 41)]; }
  if (S.view === "week") { const m = monday(S.sel); return [addDays(m, -7), addDays(m, 13)]; }
  return [S.listFrom, addDays(S.listFrom, 41)];
}

/** Makes sure what is on screen is loaded, then draws. force asks the server again. */
async function ensure(force = false) {
  const [from, to] = neededRange();
  if (!force && S.range && from >= S.range[0] && to <= S.range[1]) { render(); return; }
  const pf = addDays(from, -7), pt = addDays(to, 7);
  const seq = ++S.seq;
  render();
  try {
    const data = await getJson(`/api/schedule?from=${pf}&to=${pt}`);
    if (seq !== S.seq) return;
    S.data = { franchise: null, tiers: [], teams: [], matchDays: [], events: [], ...data };
    S.mdIndex = new Map((S.data.matchDays || []).map((m) => [m.date, m]));
    S.range = [pf, pt];
    S.error = null;
    S.loadedAt = Date.now();
    if (isTierFilter() && !(S.data.tiers || []).some((t) => sameTier(t.name, S.team))) S.team = "all";
  } catch (err) {
    if (seq !== S.seq) return;
    S.error = err.message;
    // What is asked for is not loaded, so the error is shown rather than an empty calendar.
    if (!(S.range && from >= S.range[0] && to <= S.range[1])) { S.data = null; S.range = null; }
  }
  render();
}
const go = () => ensure(false);
const reload = () => ensure(true);

async function open() {
  if (S.scout) return;
  S.today = etNow().date;
  // The first time: the day that was open before a reload, unless another page has already
  // asked for a day (Tryouts' "On the Scheduler"). Only a real date is taken.
  if (!S.sel && !S.listFrom) {
    const before = kept("scheduler");
    const real = (s) => isDate(s) && toS(toD(s)) === s;
    if (real(before?.sel) && real(before?.listFrom)) { S.sel = before.sel; S.listFrom = before.listFrom; }
  }
  if (!S.sel) S.sel = S.today;
  if (!S.listFrom) S.listFrom = S.today;
  if (!S.prefsTried) { render(); await loadPrefs(); }
  // go() asks the server when the day to show is outside what is loaded (opened from Tryouts).
  // What was loaded more than half a minute ago is asked for again: a live update may have
  // been missed while the connection was down.
  if (S.stale || !S.data || Date.now() - S.loadedAt > 30 * 1000) { S.stale = false; await reload(); } else await go();
}

function reloadIfShown() {
  // Nothing asked for yet; but a load that failed is tried again.
  if (!S.data && !S.error) return;
  if (!shown()) { S.stale = true; return; }
  // Half-filled forms are never drawn away: the reload waits until the form is closed. The
  // entry being edited is checked, so the form can say if someone else changed it.
  if (S.form) { S.pending = true; checkOpenEntry(); return; }
  reload();
}

/** Asks whether the entry open in the form was changed by someone else, and says so in it. */
async function checkOpenEntry() {
  const F = S.form;
  if (!F?.id || !F.ev?.firstDay) return;
  // Asked over the entry's own days as they were when it was opened (not what the calendar
  // shows now, which can have moved on): if it is not there, it was moved or deleted.
  const from = F.ev.firstDay;
  const last = F.ev.lastDay || from;
  const to = last < addDays(from, 119) ? last : addDays(from, 119);
  let j;
  try { j = await getJson(`/api/schedule?from=${from}&to=${to}`); } catch { return; }
  if (S.form !== F) return;
  const now = (j?.events || []).find((x) => x.id === F.id);
  const was = F.ev.updatedAt ?? F.ev.createdAt ?? null;
  if (!now) F.changed = "Someone else changed or deleted this entry since you opened it. Close it and open it again to see where it is now.";
  else if ((now.updatedAt ?? now.createdAt ?? null) !== was)
    F.changed = `${now.updatedBy || "Someone"} changed this entry since you opened it. Close it and open it again to see their change.`;
  else return;
  updateWarn();
}

function tick() {
  if (!S.data || !shown()) return;
  if (etNow().date !== S.today) render(); else drawNow();
}

// ---- remembered: the view and the filters, per person ----

async function loadPrefs() {
  S.prefsTried = true;
  try {
    const r = await fetch("/api/prefs/scheduler");
    if (!r.ok) return;
    const j = await r.json();
    S.prefsLoaded = true;
    const v = j?.value;
    if (v && typeof v === "object") {
      if (["month", "week", "list"].includes(v.view)) S.view = v.view;
      if (typeof v.team === "string" && v.team) S.team = v.team;
      if (v.kinds && typeof v.kinds === "object") {
        for (const k of Object.keys(S.kinds)) if (typeof v.kinds[k] === "boolean") S.kinds[k] = v.kinds[k];
        savedKinds = v.kinds;
      }
    }
  } catch { /* kept as they are, and not saved */ }
}
let prefTimer = 0;
let savedKinds = null;   // the kind filters as stored, which a phone (with none to show) keeps
function savePrefs() {
  if (!S.prefsLoaded) return;
  // A phone shows every kind, so it saves the kind filters back as they were, not its own.
  if (!PHONE.matches) savedKinds = { ...S.kinds };
  const kinds = savedKinds;
  clearTimeout(prefTimer);
  prefTimer = setTimeout(() => {
    fetch("/api/prefs/scheduler", {
      method: "POST",
      headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
      body: JSON.stringify({ view: S.view, team: S.team, ...(kinds ? { kinds } : {}) }),
    }).catch(() => {});
  }, 400);
}

// ---- drawing ----

function render() {
  const el = host();
  if (!el) return;
  section?.toggleAttribute("data-phone", PHONE.matches);
  // Where focus was, so it can be put back once everything is drawn again.
  const ae = document.activeElement;
  const focusIn = !ae || ae === document.body || el.contains(ae);
  const keep = ae && el.contains(ae) ? keyOf(ae) : null;
  if (!S.data) {
    // Failed: the way back (and forward) stays, with a way to try again.
    const nav = S.sel && S.listFrom ? `<div class="sch-row">
        <button type="button" class="sch-nb" data-act="prev" aria-label="Back">‹</button>
        <span class="sch-ttl">${esc(periodTitle())}</span>
        <button type="button" class="sch-nb" data-act="next" aria-label="Forward">›</button>
        <button type="button" class="sch-nb" data-act="today">Today</button>
        ${viewSwitch("sch-seg")}
      </div>` : "";
    el.innerHTML = S.error
      ? `<div class="sch-wrap" style="padding:${PHONE.matches ? "12px" : "4px 6px"}">${nav}
          <p class="hint error">could not load the Scheduler — ${esc(S.error)}</p>
          <div><button type="button" class="sch-btn" data-act="retry">Try again</button></div>
        </div>`
      : `<p class="hint" style="padding:18px 22px">loading…</p>`;
    refocus(el, keep) || (focusIn && S.error && refocus(el, `[data-act="retry"]`));
    return;
  }
  if (!S.data.franchise) {
    el.innerHTML = `<p class="hint" style="padding:18px 22px">Set your franchise in Settings first. The Scheduler shows its teams' match days.</p>`;
    return;
  }
  S.today = etNow().date;
  if (!S.sel) S.sel = S.today;
  if (!S.listFrom) S.listFrom = S.today;
  stay("scheduler", { sel: S.sel, listFrom: S.listFrom });
  const phone = PHONE.matches;
  // On a phone the form takes the whole page: the calendar's scroll is kept for when it closes.
  if (phone && S.form && formScroll === null) formScroll = content?.scrollTop ?? 0;
  el.innerHTML = phone ? phoneHtml() : wideHtml();
  if (phone && S.form && S.form !== shownForm && content) content.scrollTop = 0;
  if (!S.form && formScroll !== null) {
    if (phone && content) content.scrollTop = formScroll;
    formScroll = null;
  }
  if (S.form && S.form !== shownForm) focusForm(el, phone);
  else if (!S.form && shownForm) { if (focusIn) focusBack(el, shownForm); }
  else if (keep) refocus(el, keep);
  shownForm = S.form;
  drawNow();
  updateWarn();
}

// ---- focus, so everything can be done from the keyboard ----

let shownForm = null;     // the form drawn last, to tell when one opens or closes
let returnTo = null;      // what opened the form, for focus to go back to when it closes
let formScroll = null;    // on a phone, the calendar's scroll while a form covers it

const KEY_ATTRS = ["act", "f", "k", "t", "n", "v", "date", "id", "type", "sid"];
/** A selector that finds the same control once the page is drawn again. */
function keyOf(n) {
  const a = n?.closest?.("[data-act], [data-f]");
  if (!a) return null;
  return KEY_ATTRS.filter((k) => a.dataset[k] != null)
    .map((k) => `[data-${k}="${window.CSS.escape(a.dataset[k])}"]`).join("");
}
/** Focuses the first control matching a selector that can take focus; true if one did. */
function refocus(el, sel) {
  if (!sel) return false;
  let list;
  try { list = [...el.querySelectorAll(sel)]; } catch { return false; }
  const n = list.find((x) => x.tabIndex >= 0 && !x.disabled);
  if (!n) return false;
  n.focus({ preventScroll: true });
  // Typing carries on at the end of what was typed (date and time boxes have no caret to set).
  if (n.matches("input[type=text], textarea")) n.setSelectionRange(n.value.length, n.value.length);
  return true;
}
/** A form has just opened: focus goes to its first field (on a phone to Back, so no keyboard pops up). */
function focusForm(el, phone) {
  const n = phone ? el.querySelector(".sch-back") : el.querySelector(".sch-form [data-f]:not([disabled])");
  n?.focus({ preventScroll: true });
  // Below STACKED the form sits under the calendar rather than beside it, so it is brought into view.
  // That waits a frame because the overlap warnings are added to the form after this runs.
  if (!phone && STACKED.matches) requestAnimationFrame(() =>
    el.querySelector(".sch-panel")?.scrollIntoView({ block: "nearest", behavior: "smooth" }));
}
/** A form has just closed: focus goes back to what opened it, or to the entry, or the day. */
function focusBack(el, F) {
  const opener = returnTo;
  returnTo = null;
  refocus(el, opener)
    || (F.id != null && refocus(el, `[data-act="edit"][data-id="${F.id}"]`))
    || refocus(el, `[data-act="day"][data-date="${S.sel}"]`)
    || refocus(el, `[data-act="new"]`);
}

function periodTitle() {
  if (S.view === "month") return `${MONTHS[monthOf(S.sel)]} ${S.sel.slice(0, 4)}`;
  if (S.view === "week") {
    const m = monday(S.sel), s = addDays(m, 6);
    return monthOf(m) === monthOf(s)
      ? `${dayNum(m)} – ${dayNum(s)} ${MON[monthOf(s)]} ${s.slice(0, 4)}`
      : `${dayNum(m)} ${MON[monthOf(m)]} – ${dayNum(s)} ${MON[monthOf(s)]} ${s.slice(0, 4)}`;
  }
  return `From ${dayLabel(S.listFrom)}`;
}

function periodDays() {
  if (S.view === "month") {
    const out = [];
    for (let d = firstOfMonth(S.sel), end = lastOfMonth(S.sel); d <= end; d = addDays(d, 1)) out.push(d);
    return out;
  }
  if (S.view === "week") { const m = monday(S.sel); return [0, 1, 2, 3, 4, 5, 6].map((i) => addDays(m, i)); }
  return listDays();
}
const listDays = () => Array.from({ length: 42 }, (_, i) => addDays(S.listFrom, i));

function kindCounts() {
  const days = periodDays();
  const counts = { md: days.filter((d) => mdFor(d)).length, scrim: 0, tryout: 0, combine: 0, other: 0 };
  for (const ev of S.data.events || []) {
    if (passTeam(ev) && days.some((d) => occurs(ev, d)) && ev.kind in counts) counts[ev.kind]++;
  }
  return counts;
}

function weekNote() {
  if (S.view !== "week") return "";
  const m = monday(S.sel);
  const mds = [0, 1, 2, 3, 4, 5, 6].map((i) => mdFor(addDays(m, i))).filter(Boolean);
  if (!mds.length) return "";
  return `<span class="hint wk">${esc(mds.map((x) => x.matchDay || x.label).join(" and "))} this week</span>`;
}

function viewSwitch(cls) {
  return `<div class="${cls}">${["month", "week", "list"].map((v) =>
    `<button type="button" data-act="view" data-v="${v}" class="${S.view === v ? "on" : ""}">${v[0].toUpperCase()}${v.slice(1)}</button>`).join("")}</div>`;
}

function teamPills() {
  const tiers = S.data.tiers || [];
  return [
    `<button type="button" class="sch-tp all${S.team === "all" ? " on" : ""}" data-act="team" data-t="all">All</button>`,
    `<button type="button" class="sch-tp${S.team === "staff" ? " on" : ""}" style="--tc:${STAFF}" data-act="team" data-t="staff">Staff</button>`,
    ...tiers.map((t) => `<button type="button" class="sch-tp${sameTier(S.team, t.name) ? " on" : ""}" style="--tc:${tc(t.name)}" data-act="team" data-t="${esc(t.name)}">${esc(t.name)}</button>`),
  ].join("");
}

/** Asking the server again failed: what shows may be out of date, so it says so. */
function errorBar() {
  if (!S.error) return "";
  return `<div class="sch-err" role="alert"><span>Could not refresh the Scheduler — ${esc(String(S.error).replace(/\.?$/, "."))} What shows may be out of date.</span><button type="button" class="sch-btn" data-act="retry">Retry</button></div>`;
}

function wideHtml() {
  const counts = kindCounts();
  // Scrims can no longer be added, so their filter shows only while an older one is still on.
  const hasScrims = (S.data.events || []).some((ev) => ev.kind === "scrim");
  const kinds = KINDS.filter((k) => k.key !== "scrim" || hasScrims).map((k) => `<button type="button" class="sch-kp ${KIND_CLS[k.key]}${S.kinds[k.key] ? "" : " off"}" data-act="kind" data-k="${k.key}" aria-pressed="${S.kinds[k.key]}"><i></i>${k.label} <span class="n">${counts[k.key]}</span></button>`).join("");
  const main = S.view === "month" ? monthHtml() : S.view === "week" ? weekHtml() : listHtml();
  return `<div class="sch-wrap">
    <div class="sch-row">
      <button type="button" class="sch-nb" data-act="prev" aria-label="Back">‹</button>
      <span class="sch-ttl">${esc(periodTitle())}</span>
      <button type="button" class="sch-nb" data-act="next" aria-label="Forward">›</button>
      <button type="button" class="sch-nb" data-act="today">Today</button>
      ${viewSwitch("sch-seg")}
      ${weekNote()}
      <span class="sch-sp"></span><span class="hint">All times Eastern (ET)</span>
    </div>
    <div class="sch-row">${teamPills()}<span class="sch-vr"></span>${kinds}</div>
    ${errorBar()}
    <div class="sch-split">
      <div class="sch-main">${main}</div>
      <aside class="sch-panel">${S.form ? formHtml() : dayHtml(S.sel)}</aside>
    </div>
    ${S.view === "week" ? `<span class="hint">Click an empty time to add an event there.</span>` : ""}
  </div>`;
}

// -- month --

/** Lets something clickable that is not a button be reached and used from the keyboard. */
const focusable = (label) => `tabindex="0" role="button" aria-label="${esc(label)}"`;

function mdStrip(md) {
  return `<div class="md" data-act="day" data-date="${md.date}" title="${esc(md.matchDay || md.label)}">${esc(md.label)}<span class="sp"></span>${
    md.games.map((g) => `<i class="dt" style="--tc:${tc(g.tier)}" title="${esc(g.tier)}: ${esc(g.team)} vs ${esc(g.opponent)}"></i>`).join("")}</div>`;
}

function barLabel(ev) {
  return [evTitle(ev), forText(ev) === "All tiers" ? "all tiers" : forText(ev), ev.start ? timeText(ev, true) : ""].filter(Boolean).join(" · ");
}

function cellText(ev) {
  const time = ev.start ? `<b>${esc(timeText(ev, true))}</b> ` : "";
  if (ev.kind === "scrim") return `${time}${tierTag(scrimTier(ev)) || "Scrim"} scrim`;
  if (ev.kind === "tryout" && ev.tiers?.length) return `${time}${tierTag(ev.tiers[0])} tryout`;
  return `${time}${esc(evTitle(ev))}`;
}

function monthHtml() {
  const first = firstOfMonth(S.sel), last = lastOfMonth(S.sel), start = monday(first);
  let html = `<div class="sch-mg">${DAYS.map((d) => `<div class="wd">${d.toUpperCase()}</div>`).join("")}`;
  for (let w = 0; w < 6; w++) {
    const row = Array.from({ length: 7 }, (_, i) => addDays(start, w * 7 + i));
    if (row[0] > last) break;
    // Events over several days are bars across the week. Each keeps its own line in every
    // square of the row, so a bar stays straight.
    const bars = (S.data.events || [])
      .filter((ev) => visible(ev) && multi(ev) && row.some((d) => occurs(ev, d)))
      .sort((a, b) => (a.firstDay < b.firstDay ? -1 : a.firstDay > b.firstDay ? 1 : a.id - b.id));
    row.forEach((d, col) => { html += cellHtml(d, col, first.slice(0, 7), bars); });
  }
  return `${html}</div>`;
}

function cellHtml(d, col, month, bars) {
  const cls = ["c"];
  if (d.slice(0, 7) !== month) cls.push("out");
  if (d === S.today) cls.push("today");
  if (d === S.sel) cls.push("sel");
  let inner = `<div class="dn"><b>${dayNum(d)}</b><button type="button" class="plus" data-act="add" data-date="${d}" title="Add on ${esc(dayLabel(d))}" aria-label="Add on ${esc(dayLabel(d))}">+</button></div>`;
  for (const ev of bars) {
    if (!occurs(ev, d)) { inner += `<span class="cmb gap"></span>`; continue; }
    const first = !occurs(ev, addDays(d, -1)), end = !occurs(ev, addDays(d, 1)) || col === 6;
    // The labelled piece of a bar (where it starts in each week) is the one the keyboard reaches.
    const lead = first || col === 0;
    inner += `<span class="cmb ${KIND_CLS[ev.kind]}${first ? " start" : ""}${end ? " end" : ""}" data-act="edit" data-id="${ev.id}" title="${esc(plainTitle(ev))}"${
      lead ? ` ${focusable(plainTitle(ev))}` : ""}>${lead ? `<span>${esc(barLabel(ev))}</span>` : ""}</span>`;
  }
  const md = mdVisible(d);
  if (md) inner += mdStrip(md);
  const singles = eventsOn(d).filter((ev) => !multi(ev));
  inner += singles.slice(0, 3).map((ev) =>
    `<span class="e ${KIND_CLS[ev.kind]}" data-act="edit" data-id="${ev.id}" title="${esc(plainTitle(ev))}" ${focusable(plainTitle(ev))}>${cellText(ev)}</span>`).join("");
  if (singles.length > 3) inner += `<span class="more">+${singles.length - 3} more</span>`;
  return `<div class="${cls.join(" ")}" data-act="day" data-date="${d}" ${focusable(dayLabel(d))}>${inner}</div>`;
}

// -- week --

/** The hours to show: 4 PM to midnight, stretched for anything earlier or later. */
function hoursFor(lists) {
  let lo = 16 * 60, hi = 24 * 60;
  for (const ev of lists.flat()) {
    const s = mins(ev.start);
    if (s === null) continue;
    const e = ev.kind === "scrim" || !ev.end ? s + 60 : endMins(ev.end);
    lo = Math.min(lo, s); hi = Math.max(hi, e);
  }
  return [Math.floor(lo / 60), Math.min(24, Math.ceil(hi / 60))];
}

function blocksHtml(list, sh, eh, px) {
  const items = list.map((ev) => {
    const s = mins(ev.start);
    const scrim = ev.kind === "scrim" || !ev.end;
    // Drawn at least tall enough for its time and title (36px), however short it is.
    const least = s + Math.round((36 / px) * 60);
    const e = scrim ? least : Math.max(endMins(ev.end), least);
    // Drawn past the bottom of the grid, it is moved up to fit, and sits beside what it then meets.
    const over = Math.max(0, e - eh * 60);
    return { ev, s: s - over, e: e - over, scrim };
  }).sort((a, b) => a.s - b.s || a.e - b.e);
  // Things at the same time sit side by side.
  let out = "", cluster = [], ends = [];
  const flush = () => { for (const it of cluster) out += blockHtml(it, ends.length, sh, eh, px); cluster = []; ends = []; };
  for (const it of items) {
    if (cluster.length && it.s >= Math.max(...ends)) flush();
    let lane = ends.findIndex((end) => end <= it.s);
    if (lane < 0) { lane = ends.length; ends.push(it.e); } else ends[lane] = it.e;
    it.lane = lane;
    cluster.push(it);
  }
  flush();
  return out;
}

function blockHtml(it, n, sh, eh, px) {
  const { ev } = it;
  const height = it.scrim ? 36 : Math.max(36, ((it.e - it.s) / 60) * px);
  // A block late in the evening is drawn taller than its time; it is lifted to fit above
  // midnight rather than cut off at the bottom of the grid.
  const top = Math.max(0, Math.min(((it.s - sh * 60) / 60) * px, (eh - sh) * px - height));
  const pos = n > 1 ? `left:calc(${it.lane} * 100% / ${n} + 2px);width:calc(100% / ${n} - 4px);right:auto;` : "";
  const head = it.scrim ? `${t12(ev.start)} · ${KIND_NAME[ev.kind]}` : range12(ev.start, ev.end);
  // A scrim block is only tall enough for one line under its time, so in a narrow week column
  // the opponent is shortened with an ellipsis and the tier stays whole beside it, rather than
  // wrapping the tier onto a line the block cuts off. The full text is in the block's title.
  const tier = tierTag(scrimTier(ev));
  const body = ev.kind === "scrim"
    ? `<span class="sl"><span class="op">vs ${esc(ev.opponent || "TBD")}</span>${tier ? `<span class="tr">&nbsp;· ${tier}</span>` : ""}</span>`
    : `${esc(evTitle(ev))}${height >= 52 ? `<br><span class="for">${forHtml(ev)}</span>` : ""}`;
  // "is-scrim", not plain "scrim": the shell uses .scrim for a dialog's backdrop, which would
  // turn the block into a centred, blurred grid.
  return `<div class="blk ${KIND_CLS[ev.kind]}${it.scrim ? " is-scrim" : ""}" style="top:${top}px;height:${height}px;${pos}" data-act="edit" data-id="${ev.id}" title="${esc(plainTitle(ev))}" ${focusable(plainTitle(ev))}><small>${esc(head)}</small>${body}</div>`;
}

function ghostHtml(d, sh, px) {
  if (!S.ghost || S.ghost.date !== d) return "";
  const top = ((mins(S.ghost.time) - sh * 60) / 60) * px;
  return `<div class="ghost" style="top:${top}px">${esc(t12(S.ghost.time))}</div>`;
}

function gutterHtml(sh, eh, px) {
  let h = "";
  for (let hr = sh; hr < eh; hr++)
    h += `<span class="${hr === sh ? "first" : ""}" style="top:${(hr - sh) * px}px">${hourLabel(hr)}</span>`;
  return h;
}

function weekHtml() {
  const m = monday(S.sel);
  const days = [0, 1, 2, 3, 4, 5, 6].map((i) => addDays(m, i));
  const per = days.map((d) => eventsOn(d));
  const timed = per.map((list) => list.filter((ev) => ev.start));
  const [sh, eh] = hoursFor(timed);
  const H = (eh - sh) * HOUR;
  const dc = (d) => [d < S.today ? "past" : "", d === S.today ? "tdy" : "", d === S.sel ? "sel" : ""].filter(Boolean).join(" ");
  const head = days.map((d) => `<div class="${dc(d)}" data-act="day" data-date="${d}" ${focusable(dayLabel(d))}><small>${DAYS[isoDow(d) - 1].toUpperCase()}</small><b>${dayNum(d)}</b></div>`).join("");
  const allDay = days.map((d, i) => {
    const md = mdVisible(d);
    const items = per[i].filter((ev) => !ev.start).map((ev) =>
      `<span class="e ${KIND_CLS[ev.kind]}" data-act="edit" data-id="${ev.id}" title="${esc(plainTitle(ev))}" ${focusable(plainTitle(ev))}>${esc(evTitle(ev))}</span>`).join("");
    return `<div class="${dc(d)}">${md ? mdStrip(md) : ""}${items}</div>`;
  }).join("");
  const cols = days.map((d, i) => `<div class="col ${dc(d)}" data-act="slot" data-date="${d}" data-sh="${sh}" data-px="${HOUR}" style="height:${H}px">${blocksHtml(timed[i], sh, eh, HOUR)}${ghostHtml(d, sh, HOUR)}</div>`).join("");
  return `<div class="sch-tg">
    <div class="hd"><div></div>${head}</div>
    <div class="ad"><div>ALL DAY</div>${allDay}</div>
    <div class="bd" data-now data-sh="${sh}" data-eh="${eh}" data-px="${HOUR}" data-days="${days.join(",")}"><div class="gut" style="height:${H}px">${gutterHtml(sh, eh, HOUR)}</div>${cols}</div>
  </div>`;
}

/** The red line at the time it is now, Eastern: solid across today, faint across the rest. */
function drawNow() {
  const view = section;
  if (!view) return;
  view.querySelectorAll(".nowall, .nowday, .nowg").forEach((n) => n.remove());
  const now = etNow();
  for (const bd of view.querySelectorAll("[data-now]")) {
    const sh = Number(bd.dataset.sh), eh = Number(bd.dataset.eh), px = Number(bd.dataset.px);
    const i = (bd.dataset.days || "").split(",").indexOf(now.date);
    if (i < 0 || now.mins < sh * 60 || now.mins > eh * 60) continue;
    const top = `${((now.mins - sh * 60) / 60) * px}px`;
    const cols = bd.querySelectorAll(":scope > .col, :scope > .c");
    if (cols.length > 1) {
      const all = document.createElement("div");
      all.className = "nowall"; all.style.top = top;
      bd.appendChild(all);
    }
    const line = document.createElement("div");
    line.className = "nowday"; line.style.top = top;
    cols[i]?.appendChild(line);
    const label = document.createElement("span");
    label.className = "nowg"; label.style.top = top;
    label.textContent = t12(hhmm(now.mins), { bare: true });
    bd.querySelector(":scope > .gut, :scope > .g")?.appendChild(label);
  }
}

// -- list --

function listHtml() {
  let out = `<div class="sch-list">`;
  let empty = [];
  const fold = () => {
    if (!empty.length) return;
    out += `<div class="sch-fold">${empty.length === 1
      ? `Nothing on ${esc(dayLabel(empty[0]))}`
      : `Nothing from ${esc(dayLabel(empty[0]))} to ${esc(dayLabel(empty[empty.length - 1]))}`}</div>`;
    empty = [];
  };
  for (const d of listDays()) {
    const md = mdVisible(d);
    const list = eventsOn(d);
    if (!md && !list.length) { empty.push(d); continue; }
    fold();
    out += `<div class="sch-lday${d === S.sel ? " sel" : ""}${d < S.today ? " past" : ""}${d === S.today ? " tdy" : ""}">
      <button type="button" class="sch-ldate" data-act="day" data-date="${d}"><small>${DAYS[isoDow(d) - 1]}</small><b>${dayNum(d)}</b><small>${MON[monthOf(d)]}</small></button>
      <div class="sch-litems">${md ? mdCard(md) : ""}${list.map(cardHtml).join("")}</div>
    </div>`;
  }
  fold();
  return `${out}</div>`;
}

// -- the chosen day --

function mdCard(md) {
  return `<div class="sch-ent k-md nohit">
    <div class="r1"><b>${esc(md.matchDay || md.label)}</b><span class="kt">${md.preseason ? "Preseason" : "Match day"}</span></div>
    <span class="hint">${PHONE.matches ? "4 games each" : "4 games per team · date only"}</span>
    <div class="sch-fx">${md.games.map((g) => `<span>${tierTag(g.tier)}</span><span>${esc(g.team)}</span><span class="op">vs ${esc(g.opponent)}</span>`).join("")}</div>
  </div>`;
}

function cardHtml(ev) {
  const linked = ev.tryoutSessionId != null;
  return `<div class="sch-ent ${KIND_CLS[ev.kind]}${linked ? " nohit" : ""}"${linked ? "" : ` data-act="edit" data-id="${ev.id}" ${focusable(plainTitle(ev))}`}>
    <div class="r1"><b>${esc(timeText(ev))}</b><span class="kt">${KIND_NAME[ev.kind]}</span>${linked ? `<span class="from">from Tryouts</span>` : ""}</div>
    <span class="tt">${esc(evTitle(ev))}</span>
    <span class="hint">${forHtml(ev)}${multi(ev) ? ` · ${esc(spanText(ev))}` : ""}</span>
    ${ev.notes ? `<span class="nt">${esc(ev.notes)}</span>` : ""}
    ${linked ? `<div class="sch-btns"><button type="button" class="sch-btn" data-act="open-tryout" data-sid="${ev.tryoutSessionId}">Open session</button><button type="button" class="sch-btn" data-act="edit" data-id="${ev.id}">Change time</button></div>` : ""}
  </div>`;
}

function dayItems(d) {
  const md = mdVisible(d);
  const list = eventsOn(d);
  if (!md && !list.length) return `<p class="hint">Nothing on this day.</p>`;
  return `${md ? mdCard(md) : ""}${list.map(cardHtml).join("")}`;
}

function dayHtml(d) {
  return `<div class="sch-card">
    <span class="sch-ttl sm">${esc(dayLabel(d))}</span>
    <div class="sch-btns"><button type="button" class="sch-btn go" data-act="new" data-type="event" data-date="${d}">+ Event</button></div>
    ${dayItems(d)}
  </div>`;
}

// ---- the form (adding and changing) ----

function defaultTeam() {
  if (!isTierFilter()) return "";
  return S.data.teams?.find((t) => sameTier(t.tier, S.team))?.team ?? "";
}

function newForm(type, date, time) {
  const start = time || "20:00";
  const tierF = isTierFilter() ? S.team : null;
  S.form = {
    type, id: null, linked: false, ev: null, error: null, saving: false,
    d: {
      team: defaultTeam(), opponent: "", start, end: hhmm(Math.min(mins(start) + 120, 1440)), notes: "",
      kind: "other", title: "", audience: tierF ? "tiers" : S.team === "staff" ? "staff" : "all",
      tiers: tierF ? [tierF] : [], firstDay: date, lastDay: date, weekdays: [1, 2, 3, 4, 5, 6, 7], allDay: false,
    },
  };
  snapForm();
  S.sel = date;
  listFollow();
  S.ghost = time ? { date, time } : null;
}

function editForm(ev) {
  const start = ev.start || "20:00";
  S.form = {
    type: ev.kind === "scrim" ? "scrim" : "event", id: ev.id, linked: ev.tryoutSessionId != null, ev,
    error: null, saving: false,
    d: {
      team: ev.team || "", opponent: ev.opponent || "", start,
      end: ev.end ? (ev.end === "24:00" ? "00:00" : ev.end) : hhmm(Math.min(mins(start) + 120, 1440)),
      notes: ev.notes || "", kind: ev.kind === "scrim" ? "other" : ev.kind, title: ev.title || "",
      audience: ev.audience || "all", tiers: [...(ev.tiers || [])], firstDay: ev.firstDay, lastDay: lastDay(ev),
      weekdays: ev.weekdays?.length ? [...ev.weekdays] : [1, 2, 3, 4, 5, 6, 7], allDay: !ev.start,
    },
  };
  snapForm();
  if (!occurs(ev, S.sel || "")) S.sel = ev.firstDay;
  listFollow();
  S.ghost = null;
}

// What the form held when it opened, to tell whether anything has been typed or changed since.
const snapForm = () => { if (S.form) S.form.snap = JSON.stringify(S.form.d); };
const formDirty = () => !!S.form && JSON.stringify(S.form.d) !== S.form.snap;
/** True when the open form may be put away: nothing changed in it, or the person says so. */
const mayDiscard = () => !formDirty() || window.confirm("Discard your changes?");

/** The list starts again at the chosen day when that day has gone outside it. */
function listFollow() {
  if (S.view === "list" && isDate(S.sel) && isDate(S.listFrom)
    && (S.sel < S.listFrom || S.sel > addDays(S.listFrom, 41))) S.listFrom = S.sel;
}

function setFormDate(date) {
  const d = S.form.d;
  d.firstDay = date;
  if (S.form.type === "scrim" || d.kind === "tryout" || !isDate(d.lastDay) || d.lastDay < date) d.lastDay = date;
}

/** Moves a new form to a day (and time) clicked on the calendar. A move alone is not a change. */
function moveNewForm(date, time) {
  const F = S.form, clean = !formDirty();
  setFormDate(date);
  if (time) {
    F.d.start = time; F.d.end = hhmm(Math.min(mins(time) + 120, 1440)); F.d.allDay = false;
    S.ghost = { date, time };
  } else S.ghost = null;
  if (clean) snapForm();
  S.sel = date;
}

/** Draws a form just opened in place of another: a live update held back meanwhile is read first. */
function catchUp() {
  if (S.pending) { S.pending = false; reload(); } else go();
}

function closeForm() {
  S.form = null;
  S.ghost = null;
  if (S.pending) { S.pending = false; reload(); } else render();
}

const val = (v) => esc(v ?? "");

function formHtml() {
  const F = S.form, d = F.d, scrim = F.type === "scrim", tryout = !scrim && d.kind === "tryout";
  const what = scrim ? "scrim" : tryout ? "tryout" : d.kind === "combine" ? "combine" : "event";
  const tiers = S.data.tiers || [];
  const date = isDate(d.firstDay) ? d.firstDay : S.sel;

  // Everything new is an event. A scrim made before scrims were dropped from adding still
  // opens in its own form, to be changed or deleted.
  const typeSwitch = "";

  // What else is on that day, whatever the filters say.
  const others = eventsOn(date, true).filter((ev) => ev.id !== F.id);
  const md = S.mdIndex.get(date);
  const alsoBits = [
    ...(md ? [`${esc(md.label)} (${md.games.length} ${md.games.length === 1 ? "team" : "teams"})`] : []),
    ...others.map((ev) => `${esc(ev.start ? t12(ev.start) : "All day")} ${ev.kind === "scrim" ? `${tierTag(scrimTier(ev))} scrim vs ${esc(ev.opponent || "TBD")}` : esc(evTitle(ev))}`),
  ];
  const also = alsoBits.length ? `<div class="also">Also on ${esc(dayLabel(date))}: ${alsoBits.join("; ")}</div>` : "";

  let fields;
  if (scrim) {
    const teamCol = d.team ? `color:${tc(teamTier(d.team))}` : "";
    fields = `
      <label class="fld"><span>Team</span><select data-f="team" style="${teamCol}">
        <option value="">Choose a team</option>
        ${(S.data.teams || []).map((t) => `<option value="${val(t.team)}" style="color:${tc(t.tier)}"${sameTier(t.team, d.team) ? " selected" : ""}>${esc(t.team)} · ${esc(t.tier)}</option>`).join("")}
      </select></label>
      <label class="fld"><span>Opponent</span><input type="text" data-f="opponent" maxlength="80" placeholder="Team you're playing" value="${val(d.opponent)}"></label>
      <div class="two">
        <label class="fld"><span>Date</span><input type="date" data-f="firstDay" value="${val(d.firstDay)}"></label>
        <label class="fld"><span>Start time</span><input type="time" step="900" data-f="start" value="${val(d.start)}"></label>
      </div>
      <span class="hint">Eastern time (ET), the same for everyone.${S.ghost ? " Filled in from the time you clicked." : ""}</span>`;
  } else {
    const lockKind = F.linked || (F.id && d.kind === "tryout");
    const kindChips = ["tryout", "combine", "other"].map((k) => {
      const off = lockKind ? k !== d.kind : ((F.id && k === "tryout") || (k === "tryout" && S.held && (!S.held.tryouts || !S.held.tiers.length)));
      return `<button type="button" class="chip ${KIND_CLS[k]}${d.kind === k ? " on" : ""}" data-act="kindset" data-k="${k}"${off ? " disabled" : ""}>${KIND_NAME[k]}</button>`;
    }).join("");
    const forPills = tryout
      ? tiers.filter((t) => !S.held || F.linked || S.held.tiers.some((n) => sameTier(n, t.name))).map((t) => `<button type="button" class="sch-tp${sameTier(d.tiers[0], t.name) ? " on" : ""}" style="--tc:${tc(t.name)}" data-act="for" data-t="${val(t.name)}"${F.linked ? " disabled" : ""}>${esc(t.name)}</button>`).join("")
      : [
        `<button type="button" class="sch-tp all${d.audience === "all" ? " on" : ""}" data-act="for" data-t="all">All tiers</button>`,
        `<button type="button" class="sch-tp${d.audience === "staff" ? " on" : ""}" style="--tc:${STAFF}" data-act="for" data-t="staff">Staff</button>`,
        ...tiers.map((t) => `<button type="button" class="sch-tp${d.audience === "tiers" && d.tiers.some((x) => sameTier(x, t.name)) ? " on" : ""}" style="--tc:${tc(t.name)}" data-act="for" data-t="${val(t.name)}">${esc(t.name)}</button>`),
      ].join("");
    const isMulti = !tryout && isDate(d.firstDay) && isDate(d.lastDay) && d.lastDay > d.firstDay;
    const dates = tryout
      ? `<label class="fld"><span>Date</span><input type="date" data-f="firstDay" value="${val(d.firstDay)}"></label>`
      : `<div class="two">
          <label class="fld"><span>First day</span><input type="date" data-f="firstDay" value="${val(d.firstDay)}"></label>
          <label class="fld"><span>Last day</span><input type="date" data-f="lastDay" min="${val(d.firstDay)}" value="${val(d.lastDay)}"></label>
        </div>`;
    const weekdays = isMulti
      ? `<div class="fld"><span>On these days</span><div class="sch-chips">${DAYS.map((n, i) =>
        `<button type="button" class="chip wd ${KIND_CLS[d.kind]}${d.weekdays.includes(i + 1) ? " on" : ""}" data-act="wd" data-n="${i + 1}">${n}</button>`).join("")}</div></div>`
      : "";
    const off = !tryout && d.allDay ? " disabled" : "";
    const times = `<div class="two">
        <label class="fld"><span>${isMulti ? "Each day from" : "From"}</span><input type="time" step="900" data-f="start" value="${val(d.start)}"${off}></label>
        <label class="fld"><span>To</span><input type="time" step="900" data-f="end" value="${val(d.end)}"${off}></label>
      </div>
      ${tryout ? "" : `<label class="tick"><input type="checkbox" data-act="allday"${d.allDay ? " checked" : ""}> All day, no times</label>`}
      <span class="hint">Eastern time (ET), the same for everyone.</span>`;
    const link = !tryout ? ""
      : F.linked
        ? `<div class="also">This is a session in Off Season → Tryouts. Renaming it here renames the session. It is deleted in Tryouts, with its players. <button type="button" class="sch-link" data-act="open-tryout" data-sid="${F.ev.tryoutSessionId}">Open session ›</button></div>`
        : `<div class="also">Saving also makes this session in Off Season → Tryouts, ready for players.</div>`;
    fields = `
      <div class="fld"><span>Kind</span><div class="sch-chips">${kindChips}</div></div>
      <label class="fld"><span>${tryout ? "Session name" : "Title"}</span><input type="text" data-f="title" maxlength="80" placeholder="${tryout ? "Optional: the tier and date if left empty" : d.kind === "combine" ? "Combines" : "Tier lock, Draft, Staff meeting…"}" value="${val(d.title)}"></label>
      <div class="fld"><span>${tryout ? "Tier" : "For"}</span><div class="sch-chips">${forPills}</div></div>
      ${dates}${weekdays}${times}${link}`;
  }

  const ev = F.ev;
  const foot = F.id
    ? `${F.linked ? "" : `<button type="button" class="sch-btn bad" data-act="delete">Delete</button>`}
       ${ev && ev.kind !== "tryout" && ev.kind !== "scrim" ? `<button type="button" class="sch-btn" data-act="dup" title="A copy, a week later">Duplicate</button>` : ""}
       <button type="button" class="sch-btn" data-act="cancel">Cancel</button>
       <button type="button" class="sch-btn go" data-act="save"${F.saving ? " disabled" : ""}>${F.saving ? "Saving…" : "Save"}</button>`
    : `<button type="button" class="sch-btn" data-act="cancel">Cancel</button>
       <button type="button" class="sch-btn go" data-act="save"${F.saving ? " disabled" : ""}>${F.saving ? "Saving…" : `Save ${what}`}</button>`;

  return `<div class="sch-card sch-form">
    <button type="button" class="sch-back" data-act="back">‹ Back to ${esc(dayLabel(S.sel))}</button>
    <div class="sch-fhead"><span class="sch-ttl sm">${F.id ? (F.linked ? "Change tryout" : `Edit ${what}`) : `New ${what}`}</span>${typeSwitch}</div>
    ${also}
    <div class="sch-warns"></div>
    ${fields}
    <label class="fld"><span>Notes</span><textarea data-f="notes" rows="2" maxlength="1000" placeholder="Optional">${esc(d.notes)}</textarea></label>
    <label class="disc"><input type="checkbox" disabled> Post to Discord (coming later)</label>
    ${ev ? `<span class="byline">${esc(byline(ev))}</span>` : ""}
    ${F.error ? `<p class="hint error">${esc(F.error)}</p>` : ""}
    <div class="foot">${foot}</div>
  </div>`;
}

function byline(ev) {
  // The day it was done, Eastern, like every other date here.
  const when = (iso) => {
    const t = new Date(iso);
    if (Number.isNaN(t.getTime())) return "";
    const p = new Intl.DateTimeFormat("en-US", { timeZone: "America/New_York", day: "numeric", month: "numeric" }).formatToParts(t);
    const n = (k) => Number(p.find((x) => x.type === k)?.value);
    return `${n("day")} ${MON[n("month") - 1]}`;
  };
  let s = `Added by ${ev.createdBy || "someone"}`;
  if (ev.updatedBy) s += ` · edited by ${ev.updatedBy}${ev.updatedAt ? `, ${when(ev.updatedAt)}` : ""}`;
  else if (ev.createdAt) s += `, ${when(ev.createdAt)}`;
  return s;
}

// -- warnings: said, never in the way of saving --

function warnings() {
  const F = S.form;
  if (!F || !S.data) return [];
  const d = F.d, out = [];
  if (!isDate(d.firstDay)) return out;
  const scrim = F.type === "scrim", tryout = !scrim && d.kind === "tryout";

  if (scrim && d.team) {
    const md = S.mdIndex.get(d.firstDay);
    const g = md?.games?.find((x) => sameTier(x.team, d.team));
    if (g) out.push(`${d.team} plays ${md.matchDay || md.label} that day, against ${g.opponent}.`);
  }

  const s = mins(d.start);
  if (s === null || (!scrim && !tryout && d.allDay)) return out;
  const e = scrim ? s + 60 : endMins(d.end);
  const mine = scrim ? [teamTier(d.team)].filter(Boolean) : d.audience === "tiers" ? d.tiers : null;
  const days = checkDays(F);

  // Days past what is loaded are checked against what was asked for apart (see furtherDays).
  const pool = [...(S.data.events || [])];
  const ok = furtherReady();
  if (ok) {
    const ids = new Set(pool.map((x) => x.id));
    for (const x of ok.events) if (!ids.has(x.id)) pool.push(x);
  }
  for (const ev of pool) {
    if (ev.id === F.id || !ev.start) continue;
    const theirs = ev.kind === "scrim" ? [scrimTier(ev)].filter(Boolean) : ev.audience === "tiers" ? ev.tiers || [] : null;
    if (mine && theirs && !mine.some((a) => theirs.some((b) => sameTier(a, b)))) continue;
    const es = mins(ev.start), ee = ev.kind === "scrim" || !ev.end ? es + 60 : endMins(ev.end);
    if (!(s < ee && es < e)) continue;
    const day = days.find((x) => occurs(ev, x));
    if (!day) continue;
    const what = ev.kind === "scrim" ? `${scrimTier(ev) || ""} scrim vs ${ev.opponent || "TBD"}`.trim() : evTitle(ev);
    out.push(`Overlaps ${t12(ev.start)} ${what}${days.length > 1 ? ` on ${dayLabel(day)}` : ""}.`);
    if (out.length >= 4) break;
  }
  return out;
}

/** The days a form's clash warnings look at. */
function checkDays(F) {
  const d = F.d, scrim = F.type === "scrim", tryout = !scrim && d.kind === "tryout";
  const days = [];
  if (!isDate(d.firstDay)) return days;
  if (scrim || tryout || !isDate(d.lastDay) || d.lastDay <= d.firstDay) days.push(d.firstDay);
  else for (let x = d.firstDay; x <= d.lastDay && days.length < 62; x = addDays(x, 1))
    if (d.weekdays.includes(isoDow(x))) days.push(x);
  return days;
}

// A form's days can run past what is loaded (a combine over several weeks). Those days are
// asked for apart, only for its clash warnings, so the calendar's own data is untouched.
let further = null;   // { from, to, data, events, done, failed }

/** When the open form's days run outside what is loaded (before or after), all of them:
 *  { from, to }, or null. A form's days span 62 at most, inside the server's 120-day limit. */
function furtherDays() {
  const F = S.form;
  if (!F || !S.range) return null;
  const d = F.d;
  if (mins(d.start) === null || (F.type !== "scrim" && d.kind !== "tryout" && d.allDay)) return null;
  const days = checkDays(F);
  if (!days.length) return null;
  const from = days[0], to = days[days.length - 1];
  if (from >= S.range[0] && to <= S.range[1]) return null;
  return { from, to };
}
const furtherReady = () => (further && further.data === S.data && further.done && !further.failed ? further : null);

function fetchFurther() {
  const need = furtherDays();
  if (!need) return;
  if (further && further.data === S.data && further.from <= need.from && further.to >= need.to) return;
  const mine = further = { from: need.from, to: need.to, data: S.data, events: [], done: false, failed: false };
  getJson(`/api/schedule?from=${need.from}&to=${need.to}`)
    .then((j) => { mine.events = j?.events || []; })
    .catch(() => { mine.failed = true; })
    .finally(() => { mine.done = true; if (further === mine && S.form) updateWarn(); });
}

function updateWarn() {
  const box = section?.querySelector(".sch-warns");
  if (!box) return;
  fetchFurther();
  const F = S.form;
  let html = warnings().map((w) => `<div class="warn">${esc(w)}</div>`).join("");
  // Someone else saved this entry while it was open here (see checkOpenEntry).
  if (F?.changed) html = `<div class="warn">${esc(F.changed)}</div>${html}`;
  // Said when some of the form's days have not been, or could not be, checked.
  const need = furtherDays();
  if (need) {
    const mineNow = further && further.data === S.data && further.from <= need.from && further.to >= need.to ? further : null;
    if (!mineNow || !mineNow.done) html += `<span class="hint">Checking all its days for clashes…</span>`;
    else if (mineNow.failed)
      html += `<span class="hint">Only checked for clashes from ${esc(dayLabel(S.range[0]))} to ${esc(dayLabel(S.range[1]))}: the other days could not be read.</span>`;
  }
  box.innerHTML = html;
}

// -- saving, deleting, copying --

function tierOrder(list) {
  const order = (S.data.tiers || []).map((t) => t.name.toLowerCase());
  return [...list].sort((a, b) => order.indexOf(a.toLowerCase()) - order.indexOf(b.toLowerCase()));
}

/** The end must come after the start, on the same day: nothing runs past midnight ET yet. */
function checkEnd(d) {
  const s = mins(d.start), e = endMins(d.end);
  if (e === s) throw new Error("The end time must be after the start.");
  if (e < s) throw new Error("An entry can't run past midnight ET. End it at 12 AM.");
}

function bodyFromForm() {
  const F = S.form, d = F.d;
  const no = (msg) => { throw new Error(msg); };
  if (F.type === "scrim") {
    if (!d.team) no("Choose which team the scrim is for.");
    if (!isDate(d.firstDay)) no("Pick the date.");
    if (!d.start) no("Give the start time.");
    return { id: F.id ?? undefined, kind: "scrim", team: d.team, opponent: d.opponent.trim(), firstDay: d.firstDay, start: d.start, notes: d.notes };
  }
  if (d.kind === "tryout") {
    // A Tryouts session keeps its own tier (it may have none), so only a new one needs one.
    if (!F.linked && !d.tiers.length) no("Pick the tier the tryout is for.");
    if (!isDate(d.firstDay)) no("Pick the date.");
    if (!d.start || !d.end) no("Give a start and an end time.");
    checkEnd(d);
    return { id: F.id ?? undefined, kind: "tryout", title: d.title.trim(), audience: "tiers", tiers: d.tiers.length ? [d.tiers[0]] : [], firstDay: d.firstDay, lastDay: d.firstDay, start: d.start, end: d.end, notes: d.notes };
  }
  if (!d.title.trim()) no("Give it a title.");
  if (!isDate(d.firstDay)) no("Pick the first day.");
  const last = isDate(d.lastDay) ? d.lastDay : d.firstDay;
  if (last < d.firstDay) no("The last day is before the first.");
  const isMulti = last > d.firstDay;
  if (isMulti && !d.weekdays.length) no("Pick at least one day of the week.");
  if (!d.allDay) {
    if (!d.start || !d.end) no("Give a start and an end time, or tick All day.");
    checkEnd(d);
  }
  return {
    id: F.id ?? undefined, kind: d.kind, title: d.title.trim(),
    audience: d.audience, tiers: d.audience === "tiers" ? tierOrder(d.tiers) : [],
    firstDay: d.firstDay, lastDay: last,
    weekdays: isMulti && d.weekdays.length < 7 ? [...d.weekdays].sort((a, b) => a - b) : null,
    start: d.allDay ? null : d.start, end: d.allDay ? null : d.end, notes: d.notes,
  };
}

async function save() {
  const F = S.form;
  if (!F || F.saving) return;
  let body;
  try { body = bodyFromForm(); } catch (err) { F.error = err.message; render(); return; }
  // An edit says which version of the entry it was made on: if someone else has saved it
  // since, the server refuses (409) and says who, and the form shows that like any error.
  if (F.id && F.ev) body.seen = F.ev.updatedAt ?? F.ev.createdAt ?? null;
  F.saving = true; F.error = null; render();
  try {
    const saved = await post("/api/schedule", body);
    S.form = null; S.ghost = null; S.pending = false;
    // The saved entry goes into what is shown at once, so reopening it before the reload
    // lands edits this version, not the one before (whose stamp the server would refuse).
    if (saved?.event && S.data) {
      const at = S.data.events.findIndex((x) => x.id === saved.event.id);
      if (at >= 0) S.data.events[at] = saved.event;
    }
    S.sel = body.firstDay;
    listFollow();
    toast(F.id ? "Saved." : body.kind === "tryout" ? "Added, and the session is in Tryouts." : "Added.");
    await reload();
  } catch (err) {
    F.saving = false; F.error = err.message;
    // Changed or deleted by someone else: closing the form reads the Scheduler again, so
    // opening the entry again shows where it is now.
    if (err.status === 409 || err.status === 404) S.pending = true;
    render();
  }
}

/** fromKey: Delete was pressed from the keyboard, so focus goes to the Undo it offers. */
async function del(fromKey = false) {
  const F = S.form;
  if (!F?.id || F.linked) return;
  const id = F.id;
  try {
    await post(`/api/schedule/${id}/delete`);
    S.form = null; S.ghost = null; S.pending = false;
    toast("Deleted.", async () => { await post(`/api/schedule/${id}/restore`); toast("Put back."); await reload(); }, fromKey);
    await reload();
  } catch (err) { F.error = err.message; render(); }
}

async function dup() {
  const F = S.form, ev = F?.ev;
  // Scrims can no longer be added, so an older one is not copied either.
  if (!ev || ev.kind === "tryout" || ev.kind === "scrim" || F.saving) return;
  F.saving = true;   // a double click makes one copy, not two
  const body = {
    kind: ev.kind, title: ev.title, team: ev.team, opponent: ev.opponent, audience: ev.audience, tiers: ev.tiers || [],
    firstDay: addDays(ev.firstDay, 7), lastDay: addDays(lastDay(ev), 7), weekdays: ev.weekdays, start: ev.start,
    end: ev.end, notes: ev.notes,
  };
  try {
    await post("/api/schedule", body);
    S.form = null; S.ghost = null; S.pending = false;
    S.sel = body.firstDay;
    listFollow();
    toast(`Copied to ${dayLabel(body.firstDay)}.`);
    await reload();
  } catch (err) { F.saving = false; F.error = err.message; render(); }
}

let toastTimer = 0;
/** focus: put the keyboard on Undo (the action came from the keyboard). */
function toast(message, undo, focus = false) {
  document.querySelector(".sch-toast")?.remove();
  const t = document.createElement("div");
  t.className = "sch-toast";
  t.setAttribute("role", "status");
  t.innerHTML = `<span>${esc(message)}</span>${undo ? `<button type="button">Undo</button>` : ""}`;
  document.body.appendChild(t);
  if (undo) {
    const b = t.querySelector("button");
    b.addEventListener("click", async () => {
      t.remove();
      try { await undo(); } catch (err) { toast(err.message); }
    });
    if (focus) b.focus();
  }
  clearTimeout(toastTimer);
  // While the keyboard is on Undo, the message waits for it to move away.
  const gone = () => {
    if (t.contains(document.activeElement)) { toastTimer = setTimeout(gone, 1500); return; }
    t.remove();
  };
  toastTimer = setTimeout(gone, undo ? 8000 : 3500);
}

function openTryout(id) {
  if (!Number.isFinite(id)) return;
  if (typeof bridge.openTryoutSession === "function") bridge.openTryoutSession(id);
  else document.querySelector('#sub-nav button[data-view="tryout"]')?.click();
}

// ---- on a phone ----

function phoneTitle() {
  if (S.view === "month") return `${MONTHS[monthOf(S.sel)]} ${S.sel.slice(0, 4)}`;
  if (S.view === "week") {
    const m = monday(S.sel), s = addDays(m, 6);
    return monthOf(m) === monthOf(s) ? `${dayNum(m)} – ${dayNum(s)} ${MON[monthOf(s)]}` : `${dayNum(m)} ${MON[monthOf(m)]} – ${dayNum(s)} ${MON[monthOf(s)]}`;
  }
  return `From ${dayNum(S.listFrom)} ${MON[monthOf(S.listFrom)]}`;
}

const dayKinds = (d) => [...new Set(eventsOn(d).map((ev) => ev.kind))];

function phoneMonth() {
  const first = firstOfMonth(S.sel), last = lastOfMonth(S.sel), start = monday(first), month = first.slice(0, 7);
  let h = `<div class="schp-cg">${"MTWTFSS".split("").map((c) => `<span class="w">${c}</span>`).join("")}`;
  for (let w = 0; w < 6; w++) {
    const row = Array.from({ length: 7 }, (_, i) => addDays(start, w * 7 + i));
    if (row[0] > last) break;
    for (const d of row) {
      const cls = ["d", d.slice(0, 7) !== month ? "o" : "", d === S.sel ? "sel" : "", d === S.today ? "tdy" : "", mdVisible(d) ? "mdb" : ""].filter(Boolean).join(" ");
      h += `<button type="button" class="${cls}" data-act="day" data-date="${d}"><b>${dayNum(d)}</b><span class="dd">${dayKinds(d).slice(0, 3).map((k) => `<i class="${KIND_CLS[k]}"></i>`).join("")}</span></button>`;
    }
  }
  return `${h}</div>`;
}

function weekStrip() {
  const m = monday(S.sel);
  return `<div class="schp-ws">${[0, 1, 2, 3, 4, 5, 6].map((i) => {
    const d = addDays(m, i);
    const kinds = [...(mdVisible(d) ? ["md"] : []), ...dayKinds(d)].slice(0, 4);
    const cls = [d === S.sel ? "on" : "", d === S.today ? "tdyp" : "", d < S.today ? "pst" : ""].filter(Boolean).join(" ");
    return `<button type="button" class="${cls}" data-act="day" data-date="${d}"><small>${"MTWTFSS"[i]}</small><b>${dayNum(d)}</b><span class="dd">${kinds.map((k) => `<i class="${KIND_CLS[k]}"></i>`).join("")}</span></button>`;
  }).join("")}</div>`;
}

function phoneDayGrid(d) {
  const all = eventsOn(d);
  const md = mdVisible(d);
  const allDay = all.filter((ev) => !ev.start);
  const timed = all.filter((ev) => ev.start);
  const [sh, eh] = hoursFor([timed]);
  const H = (eh - sh) * PHOUR;
  return `${md ? mdCard(md) : ""}${allDay.map(cardHtml).join("")}
    <div class="schp-ptg" data-now data-sh="${sh}" data-eh="${eh}" data-px="${PHOUR}" data-days="${d}">
      <div class="g" style="height:${H}px">${gutterHtml(sh, eh, PHOUR)}</div>
      <div class="c${d < S.today ? " past" : ""}" data-act="slot" data-date="${d}" data-sh="${sh}" data-px="${PHOUR}" style="height:${H}px">${blocksHtml(timed, sh, eh, PHOUR)}${ghostHtml(d, sh, PHOUR)}</div>
    </div>
    <span class="hint">Tap an empty hour to add an event there.</span>`;
}

function phoneHtml() {
  if (S.form) return `<div class="scp schp-formwrap">${formHtml()}</div>`;
  const top = `<div class="schp-pin">
      <div class="schp-nav"><button type="button" class="sch-nb" data-act="prev" aria-label="Back">‹</button><b>${esc(phoneTitle())}</b><button type="button" class="sch-nb" data-act="next" aria-label="Forward">›</button><button type="button" class="sch-nb" data-act="today">Today</button></div>
      ${viewSwitch("schp-seg")}
      <div class="schp-fl">${teamPills()}</div>
      ${S.view === "week" ? weekStrip() : ""}
    </div>`;
  let body;
  if (S.view === "month") body = `${phoneMonth()}<div class="schp-lbl">${esc(dayLabel(S.sel))}</div>${dayItems(S.sel)}`;
  else if (S.view === "week") body = `<div class="schp-lbl">${esc(dayLabel(S.sel))}</div>${phoneDayGrid(S.sel)}`;
  else body = listHtml();
  return `<div class="scp">${top}<div class="schp-body">${errorBar()}${body}<span class="hint">All times Eastern (ET)</span></div>
    <button type="button" class="schp-add" data-act="new" data-type="event" data-date="${S.sel}">+ Event for ${esc(dayLabel(S.sel))}</button></div>`;
}

// ---- what clicks and typing do ----

function step(n) {
  if (S.view === "month") S.sel = addMonths(S.sel, n);
  else if (S.view === "week") S.sel = addDays(S.sel, 7 * n);
  else S.listFrom = addDays(S.listFrom, 28 * n);
  go();
}

function wire(el) {
  if (!el) return;
  el.addEventListener("click", (e) => {
    const a = e.target.closest("[data-act]");
    if (!a || !el.contains(a) || a.disabled) return;
    const F = S.form;
    switch (a.dataset.act) {
      case "prev": step(-1); break;
      case "next": step(1); break;
      case "today": S.sel = S.today; S.listFrom = S.today; go(); break;
      case "view": {
        // The list starts at the chosen day the three views share.
        if (a.dataset.v === "list" && S.view !== "list" && isDate(S.sel)) S.listFrom = S.sel;
        S.view = a.dataset.v; savePrefs(); go();
        break;
      }
      case "team": S.team = a.dataset.t; savePrefs(); render(); break;
      case "kind": S.kinds[a.dataset.k] = !S.kinds[a.dataset.k]; savePrefs(); render(); break;
      case "retry": S.error = null; reload(); break;
      case "day": {
        const date = a.dataset.date;
        // A new form takes the day clicked; an open edit is left for the day instead, once
        // anything changed in it is let go.
        if (F && !F.id) moveNewForm(date);
        else if (F) { if (!mayDiscard()) break; S.form = null; S.ghost = null; }
        S.sel = date;
        // A live update held back while the form was open is caught up with now.
        if (!S.form && S.pending) { S.pending = false; reload(); } else go();
        // Below STACKED the day's panel sits under the calendar, often below the fold: it is
        // brought into view, or a click would seem to do nothing.
        if (!PHONE.matches && STACKED.matches) requestAnimationFrame(() =>
          document.querySelector("#view-scheduler .sch-panel")?.scrollIntoView({ block: "nearest", behavior: "smooth" }));
        break;
      }
      case "add": {
        // A new form already open just moves to the day.
        if (F && !F.id) { moveNewForm(a.dataset.date); go(); break; }
        if (F && !mayDiscard()) break;
        returnTo = keyOf(a);
        newForm("event", a.dataset.date); catchUp();
        break;
      }
      case "new": {
        if (F && !mayDiscard()) break;
        returnTo = keyOf(a);
        newForm(a.dataset.type, a.dataset.date || S.sel); catchUp();
        break;
      }
      case "slot": {
        const r = a.getBoundingClientRect();
        const px = Number(a.dataset.px), sh = Number(a.dataset.sh);
        let m = sh * 60 + Math.floor((((e.clientY - r.top) / px) * 60) / 30) * 30;
        m = Math.max(0, Math.min(m, 23 * 60 + 30));
        const time = hhmm(m), date = a.dataset.date;
        if (F && !F.id) { moveNewForm(date, time); render(); break; }
        if (F && !mayDiscard()) break;
        returnTo = null;
        newForm("event", date, time);
        if (S.pending) catchUp(); else render();
        break;
      }
      case "edit": {
        const id = Number(a.dataset.id);
        const ev = (S.data?.events || []).find((x) => x.id === id);
        if (!ev || ev.id === F?.id) break;   // already open
        if (F && !mayDiscard()) break;
        returnTo = keyOf(a);
        if (!S.pending) { editForm(ev); go(); break; }
        // A live update was held back while the last form was open: what is shown may be out
        // of date, so the entry is read again before it is opened.
        S.pending = false; S.form = null; S.ghost = null;
        reload().then(() => {
          const now = (S.data?.events || []).find((x) => x.id === id);
          if (!now) { toast("That entry was changed or deleted by someone else."); return; }
          if (!S.form) { editForm(now); go(); }
        });
        break;
      }
      case "back": case "cancel": closeForm(); break;
      case "type": if (F && !F.id) { F.type = a.dataset.type; F.error = null; render(); } break;
      case "kindset": {
        if (!F) break;
        const d = F.d;
        d.kind = a.dataset.k;
        if (d.kind === "tryout") {
          let first = d.tiers[0] || (isTierFilter() ? S.team : null);
          // An elevated scout can only make a tryout for a tier they hold; with one tier, it is that one.
          if (S.held && !S.held.tiers.some((n) => sameTier(n, first))) first = S.held.tiers.length === 1 ? S.held.tiers[0] : null;
          d.audience = "tiers"; d.tiers = first ? [first] : [];
          d.lastDay = d.firstDay; d.allDay = false;
        } else if (!F.id && d.audience === "tiers" && !d.tiers.length) d.audience = "all";
        F.error = null;
        render();
        break;
      }
      case "for": {
        if (!F) break;
        const d = F.d, t = a.dataset.t;
        if (d.kind === "tryout") { d.audience = "tiers"; d.tiers = [t]; }
        else if (t === "all") { d.audience = "all"; d.tiers = []; }
        else if (t === "staff") { d.audience = "staff"; d.tiers = []; }
        else {
          const base = d.audience === "tiers" ? d.tiers : [];
          d.tiers = base.some((x) => sameTier(x, t)) ? base.filter((x) => !sameTier(x, t)) : [...base, t];
          d.audience = d.tiers.length ? "tiers" : "all";
        }
        render();
        break;
      }
      case "wd": {
        if (!F) break;
        const n = Number(a.dataset.n), w = F.d.weekdays;
        F.d.weekdays = w.includes(n) ? w.filter((x) => x !== n) : [...w, n];
        render();
        break;
      }
      case "allday": if (F) { F.d.allDay = a.checked; render(); } break;
      case "save": save(); break;
      case "delete": del(e.detail === 0); break;   // no clicks counted: Enter or Space
      case "dup": dup(); break;
      case "open-tryout": openTryout(Number(a.dataset.sid)); break;
      default: break;
    }
  });

  el.addEventListener("input", (e) => {
    const f = e.target.dataset?.f;
    if (!f || !S.form) return;
    S.form.d[f] = e.target.value;
    if (f === "start" || f === "end") updateWarn();
  });

  el.addEventListener("change", (e) => {
    const f = e.target.dataset?.f;
    if (!f || !S.form) return;
    S.form.d[f] = e.target.value;
    if (f === "firstDay" || f === "lastDay") {
      // A date box says "changed" while its year is still being typed (0002, 0020, …): the
      // form is only drawn again once the date is a real one, so typing is not interrupted.
      if (!isDate(e.target.value) || Number(e.target.value.slice(0, 4)) < 2000) return;
      const d = S.form.d;
      if (f === "firstDay" && isDate(d.firstDay)) { setFormDate(d.firstDay); S.sel = d.firstDay; S.ghost = null; listFollow(); }
      if (isDate(d.lastDay) && isDate(d.firstDay) && d.lastDay < d.firstDay) d.lastDay = d.firstDay;
      go();
    } else if (f === "team") render();
    else updateWarn();
  });

  el.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && S.form) { closeForm(); return; }
    // Entries, days and day headers are not buttons, but act like them: Enter or Space does
    // what a click does.
    if (e.key !== "Enter" && e.key !== " ") return;
    const a = e.target;
    if (!a?.matches?.('[role="button"][data-act]') || !el.contains(a)) return;
    e.preventDefault();
    a.click();
  });
}

// ---- looks ----

function CSS() {
  return `
#view-scheduler { padding: 22px 28px 40px; }
#view-scheduler .sch-wrap { display:flex; flex-direction:column; gap:12px; }
#view-scheduler .sch-row { display:flex; align-items:center; gap:8px; flex-wrap:wrap; }
#view-scheduler .sch-sp { flex:1; }
#view-scheduler .sch-ttl { font:700 1.25rem/1.1 var(--font); letter-spacing:-.04em; color:var(--text); min-width:160px; text-align:center; margin:0 6px; }
#view-scheduler .sch-ttl.sm { font-size:1.05rem; min-width:0; text-align:left; margin:0; }
#view-scheduler .hint { font-size:.76rem; color:var(--faint); margin:0; }
#view-scheduler .hint.wk { font-size:.8rem; color:var(--dim); }
#view-scheduler .hint.error { color:var(--crit); font-size:.8rem; }
#view-scheduler .tc { color:var(--tc); }
#view-scheduler button { font-family:inherit; }
#view-scheduler .sch-nb { display:inline-flex; align-items:center; justify-content:center; height:30px; min-width:30px; padding:0 10px; font-size:.76rem; font-weight:550; border-radius:8px; border:1px solid var(--line-strong); background:rgba(var(--tint), .04); color:var(--text-2); cursor:pointer; white-space:nowrap; transition:.15s ease; }
#view-scheduler .sch-nb[aria-label] { padding:0; font-size:1rem; color:var(--dim); }
#view-scheduler .sch-nb:hover:not(:disabled) { color:var(--text); border-color:rgba(var(--tint), .16); background:rgba(var(--tint), .08); }
#view-scheduler .sch-seg { display:inline-flex; gap:4px; padding:3px; border-radius:9px; background:rgba(0,0,0,.2); margin-left:6px; }
#view-scheduler .sch-seg.sm { margin-left:0; }
#view-scheduler .sch-seg button { font-size:.75rem; padding:6px 10px; border-radius:7px; background:transparent; border:0; color:var(--faint); cursor:pointer; white-space:nowrap; transition:.15s ease; }
#view-scheduler .sch-seg button:hover:not(:disabled) { color:var(--dim); background:transparent; }
#view-scheduler .sch-seg button.on, #view-scheduler .sch-seg button.on:hover:not(:disabled) { background:var(--seg-on); color:var(--seg-on-tx); box-shadow:inset 0 0 0 1px rgba(var(--tint), .05); }
#view-scheduler .sch-vr { width:1px; height:18px; background:var(--line-strong); margin:0 4px; }
#view-scheduler .sch-tp { display:inline-flex; align-items:center; height:28px; font-size:.74rem; font-weight:500; padding:0 11px; border-radius:99px; border:1px solid var(--line); background:rgba(var(--tint), .03); color:color-mix(in srgb, var(--tc, var(--dim)) 55%, var(--faint)); white-space:nowrap; cursor:pointer; transition:.15s ease; }
#view-scheduler .sch-tp:hover:not(:disabled) { background:rgba(var(--tint), .03); border-color:color-mix(in srgb, var(--tc, var(--dim)) 50%, transparent); color:color-mix(in srgb, var(--tc, var(--dim)) 75%, var(--dim)); }
#view-scheduler .sch-tp.on, #view-scheduler .sch-tp.on:hover:not(:disabled) { color:var(--tc); border-color:color-mix(in srgb, var(--tc) 45%, transparent); background:color-mix(in srgb, var(--tc) 12%, transparent); }
#view-scheduler .sch-tp.all { color:var(--dim); }
#view-scheduler .sch-tp.all:hover:not(:disabled) { color:var(--text-2); border-color:var(--line-strong); }
#view-scheduler .sch-tp.all.on, #view-scheduler .sch-tp.all.on:hover:not(:disabled) { color:var(--accent-soft); border-color:var(--accent-ln); background:var(--accent-bg); }
#view-scheduler .sch-tp:disabled { cursor:default; opacity:.5; }
#view-scheduler .sch-tp.on:disabled { opacity:.9; }
#view-scheduler .sch-kp { height:28px; font-size:.74rem; font-weight:500; padding:0 11px; border-radius:99px; background:color-mix(in srgb, var(--k) 11%, transparent); border:1px solid color-mix(in srgb, var(--k) 40%, transparent); color:var(--k); white-space:nowrap; display:inline-flex; align-items:center; gap:6px; cursor:pointer; transition:.15s ease; }
#view-scheduler .sch-kp:hover:not(:disabled) { background:color-mix(in srgb, var(--k) 16%, transparent); border-color:color-mix(in srgb, var(--k) 55%, transparent); color:var(--k); }
#view-scheduler .sch-kp i { width:7px; height:7px; border-radius:50%; background:var(--k); }
#view-scheduler .sch-kp .n { font-size:.68rem; color:color-mix(in srgb, var(--k) 70%, var(--dim)); font-variant-numeric:tabular-nums; }
#view-scheduler .sch-kp.off, #view-scheduler .sch-kp.off:hover:not(:disabled) { opacity:.45; background:rgba(var(--tint), .03); border-color:var(--line); color:var(--dim); }
#view-scheduler .sch-kp.off i { background:none; box-shadow:inset 0 0 0 1px var(--k); }
#view-scheduler .sch-kp.off .n { color:var(--faint); }
#view-scheduler .k-md { --k:var(--accent-2-soft); --kb:color-mix(in srgb, var(--accent-2-soft) 14%, var(--surface)); --kl:color-mix(in srgb, var(--accent-2-soft) 40%, transparent); }
#view-scheduler .k-scrim { --k:var(--ok); --kb:color-mix(in srgb, var(--ok) 14%, var(--surface)); --kl:color-mix(in srgb, var(--ok) 40%, transparent); }
#view-scheduler .k-tryout { --k:var(--warn); --kb:color-mix(in srgb, var(--warn) 14%, var(--surface)); --kl:color-mix(in srgb, var(--warn) 40%, transparent); }
#view-scheduler .k-combine { --k:var(--purple); --kb:color-mix(in srgb, var(--purple) 14%, var(--surface)); --kl:color-mix(in srgb, var(--purple) 40%, transparent); }
#view-scheduler .k-other { --k:var(--dim); --kb:color-mix(in srgb, var(--dim) 10%, var(--surface)); --kl:color-mix(in srgb, var(--dim) 30%, transparent); }
#view-scheduler .sch-err { display:flex; align-items:center; gap:12px; background:var(--crit-bg); border:1px solid var(--crit-ln); color:var(--crit); font-size:.8rem; border-radius:10px; padding:9px 12px; }
#view-scheduler .sch-err span { flex:1; }
#view-scheduler [role="button"][data-act]:focus-visible { outline:2px solid var(--accent); outline-offset:-2px; }
#view-scheduler .sch-split { display:grid; grid-template-columns:minmax(0, 1fr) 300px; gap:16px; align-items:start; }
#view-scheduler .sch-panel { position:sticky; top:0; }
/* With the sidebar beside it, a 300px day panel would crush the week and month columns to slivers on tablets and small laptops, so there it moves under the calendar. */
@media (max-width:1180px) { #view-scheduler .sch-split { grid-template-columns:minmax(0, 1fr); } #view-scheduler .sch-panel { position:static; } }

/* month */
#view-scheduler .sch-mg { display:grid; grid-template-columns:repeat(7, minmax(0, 1fr)); border:1px solid var(--line); border-radius:var(--radius); overflow:hidden; background:linear-gradient(150deg, rgba(var(--tint), .017), transparent 48%), var(--surface); box-shadow:var(--shadow); }
#view-scheduler .sch-mg .wd { background:none; border-bottom:1px solid var(--line); border-right:1px solid var(--line-soft); padding:9px 8px; font-size:.62rem; font-weight:700; letter-spacing:.08em; color:var(--faint); }
#view-scheduler .sch-mg .wd:nth-child(7n) { border-right:0; }
#view-scheduler .sch-mg .c { min-height:104px; padding:6px; border-right:1px solid var(--line-soft); border-bottom:1px solid var(--line-soft); display:flex; flex-direction:column; gap:3px; cursor:pointer; overflow:visible; min-width:0; transition:background-color .12s ease; }
#view-scheduler .sch-mg .c:nth-child(7n) { border-right:0; }
#view-scheduler .sch-mg .c:hover { background:rgba(var(--tint), .02); }
#view-scheduler .sch-mg .dn { font-size:.74rem; color:var(--dim); display:flex; align-items:center; justify-content:space-between; height:22px; font-variant-numeric:tabular-nums; }
#view-scheduler .sch-mg .dn b { font-weight:500; min-width:22px; height:22px; display:grid; place-items:center; border-radius:50%; }
#view-scheduler .sch-mg .today .dn b { background:var(--accent); color:var(--accent-ink); font-weight:700; box-shadow:var(--glow); }
#view-scheduler .sch-mg .out .dn { color:var(--faint); }
#view-scheduler .sch-mg .out .e, #view-scheduler .sch-mg .out .md, #view-scheduler .sch-mg .out .cmb { opacity:.45; }
#view-scheduler .sch-mg .sel, #view-scheduler .sch-mg .sel:hover { background:rgba(67,214,231,.04); box-shadow:inset 0 0 0 1px var(--accent); }
#view-scheduler .sch-mg .plus { font-size:.9rem; line-height:1; color:var(--faint); border:0; border-radius:6px; padding:2px 5px; background:none; opacity:0; cursor:pointer; transition:opacity .12s ease, color .12s ease; }
#view-scheduler .sch-mg .c:hover .plus, #view-scheduler .sch-mg .plus:focus-visible { opacity:1; }
#view-scheduler .sch-mg .plus:hover { color:var(--accent-soft); background:none; border-color:transparent; }
#view-scheduler .sch-mg .more { font-size:.66rem; color:var(--faint); }
#view-scheduler .e { display:block; font-size:.68rem; line-height:1.4; padding:2px 6px 2px 14px; position:relative; border-radius:5px; background:transparent; color:var(--dim); white-space:nowrap; overflow:hidden; text-overflow:ellipsis; cursor:pointer; flex-shrink:0; transition:background-color .12s ease; }
#view-scheduler .e::before { content:""; position:absolute; left:4px; top:50%; width:6px; height:6px; margin-top:-3px; border-radius:50%; background:var(--k); }
#view-scheduler .e:hover { background:color-mix(in srgb, var(--k) 10%, transparent); color:var(--text-2); }
#view-scheduler .e b { font-weight:600; color:var(--text-2); font-variant-numeric:tabular-nums; }
#view-scheduler .md { white-space:nowrap; overflow:hidden; display:flex; align-items:center; gap:5px; height:22px; padding:0 7px; border-radius:6px; background:var(--info-bg); border:1px solid var(--info-ln); color:var(--info-tx); font-size:.68rem; font-weight:650; cursor:pointer; flex-shrink:0; }
#view-scheduler .md .sp { flex:1; }
#view-scheduler .dt { width:6px; height:6px; border-radius:50%; background:var(--tc); flex-shrink:0; }
#view-scheduler .cmb { display:block; position:relative; margin:0 -6px; height:22px; background:var(--kb); border-top:1px solid var(--kl); border-bottom:1px solid var(--kl); font-size:.68rem; font-weight:600; line-height:20px; color:var(--k); padding:0 7px; white-space:nowrap; cursor:pointer; flex-shrink:0; }
#view-scheduler .cmb.start { margin-left:0; border-left:1px solid var(--kl); border-radius:6px 0 0 6px; }
#view-scheduler .cmb.end { margin-right:0; border-right:1px solid var(--kl); border-radius:0 6px 6px 0; }
#view-scheduler .cmb.start.end { border-radius:6px; }
#view-scheduler .cmb.gap { visibility:hidden; }
#view-scheduler .cmb span { position:relative; z-index:2; }

/* week */
#view-scheduler .sch-tg { border:1px solid var(--line); border-radius:var(--radius); overflow:hidden; background:linear-gradient(150deg, rgba(var(--tint), .017), transparent 48%), var(--surface); box-shadow:var(--shadow); }
#view-scheduler .sch-tg .hd, #view-scheduler .sch-tg .ad, #view-scheduler .sch-tg .bd { display:grid; grid-template-columns:56px repeat(7, minmax(0, 1fr)); }
#view-scheduler .sch-tg .hd > div { background:none; border-bottom:1px solid var(--line); border-left:1px solid var(--line-soft); padding:10px 8px 8px; text-align:center; cursor:pointer; transition:background-color .12s ease; }
#view-scheduler .sch-tg .hd > div:first-child { cursor:default; border-left:0; }
#view-scheduler .sch-tg .hd small { display:block; font-size:.62rem; font-weight:700; letter-spacing:.08em; color:var(--dim); }
#view-scheduler .sch-tg .hd b { font:650 1.05rem/1.2 var(--font); letter-spacing:-.03em; color:var(--text-2); font-variant-numeric:tabular-nums; }
#view-scheduler .sch-tg .hd .sel { background:rgba(67,214,231,.07); }
#view-scheduler .sch-tg .hd .tdy b { color:var(--accent-soft); }
#view-scheduler .sch-tg .hd .tdy { box-shadow:inset 0 -2px 0 var(--accent); }
#view-scheduler .sch-tg .ad > div { border-bottom:1px solid var(--line); border-left:1px solid var(--line-soft); padding:6px; min-height:40px; display:flex; flex-direction:column; gap:4px; min-width:0; }
#view-scheduler .sch-tg .ad > div:first-child { white-space:nowrap; border-left:0; padding-left:0; font-size:.62rem; font-weight:700; letter-spacing:.08em; color:var(--faint); align-items:flex-end; justify-content:center; padding-right:8px; }
#view-scheduler .sch-tg .ad > div.sel { background:rgba(67,214,231,.05); }
#view-scheduler .sch-tg .hd .past small, #view-scheduler .sch-tg .hd .past b, #view-scheduler .sch-tg .ad .past { color:var(--faint); }
#view-scheduler .sch-tg .ad .past { opacity:.55; }
#view-scheduler .sch-tg .bd { position:relative; }
#view-scheduler .sch-tg .col { position:relative; border-left:1px solid var(--line-soft); background:repeating-linear-gradient(var(--line-soft) 0 1px, transparent 1px ${HOUR}px); cursor:pointer; transition:background-color .12s ease; }
#view-scheduler .sch-tg .col:last-child { border-right:0; }
#view-scheduler .sch-tg .col:hover { background-color:rgba(var(--tint), .015); }
#view-scheduler .sch-tg .col.sel, #view-scheduler .sch-tg .col.sel:hover { background-color:rgba(67,214,231,.035); }
#view-scheduler .sch-tg .col.past .blk { opacity:.5; }
#view-scheduler .sch-tg .gut { position:relative; }
#view-scheduler .sch-tg .gut span { position:absolute; right:8px; font-size:.66rem; color:var(--faint); transform:translateY(-50%); white-space:nowrap; font-variant-numeric:tabular-nums; }
#view-scheduler .sch-tg .gut span.first { transform:none; }
#view-scheduler .blk { position:absolute; left:3px; right:3px; border-radius:7px; padding:5px 7px; background:var(--kb); border:1px solid var(--kl); font-size:.7rem; line-height:1.3; overflow:hidden; color:var(--text-2); cursor:pointer; z-index:2; transition:filter .12s ease, border-color .12s ease; }
#view-scheduler .blk small { display:block; font-size:.66rem; font-weight:650; color:var(--k); white-space:nowrap; overflow:hidden; text-overflow:ellipsis; font-variant-numeric:tabular-nums; }
#view-scheduler .blk .for { font-size:.66rem; color:color-mix(in srgb, var(--k) 60%, var(--dim)); }
#view-scheduler .blk.is-scrim { border-bottom-style:dotted; border-bottom-color:var(--k); border-radius:7px 7px 0 0; }
#view-scheduler .blk .sl { display:flex; min-width:0; white-space:nowrap; }
#view-scheduler .blk .sl .op { min-width:0; overflow:hidden; text-overflow:ellipsis; }
#view-scheduler .blk .sl .tr { flex:none; }
#view-scheduler .blk:hover { filter:brightness(1.15); border-color:color-mix(in srgb, var(--k) 60%, transparent); }
#view-scheduler .ghost { position:absolute; left:3px; right:3px; height:24px; border:1px dashed var(--accent-ln); background:transparent; border-radius:7px; font-size:.66rem; font-weight:600; color:var(--accent-soft); padding:4px 7px; pointer-events:none; z-index:1; }
#view-scheduler .nowall { position:absolute; left:56px; right:0; height:0; border-top:1px dashed rgba(237,157,157,.35); z-index:1; pointer-events:none; }
#view-scheduler .nowday { position:absolute; left:0; right:0; height:2px; margin-top:-1px; background:var(--crit-strong); box-shadow:0 0 8px rgba(224,112,90,.6); z-index:3; pointer-events:none; }
#view-scheduler .nowg, #view-scheduler .sch-tg .gut span.nowg, #view-scheduler .schp-ptg .g span.nowg { position:absolute; right:4px; transform:translateY(-50%); font-size:.62rem; font-weight:700; color:#1a0709; background:var(--crit-strong); border-radius:99px; padding:0 6px; z-index:3; line-height:16px; font-variant-numeric:tabular-nums; }

/* list */
#view-scheduler .sch-list { display:flex; flex-direction:column; gap:10px; }
#view-scheduler .sch-lday { display:grid; grid-template-columns:56px minmax(0, 1fr); gap:12px; background:none; border:0; border-radius:0; padding:0; align-items:start; }
#view-scheduler .sch-lday.sel .sch-ldate { border-color:var(--accent-ln); background:var(--accent-bg); }
#view-scheduler .sch-lday.past { opacity:.55; }
#view-scheduler .sch-ldate { display:grid; justify-items:center; gap:0; padding:6px 0; border:1px solid var(--line); border-radius:10px; background:rgba(var(--tint), .02); color:var(--faint); cursor:pointer; text-align:center; transition:.15s ease; }
#view-scheduler .sch-ldate:hover:not(:disabled) { border-color:var(--line-strong); background:var(--hover); color:var(--dim); }
#view-scheduler .sch-ldate small { font-size:.62rem; font-weight:700; color:inherit; text-transform:uppercase; letter-spacing:.06em; }
#view-scheduler .sch-ldate b { font:700 1.2rem/1.15 var(--font); letter-spacing:-.04em; color:var(--text); font-variant-numeric:tabular-nums; }
#view-scheduler .sch-lday.tdy .sch-ldate b { color:var(--accent-soft); }
#view-scheduler .sch-litems { display:flex; flex-direction:column; gap:8px; min-width:0; }
#view-scheduler .sch-fold { font-size:.74rem; color:var(--faint); padding:8px 12px; border:1px dashed var(--line); border-radius:10px; margin-left:0; }

/* panel: the chosen day, and the form */
#view-scheduler .sch-card { background:linear-gradient(150deg, rgba(var(--tint), .017), transparent 48%), var(--surface); border:1px solid var(--line); border-radius:var(--radius); box-shadow:var(--shadow); padding:16px 18px 18px; display:flex; flex-direction:column; gap:10px; }
#view-scheduler .sch-btns { display:flex; gap:6px; flex-wrap:wrap; }
#view-scheduler .sch-btn { display:inline-flex; align-items:center; justify-content:center; gap:6px; height:30px; font-size:.76rem; font-weight:550; padding:0 10px; border-radius:8px; background:rgba(var(--tint), .04); border:1px solid var(--line-strong); color:var(--text-2); cursor:pointer; white-space:nowrap; transition:.15s ease; }
#view-scheduler .sch-btn:hover:not(:disabled) { color:var(--text); background:rgba(var(--tint), .08); border-color:rgba(var(--tint), .16); }
#view-scheduler .sch-btn.go { background:var(--accent-bg); border-color:var(--accent-ln); color:var(--accent-soft); }
#view-scheduler .sch-btn.go:hover:not(:disabled) { background:rgba(67,214,231,.2); border-color:var(--accent-ln); color:var(--accent-soft); }
#view-scheduler .sch-btn.bad { color:var(--crit); border-color:var(--crit-ln); background:var(--crit-bg); }
#view-scheduler .sch-btn.bad:hover:not(:disabled) { color:#ffb9b9; background:rgba(237,157,157,.2); border-color:var(--crit-ln); }
#view-scheduler .sch-btn:disabled { opacity:.4; cursor:default; }
#view-scheduler .sch-ent { background:rgba(var(--tint), .02); border:1px solid var(--line); border-radius:12px; padding:12px 13px; box-shadow:none; display:flex; flex-direction:column; gap:6px; cursor:pointer; min-width:0; color:var(--text-2); transition:.15s ease; }
#view-scheduler .sch-ent.nohit { cursor:default; }
#view-scheduler .sch-ent:not(.nohit):hover { border-color:var(--line-strong); background:var(--hover); }
#view-scheduler .sch-ent .r1 { display:flex; gap:6px; align-items:center; flex-wrap:wrap; }
#view-scheduler .sch-ent .r1 b { font-size:.74rem; font-weight:600; color:var(--dim); font-variant-numeric:tabular-nums; }
#view-scheduler .sch-ent.k-md .r1 b { font-size:.9rem; font-weight:650; color:var(--text); letter-spacing:-.02em; }
#view-scheduler .sch-ent .tt { font-size:.9rem; font-weight:650; letter-spacing:-.02em; color:var(--text); overflow-wrap:anywhere; }
#view-scheduler .sch-ent .nt { font-size:.74rem; color:var(--faint); white-space:pre-wrap; overflow-wrap:anywhere; }
#view-scheduler .sch-ent .hint { font-size:.72rem; color:var(--faint); }
#view-scheduler .kt { display:inline-flex; align-items:center; height:20px; font-size:.64rem; font-weight:650; letter-spacing:.02em; padding:0 7px; border-radius:6px; background:color-mix(in srgb, var(--k) 11%, transparent); color:var(--k); border:1px solid color-mix(in srgb, var(--k) 40%, transparent); line-height:1; }
#view-scheduler .from { display:inline-flex; align-items:center; height:18px; font-size:.62rem; font-weight:700; letter-spacing:.06em; text-transform:uppercase; color:var(--warn); background:var(--warn-bg); border:0; border-radius:4px; padding:0 6px; }
#view-scheduler .sch-fx { display:grid; grid-template-columns:auto 1fr auto; gap:0 10px; font-size:.76rem; margin-top:2px; }
#view-scheduler .sch-fx > span { padding:4px 0; border-bottom:1px solid var(--line-soft); color:var(--text-2); }
#view-scheduler .sch-fx span .tc { font-weight:650; }
#view-scheduler .sch-fx .op { color:var(--dim); }
#view-scheduler .sch-back, #view-scheduler .sch-link { background:none; border:0; padding:0; color:var(--accent); font-size:.76rem; cursor:pointer; align-self:flex-start; }
#view-scheduler .sch-back:hover:not(:disabled), #view-scheduler .sch-link:hover:not(:disabled) { background:none; border-color:transparent; color:var(--accent-soft); text-decoration:underline; text-underline-offset:2px; }
#view-scheduler .sch-fhead { display:flex; justify-content:space-between; align-items:center; gap:8px; }
#view-scheduler .fld { display:flex; flex-direction:column; gap:5px; min-width:0; }
#view-scheduler .fld > span { font-size:.76rem; font-weight:600; letter-spacing:0; text-transform:none; color:var(--dim); }
#view-scheduler .sch-form input[type=text], #view-scheduler .sch-form input[type=date], #view-scheduler .sch-form input[type=time],
#view-scheduler .sch-form select, #view-scheduler .sch-form textarea { width:100%; box-sizing:border-box; min-height:36px; background:var(--field); border:1px solid var(--line-strong); border-radius:10px; padding:7px 11px; font:inherit; font-size:.84rem; color:var(--text-2); color-scheme:inherit; transition:border-color .15s ease; }
#view-scheduler .sch-form input:hover:not(:disabled), #view-scheduler .sch-form select:hover, #view-scheduler .sch-form textarea:hover { border-color:rgba(var(--tint), .16); }
#view-scheduler .sch-form input:focus, #view-scheduler .sch-form select:focus, #view-scheduler .sch-form textarea:focus { border-color:var(--accent-ln); box-shadow:0 0 0 3px rgba(67,214,231,.12); outline:0; }
#view-scheduler .sch-form input:disabled { opacity:.4; }
#view-scheduler .sch-form textarea { resize:vertical; min-height:56px; line-height:1.45; }
#view-scheduler .sch-form option { color:var(--text); background:var(--surface); }
#view-scheduler .two { display:grid; grid-template-columns:1fr 1fr; gap:8px; }
#view-scheduler .sch-chips { display:flex; gap:5px; flex-wrap:wrap; }
#view-scheduler .chip { display:inline-flex; align-items:center; height:28px; font-size:.74rem; font-weight:500; padding:0 11px; border-radius:99px; border:1px solid var(--line); color:var(--dim); background:rgba(var(--tint), .03); cursor:pointer; white-space:nowrap; transition:.15s ease; }
#view-scheduler .chip:hover:not(:disabled) { color:var(--text-2); border-color:var(--line-strong); background:rgba(var(--tint), .03); }
#view-scheduler .chip.wd { height:26px; padding:0 8px; font-size:.7rem; }
#view-scheduler .chip.on, #view-scheduler .chip.on:hover:not(:disabled) { background:color-mix(in srgb, var(--k, var(--accent)) 12%, transparent); color:var(--k, var(--accent-soft)); border-color:color-mix(in srgb, var(--k, var(--accent)) 45%, transparent); }
/* Other's colour is the same grey as an unpicked chip's text, so picked it takes the main text
   colour and a firmer fill and edge to read as picked. */
#view-scheduler .chip.k-other.on, #view-scheduler .chip.k-other.on:hover:not(:disabled) { color:var(--text-2); background:color-mix(in srgb, var(--dim) 18%, transparent); border-color:color-mix(in srgb, var(--dim) 70%, transparent); }
#view-scheduler .chip:disabled { cursor:default; opacity:.4; }
#view-scheduler .chip.on:disabled { opacity:.9; }
#view-scheduler .tick, #view-scheduler .disc { display:flex; align-items:center; gap:9px; font-size:.84rem; color:var(--text-2); cursor:pointer; margin:0; }
#view-scheduler .disc { color:var(--faint); opacity:.7; cursor:default; }
#view-scheduler .tick input, #view-scheduler .disc input { appearance:none; width:17px; height:17px; margin:0; flex:none; border:1px solid var(--line-strong); border-radius:5px; background:var(--field); display:grid; place-items:center; cursor:pointer; }
#view-scheduler .tick input::after, #view-scheduler .disc input::after { content:""; width:9px; height:9px; border-radius:2px; background:var(--accent); box-shadow:var(--glow); transform:scale(0); transition:transform .12s; }
#view-scheduler .tick input:checked, #view-scheduler .disc input:checked { border-color:var(--accent-ln); background:var(--accent-bg); }
#view-scheduler .tick input:checked::after, #view-scheduler .disc input:checked::after { transform:scale(1); }
#view-scheduler .disc input:disabled { opacity:.4; cursor:default; }
#view-scheduler .warn { background:var(--warn-bg); border:1px solid var(--warn-ln); color:var(--warn); font-size:.76rem; border-radius:9px; padding:8px 11px; }
#view-scheduler .sch-warns { display:flex; flex-direction:column; gap:4px; }
#view-scheduler .sch-warns:empty { display:none; }
#view-scheduler .also { font-size:.74rem; color:var(--faint); background:var(--inset); border:1px solid var(--line); border-radius:9px; padding:8px 10px; line-height:1.45; }
#view-scheduler .byline { font-size:.72rem; color:var(--faint); }
#view-scheduler .foot { display:flex; gap:6px; justify-content:flex-end; align-items:center; border-top:1px solid var(--line); padding-top:12px; flex-wrap:wrap; }
#view-scheduler .foot .bad { margin-right:auto; }

/* phone */
#view-scheduler[data-phone] { padding:0 0 calc(84px + env(safe-area-inset-bottom)); }
#view-scheduler[data-phone] .schp-pin { position:sticky; top:0; z-index:5; background:rgba(var(--ground), .9); backdrop-filter:blur(14px); padding:9px 12px; display:flex; flex-direction:column; gap:8px; border-bottom:1px solid var(--line); }
#view-scheduler[data-phone] .schp-nav { display:flex; align-items:center; gap:8px; }
#view-scheduler[data-phone] .schp-nav b { flex:1; text-align:center; font:700 1rem/1.2 var(--font); letter-spacing:-.03em; }
#view-scheduler[data-phone] .sch-nb { font-size:.84rem; height:34px; padding:0 11px; border-radius:9px; }
#view-scheduler[data-phone] .schp-seg { display:grid; grid-template-columns:1fr 1fr 1fr; gap:4px; padding:3px; border:0; border-radius:9px; background:rgba(0,0,0,.2); overflow:hidden; }
#view-scheduler[data-phone] .schp-seg button { padding:8px 2px; background:none; border:0; border-radius:7px; color:var(--faint); font-size:.84rem; cursor:pointer; }
#view-scheduler[data-phone] .schp-seg button.on { background:var(--seg-on); color:var(--seg-on-tx); box-shadow:inset 0 0 0 1px rgba(var(--tint), .05); }
#view-scheduler[data-phone] .schp-fl { display:flex; gap:6px; overflow-x:auto; scrollbar-width:none; }
#view-scheduler[data-phone] .schp-fl .sch-tp { font-size:.78rem; height:30px; padding:0 11px; border-radius:99px; }
#view-scheduler[data-phone] .schp-body { padding:10px 12px 12px; display:flex; flex-direction:column; gap:8px; }
#view-scheduler[data-phone] .sch-err { font-size:.84rem; }
#view-scheduler[data-phone] .schp-lbl { font-size:.66rem; font-weight:700; letter-spacing:.08em; text-transform:uppercase; color:var(--faint); margin-top:4px; }
#view-scheduler[data-phone] .schp-cg { display:grid; grid-template-columns:repeat(7, minmax(0, 1fr)); gap:2px; text-align:center; }
#view-scheduler[data-phone] .schp-cg .w { font-size:.64rem; font-weight:700; color:var(--faint); padding-bottom:2px; }
#view-scheduler[data-phone] .schp-cg .d { height:44px; border-radius:8px; position:relative; font-size:.84rem; padding:4px 0 0; color:var(--text); border:1px solid transparent; background:none; cursor:pointer; font-variant-numeric:tabular-nums; }
#view-scheduler[data-phone] .schp-cg .d b { font-weight:500; display:inline-grid; place-items:center; width:22px; height:22px; border-radius:50%; }
#view-scheduler[data-phone] .schp-cg .d.o { color:var(--faint); }
#view-scheduler[data-phone] .schp-cg .d.sel { background:var(--accent-bg); border-color:var(--accent-ln); }
#view-scheduler[data-phone] .schp-cg .d.tdy b { background:var(--accent); color:var(--accent-ink); font-weight:700; box-shadow:var(--glow); }
#view-scheduler[data-phone] .schp-cg .d.mdb::after { content:""; position:absolute; left:4px; right:4px; bottom:3px; height:3px; border-radius:2px; background:var(--info-ln); }
#view-scheduler[data-phone] .dd { display:flex; justify-content:center; gap:2px; height:5px; }
#view-scheduler[data-phone] .schp-cg .dd { position:absolute; left:0; right:0; bottom:9px; }
#view-scheduler[data-phone] .dd i { width:5px; height:5px; border-radius:50%; background:var(--k); }
#view-scheduler[data-phone] .schp-ws { display:grid; grid-template-columns:repeat(7, minmax(0, 1fr)); gap:3px; text-align:center; }
#view-scheduler[data-phone] .schp-ws button { border-radius:8px; padding:4px 0 5px; display:flex; flex-direction:column; align-items:center; gap:1px; background:none; border:0; color:var(--text); cursor:pointer; }
#view-scheduler[data-phone] .schp-ws small { font-size:.64rem; font-weight:700; color:var(--faint); text-transform:uppercase; letter-spacing:.06em; }
#view-scheduler[data-phone] .schp-ws b { font-weight:600; font-size:1rem; font-variant-numeric:tabular-nums; letter-spacing:-.03em; }
#view-scheduler[data-phone] .schp-ws .on { background:var(--accent-bg); color:var(--accent-soft); box-shadow:inset 0 0 0 1px var(--accent-ln); }
#view-scheduler[data-phone] .schp-ws .tdyp b { color:var(--accent-soft); }
#view-scheduler[data-phone] .schp-ws .pst { opacity:.45; }
#view-scheduler[data-phone] .schp-ptg { display:grid; grid-template-columns:44px 1fr; position:relative; }
#view-scheduler[data-phone] .schp-ptg .g { position:relative; }
#view-scheduler[data-phone] .schp-ptg .g span { position:absolute; right:8px; font-size:.66rem; color:var(--faint); transform:translateY(-50%); white-space:nowrap; font-variant-numeric:tabular-nums; }
#view-scheduler[data-phone] .schp-ptg .g span.first { transform:none; }
#view-scheduler[data-phone] .schp-ptg .g span.nowg { right:4px; color:#1a0709; font-size:.62rem; transform:translateY(-50%); }
#view-scheduler[data-phone] .schp-ptg .c { position:relative; background:repeating-linear-gradient(var(--line-soft) 0 1px, transparent 1px ${PHOUR}px); }
#view-scheduler[data-phone] .schp-ptg .c.past .blk { opacity:.5; }
#view-scheduler[data-phone] .blk { font-size:.8rem; }
#view-scheduler[data-phone] .blk small { font-size:.74rem; }
/* The phone's larger text leaves a 36px scrim block a pixel short for its two lines, which
   pressed the opponent onto the dotted edge; a smaller top padding gives it room. */
#view-scheduler[data-phone] .blk.is-scrim { padding-top:3px; padding-bottom:2px; }
#view-scheduler[data-phone] .sch-ent .tt { font-size:.95rem; }
#view-scheduler[data-phone] .sch-lday { grid-template-columns:46px minmax(0, 1fr); padding:0; }
#view-scheduler[data-phone] .sch-fold { margin-left:0; }
#view-scheduler[data-phone] .schp-add { position:fixed; left:12px; right:12px; bottom:calc(12px + env(safe-area-inset-bottom)); z-index:20; padding:13px 0; border-radius:12px; border:1px solid transparent; background:linear-gradient(135deg, var(--accent-soft), var(--accent)); color:var(--accent-ink); font-size:.95rem; font-weight:650; cursor:pointer; box-shadow:0 0 20px rgba(67,214,231,.25), var(--shadow-pop); }
#view-scheduler[data-phone] .schp-formwrap { padding:10px 12px; }
#view-scheduler[data-phone] .sch-form input[type=text], #view-scheduler[data-phone] .sch-form input[type=date], #view-scheduler[data-phone] .sch-form input[type=time],
#view-scheduler[data-phone] .sch-form select, #view-scheduler[data-phone] .sch-form textarea { font-size:16px; padding:8px 10px; }
#view-scheduler[data-phone] .sch-btn { font-size:.88rem; height:36px; padding:0 13px; border-radius:10px; }
/* Delete, Duplicate, Cancel and Save on one row at 360 wide: Save used to drop to a row of its own. */
#view-scheduler[data-phone] .foot .sch-btn { padding:0 9px; }
#view-scheduler[data-phone] .sch-back { font-size:.88rem; }

/* the message at the bottom, with Undo */
.sch-toast { position:fixed; left:50%; bottom:24px; transform:translateX(-50%); z-index:60; background:rgba(23,26,30,.97); border:1px solid var(--line-strong); color:var(--text-2); border-radius:12px; padding:11px 14px; font:.8rem/1.4 var(--font); letter-spacing:-.01em; display:flex; gap:14px; align-items:center; box-shadow:var(--shadow-pop); }
.sch-toast button { background:none; border:0; color:var(--accent); font:inherit; font-weight:650; cursor:pointer; padding:0; }
.sch-toast button:hover:not(:disabled) { background:none; border-color:transparent; color:var(--accent-soft); text-decoration:underline; text-underline-offset:2px; }
@media (max-width:760px) { .sch-toast { bottom:calc(80px + env(safe-area-inset-bottom)); max-width:calc(100% - 24px); } }
@media (prefers-reduced-motion:no-preference) { #view-scheduler .blk, #view-scheduler .e { transition:filter .12s; } }

/* the light theme: the dark wells behind the segmented rows, the pale pink hover ink, the
   brightening hover, dark ink on the red "now" label and the near-black toast would all read
   wrong on a white page, so they get light values here */
:root[data-theme="light"] #view-scheduler .sch-seg, :root[data-theme="light"] #view-scheduler[data-phone] .schp-seg { background:rgba(var(--tint), .06); }
:root[data-theme="light"] #view-scheduler .sch-btn.go:hover:not(:disabled) { background:rgba(8,151,170,.16); }
:root[data-theme="light"] #view-scheduler .sch-btn.bad:hover:not(:disabled) { color:var(--crit); background:rgba(200,69,63,.14); }
:root[data-theme="light"] #view-scheduler .blk:hover { filter:brightness(.96); }
:root[data-theme="light"] #view-scheduler .nowall { border-top-color:rgba(200,69,63,.35); }
:root[data-theme="light"] #view-scheduler .nowday { box-shadow:0 0 6px rgba(208,85,61,.35); }
:root[data-theme="light"] #view-scheduler .nowg, :root[data-theme="light"] #view-scheduler .sch-tg .gut span.nowg, :root[data-theme="light"] #view-scheduler .schp-ptg .g span.nowg, :root[data-theme="light"] #view-scheduler[data-phone] .schp-ptg .g span.nowg { color:#fff; }
:root[data-theme="light"] .sch-toast { background:rgba(var(--surface-rgb), .97); }
`;
}
