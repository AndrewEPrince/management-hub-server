// Tryouts, with a day and times (served as /hub/scripts/web-tryouts.js).
//
// The hub's Tryouts page is unchanged; this sits on top of it. "+ New" asks for a name, a day
// and a start and end time before the session is made (hub-bridge.js calls askTryoutTime), so
// a new session goes straight onto the Scheduler. Each session in the list shows its day and
// times under its name, and the open session's bar shows them with a way to change them and
// a link to that day on the Scheduler. Sessions from before have no day: "No date", in amber,
// and they stay off the Scheduler until someone gives them one.
//
// Every time is Eastern (ET), the same for everyone.

import { on } from "./bridge.js";

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

// ---- Eastern days and times ----

function todayEastern() {
  const parts = new Intl.DateTimeFormat("en-CA", { timeZone: "America/New_York", year: "numeric", month: "2-digit", day: "2-digit" }).formatToParts(new Date());
  const get = (t) => parts.find((p) => p.type === t)?.value;
  return `${get("year")}-${get("month")}-${get("day")}`;
}

const DAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

/** "Thu 10 Dec" */
function dayLabel(date) {
  const [y, m, d] = date.split("-").map(Number);
  const when = new Date(Date.UTC(y, m - 1, d));
  return `${DAYS[when.getUTCDay()]} ${d} ${MONTHS[m - 1]}`;
}

/** "5:00 PM" from "17:00"; "24:00" is midnight. */
function timeLabel(t) {
  if (!t) return "";
  let [h, m] = t.split(":").map(Number);
  if (h === 24) h = 0;
  const pm = h >= 12;
  const h12 = h % 12 === 0 ? 12 : h % 12;
  return `${h12}:${String(m).padStart(2, "0")} ${pm ? "PM" : "AM"}`;
}

/** "Thu 10 Dec · 5:00 – 7:00 PM" */
function whenLabel(s) {
  if (!s?.date) return "";
  const a = timeLabel(s.start), b = timeLabel(s.end);
  const same = a.slice(-2) === b.slice(-2);
  const range = s.start && s.end ? `${same ? a.slice(0, -3) : a} – ${b}` : a;
  return `${dayLabel(s.date)}${range ? ` · ${range}` : ""}`;
}

// ---- the dialog ----

const style = document.createElement("style");
style.textContent = `
  .web-tyscrim { z-index: 60; }
  .web-tyscrim .bd-dialog { width: 460px; max-width: 100%; }
  .web-tyscrim .bd-dialoghead h3 { margin: 0; flex: 1; min-width: 0; font-size: 1rem; font-weight: 650; letter-spacing: -.025em; color: var(--text); }
  .web-tyscrim .bd-dialoghead .bd-close { margin-left: auto; }
  .web-tyrow { display: grid; grid-template-columns: 1.3fr 1fr 1fr; gap: 10px; }
  .web-tyscrim input[type=date], .web-tyscrim input[type=time] { background: var(--field); color: var(--text-2); border: 1px solid var(--line-strong);
    border-radius: 10px; min-height: 36px; padding: 7px 11px; font: inherit; font-size: .84rem; color-scheme:inherit; width: 100%; box-sizing: border-box;
    transition: border-color .15s; }
  .web-tyscrim input[type=date]:hover, .web-tyscrim input[type=time]:hover { border-color: rgba(var(--tint), .16); }
  .web-tyscrim input[type=date]:focus, .web-tyscrim input[type=time]:focus { border-color: var(--accent-ln); box-shadow: 0 0 0 3px var(--accent-bg); outline: 0; }
  .web-tyscrim .web-tyhint { font-size: .76rem; color: var(--dim); line-height: 1.45; }
  .web-tyscrim .web-tyerr { font-size: .76rem; color: var(--crit); min-height: 0; }
  .web-tyscrim .web-tyerr:empty { display: none; }
  .web-tyscrim .web-tyfoot { display: flex; justify-content: flex-end; gap: 8px; margin: 2px -20px -18px; padding: 14px 20px; border-top: 1px solid var(--line); }
  .web-tyscrim .web-tyfoot button { height: 36px; padding: 0 14px; border-radius: 10px; font-size: .82rem; font-weight: 550; }
  .web-tyscrim button.go { border-color: transparent; background: linear-gradient(135deg, var(--accent-soft), var(--accent)); color: var(--accent-ink); font-weight: 650;
    box-shadow: 0 0 20px rgba(67,214,231,.25); }
  .web-tyscrim button.go:hover:not(:disabled) { background: linear-gradient(135deg, #8df6f3, #5de0ee); color: var(--accent-ink); box-shadow: 0 0 26px rgba(67,214,231,.4); }
  /* In light the accent is a deep teal with white ink, so the pale hover gradient would lose the text,
     and a bright cyan glow looks like a smudge on white: hover goes darker and the glow is softer. */
  :root[data-theme="light"] .web-tyscrim button.go { box-shadow: 0 2px 10px rgba(8,151,170,.22); }
  :root[data-theme="light"] .web-tyscrim button.go:hover:not(:disabled) { background: linear-gradient(135deg, #056b78, #077f90); box-shadow: 0 2px 14px rgba(8,151,170,.3); }
  .web-tysesstime { display: block; font-size: .7rem; color: var(--faint); font-weight: 400; margin-top: 2px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .ty-sess.on .web-tysesstime { color: var(--dim); }
  .web-tysesstime.nodate { color: var(--warn); }
  .web-tywhen { font-size: .76rem; font-weight: 600; color: var(--text-2); background: rgba(var(--tint), .04); border: 1px solid var(--line-strong); border-radius: 8px;
    height: 28px; padding: 0 10px; margin-bottom: 4px; font-variant-numeric: tabular-nums;
    display: inline-flex; gap: 10px; align-items: center; white-space: nowrap; }
  .web-tywhen.nodate { color: var(--warn); background: var(--warn-bg); border-color: var(--warn-ln); }
  .web-tywhen button { background: none; border: 0; padding: 0; color: var(--accent); font: inherit; font-size: .72rem; font-weight: 600; cursor: pointer; border-radius: 0; }
  .web-tywhen.nodate button { color: var(--warn); }
  .web-tywhen button:hover { text-decoration: underline; text-underline-offset: 2px; background: none; }
  button.web-tygo { background: none; border: 0; padding: 0; margin-bottom: 9px; font: inherit; font-size: .74rem; color: var(--accent); cursor: pointer; white-space: nowrap; border-radius: 0; }
  button.web-tygo:hover { text-decoration: underline; text-underline-offset: 2px; background: none; }
  /* With the times and the Scheduler link in it, the bar is too long for a tablet: it wraps. */
  #tryout-content .ty-bar:has(.web-tywhen) { flex-wrap: wrap; row-gap: 6px; }
  @media (max-width: 760px) {
    .web-tyscrim { padding: 12px; align-items: flex-end; }
    .web-tyrow { grid-template-columns: 1fr 1fr; }
    .web-tyrow > :first-child { grid-column: 1 / -1; }
    .web-tyscrim input, .web-tyscrim input[type=date], .web-tyscrim input[type=time] { font-size: 16px; }
  }
`;
document.head.appendChild(style);

function tierName(tierId) {
  const button = document.querySelector(`#tryout-content .ty-newbtn[data-new="${tierId ?? ""}"]`);
  const name = button?.closest(".ty-thead")?.firstElementChild?.textContent?.trim();
  return name && !/^no tier$/i.test(name) ? name : null;
}

/**
 * Asks for a session's name, day and times. Resolves to { name, date, start, end } (Eastern),
 * or null when cancelled. With `change`, the name is not asked and saving is done here. With
 * `submit`, the session is made by it while the dialog is still open: a refusal is shown in
 * the dialog, with everything typed still there, and it resolves only once that has worked.
 */
export function askTryoutTime({ tierId = null, change = null, submit = null } = {}) {
  return new Promise((resolve) => {
    const tier = change ? change.tier : tierName(tierId);
    const scrim = document.createElement("div");
    scrim.className = "bd-scrim web-tyscrim";
    const title = change ? `When is ${esc(change.name)}?` : `New ${tier ? `${esc(tier)} ` : ""}tryout session`;
    scrim.innerHTML = `
      <div class="bd-dialog" role="dialog" aria-modal="true">
        <div class="bd-dialoghead"><h3>${title}</h3><button class="bd-close" data-x aria-label="Close">×</button></div>
        ${change ? "" : `<label class="bd-field"><span>Name</span><input type="text" data-name maxlength="80" value="${esc(tier ? `${tier} tryouts` : "Tryouts")}"></label>`}
        <div class="web-tyrow">
          <label class="bd-field"><span>Date</span><input type="date" data-date value="${esc(change?.date || todayEastern())}"></label>
          <label class="bd-field"><span>Start</span><input type="time" data-start step="900" value="${esc(change?.start || "17:00")}"></label>
          <label class="bd-field"><span>End</span><input type="time" data-end step="900" value="${esc((change?.end === "24:00" ? "00:00" : change?.end) || "19:00")}"></label>
        </div>
        <span class="web-tyhint">Eastern time (ET), the same for everyone. It goes on the Scheduler as ${tier ? `a ${esc(tier)}` : "a"} tryout.</span>
        <span class="web-tyerr" data-err></span>
        <div class="web-tyfoot"><button data-x>Cancel</button><button class="go" data-ok>${change ? "Save" : "Create session"}</button></div>
      </div>`;
    document.body.appendChild(scrim);
    const q = (s) => scrim.querySelector(s);
    // While it is saving, it can't be closed: the save may still go through.
    let busy = false, closed = false;
    const close = (value) => {
      if (closed) return;
      closed = true;
      scrim.remove(); document.removeEventListener("keydown", onKey, true); resolve(value);
    };
    const onKey = (e) => { if (e.key === "Escape") { e.stopPropagation(); if (!busy) close(null); } };
    document.addEventListener("keydown", onKey, true);
    scrim.addEventListener("click", (e) => { if (!busy && (e.target === scrim || e.target.closest("[data-x]"))) close(null); });
    (q("[data-name]") ?? q("[data-date]")).focus();
    q("[data-name]")?.select();

    q("[data-ok]").addEventListener("click", async () => {
      if (busy) return;
      const name = q("[data-name]")?.value.trim();
      const date = q("[data-date]").value, start = q("[data-start]").value, end = q("[data-end]").value;
      const err = q("[data-err]");
      if (!change && !name) { err.textContent = "Give the session a name."; return; }
      if (!date) { err.textContent = "Pick a date."; return; }
      // A date box lets a year of more than four digits be typed, which no day on the Scheduler has.
      if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) { err.textContent = "Pick a date with a four-digit year."; return; }
      if (!start || !end) { err.textContent = "Give a start and an end time."; return; }
      // An end of 12 AM is midnight, the end of the day; anything later is not allowed yet.
      if (end !== "00:00" && end === start) { err.textContent = "The end time must be after the start."; return; }
      if (end !== "00:00" && end < start) { err.textContent = "An entry can't run past midnight ET. End it at 12 AM."; return; }
      if (!change && !submit) { close({ name, date, start, end }); return; }

      const ok = q("[data-ok]");
      ok.disabled = true;
      busy = true;
      err.textContent = "";
      // A server that never answers (mid-restart, or a phone dropping off the network) must not
      // trap the page under the dialog: after a while it can be closed again. Saving stays off,
      // since the first try may still go through.
      const slow = setTimeout(() => {
        if (!busy || closed) return;
        busy = false;
        err.textContent = "The server hasn't answered yet. It may still save: close this and look again in a moment.";
      }, 15000);
      try {
        if (!change) {
          await submit({ name, date, start, end });
          close({ name, date, start, end });
          return;
        }
        const res = await fetch("/api/schedule/tryout-time", {
          method: "POST",
          headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
          body: JSON.stringify({ sessionId: change.sessionId, date, start, end }),
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) throw new Error(data.error ?? "That could not be saved.");
        const e = data.event;
        close({ date: e.firstDay, start: e.start, end: e.end, eventId: e.id });
      } catch (e) {
        // A request that never reached the server fails with a TypeError and a browser's wording.
        err.textContent = e instanceof TypeError ? "The server could not be reached. Try again." : (e.message || "That could not be saved.");
        ok.disabled = false;
        busy = false;
      } finally {
        clearTimeout(slow);
      }
    });
  });
}

// ---- the day and times, on the Tryouts page ----

let sessions = new Map();   // session id -> { sessionId, name, tier, date, start, end }

window.addEventListener("gmhub:tryouts", (e) => {
  sessions = new Map((e.detail?.sessions ?? []).map((s) => [Number(s.sessionId), s]));
});

function decorate() {
  const host = document.getElementById("tryout-content");
  if (!host) return;

  for (const b of host.querySelectorAll(".ty-sess[data-session]")) {
    if (b.querySelector(".web-tysesstime")) continue;
    const s = sessions.get(Number(b.dataset.session));
    if (!s) continue;
    const small = document.createElement("small");
    small.className = `web-tysesstime${s.date ? "" : " nodate"}`;
    small.textContent = s.date ? whenLabel(s) : "No date";
    b.appendChild(small);
  }

  const bar = host.querySelector(".ty-bar");
  if (!bar || bar.querySelector(".web-tywhen") || host.querySelector("#ty-name")) return;
  const open = Number(host.querySelector(".ty-sess.on[data-session]")?.dataset.session);
  const s = sessions.get(open);
  if (!s) return;

  const when = document.createElement("span");
  when.className = `web-tywhen${s.date ? "" : " nodate"}`;
  when.innerHTML = s.date
    ? `${esc(whenLabel(s))} <button type="button" data-change>Change</button>`
    : `No date <button type="button" data-change>Set one</button>`;
  const after = bar.querySelector(".ty-tag") ?? bar.querySelector("#ty-title");
  if (!after) return;
  after.after(when);
  if (s.date) {
    const go = document.createElement("button");
    go.type = "button";
    go.className = "web-tygo";
    go.textContent = "On the Scheduler ›";
    go.addEventListener("click", () => {
      window.dispatchEvent(new CustomEvent("gmhub:scheduler-open", { detail: { date: s.date } }));
    });
    when.after(go);
  }
  when.querySelector("[data-change]").addEventListener("click", async () => {
    // The page may have been sent the sessions again since (a score entered), so the entry
    // as it is now is the one changed.
    const current = sessions.get(s.sessionId) ?? s;
    const changed = await askTryoutTime({ change: current });
    if (!changed) return;
    // Changed in place: reloading Tryouts would throw away half-typed notes and scores.
    Object.assign(sessions.get(s.sessionId) ?? current, changed);
    host.querySelectorAll(".web-tysesstime, .web-tywhen, .web-tygo").forEach((n) => n.remove());
    decorate();
  });
}

const host = document.getElementById("tryout-content");
if (host) {
  // render() builds the page and wires it in one go, so this runs once it is all there.
  // Each pass skips what it has already added, so its own changes end the loop.
  new MutationObserver(decorate).observe(host, { childList: true, subtree: true });
}

// A session's day or times changed elsewhere (on the Scheduler, or by someone else), or the
// live connection came back after a gap in which that may have happened: the times shown are
// read again and redrawn in place. The hub's page itself is not reloaded, so half-typed notes
// and scores are kept. A Tryouts page that is not on screen reads them afresh when it is shown.
let refreshing = 0;   // moved on by each read, so only the latest one is drawn
async function refreshTimes() {
  const host = document.getElementById("tryout-content");
  if (!host || host.getClientRects().length === 0 || !host.querySelector(".ty-sess[data-session]")) return;
  const mine = ++refreshing;
  const open = Number(host.querySelector(".ty-sess.on[data-session]")?.dataset.session);
  let result = null;
  try {
    // Asked of the server directly, not through the bridge, so the hub's own idea of which
    // session is open is left as it is.
    const res = await fetch("/api/rpc", {
      method: "POST",
      headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
      body: JSON.stringify({ method: "tryout.get", params: open ? { sessionId: open } : {} }),
    });
    if (!res.ok) return;
    result = (await res.json())?.result;
  } catch {
    return;
  }
  if (mine !== refreshing || !Array.isArray(result?.sessions)) return;
  sessions = new Map(result.sessions.map((s) => [Number(s.sessionId), s]));
  host.querySelectorAll(".web-tysesstime, .web-tywhen, .web-tygo").forEach((n) => n.remove());
  decorate();
}
on("schedule.saved", refreshTimes);
on("live.reconnected", refreshTimes);
