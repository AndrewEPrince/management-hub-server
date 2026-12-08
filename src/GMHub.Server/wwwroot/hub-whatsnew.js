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
  .wn-scrim { position: fixed; inset: 0; z-index: 46; background: rgba(6, 8, 10, .72); display: flex; align-items: flex-start;
    justify-content: center; padding: 28px 16px; overflow-y: auto; }
  .wn-card { width: min(560px, 100%); margin: auto 0; background: var(--surface); border: 1px solid var(--line); border-radius: 6px;
    padding: 18px 20px 16px; display: flex; flex-direction: column; gap: 12px; box-shadow: 0 24px 60px -20px #000; color: var(--text);
    font-family: var(--sans); font-size: 13px; }
  .wn-card:focus { outline: none; }
  .wn-head { display: flex; align-items: flex-start; gap: 8px; }
  .wn-title { flex: 1; min-width: 0; }
  .wn-kicker { margin: 0 0 4px; font-size: 10.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--accent); }
  .wn-name { margin: 0; font-family: var(--serif); font-weight: 500; font-size: 24px; line-height: 1.1; color: var(--text); }
  button.wn-close { flex: none; background: none; border: 1px solid transparent; color: var(--dim); font-size: 18px; line-height: 1;
    padding: 4px 8px; border-radius: 3px; min-width: 32px; min-height: 32px; cursor: pointer; }
  button.wn-close:hover { color: var(--text); border-color: var(--line); }
  .wn-body { max-height: min(60vh, 520px); overflow-y: auto; padding-right: 4px; }
  .wn-h { margin: 10px 0 6px; font-size: 11px; letter-spacing: .06em; text-transform: uppercase; color: var(--faint); font-weight: 500; }
  .wn-h:first-child { margin-top: 0; }
  .wn-list { margin: 0; padding-left: 18px; display: flex; flex-direction: column; gap: 7px; }
  .wn-list li { line-height: 1.45; color: var(--text); }
  .wn-p { margin: 0 0 8px; line-height: 1.45; }
  .wn-dim { color: var(--dim); }
  .wn-body code { font-family: var(--mono); font-size: 12px; background: var(--bg); border: 1px solid var(--line-soft); border-radius: 3px; padding: 0 4px; }
  .wn-foot { display: flex; align-items: center; justify-content: flex-end; gap: 14px; padding-top: 4px; }
  .wn-link { margin-right: auto; font-size: 12px; color: var(--dim); }
  .wn-link:hover { color: var(--text); }
  button.wn-ok { padding: 6px 16px; font: inherit; font-size: 13px; border-radius: 4px; background: #1b2740; border: 1px solid #35507f;
    color: #bcd0f5; cursor: pointer; }
  button.wn-ok:hover { background: #22304f; }
  button.wn-ok:focus-visible, button.wn-close:focus-visible, .wn-link:focus-visible, button.wn-again:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  button.wn-again { padding: 4px 12px; font: inherit; font-size: 12.5px; border-radius: 3px; background: none;
    border: 1px solid var(--line); color: var(--dim); cursor: pointer; }
  button.wn-again:hover { color: var(--text); border-color: var(--dim); }
  @media (prefers-reduced-motion: no-preference) {
    .wn-scrim { animation: wn-fade .14s ease-out; }
    .wn-card { animation: wn-rise .16s ease-out; }
  }
  @keyframes wn-fade { from { opacity: 0; } }
  @keyframes wn-rise { from { opacity: 0; transform: translateY(8px); } }
  @media (max-width: 560px) {
    .wn-scrim { padding: 12px 10px; align-items: stretch; }
    .wn-card { padding: 16px 14px 14px; margin: 0; width: 100%; }
    .wn-name { font-size: 20px; }
    .wn-body { max-height: none; }
    button.wn-ok { min-height: 40px; }
  }`;
document.head.appendChild(style);

// After the page has drawn itself, so the card sits over a finished page rather than a blank one.
setTimeout(() => showIfUnseen().catch(() => {}), 600);
