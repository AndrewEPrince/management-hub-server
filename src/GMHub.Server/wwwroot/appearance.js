// Appearance: each person's light or dark theme, and the franchise's backdrop.
//
// The theme is one person's own. It is kept on the server with their other preferences (under
// "appearance"), so it follows them to every device, and the server writes it onto each page
// as it sends it (data-theme on <html>), so a page never flashes the other theme first. The
// switch in the top bar, and Settings > Appearance, change it.
//
// The backdrop is the franchise's: the GM chooses it in Settings > Appearance and everyone sees
// it, on every hub page and on the server's own pages. Each person can turn it off for
// themselves. It is drawn as fixed layers behind the page (#gm-backdrop): the panels stay
// solid unless the GM turns glass on, so text always sits on a panel.
//
// The same file is loaded by the hub page (as /hub/scripts/web-appearance.js, imported by the
// bridge) and by the server's own pages (as /appearance.js, imported by setup.js).

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

const PRESETS = [
  ["aurora", "Aurora", "radial-gradient(ellipse at 20% 0%, rgba(67,214,231,.22), transparent 55%), radial-gradient(ellipse at 85% 10%, rgba(72,137,255,.22), transparent 50%), radial-gradient(ellipse at 60% 110%, rgba(150,110,255,.14), transparent 55%)"],
  ["ember", "Ember", "radial-gradient(ellipse at 50% 120%, rgba(240,120,60,.28), transparent 60%), radial-gradient(ellipse at 10% 0%, rgba(240,197,111,.12), transparent 45%)"],
  ["tide", "Tide", "linear-gradient(180deg, rgba(40,110,170,.28), transparent 70%), radial-gradient(ellipse at 80% 100%, rgba(67,214,231,.16), transparent 55%)"],
  ["kickoff", "Kickoff", "radial-gradient(ellipse at 0% 50%, rgba(70,150,255,.24), transparent 45%), radial-gradient(ellipse at 100% 50%, rgba(255,150,40,.22), transparent 45%)"],
];
const KINDS = [
  ["default", "Default glow", "The app's own faint glow."],
  ["colour", "Franchise colour", "The glow in a colour from your logo."],
  ["preset", "Preset", "A gradient made for the app."],
  ["image", "Your own picture", "Dimmed and softened behind the page."],
  ["watermark", "Logo watermark", "Your logo, large and faint, in a corner."],
  ["pattern", "Arena pattern", "A faint hex pattern, like an arena wall."],
];

let prefs = { theme: document.documentElement.dataset.theme === "light" ? "light" : "dark", backdrop: true };
let franchise = null;       // what /api/backdrop says: { settings, picture, logo, minImageDim }
let preview = null;         // settings being tried in Settings, not yet saved
const themeListeners = new Set();

const theme = () => (document.documentElement.dataset.theme === "light" ? "light" : "dark");
const rgb = (hex) => { const n = parseInt(hex.slice(1), 16); return `${n >> 16},${(n >> 8) & 255},${n & 255}`; };

/**
 * The arena wall's hex cell as an SVG. `strong` is for the small swatch in Settings: there the
 * cell is drawn at a fraction of its size, so the faint page stroke would vanish.
 */
function hexPattern(strong = false) {
  const light = theme() === "light";
  const colour = light ? "#0a8fa0" : "#43d6e7";
  const alpha = strong ? (light ? ".6" : ".5") : (light ? ".16" : ".09");
  return "data:image/svg+xml," + encodeURIComponent(
    `<svg xmlns="http://www.w3.org/2000/svg" width="56" height="97" viewBox="0 0 56 97"><path d="M28 0l28 16v32L28 64 0 48V16zM28 64v33" fill="none" stroke="${colour}" stroke-opacity="${alpha}" stroke-width="${strong ? 3 : 1.2}"/></svg>`);
}

// A picture outline, shown in a swatch whose picture (or logo) has not been put up yet.
const PICTURE = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="5" width="18" height="14" rx="2"/><circle cx="9" cy="10" r="1.6"/><path d="m21 16-5-5-8 8"/></svg>`;

/** The CSS background for a backdrop, drawn over the theme's own ground colour. */
function backgroundOf(s, state = franchise) {
  const glow = (c, a) => `radial-gradient(circle at 58% -15%, rgba(${c},${a}), transparent 30rem)`;
  switch (s.kind) {
    case "colour": return `${glow(rgb(s.colour), .22)}, radial-gradient(circle at 0% 110%, rgba(${rgb(s.colour)},.1), transparent 28rem), var(--bg)`;
    case "preset": return `${(PRESETS.find((p) => p[0] === s.preset) ?? PRESETS[0])[2]}, var(--bg)`;
    case "image": return state?.picture ? `url("/branding/backdrop?v=${encodeURIComponent(state.picture)}") center / cover no-repeat, var(--bg)` : null;
    case "watermark": return `${glow("67,214,231", .08)}, var(--bg)`;
    case "pattern": return `url("${hexPattern()}") 0 0 / 56px 97px, ${glow("67,214,231", .1)}, var(--bg)`;
    default: return null;
  }
}

function layers() {
  let el = document.getElementById("gm-backdrop");
  if (!el) {
    el = document.createElement("div");
    el.id = "gm-backdrop";
    el.setAttribute("aria-hidden", "true");
    el.innerHTML = `<div class="gm-bd-img"></div><img class="gm-bd-mark" alt="" hidden><div class="gm-bd-dim"></div>`;
    document.body.prepend(el);
  }
  return el;
}

/** Draws the backdrop: the one being tried in Settings, else the franchise's, unless this person turned it off. */
function paint() {
  const root = document.documentElement;
  const s = preview ?? franchise?.settings;
  const bg = s && (preview || prefs.backdrop !== false) ? backgroundOf(s) : null;
  root.classList.toggle("gm-has-backdrop", Boolean(bg));
  root.classList.toggle("gm-glass", Boolean(bg && s.glass));
  if (!bg) { document.getElementById("gm-backdrop")?.remove(); return; }
  const el = layers();
  el.querySelector(".gm-bd-img").style.background = bg;
  el.style.setProperty("--gm-bd-blur", `${s.kind === "image" ? s.blur : 0}px`);
  el.style.setProperty("--gm-bd-dim", String((s.dim ?? 0) / 100));
  const mark = el.querySelector(".gm-bd-mark");
  const logo = s.kind === "watermark" && franchise?.logo ? `/branding/logo?v=${encodeURIComponent(franchise.logo)}` : null;
  mark.hidden = !logo;
  if (logo && mark.getAttribute("src") !== logo) mark.src = logo;
}

/** Asks the server for the franchise's backdrop and draws it. Called again when the GM saves a new one. */
export async function refreshBackdrop() {
  const res = await fetch("/api/backdrop").catch(() => null);
  if (!res?.ok) return;
  franchise = await res.json();
  paint();
  for (const fn of backdropListeners) fn(franchise);
}
const backdropListeners = new Set();

async function loadPrefs() {
  const res = await fetch("/api/prefs/appearance").catch(() => null);
  if (!res?.ok) return false;
  const { value } = await res.json().catch(() => ({}));
  if (value && typeof value === "object") prefs = { ...prefs, ...value };
  setTheme(prefs.theme === "light" ? "light" : "dark", false);
  return true;
}

async function savePrefs() {
  const res = await fetch("/api/prefs/appearance", {
    method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: JSON.stringify({ theme: prefs.theme, backdrop: prefs.backdrop !== false }),
  }).catch(() => null);
  return Boolean(res?.ok);
}

/** Switches the page to a theme; `save` keeps it as this person's own. */
export function setTheme(next, save = true) {
  const root = document.documentElement;
  root.dataset.theme = next;
  prefs.theme = next;
  document.querySelector('meta[name="theme-color"]')?.setAttribute("content", next === "light" ? "#f3f5f7" : "#07090b");
  paint();   // the pattern and the dim are drawn in the theme's own colours
  for (const fn of themeListeners) fn(next);
  return save ? savePrefs() : Promise.resolve(true);
}

// ---- the switch in the top bar ----

const SUN = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><circle cx="12" cy="12" r="4"/><path d="M12 2.5v2.2M12 19.3v2.2M4.6 4.6l1.6 1.6M17.8 17.8l1.6 1.6M2.5 12h2.2M19.3 12h2.2M4.6 19.4l1.6-1.6M17.8 6.2l1.6-1.6"/></svg>`;
const MOON = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z"/></svg>`;

/** A button that flips between light and dark, saved for this person. */
export function themeToggle() {
  const b = document.createElement("button");
  b.type = "button";
  b.className = "gm-theme-toggle";
  const draw = () => {
    const light = theme() === "light";
    b.innerHTML = light ? MOON : SUN;
    b.title = light ? "Switch to the dark theme" : "Switch to the light theme";
    b.setAttribute("aria-label", b.title);
  };
  draw();
  themeListeners.add(draw);
  b.addEventListener("click", () => setTheme(theme() === "light" ? "dark" : "light"));
  return b;
}

// ---- Settings > Appearance ----

/** Up to three strong colours from the franchise's logo, for the colour backdrop. */
async function logoColours(version) {
  if (!version) return [];
  try {
    const img = new Image();
    img.src = `/branding/logo?v=${encodeURIComponent(version)}`;
    await img.decode();
    const c = document.createElement("canvas"); c.width = c.height = 48;
    const g = c.getContext("2d", { willReadFrequently: true });
    g.drawImage(img, 0, 0, 48, 48);
    const px = g.getImageData(0, 0, 48, 48).data;
    const buckets = new Map();
    for (let i = 0; i < px.length; i += 4) {
      const [r, gr, b, a] = [px[i], px[i + 1], px[i + 2], px[i + 3]];
      if (a < 200) continue;
      const max = Math.max(r, gr, b), min = Math.min(r, gr, b);
      if (max < 60 || max - min < 50) continue;   // near black, white or grey: not a colour
      const key = `${r >> 5},${gr >> 5},${b >> 5}`;
      const k = buckets.get(key) ?? { n: 0, r: 0, g: 0, b: 0 };
      k.n++; k.r += r; k.g += gr; k.b += b;
      buckets.set(key, k);
    }
    const hex = (v) => Math.round(v).toString(16).padStart(2, "0");
    const found = [];
    for (const k of [...buckets.values()].sort((a, b) => b.n - a.n)) {
      const c2 = [k.r / k.n, k.g / k.n, k.b / k.n];
      if (found.some((f) => Math.abs(f[0] - c2[0]) + Math.abs(f[1] - c2[1]) + Math.abs(f[2] - c2[2]) < 90)) continue;
      found.push(c2);
      if (found.length === 3) break;
    }
    return found.map((c2) => `#${hex(c2[0])}${hex(c2[1])}${hex(c2[2])}`);
  } catch { return []; }
}

/** A picture shrunk to at most 2560 pixels wide, as base64 WebP (JPEG where WebP cannot be made). */
async function shrink(file) {
  const bitmap = await createImageBitmap(file);
  const scale = Math.min(1, 2560 / bitmap.width);
  const c = document.createElement("canvas");
  c.width = Math.round(bitmap.width * scale); c.height = Math.round(bitmap.height * scale);
  c.getContext("2d").drawImage(bitmap, 0, 0, c.width, c.height);
  let url = c.toDataURL("image/webp", 0.85);
  if (!url.startsWith("data:image/webp")) url = c.toDataURL("image/jpeg", 0.86);
  return url.slice(url.indexOf(",") + 1);
}

async function send(path, body) {
  const res = await fetch(path, {
    method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(body ?? {}),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error ?? `The server said no (${res.status}).`);
  return data;
}

/**
 * Fills two Settings sections: Theme (everyone's own) and Backdrop (the GM chooses; everyone
 * else sees what was chosen). `isGm` decides which.
 */
export function mountAppearanceSettings(themeHost, backdropHost, isGm) {
  // Theme: two choices, saved for this person.
  const drawTheme = () => {
    const t = theme();
    themeHost.innerHTML = `<div class="gm-seg" role="radiogroup" aria-label="Theme">
        <button type="button" role="radio" data-theme-pick="dark" aria-checked="${t === "dark"}">${MOON}<span>Dark</span></button>
        <button type="button" role="radio" data-theme-pick="light" aria-checked="${t === "light"}">${SUN}<span>Light</span></button>
      </div>
      <p class="set-hint gm-said" role="status"></p>`;
  };
  drawTheme();
  themeListeners.add(drawTheme);
  themeHost.addEventListener("click", async (e) => {
    const b = e.target.closest("[data-theme-pick]");
    if (!b) return;
    const ok = await setTheme(b.dataset.themePick);
    const said = themeHost.querySelector(".gm-said");
    if (said) said.textContent = ok ? "Saved. It follows you to every device you sign in on." : "Not saved: the server could not be reached. Try again.";
  });

  // The per-person tick has its own message line under it, so its answer is not read as being
  // about the team-wide backdrop, and an AGM or scout (who has no Save row) sees it too.
  let draft = null, colours = [], said = "", mineSaid = "", busy = false;

  const drawBackdrop = () => {
    const kept = franchise?.settings ?? { kind: "default", dim: 0, blur: 0, glass: false };
    const s = draft ?? kept;
    const changed = draft && JSON.stringify(draft) !== JSON.stringify(kept);
    const mine = `<label class="checkline gm-mine"><input type="checkbox" data-mine ${prefs.backdrop !== false ? "checked" : ""}>
      <span>Show the franchise's backdrop</span></label>
      <p class="set-hint">Only for you. Off shows the plain background on every device you sign in on.</p>
      <p class="set-hint gm-said gm-mine-said" role="status">${esc(mineSaid)}</p>`;
    if (!isGm) {
      const name = KINDS.find((k) => k[0] === kept.kind)?.[1] ?? "Default glow";
      const extra = kept.kind === "preset" ? `: ${PRESETS.find((p) => p[0] === kept.preset)?.[1] ?? ""}` : "";
      backdropHost.innerHTML = `<p class="gm-now">The GM has chosen <b>${esc(name + extra)}</b>.</p>${mine}`;
      return;
    }
    const min = s.kind === "image" ? franchise?.minImageDim ?? 40 : 0;
    // "Your own picture" before any picture is up has nothing to preview or save, so only the
    // upload button (and Undo, to go back) stays live.
    const noPic = s.kind === "image" && !franchise?.picture;
    const opts = s.kind === "colour"
      ? `<div class="gm-opts">${(colours.length ? colours : ["#43d6e7"]).map((c, i) => {
          // Each logo colour is named by its place, so the choices read apart on screen and to a screen reader.
          const name = colours.length ? `Logo colour ${i + 1}` : "App cyan";
          return `<button type="button" class="gm-chip" data-colour="${c}" aria-pressed="${s.colour === c}" title="${name} (${c})" aria-label="${name} (${c})"><i style="background:${c}"></i>${name}</button>`;
        }).join("")}
          <label class="gm-chip gm-pick"><input type="color" data-colour-input value="${esc(s.colour ?? "#43d6e7")}">Any colour</label></div>`
      : s.kind === "preset"
        ? `<div class="gm-opts">${PRESETS.map(([k, n]) => `<button type="button" class="gm-chip" data-preset="${k}" aria-pressed="${s.preset === k}">${n}</button>`).join("")}</div>`
        : s.kind === "image"
          ? `<div class="gm-opts"><label class="gm-upload"><input type="file" data-picture accept="image/png,image/jpeg,image/webp">${franchise?.picture ? "Choose another picture" : "Upload a picture"}</label>
              ${franchise?.picture ? `<button type="button" class="gm-chip" data-remove-picture>Remove the picture</button>` : ""}</div>
              <p class="set-hint">PNG, JPG or WebP. It is shrunk to 2560 pixels wide and kept on this server.</p>`
          : s.kind === "watermark" && !franchise?.logo
            ? `<p class="set-hint gm-warn">Put up a franchise logo first, under Franchise logo.</p>` : "";
    backdropHost.innerHTML = `
      <div class="gm-kinds">${KINDS.map(([k, n, note]) => `<button type="button" data-kind="${k}" aria-pressed="${s.kind === k}">
        <span class="gm-sw" data-sw="${k}"></span><span><b>${n}</b><small>${note}</small></span></button>`).join("")}</div>
      ${opts}
      <div class="gm-sliders">
        <label class="gm-slider"><span>Dim <em>${s.dim}%</em></span><input type="range" data-dim min="${min}" max="90" step="5" value="${Math.max(s.dim, min)}" ${s.kind === "default" || noPic ? "disabled" : ""}></label>
        <label class="gm-slider"><span>Blur <em>${s.kind === "image" ? s.blur : 0}px</em></span><input type="range" data-blur min="0" max="20" step="1" value="${s.kind === "image" ? s.blur : 0}" ${s.kind === "image" && !noPic ? "" : "disabled"}></label>
      </div>
      ${s.kind === "image" ? `<p class="set-hint">A picture can't be dimmed below ${min}%, so text stays readable.</p>` : ""}
      <label class="checkline gm-glass-tick"><input type="checkbox" data-glass ${s.glass ? "checked" : ""} ${s.kind === "default" || noPic ? "disabled" : ""}><span>Glass panels: the backdrop shows faintly through them</span></label>
      <div class="gm-actions">
        <button type="button" class="primary" data-save ${changed && !busy && !noPic ? "" : "disabled"}>Save for everyone</button>
        <button type="button" data-undo ${changed && !busy ? "" : "disabled"}>Undo changes</button>
        <span class="set-hint gm-said" role="status">${esc(said)}</span>
      </div>
      <p class="set-hint">Changes show on this page as you make them. Everyone on the team sees the backdrop once you save.</p>
      ${mine}`;
    for (const sw of backdropHost.querySelectorAll("[data-sw]")) {
      const k = sw.dataset.sw;
      // A picture or watermark with nothing put up yet is drawn as an empty slot (a dashed box
      // round a picture outline), so it reads as "add one", not as a picture that failed to load.
      const empty = (k === "image" && !franchise?.picture) || (k === "watermark" && !franchise?.logo);
      sw.classList.toggle("gm-sw-empty", empty);
      sw.innerHTML = empty ? PICTURE : "";
      if (empty) { sw.style.background = ""; continue; }
      // The pattern's swatch draws its cells small and strong, so a few whole ones fit in the square.
      const bg = k === "watermark" ? `url("/branding/logo?v=${encodeURIComponent(franchise.logo)}") center / 70% no-repeat, var(--inset)`
        : k === "pattern" ? `url("${hexPattern(true)}") center / 22px 38px, radial-gradient(circle at 60% 0%, rgba(67,214,231,.12), transparent 70%), var(--bg)`
        : backgroundOf({ kind: k, colour: s.colour ?? colours[0] ?? "#43d6e7", preset: s.preset ?? "aurora" }, franchise ?? {})
          ?? `radial-gradient(circle at 60% 0%, rgba(67,214,231,.2), transparent 70%), var(--bg)`;
      sw.style.background = bg;
    }
  };

  const tryOut = (next) => {
    draft = next;
    preview = draft;
    said = "";
    paint();
    drawBackdrop();
  };
  const current = () => ({ ...(draft ?? franchise?.settings ?? { kind: "default", dim: 0, blur: 0, glass: false }) });

  backdropHost.addEventListener("click", async (e) => {
    const t = e.target;
    const kind = t.closest("[data-kind]")?.dataset.kind;
    if (kind) {
      const s = current();
      s.kind = kind;
      if (kind === "colour") s.colour ??= colours[0] ?? "#43d6e7";
      if (kind === "preset") s.preset ??= "aurora";
      if (kind === "image") { s.dim = Math.max(s.dim || 55, franchise?.minImageDim ?? 40); s.blur = s.blur || 6; }
      return tryOut(s);
    }
    const colour = t.closest("[data-colour]")?.dataset.colour;
    if (colour) return tryOut({ ...current(), colour });
    const preset = t.closest("[data-preset]")?.dataset.preset;
    if (preset) return tryOut({ ...current(), preset });
    if (t.closest("[data-undo]")) { draft = null; preview = null; said = ""; paint(); return drawBackdrop(); }
    if (t.closest("[data-remove-picture]")) {
      busy = true; drawBackdrop();
      try { await send("/api/backdrop/picture/remove"); said = "Picture removed."; draft = null; preview = null; await refreshBackdrop(); }
      catch (err) { said = err.message; }
      busy = false; return drawBackdrop();
    }
    if (t.closest("[data-save]") && draft) {
      busy = true; drawBackdrop();
      try { await send("/api/backdrop", draft); said = "Saved. Everyone on the team sees it now."; draft = null; preview = null; await refreshBackdrop(); }
      catch (err) { said = err.message; }
      busy = false; return drawBackdrop();
    }
  });
  // While a slider or the colour picker is being dragged, only the page and the slider's own
  // number change: drawing the section again would drop the slider from under the pointer.
  backdropHost.addEventListener("input", (e) => {
    const t = e.target;
    const next = t.matches("[data-dim]") ? { dim: Number(t.value) }
      : t.matches("[data-blur]") ? { blur: Number(t.value) }
      : t.matches("[data-colour-input]") ? { colour: t.value.toLowerCase() } : null;
    if (!next) return;
    draft = { ...current(), ...next };
    preview = draft;
    paint();
    const label = t.closest(".gm-slider")?.querySelector("em");
    if (label) label.textContent = t.matches("[data-dim]") ? `${t.value}%` : `${t.value}px`;
    const save = backdropHost.querySelector("[data-save]"), undo = backdropHost.querySelector("[data-undo]");
    if (save) save.disabled = busy || (draft.kind === "image" && !franchise?.picture);
    if (undo) undo.disabled = busy;
  });
  backdropHost.addEventListener("change", async (e) => {
    const t = e.target;
    if (t.matches("[data-dim], [data-blur]")) return drawBackdrop();
    if (t.matches("[data-colour-input]")) return tryOut({ ...current(), colour: t.value.toLowerCase() });
    if (t.matches("[data-glass]")) return tryOut({ ...current(), glass: t.checked });
    if (t.matches("[data-mine]")) {
      prefs.backdrop = t.checked;
      paint();
      mineSaid = (await savePrefs()) ? (t.checked ? "The backdrop is back on for you." : "The backdrop is off for you.") : "Not saved: the server could not be reached.";
      return drawBackdrop();
    }
    if (t.matches("[data-picture]") && t.files?.[0]) {
      busy = true; said = "Uploading…"; drawBackdrop();
      try {
        const image = await shrink(t.files[0]);
        await send("/api/backdrop/picture", { image });
        await refreshBackdrop();
        said = "Picture uploaded. Save to show it to everyone.";
        busy = false;
        return tryOut({ ...current(), kind: "image", dim: Math.max(current().dim || 55, franchise?.minImageDim ?? 40), blur: current().blur || 6 });
      } catch (err) { said = err.message || "That picture could not be read."; }
      busy = false; drawBackdrop();
    }
  });

  // The logo's colours are looked for once the franchise's backdrop (which names the logo) is known.
  let lookedFor = null;
  const findColours = () => {
    if (!franchise?.logo || lookedFor === franchise.logo) return;
    lookedFor = franchise.logo;
    logoColours(franchise.logo).then((c) => { colours = c; if (!busy) drawBackdrop(); });
  };
  backdropListeners.add(() => { findColours(); if (!draft) drawBackdrop(); });
  // The pattern swatch is drawn in the theme's own colour, so it is drawn again when the theme flips.
  themeListeners.add(() => { if (!busy) drawBackdrop(); });
  findColours();
  drawBackdrop();
}

// ---- the layers' own look ----

const style = document.createElement("style");
style.textContent = `
  #gm-backdrop { position: fixed; inset: 0; z-index: -1; overflow: hidden; pointer-events: none; background: var(--bg); }
  :root.gm-has-backdrop body { background: none; }
  .gm-bd-img { position: absolute; inset: calc(var(--gm-bd-blur, 0px) * -2.5); filter: blur(var(--gm-bd-blur, 0px)); transition: filter .25s; }
  .gm-bd-mark { position: absolute; right: -6vw; bottom: -14vh; width: min(46vw, 900px); height: auto; opacity: .07;
    /* Faded to nothing at the edges, so a square logo with its own background never draws a box. */
    -webkit-mask-image: radial-gradient(closest-side, #000 55%, transparent); mask-image: radial-gradient(closest-side, #000 55%, transparent); }
  html[data-theme="light"] .gm-bd-mark { opacity: .09; }
  .gm-bd-dim { position: absolute; inset: 0; background: rgb(var(--ground, 7, 9, 11)); opacity: var(--gm-bd-dim, 0); transition: opacity .25s; }
  /* Glass: the surfaces let the backdrop through, softened. Written as :root.gm-glass and put
     after the shell's sheet, so it outranks the light theme's own --surface as well. */
  :root.gm-glass { --surface: rgba(var(--surface-rgb, 18, 21, 24), .8); }
  html.gm-glass .panel, html.gm-glass .set-block, html.gm-glass .ll-card, html.gm-glass .stat-card, html.gm-glass .card,
  html.gm-glass .block, html.gm-glass .scoutapp, html.gm-glass .phone-team details.fold, html.gm-glass .phone-team .waiting { backdrop-filter: blur(14px); }
  /* A block drawn flat inside another glass box (the phone Team page's waiting box and folds) must not
     blur again: it would show a blurred patch under part of its box and a seam where it ends. */
  html.gm-glass .phone-team .waiting .block, html.gm-glass .phone-team details.fold .block { backdrop-filter: none; }
  /* The waiting box is only a faint amber tint; under glass it sits on the same glass surface as
     the panels beside it, so its amber text stays readable over a loud picture. */
  html.gm-glass .phone-team .waiting { background: linear-gradient(var(--warn-bg), var(--warn-bg)), var(--surface); }
  /* A sticky table header stays solid under glass: rows scroll under it, and would show through. */
  html.gm-glass .tbl th { background: rgb(var(--surface-rgb, 18, 21, 24)); }

  button.gm-theme-toggle { flex: none; width: 36px; height: 36px; min-height: 0; padding: 0; display: grid; place-items: center;
    border: 1px solid var(--line-strong); border-radius: 10px; background: rgba(var(--tint, 255, 255, 255), .03); color: var(--dim); cursor: pointer; }
  button.gm-theme-toggle:hover:not(:disabled) { color: var(--text); background: rgba(var(--tint, 255, 255, 255), .06); border-color: var(--line-strong); }
  button.gm-theme-toggle svg { width: 17px; height: 17px; }

  .gm-seg { display: inline-flex; gap: 4px; padding: 4px; border: 1px solid var(--line-strong); border-radius: 12px; background: var(--inset); }
  .gm-seg button { display: inline-flex; align-items: center; gap: 8px; min-height: 36px; padding: 0 16px; border: 1px solid transparent; border-radius: 9px;
    background: transparent; color: var(--dim); font: inherit; font-size: .84rem; font-weight: 550; cursor: pointer; }
  .gm-seg button svg { width: 16px; height: 16px; }
  .gm-seg button[aria-checked="true"] { color: var(--text); background: var(--surface); border-color: var(--line-strong); box-shadow: 0 1px 2px rgba(0,0,0,.15); }
  .gm-kinds { display: grid; grid-template-columns: repeat(auto-fill, minmax(230px, 1fr)); gap: 8px; margin: 4px 0 12px; }
  .gm-kinds button { display: grid; grid-template-columns: 44px 1fr; gap: 12px; align-items: center; min-height: 58px; padding: 7px 12px 7px 7px; text-align: left;
    border: 1px solid var(--line); border-radius: 12px; background: rgba(var(--tint, 255, 255, 255), .02); color: var(--text-2); font: inherit; cursor: pointer; }
  .gm-kinds button:hover { background: rgba(var(--tint, 255, 255, 255), .045); }
  .gm-kinds button[aria-pressed="true"] { border-color: var(--accent-ln); background: var(--accent-bg); color: var(--text); }
  .gm-kinds b { display: block; font-size: .84rem; font-weight: 650; }
  .gm-kinds small { display: block; color: var(--dim); font-size: .74rem; line-height: 1.35; }
  .gm-sw { display: grid; place-items: center; width: 44px; height: 44px; border-radius: 9px; border: 1px solid var(--line-strong); }
  .gm-sw.gm-sw-empty { border-style: dashed; background: var(--inset); color: var(--dim); }
  .gm-sw svg { width: 22px; height: 22px; }
  .gm-opts { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 0 0 12px; }
  /* The chips that are labels (Any colour, the upload) drop the shell's label margin and weight,
     so they line up with the button chips beside them. */
  .gm-opts label { margin: 0; font-weight: inherit; }
  /* The phone's Settings make its buttons 40px; the label chips grow with them. */
  #view-settings[data-phone] .gm-opts label { min-height: 40px; }
  .gm-chip { display: inline-flex; align-items: center; gap: 8px; min-height: 36px; padding: 0 12px; border-radius: 9px; border: 1px solid var(--line-strong);
    background: rgba(var(--tint, 255, 255, 255), .03); color: var(--text-2); font: inherit; font-size: .8rem; cursor: pointer; }
  .gm-chip[aria-pressed="true"] { border-color: var(--accent-ln); background: var(--accent-bg); color: var(--accent-soft); }
  .gm-chip i { width: 14px; height: 14px; border-radius: 50%; box-shadow: inset 0 0 0 1px rgba(0,0,0,.2); }
  .gm-pick input { width: 22px; height: 22px; padding: 0; border: 0; background: none; cursor: pointer; }
  .gm-upload { display: inline-flex; align-items: center; min-height: 36px; padding: 0 14px; border: 1px dashed var(--accent-ln); border-radius: 9px;
    color: var(--accent-soft); font-size: .8rem; cursor: pointer; }
  .gm-upload input { position: absolute; width: 1px; height: 1px; opacity: 0; }
  .gm-upload:focus-within { outline: 2px solid var(--accent-ln); outline-offset: 2px; }
  .gm-sliders { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px 20px; max-width: 560px; }
  .gm-slider { display: grid; gap: 0; font-size: .8rem; color: var(--text-2); }
  .gm-slider span { display: flex; justify-content: space-between; }
  .gm-slider em { font-style: normal; color: var(--dim); font-variant-numeric: tabular-nums; }
  /* The shell's slider is a 4px track under a 22px thumb. The room around it is padding, not
     margin, so the whole band can be grabbed; the track stays 4px because only the content box is painted. */
  .gm-slider input[type="range"] { margin: 0; padding: 14px 0 12px; height: 4px; box-sizing: content-box; background-clip: content-box; }
  .gm-sliders + .set-hint, .gm-sliders + .checkline { margin-top: 6px; }
  /* That taller band would put the shell's focus ring round a tall pill, so the ring goes on the
     thumb instead. Only where the thumb can be styled; other browsers keep their own outline. */
  .gm-slider input[type="range"]:focus { box-shadow: none; }
  @supports selector(::-webkit-slider-thumb) {
    .gm-slider input[type="range"]:focus-visible { outline: 0; }
    .gm-slider input[type="range"]:focus-visible::-webkit-slider-thumb { box-shadow: 0 0 0 2px var(--accent), var(--glow); }
  }
  /* A slider that does nothing for this backdrop fades as a whole, its name and number too. */
  .gm-slider:has(input:disabled) { opacity: .45; }
  .gm-slider input:disabled { opacity: 1; cursor: default; }
  .gm-slider input:disabled::-webkit-slider-thumb { cursor: default; }
  .gm-glass-tick:has(input:disabled) { opacity: .45; cursor: default; }
  .gm-glass-tick input:disabled { opacity: 1; }
  .gm-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; margin: 14px 0 4px; }
  /* The same 36px as the other Settings buttons. */
  .gm-actions button { display: inline-flex; align-items: center; justify-content: center; height: 36px; min-height: 0; padding: 0 14px; border-radius: 10px; }
  .gm-actions .gm-said { margin: 0; }
  .gm-now { margin: 0 0 10px; color: var(--text-2); }
  .gm-warn { color: var(--warn); }
  .gm-mine { margin-top: 16px; }
  /* The tick's own message line takes no room until there is something to say. */
  .gm-mine-said:empty { display: none; }
  /* On a phone the slider's band is a full finger tall. */
  @media (max-width: 760px) { .gm-sliders { grid-template-columns: 1fr; } .gm-kinds { grid-template-columns: 1fr; }
    .gm-slider input[type="range"] { padding: 18px 0; } }
  @media (prefers-reduced-motion: reduce) { .gm-bd-img, .gm-bd-dim { transition: none; } }`;
document.head.appendChild(style);

// On load: the person's own choices (when signed in), then the franchise's backdrop.
loadPrefs().finally(() => refreshBackdrop());
