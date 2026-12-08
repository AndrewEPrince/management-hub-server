// The franchise's logo on the hub's pages — a browser-version addition.
//
// Once the GM has put a logo up (Settings › Franchise logo), a block at the top left spans the
// status line and the top row of tabs: the logo, the franchise's name, and "GM Hub" under it.
// Clicking it goes to Teams, the hub's home. The tab is titled with the franchise's name and
// carries the logo's icon. With no logo, none of this is here and the hub is exactly as it
// always was.
//
// The hub's own elements are moved, never rebuilt: #status-bar and #main-nav are put inside a
// grid beside the block, and keep their ids and everything the hub and the other scripts hung
// on them. Taking the logo down puts them back where they were.
//
// The phone's bar and menu (hub-mobile.js) show the logo too; they follow onBrand below.

import { on } from "./bridge.js";

const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
};

// What the page was sent with: the server writes it into the page's head when there is a logo,
// so the block is drawn straight away rather than after asking.
const sent = document.querySelector('meta[name="gmhub-brand"]');
let brand = sent
  ? { hasLogo: true, version: sent.content, franchise: sent.dataset.franchise ?? "" }
  : { hasLogo: false, version: null, franchise: null };

const logoUrl = (b) => `/branding/logo?v=${encodeURIComponent(b.version)}`;
const iconUrl = (b) => `/branding/icon?v=${encodeURIComponent(b.version)}`;

const watchers = new Set();

/** Calls `fn` with the logo as it is now ({ hasLogo, version, franchise }), and again whenever it changes. */
export function onBrand(fn) {
  watchers.add(fn);
  fn(brand);
  return () => watchers.delete(fn);
}

/** Asks the server about the logo again, and redraws everything that shows it if it changed. */
export async function refreshBrand() {
  let fresh = null;
  try { const res = await fetch("/api/branding", { cache: "no-store" }); if (res.ok) fresh = await res.json(); } catch { /* down */ }
  if (!fresh || (fresh.version === brand.version && fresh.franchise === brand.franchise)) return;
  brand = { hasLogo: Boolean(fresh.hasLogo), version: fresh.version ?? null, franchise: fresh.franchise ?? null };
  tab();
  block();
  for (const fn of watchers) fn(brand);
}

// ---- the tab ----

function tab() {
  document.title = brand.hasLogo && brand.franchise ? `${brand.franchise} · GM Hub` : "GM Hub";
  for (const rel of ["icon", "apple-touch-icon"]) {
    let link = document.head.querySelector(`link[rel="${rel}"]`);
    if (!brand.hasLogo) { link?.remove(); continue; }
    if (!link) { link = document.createElement("link"); link.rel = rel; document.head.append(link); }
    link.href = iconUrl(brand);
  }
}

// ---- the block at the top left, on a computer ----

function block() {
  // The server's own page (hub-page.html) has a brand block in its sidebar already: the logo
  // goes into its mark, and the name beside it. Nothing is moved.
  const brandMark = document.getElementById("brand-mark");
  if (brandMark) {
    let img = brandMark.querySelector("img");
    if (!brand.hasLogo) {
      if (img) { img.remove(); brandMark.textContent = brandMark.dataset.initials ?? "GM"; }
      return;
    }
    if (!img) {
      brandMark.dataset.initials = brandMark.textContent;
      brandMark.textContent = "";
      img = el("img");
      img.alt = "";
      brandMark.append(img);
    }
    if (img.getAttribute("src") !== logoUrl(brand)) img.src = logoUrl(brand);
    const name = document.getElementById("brand-name");
    if (name && brand.franchise) name.textContent = brand.franchise;
    return;
  }

  const bar = document.getElementById("status-bar");
  const nav = document.getElementById("main-nav");
  if (!bar || !nav) return;
  let top = document.getElementById("wb-top");

  if (!brand.hasLogo) {
    if (top) { top.before(bar, nav); top.remove(); }
    return;
  }

  if (!top) {
    top = el("div");
    top.id = "wb-top";
    const button = el("button", "wb-brand");
    button.type = "button";
    button.title = "Go to Teams";
    // Teams is in the second row, which may be hidden; pressing its tab still opens it.
    button.addEventListener("click", () => document.querySelector('#sub-nav button[data-view="roster"]')?.click());
    const img = el("img");
    img.alt = "";
    const words = el("span", "wb-words");
    words.append(el("span", "wb-name"), el("small", null, "GM Hub"));
    button.append(img, words);
    const rows = el("div", "wb-rows");
    bar.before(top);
    rows.append(bar, nav);
    top.append(button, rows);
  }
  const img = top.querySelector(".wb-brand img");
  if (img.getAttribute("src") !== logoUrl(brand)) { img.src = logoUrl(brand); img.onload = fit; }
  top.querySelector(".wb-name").textContent = brand.franchise ?? "";
  fit();
}

// The block takes width from the top row of tabs, which does not wrap well: a tab whose label
// breaks onto two lines makes the row taller and uneven. So the tabs keep to one line, and when
// they do not all fit beside the block, the block makes room: first the name goes (it is still
// in the tab's title) and a wide logo is drawn narrower, then, if even that is too much, the
// block steps aside and the row is exactly as it is with no logo.
function fit() {
  const top = document.getElementById("wb-top");
  const nav = document.getElementById("main-nav");
  if (!top || !nav) return;
  top.classList.remove("wb-compact", "wb-off");
  const over = () => nav.scrollWidth > nav.clientWidth + 1;
  if (!over()) return;
  top.classList.add("wb-compact");
  if (over()) top.classList.add("wb-off");
}

let fitting = 0;
const fitSoon = () => { cancelAnimationFrame(fitting); fitting = requestAnimationFrame(fit); };
window.addEventListener("resize", fitSoon);
// Other scripts add tabs to the row after this one has run (Current Rosters, Scheduler, Team),
// and the name's font arrives late: each changes how much room the row needs.
const mainNav = document.getElementById("main-nav");
if (mainNav) new MutationObserver(fitSoon).observe(mainNav, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ["hidden"] });
document.fonts?.ready.then(fitSoon);

const style = el("style");
style.textContent = `
  #wb-top { display: grid; grid-template-columns: auto minmax(0, 1fr); flex: none; }
  #wb-top > .wb-rows { grid-column: 2; display: flex; flex-direction: column; min-width: 0; }
  #wb-top > .wb-rows > #main-nav { flex: 1; align-items: flex-end; padding-left: 10px; }
  #wb-top button.wb-brand { display: flex; align-items: center; gap: 11px; margin: 0; padding: 6px 16px 6px 14px;
    background: none; border: 0; border-right: 1px solid var(--line); border-bottom: 1px solid var(--line); border-radius: 0;
    color: inherit; font: inherit; text-align: left; cursor: pointer; }
  #wb-top button.wb-brand:hover .wb-name { color: #fff; }
  #wb-top button.wb-brand:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
  .wb-brand img { display: block; flex: none; height: 44px; width: auto; max-width: 160px; object-fit: contain; }
  .wb-words { display: flex; flex-direction: column; min-width: 0; }
  .wb-name { font: 650 1.05rem/1.1 var(--font); letter-spacing: -.03em; color: var(--text); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 240px; }
  .wb-words small { font: 600 .68rem/1.2 var(--font); letter-spacing: .04em; text-transform: uppercase; color: var(--faint); margin-top: 3px; }
  #wb-top:not(.wb-off) #main-nav > * { white-space: nowrap; }
  #wb-top.wb-compact .wb-words { display: none; }
  #wb-top.wb-compact .wb-brand img { max-width: 96px; }
  #wb-top.wb-off > .wb-brand { display: none; }
  #wb-top.wb-off > .wb-rows > #main-nav { padding-left: 14px; }
  /* A phone has one bar of its own (hub-mobile.js), with the logo in it: no block. */
  @media (max-width: 720px) {
    #wb-top { display: block; }
    #wb-top > .wb-brand { display: none !important; }
  }`;
document.head.appendChild(style);

block();

// Told by the server when the GM changes the logo, and read again after a dropped connection.
// Hooked up once the bridge has finished loading, since this file is loaded by it.
setTimeout(() => {
  on("branding.saved", refreshBrand);
  on("live.reconnected", refreshBrand);
}, 0);

// ---- Settings › Franchise logo (the GM's) ----

const MAX_SIDE = 512;   // the logo's longest side, at most
const ICON = 256;       // the icon's side
const MAX_UPLOAD = 2 * 1024 * 1024;

/** PNG, JPEG or WebP, by the file's first bytes: never by its name or the type it claims. */
async function kindOf(file) {
  const b = new Uint8Array(await file.slice(0, 16).arrayBuffer());
  const at = (i, ...xs) => xs.every((x, j) => b[i + j] === x);
  if (at(0, 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a)) return "png";
  if (at(0, 0xff, 0xd8, 0xff)) return "jpeg";
  if (at(0, 0x52, 0x49, 0x46, 0x46) && at(8, 0x57, 0x45, 0x42, 0x50)) return "webp";
  return null;
}

async function decode(file) {
  if (/svg/i.test(file.type) || /\.svgz?$/i.test(file.name))
    throw new Error("SVG files can't be used. Save the logo as a PNG and choose that.");
  if (!(await kindOf(file))) throw new Error("That is not a PNG, JPG or WebP picture. Choose one of those.");
  try { return await createImageBitmap(file); } catch { /* an older browser: through an <img> instead */ }
  const url = URL.createObjectURL(file);
  try {
    const img = new Image();
    img.src = url;
    await img.decode();
    return img;
  } catch {
    throw new Error("This picture could not be opened. Try saving it again as a PNG.");
  } finally { URL.revokeObjectURL(url); }
}

const blobOf = (canvas, type, quality) => new Promise((done) => canvas.toBlob(done, type, quality));

/** The logo to keep: no more than MAX_SIDE on its longest side; PNG, or WebP when that is smaller. */
async function makeLogo(picture) {
  const w = picture.width, h = picture.height;
  const scale = Math.min(1, MAX_SIDE / Math.max(w, h));
  const canvas = el("canvas");
  canvas.width = Math.max(1, Math.round(w * scale));
  canvas.height = Math.max(1, Math.round(h * scale));
  const g = canvas.getContext("2d");
  g.imageSmoothingQuality = "high";
  g.drawImage(picture, 0, 0, canvas.width, canvas.height);
  const png = await blobOf(canvas, "image/png");
  const webp = await blobOf(canvas, "image/webp", 0.95);
  // A browser that cannot write WebP hands back a PNG instead.
  const logo = webp && webp.type === "image/webp" && webp.size < png.size ? webp : png;
  return { blob: logo, canvas };
}

/** Draws the square part of the picture at `at` (0 = left or top, 1 = right or bottom) into `canvas`. */
function drawIcon(picture, at, canvas, size) {
  const w = picture.width, h = picture.height, side = Math.min(w, h);
  const sx = w > h ? (w - side) * at : 0;
  const sy = h > w ? (h - side) * at : 0;
  const ratio = Math.max(1, Math.round(window.devicePixelRatio || 1));
  const px = size * ratio;
  if (canvas.width !== px) { canvas.width = px; canvas.height = px; }
  const g = canvas.getContext("2d");
  g.clearRect(0, 0, px, px);
  g.imageSmoothingQuality = "high";
  g.drawImage(picture, sx, sy, side, side, 0, 0, px, px);
}

const base64 = (blob) => new Promise((done, failed) => {
  const reader = new FileReader();
  reader.onload = () => done(String(reader.result).split(",")[1] ?? "");
  reader.onerror = () => failed(reader.error);
  reader.readAsDataURL(blob);
});

async function send(url, body) {
  let res;
  try {
    res = await fetch(url, {
      method: "POST",
      headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" },
      body: body == null ? "{}" : JSON.stringify(body),
    });
  } catch {
    throw new Error("The server could not be reached. Check it is running and try again.");
  }
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error ?? `The server said no (${res.status}).`);
  return data;
}

/**
 * The Franchise logo section: how the logo looks now, a way to choose a new one (and the
 * square of it that becomes the tab's icon), and Remove. Drawn into `host`, the space under
 * the section's heading.
 */
export function mountBrandSettings(host) {
  host.classList.add("wbs");
  host.innerHTML = `
    <div class="wbs-look">
      <div class="wbs-head"><img class="wbs-logo" alt=""><span class="wb-words"><span class="wb-name"></span><small>GM Hub</small></span></div>
      <div class="wbs-tabs">
        <span class="wbs-tab"><canvas class="wbs-i16" aria-hidden="true"></canvas><img class="wbs-i16" alt=""><span class="wbs-title"></span></span>
        <span class="wbs-big"><canvas class="wbs-i32" aria-hidden="true"></canvas><img class="wbs-i32" alt=""><small>icon</small></span>
      </div>
    </div>
    <p class="wbs-none">No logo yet. Every page looks as it always has until you add one.</p>
    <div class="wbs-edit" hidden>
      <p class="set-hint">The browser tab shows a square part of the logo. Drag the square, or use the slider, to choose it.</p>
      <div class="wbs-crop"><canvas class="wbs-whole"></canvas><span class="wbs-square"></span></div>
      <input type="range" class="wbs-slide" min="0" max="100" value="50" aria-label="Which part of the logo the icon shows">
    </div>
    <div class="wbs-confirm" hidden>
      <span>Remove the logo? Every page goes back to how it looks without one.</span>
      <button type="button" data-wbs="remove-yes">Remove</button><button type="button" data-wbs="remove-no">Keep it</button>
    </div>
    <div class="wbs-row">
      <button type="button" data-wbs="choose">Choose a picture…</button>
      <button type="button" data-wbs="save" hidden>Save logo</button>
      <button type="button" data-wbs="cancel" hidden>Cancel</button>
      <button type="button" data-wbs="remove" hidden>Remove logo</button>
      <input type="file" accept="image/png,image/jpeg,image/webp,.png,.jpg,.jpeg,.webp" hidden>
    </div>
    <p class="wbs-said" role="status"></p>
    <p class="set-hint wbs-rules">PNG, JPG or WebP. The page makes it smaller before sending it, so a large picture is fine.</p>`;

  const $ = (sel) => host.querySelector(sel);
  const button = (name) => $(`[data-wbs="${name}"]`);
  const file = $('input[type="file"]');
  const said = $(".wbs-said");
  const say = (text, bad = false) => { said.textContent = text; said.classList.toggle("bad", bad); };

  // While a new picture is being set up: the picture, its smaller logo, and where its square is.
  let editing = null;   // { picture, logo: { blob, canvas }, url, at }

  function draw() {
    const now = editing ? { hasLogo: true, franchise: brand.franchise } : brand;
    const section = host.closest(".set-block");
    if (section) section.dataset.brand = brand.hasLogo ? "1" : "";
    $(".wbs-look").hidden = !now.hasLogo;
    $(".wbs-none").hidden = now.hasLogo;
    $(".wbs-edit").hidden = !editing;
    button("save").hidden = button("cancel").hidden = !editing;
    button("choose").textContent = editing || brand.hasLogo ? "Choose another picture…" : "Choose a picture…";
    button("remove").hidden = Boolean(editing) || !brand.hasLogo || !$(".wbs-confirm").hidden;
    if (!now.hasLogo) return;

    host.querySelector(".wb-name").textContent = brand.franchise || "Your franchise";
    $(".wbs-title").textContent = `${brand.franchise || "Your franchise"} · GM Hub`;
    // The picture being set up is drawn live; otherwise the one the server has.
    for (const size of [16, 32]) {
      $(`canvas.wbs-i${size}`).hidden = !editing;
      $(`img.wbs-i${size}`).hidden = Boolean(editing);
    }
    if (editing) {
      if ($(".wbs-logo").getAttribute("src") !== editing.url) $(".wbs-logo").src = editing.url;
      drawIcon(editing.picture, editing.at, $("canvas.wbs-i16"), 16);
      drawIcon(editing.picture, editing.at, $("canvas.wbs-i32"), 32);
      cropBox();
    } else {
      $(".wbs-logo").src = logoUrl(brand);
      $("img.wbs-i16").src = $("img.wbs-i32").src = iconUrl(brand);
    }
  }

  // The whole picture with the square over it.
  function cropBox() {
    const { picture } = editing;
    const whole = $(".wbs-whole");
    const square = $(".wbs-square");
    const room = Math.min(host.clientWidth || 320, 320);
    const scale = Math.min(room / picture.width, 160 / picture.height);
    const w = Math.max(1, Math.round(picture.width * scale)), h = Math.max(1, Math.round(picture.height * scale));
    if (whole.width !== w || whole.height !== h) {
      whole.width = w; whole.height = h;
      const g = whole.getContext("2d");
      g.imageSmoothingQuality = "high";
      g.drawImage(picture, 0, 0, w, h);
    }
    const side = Math.min(w, h);
    square.style.width = square.style.height = `${side}px`;
    square.style.left = `${w > h ? (w - side) * editing.at : 0}px`;
    square.style.top = `${h > w ? (h - side) * editing.at : 0}px`;
    const slide = $(".wbs-slide");
    slide.hidden = w === h;
    slide.value = String(Math.round(editing.at * 100));
  }

  function stopEditing() {
    if (editing) URL.revokeObjectURL(editing.url);
    editing = null;
    file.value = "";
  }

  file.addEventListener("change", async () => {
    const picked = file.files?.[0];
    if (!picked) return;
    say("Opening the picture…");
    try {
      const picture = await decode(picked);
      const logo = await makeLogo(picture);
      if (logo.blob.size > MAX_UPLOAD) throw new Error("Even made smaller, this picture is over 2 MB. Choose a simpler picture.");
      stopEditing();
      editing = { picture, logo, url: URL.createObjectURL(logo.blob), at: 0.5 };
      say("");
      draw();
    } catch (err) {
      file.value = "";
      say(err.message ?? "This picture could not be opened.", true);
    }
  });

  // Dragging the square along the picture.
  const crop = $(".wbs-crop");
  let drag = null;
  crop.addEventListener("pointerdown", (e) => {
    if (!editing) return;
    const whole = $(".wbs-whole"), side = Math.min(whole.width, whole.height);
    const travel = Math.max(whole.width, whole.height) - side;
    if (travel <= 0) return;
    drag = { x: e.clientX, y: e.clientY, at: editing.at, travel, across: whole.width > whole.height };
    crop.setPointerCapture(e.pointerId);
    e.preventDefault();
  });
  crop.addEventListener("pointermove", (e) => {
    if (!drag || !editing) return;
    const moved = drag.across ? e.clientX - drag.x : e.clientY - drag.y;
    editing.at = Math.min(1, Math.max(0, drag.at + moved / drag.travel));
    draw();
  });
  const endDrag = () => { drag = null; };
  crop.addEventListener("pointerup", endDrag);
  crop.addEventListener("pointercancel", endDrag);
  $(".wbs-slide").addEventListener("input", (e) => {
    if (!editing) return;
    editing.at = Number(e.target.value) / 100;
    draw();
  });

  host.addEventListener("click", async (e) => {
    const b = e.target.closest("button[data-wbs]");
    if (!b) return;
    const act = b.dataset.wbs;
    // Most of these buttons hide themselves once pressed. Focus is moved to what comes next,
    // so someone on the keyboard is not sent back to the top of the page.
    const next = (name) => { const to = button(name); if (to && !to.hidden && to.offsetParent) to.focus(); };
    if (act === "choose") { file.click(); return; }
    if (act === "cancel") { stopEditing(); say(""); draw(); next("choose"); return; }
    if (act === "remove") { $(".wbs-confirm").hidden = false; say(""); draw(); next("remove-no"); return; }
    if (act === "remove-no") { $(".wbs-confirm").hidden = true; draw(); next("remove"); return; }

    b.disabled = true;
    let done = false;
    try {
      if (act === "save" && editing) {
        say("Saving…");
        const icon = el("canvas");
        icon.width = icon.height = ICON;
        const g = icon.getContext("2d");
        g.imageSmoothingQuality = "high";
        const { picture, at } = editing;
        const side = Math.min(picture.width, picture.height);
        g.drawImage(picture, picture.width > picture.height ? (picture.width - side) * at : 0,
          picture.height > picture.width ? (picture.height - side) * at : 0, side, side, 0, 0, ICON, ICON);
        const iconBlob = await blobOf(icon, "image/png");
        await send("/api/branding", { logo: await base64(editing.logo.blob), icon: await base64(iconBlob) });
        stopEditing();
        await refreshBrand();
        say("Saved. Everyone sees the new logo now.");
      } else if (act === "remove-yes") {
        await send("/api/branding/remove");
        $(".wbs-confirm").hidden = true;
        await refreshBrand();
        say("Logo removed.");
      }
      done = true;
    } catch (err) {
      say(err.message ?? "That did not work.", true);
    } finally {
      b.disabled = false;
      draw();
      // Saved or removed: on to choosing a picture. Refused: the same button, to try again.
      if (done) next("choose");
      else if (b.offsetParent) b.focus();
    }
  });

  onBrand(() => draw());
}

const settingsStyle = el("style");
settingsStyle.textContent = `
  .wbs { display: flex; flex-direction: column; gap: 12px; }
  .wbs [hidden] { display: none !important; }
  .wbs-look { display: flex; flex-wrap: wrap; align-items: stretch; gap: 10px; padding: 14px; border: 1px solid var(--line); border-radius: 12px; background: var(--inset); }
  .wbs-head { display: flex; align-items: center; gap: 12px; padding: 10px 14px 10px 12px; background: var(--surface);
    border: 1px solid var(--line); border-radius: 10px; min-width: 0; }
  .wbs-logo { display: block; flex: none; height: 44px; width: auto; max-width: 160px; object-fit: contain; }
  .wbs-tabs { display: flex; align-items: center; gap: 14px; padding: 8px 12px; background: var(--surface); border: 1px solid var(--line); border-radius: 10px; }
  .wbs-tab { display: flex; align-items: center; gap: 8px; padding: 6px 12px; border-radius: 8px 8px 0 0; background: var(--hover);
    font-size: .74rem; color: var(--text-2); max-width: 230px; white-space: nowrap; overflow: hidden; }
  .wbs-title { overflow: hidden; text-overflow: ellipsis; }
  .wbs-big { display: flex; flex-direction: column; align-items: center; gap: 2px; font-size: .68rem; color: var(--faint); }
  .wbs .wbs-i16 { width: 16px; height: 16px; flex: none; border-radius: 3px; }
  .wbs .wbs-i32 { width: 32px; height: 32px; flex: none; border-radius: 6px; }
  .wbs-none { margin: 0; font-size: .82rem; color: var(--faint); padding: 18px; border: 1px dashed var(--line-strong); border-radius: 12px; text-align: center; }
  .wbs-edit { display: flex; flex-direction: column; gap: 8px; }
  .wbs-edit .set-hint { margin: 0; }
  .wbs-crop { position: relative; align-self: flex-start; line-height: 0; overflow: hidden; border-radius: 8px; cursor: grab; touch-action: none; user-select: none;
    background: repeating-conic-gradient(var(--raised) 0% 25%, var(--inset) 0% 50%) 0 0 / 16px 16px; border: 1px solid var(--line); }
  .wbs-crop:active { cursor: grabbing; }
  .wbs-whole { display: block; }
  /* Outside the square is dimmed, so the part that becomes the icon stands out. */
  .wbs-square { position: absolute; box-shadow: inset 0 0 0 2px var(--accent), 0 0 0 2000px rgba(0, 0, 0, .6); pointer-events: none;
    background: transparent; }
  .wbs-slide { width: min(320px, 100%); accent-color: var(--accent); }
  .wbs-row { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
  .wbs-confirm { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; padding: 12px 14px; font-size: .82rem;
    color: var(--warn); background: var(--warn-bg); border: 1px solid var(--warn-ln); border-radius: 10px; }
  .wbs-confirm span { flex: 1 1 220px; }
  .wbs-confirm button { color: var(--warn); border-color: var(--warn-ln); background: transparent; }
  .wbs-confirm button:hover:not(:disabled) { color: var(--warn); border-color: var(--warn); background: rgba(240, 197, 111, .1); }
  .wbs-said { margin: 0; min-height: 1.2em; font-size: .78rem; color: var(--dim); }
  .wbs-said.bad { color: var(--crit); }
  .wbs-said:empty { min-height: 0; }
  .wbs-rules { margin: 0; }`;
document.head.appendChild(settingsStyle);
