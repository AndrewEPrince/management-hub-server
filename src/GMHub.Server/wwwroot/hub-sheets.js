// Pop-ups on a phone — a browser-version addition, shared by every sheet and full-screen card.
//
// Three things a phone does to a pop-up that a computer does not, each dealt with once here
// rather than sheet by sheet:
//
//  - The on-screen keyboard covers the bottom of the screen without making the page shorter,
//    and a sheet sits at the bottom. So while the keyboard is up, every pop-up's backdrop is
//    held to the part of the screen that can be seen, and the box being typed in is scrolled
//    to where it shows.
//  - A sheet's grab bar looks like something to pull. pullToClose makes it one: dragged down
//    far enough the sheet closes, the way its own close does; let go early, it springs back.
//  - A table wider than the phone scrolls sideways inside its own box, which looks like a
//    table cut short. Its edge is faded on the side there is more to see.

const PHONE = window.matchMedia("(max-width: 760px)");
const STILL = window.matchMedia("(prefers-reduced-motion: reduce)");

// ---- the keyboard ----

// Every backdrop a pop-up sits in. (The bottom sheets of the Lists pages, .ph-scrim, fit
// themselves the same way in web-lists.js.)
const BACKDROPS = ".bd-scrim, .scrim, .lo-full, .wn-scrim, .pc-scrim, .sc-scrim, .ll-scrim";

const vv = window.visualViewport;
const root = document.documentElement;

function fit() {
  // Pinched in to read, the page is left as it lies. Otherwise: is part of the screen covered?
  const whole = Math.abs(vv.scale - 1) < 0.01;
  const covered = whole && PHONE.matches && (window.innerHeight - vv.height > 1 || vv.offsetTop > 1);
  root.classList.toggle("vv-short", covered);
  if (covered) {
    root.style.setProperty("--vv-top", `${vv.offsetTop}px`);
    root.style.setProperty("--vv-h", `${vv.height}px`);
    showTyping();
  } else {
    root.style.removeProperty("--vv-top");
    root.style.removeProperty("--vv-h");
  }
}

/** Brings the box being typed in, if it is in a pop-up, to where it can be seen. */
function showTyping() {
  const box = document.activeElement;
  if (!PHONE.matches || !box?.matches?.("textarea, input, select") || !box.closest(BACKDROPS)) return;
  setTimeout(() => { if (document.activeElement === box) box.scrollIntoView({ block: "center" }); }, 250);
}

if (vv) {
  vv.addEventListener("resize", fit);
  vv.addEventListener("scroll", fit);
  PHONE.addEventListener("change", fit);
  fit();
}
document.addEventListener("focusin", showTyping);

// ---- pulling a sheet down ----

/**
 * Lets a bottom sheet be pulled down by its grip to close it. Only the grip listens, so a
 * finger anywhere else on the sheet scrolls what is in it as before. Past a third of the
 * sheet (or 90px, or a quick flick) letting go closes it through `close` — the sheet's own
 * way out, so whatever that saves is saved. Short of that it springs back.
 */
export function pullToClose(panel, grip, close) {
  let pull = null;   // { id, y, at } while a finger is down on the grip
  let moved = 0;

  const settle = (to, then) => {
    if (STILL.matches) { panel.style.transform = ""; then?.(); return; }
    panel.style.transition = "transform .18s ease";
    panel.style.transform = to;
    let done = false;
    const end = () => { if (done) return; done = true; panel.style.transition = ""; if (!then) panel.style.transform = ""; then?.(); };
    panel.addEventListener("transitionend", end, { once: true });
    setTimeout(end, 240);   // a transition that never starts (nothing to move) never ends
  };

  grip.addEventListener("pointerdown", (e) => {
    if (pull || e.button > 0 || e.target.closest("button")) return;
    pull = { id: e.pointerId, y: e.clientY, at: e.timeStamp };
    moved = 0;
    try { grip.setPointerCapture(e.pointerId); } catch { /* the pointer has already gone */ }
    panel.style.animation = "none";
    panel.style.transition = "none";
  });
  grip.addEventListener("pointermove", (e) => {
    if (!pull || e.pointerId !== pull.id) return;
    moved = Math.max(0, e.clientY - pull.y);
    panel.style.transform = `translateY(${moved}px)`;
  });
  const let_go = (e, cancelled) => {
    if (!pull || e.pointerId !== pull.id) return;
    const quick = moved > 40 && moved / Math.max(1, e.timeStamp - pull.at) > 0.6;
    const far = moved > Math.min(Math.max(90, panel.offsetHeight / 3), 220);
    pull = null;
    if (!cancelled && (far || quick)) settle("translateY(100%)", close);
    else settle("translateY(0)");
  };
  grip.addEventListener("pointerup", (e) => let_go(e, false));
  // The browser took the touch away: nothing was decided, so the sheet goes back.
  grip.addEventListener("pointercancel", (e) => let_go(e, true));
}

// ---- tables that scroll sideways ----

// The boxes that scroll sideways on a phone: the season tables of the profile and scouting
// pop-ups and of the Players profile, the Season page's squad, the tryout scouting overlay's record.
const SIDEWAYS = ".sc-panel .sc-seasons, .sc-panel table, .pc-panel .pv-block, #view-players[data-phone] .pv-block, #view-season[data-phone] .sn-sq, .ll-scrim .ll-right";

function edge(box) {
  const room = box.scrollWidth - box.clientWidth;
  box.classList.toggle("sx-more", PHONE.matches && room > 2 && box.scrollLeft < room - 2);
  box.classList.toggle("sx-back", PHONE.matches && room > 2 && box.scrollLeft > 2);
}
let queued = false;
const edges = () => {
  if (queued) return;
  queued = true;
  requestAnimationFrame(() => { queued = false; if (PHONE.matches || document.querySelector(".sx-more, .sx-back")) document.querySelectorAll(SIDEWAYS).forEach(edge); });
};
// Scrolling does not bubble, so it is caught on the way down.
document.addEventListener("scroll", (e) => { if (e.target.matches?.(SIDEWAYS)) edge(e.target); }, true);
new MutationObserver(edges).observe(document.body, { childList: true, subtree: true });
window.addEventListener("resize", edges);
edges();

const style = document.createElement("style");
style.textContent = `
  @media (max-width: 760px) {
    /* While the keyboard is up a pop-up's backdrop is the part of the screen still showing, so
       a sheet at its foot sits on the keyboard, not under it, and is no taller than what is left. */
    html.vv-short :is(${BACKDROPS}) { top: var(--vv-top, 0px); bottom: auto; height: var(--vv-h, 100%); }
    /* More of a table to the right, or back to the left: that edge fades out. */
    .sx-more { -webkit-mask-image: linear-gradient(to right, #000 calc(100% - 36px), transparent); mask-image: linear-gradient(to right, #000 calc(100% - 36px), transparent); }
    .sx-back { -webkit-mask-image: linear-gradient(to left, #000 calc(100% - 36px), transparent); mask-image: linear-gradient(to left, #000 calc(100% - 36px), transparent); }
    .sx-more.sx-back { -webkit-mask-image: linear-gradient(to right, transparent, #000 36px, #000 calc(100% - 36px), transparent); mask-image: linear-gradient(to right, transparent, #000 36px, #000 calc(100% - 36px), transparent); }
  }`;
document.head.appendChild(style);
