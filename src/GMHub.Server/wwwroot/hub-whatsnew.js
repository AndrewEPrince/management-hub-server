// What's new: a card that opens the first time a GM or AGM opens the server after it has
// moved to a new release, with what changed. Closing it (Got it, the ×, Esc, or a click
// outside) puts it away for that person, on every device: the server keeps which release each
// person last saw, so it is shown once per release and not again until the next one. A scout
// never sees it. The notes are the release's own, read once from GitHub and kept.
//
// Served as /hub/scripts/web-whatsnew.js and imported by the bridge.

let open = null;

/** The littlest markdown: ### headings, "- " bullets, **bold** and `code`; everything else is text. */
function render(notes) {
  const inline = (text) => text
    .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;")
    .replace(/\*\*(.+?)\*\*/g, "<strong>$1</strong>")
    .replace(/`([^`]+)`/g, "<code>$1</code>");
  const out = [];
  let list = null;
  const closeList = () => { if (list) { out.push(`<ul class="wn-list">${list.join("")}</ul>`); list = null; } };
  for (const raw of notes.split("\n")) {
    const line = raw.trim();
    if (!line) continue;
    if (line.startsWith("#")) { closeList(); out.push(`<h3 class="wn-h">${inline(line.replace(/^#+\s*/, ""))}</h3>`); continue; }
    if (/^[-*]\s+/.test(line)) { (list ??= []).push(`<li>${inline(line.replace(/^[-*]\s+/, ""))}</li>`); continue; }
    closeList();
    out.push(`<p class="wn-p">${inline(line)}</p>`);
  }
  closeList();
  return out.join("");
}

function onKey(e) {
  if (e.key === "Escape" && open) { e.preventDefault(); e.stopPropagation(); closeWhatsNew(); }
}

/** Puts the card away; `remember` tells the server this release has been seen. */
export function closeWhatsNew(remember = true) {
  if (!open) return;
  const was = open;
  open = null;
  was.el.remove();
  document.removeEventListener("keydown", onKey, true);
  const shell = document.getElementById("app-shell");
  if (shell && was.shellInert) shell.inert = false;
  document.documentElement.classList.remove("wn-locked");
  was.returnTo?.focus?.();
  if (remember && was.version)
    fetch("/api/whatsnew/seen", { method: "POST", headers: { "X-GMHub-Request": "1" } }).catch(() => {});
}

/** Opens the card for a release: its version and notes (markdown), and the release page's link. */
export function openWhatsNew({ version, notes, url }, { remember = true } = {}) {
  closeWhatsNew(false);
  const el = document.createElement("div");
  el.className = "wn-scrim";
  el.innerHTML = `<div class="wn-card" role="dialog" aria-modal="true" aria-labelledby="wn-title" tabindex="-1">
    <div class="wn-head">
      <div class="wn-title">
        <p class="wn-kicker">The server has been updated</p>
        <h2 id="wn-title" class="wn-name">What's new in v${version.replace(/[^\w.\-]/g, "")}</h2>
      </div>
      <button type="button" class="wn-close" aria-label="Close">×</button>
    </div>
    <div class="wn-body">${notes ? render(notes) : `<p class="wn-p wn-dim">The notes for this release could not be read just now.</p>`}</div>
    <div class="wn-foot">
      ${url ? `<a class="wn-link" href="${url.replace(/"/g, "&quot;")}" target="_blank" rel="noopener">Full release notes</a>` : ""}
      <button type="button" class="wn-ok">Got it</button>
    </div>
  </div>`;
  document.body.appendChild(el);
  const card = el.firstElementChild;
  const shell = document.getElementById("app-shell");
  const shellInert = Boolean(shell && !shell.inert);
  if (shellInert) shell.inert = true;
  document.documentElement.classList.add("wn-locked");
  open = { el, version: remember ? version : null, shellInert, returnTo: document.activeElement };
  document.addEventListener("keydown", onKey, true);
  card.querySelector(".wn-ok").focus();

  // A click outside closes it, but only one that also began outside: a text selection dragged
  // from the card out onto the scrim ends in a click there too.
  let downOnScrim = false;
  el.addEventListener("mousedown", (e) => { downOnScrim = e.target === el; });
  el.addEventListener("click", (e) => {
    if (e.target === el) { const was = downOnScrim; downOnScrim = false; if (was) closeWhatsNew(); return; }
    if (e.target.closest(".wn-close, .wn-ok")) closeWhatsNew();
  });
}

/** Asks the server whether this person has seen the running release yet; opens the card if not. */
async function showIfUnseen() {
  // The GM's and AGMs' card. An elevated scout's page says who it is for (hub-access.js), so it does not ask.
  if (document.querySelector('meta[name="gmhub-access"]')) return;
  const res = await fetch("/api/whatsnew").catch(() => null);
  if (!res?.ok) return;   // a scout, or signed out
  const state = await res.json();
  if (!state.unseen) return;
  // Nothing to say (the notes could not be read): not shown, and asked again next time.
  if (!state.notes) return;
  openWhatsNew(state);
}

/** Settings > General: a section with a button to read the running release's notes again. */
export function mountWhatsNewSetting(version) {
  const sync = document.getElementById("sync-run")?.closest(".set-block");
  if (!sync || document.getElementById("web-set-whatsnew")) return;
  const block = document.createElement("div");
  block.className = "set-block";
  block.id = "web-set-whatsnew";
  block.dataset.tab = "general";
  const h = document.createElement("h2");
  h.textContent = "This release";
  const hint = document.createElement("p");
  hint.className = "set-hint";
  hint.textContent = `This server is on v${version}. What changed is shown once after each update; read it again here.`;
  const button = document.createElement("button");
  button.type = "button";
  button.className = "wn-again";
  button.textContent = "What's new";
  button.addEventListener("click", async () => {
    const res = await fetch("/api/whatsnew/notes").catch(() => null);
    if (!res?.ok) return;
    openWhatsNew(await res.json(), { remember: false });
  });
  block.append(h, hint, button);
  // After the server-updates section when the GM has one, else after the sync section.
  (document.getElementById("web-set-updates") ?? sync).after(block);
}

const style = document.createElement("style");
style.textContent = `
  html.wn-locked { overflow: hidden; }
  .wn-scrim { position: fixed; inset: 0; z-index: 46; background: rgba(4, 6, 8, .72); backdrop-filter: blur(6px); display: flex; align-items: flex-start;
    justify-content: center; padding: 20px; overflow-y: auto; }
  /* By day a near-black scrim reads as a black sheet over a white page; a soft ink wash still sets the card apart. */
  :root[data-theme="light"] .wn-scrim { background: rgba(16, 24, 32, .32); }
  .wn-card { width: min(600px, 100%); margin: auto 0; border: 1px solid var(--line-strong); border-radius: 16px; overflow: hidden;
    background: linear-gradient(150deg, rgba(var(--tint), .02), transparent 48%), var(--surface); box-shadow: var(--shadow-pop);
    padding: 0; display: flex; flex-direction: column; color: var(--text); font-family: var(--font); font-size: .84rem; }
  .wn-card:focus { outline: none; }
  .wn-head { display: flex; align-items: center; gap: 12px; padding: 16px 20px; border-bottom: 1px solid var(--line); }
  .wn-title { flex: 1; min-width: 0; }
  .wn-kicker { margin: 0 0 3px; font-size: .68rem; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; color: var(--accent); }
  .wn-name { margin: 0; font-weight: 650; font-size: 1.05rem; letter-spacing: -.03em; line-height: 1.2; color: var(--text); }
  button.wn-close { flex: none; width: 35px; height: 35px; display: grid; place-items: center; padding: 0; background: transparent; border: 1px solid transparent;
    border-radius: 9px; color: var(--dim); font-size: 18px; line-height: 1; cursor: pointer; }
  /* on a phone the close is a full-size tap target */
  @media (max-width: 560px) { button.wn-close { width: 40px; height: 40px; } }
  button.wn-close:hover { color: var(--text); border-color: var(--line); background: rgba(var(--tint), .035); }
  .wn-body { max-height: min(60vh, 520px); overflow-y: auto; padding: 16px 20px 4px; }
  .wn-h { margin: 14px 0 8px; font-size: .68rem; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); font-weight: 700; }
  .wn-h:first-child { margin-top: 0; }
  .wn-list { margin: 0; padding-left: 18px; display: flex; flex-direction: column; gap: 8px; }
  .wn-list li { line-height: 1.5; color: var(--text-2); }
  .wn-list li::marker { color: var(--ghost); }
  .wn-list strong { color: var(--text); font-weight: 650; }
  .wn-p { margin: 0 0 8px; line-height: 1.5; color: var(--text-2); }
  .wn-dim { color: var(--dim); }
  .wn-body code { font-family: var(--mono); font-size: .78rem; background: var(--inset); border: 1px solid var(--line); border-radius: 5px; padding: 0 5px; }
  .wn-foot { display: flex; align-items: center; justify-content: flex-end; gap: 14px; padding: 14px 20px 18px; }
  .wn-link { margin-right: auto; font-size: .78rem; color: var(--dim); text-decoration: none; }
  .wn-link:hover { color: var(--text); text-decoration: underline; }
  button.wn-ok { min-height: 36px; padding: 0 18px; font: inherit; font-size: .84rem; font-weight: 600; border-radius: 10px;
    background: var(--accent-bg); border: 1px solid var(--accent-ln); color: var(--accent-soft); cursor: pointer; }
  button.wn-ok:hover { background: rgba(67,214,231,.2); }
  /* The light theme's accent is a deeper teal, so the hover wash follows it. */
  :root[data-theme="light"] button.wn-ok:hover { background: rgba(8, 151, 170, .16); }
  button.wn-ok:focus-visible, button.wn-close:focus-visible, .wn-link:focus-visible, button.wn-again:focus-visible { outline: none; box-shadow: 0 0 0 2px var(--accent-ln); }
  button.wn-again { min-height: 34px; padding: 0 14px; font: inherit; font-size: .82rem; font-weight: 500; border-radius: 9px; background: rgba(var(--tint), .03);
    border: 1px solid var(--line-strong); color: var(--text-2); cursor: pointer; }
  button.wn-again:hover { color: var(--text); background: rgba(var(--tint), .05); }
  @media (prefers-reduced-motion: no-preference) {
    .wn-scrim { animation: wn-fade .14s ease-out; }
    .wn-card { animation: wn-rise .16s ease-out; }
  }
  @keyframes wn-fade { from { opacity: 0; } }
  @keyframes wn-rise { from { opacity: 0; transform: translateY(8px); } }
  @media (max-width: 560px) {
    /* As tall as its notes and no taller than the screen: stretched to the whole screen, a short card left its
       buttons floating above an empty half. Long notes scroll inside the card, the buttons staying at its foot. */
    .wn-scrim { padding: 10px; align-items: center; }
    .wn-card { margin: 0; width: 100%; max-height: 100%; }
    .wn-head { padding: 14px 16px; }
    .wn-body { max-height: none; min-height: 0; flex: 1 1 auto; overscroll-behavior: contain; padding: 14px 16px 4px; }
    .wn-foot { padding: 12px 16px 16px; }
    button.wn-ok { min-height: 42px; }
  }`;
document.head.appendChild(style);

// After the page has drawn itself, so the card sits over a finished page rather than a blank one.
setTimeout(() => showIfUnseen().catch(() => {}), 600);
