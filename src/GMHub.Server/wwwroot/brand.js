/**
 * The franchise's logo, for the server's own pages: the sign-in card, the scouting page and
 * the Team page. (The hub's pages have their own, hub-brand.js.)
 *
 * With no logo uploaded, nothing here changes anything: every page looks as it always has.
 */

let brand = { franchise: null, hasLogo: false, version: null };
let asked = null;

/** What the server says about the logo: { franchise, hasLogo, version }. Asked once, then kept. */
export function loadBrand() {
  asked ??= fetch("/api/branding", { cache: "no-store" })
    .then((res) => (res.ok ? res.json() : null))
    .then((b) => { if (b) brand = b; tabLook(); return brand; })
    .catch(() => brand);
  return asked;
}

export const currentBrand = () => brand;

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

/** The logo as an <img>, `height` pixels tall, or nothing when there is no logo. */
export function logoImg(height, cls = "brand-logo") {
  if (!brand.hasLogo) return "";
  return `<img class="${cls}" src="/branding/logo?v=${encodeURIComponent(brand.version)}" alt="" style="height:${height}px">`;
}

/** The logo and the franchise's name, for the start of a page's top line. Empty with no logo. */
export function brandLine() {
  if (!brand.hasLogo) return "";
  return `<span class="who-brand">${logoImg(22)}<span>${esc(brand.franchise ?? "")}</span></span>`;
}

/** The tab: the franchise's name in its title and the logo's icon beside it, only while there is a logo. */
function tabLook() {
  const base = document.documentElement.dataset.baseTitle ??= document.title;
  document.title = brand.hasLogo && brand.franchise ? `${brand.franchise} · GM Hub` : base;
  for (const rel of ["icon", "apple-touch-icon"]) {
    let link = document.head.querySelector(`link[rel="${rel}"]`);
    if (!brand.hasLogo) { link?.remove(); continue; }
    if (!link) { link = document.createElement("link"); link.rel = rel; document.head.append(link); }
    link.href = `/branding/icon?v=${encodeURIComponent(brand.version)}`;
  }
}

/**
 * Asks again after the server said the logo or the franchise's name changed, and redraws every top line already on
 * the page. Returns whether anything changed.
 */
export async function refreshBrand() {
  asked = null;
  const before = brand;
  await loadBrand();
  // A new logo, or the same logo under a new franchise name.
  if (brand.version === before.version && brand.franchise === before.franchise) return false;
  for (const line of document.querySelectorAll(".team .who")) {
    line.querySelector(".who-brand")?.remove();
    if (brand.hasLogo) line.insertAdjacentHTML("afterbegin", brandLine());
  }
  return true;
}
