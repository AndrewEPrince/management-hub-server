/**
 * Every tier's colour, and what puts it on screen.
 *
 * The league gives each tier a colour of its own, and a tier's name is shown in that colour
 * wherever it appears. The colours are the league's, so they are fixed here rather than being
 * a setting.
 *
 * The GM's pages are the desktop hub's own, which the server does not change, so the colour
 * cannot be written into their markup. Instead each page says where tier names sit (see
 * paintTiers), and every tier name found there is wrapped in a span that carries the colour.
 * The page's own text is left exactly as it was: only an element is added around the name.
 */

export const TIER_COLORS = Object.freeze({
  Amateur: "#F3A9A9",
  Contender: "#D64694",
  Prospect: "#E67E22",
  Challenger: "#CEB337",
  Rival: "#2ECC71",
  Veteran: "#33FFDA",
  Elite: "#3498DB",
  Master: "#9B59B6",
  Premier: "#D600D6",
  Legend: "#D8D7D9",
});

// "Vet" is how the tier is often written; the league's sheets call it Veteran.
const ALIASES = { vet: "Veteran" };
const byLower = new Map(Object.keys(TIER_COLORS).map((n) => [n.toLowerCase(), n]));

/** The tier a name refers to, in the league's spelling, or null. Any case. */
export function tierOf(name) {
  const key = String(name ?? "").trim().toLowerCase();
  return byLower.get(key) ?? ALIASES[key] ?? null;
}

/**
 * A tier's colour, or null for a name that is not a coloured tier.
 *
 * It comes back as the stylesheet's --tier-* token, with the league's colour behind it for a
 * page without one. The light theme redefines those tokens a shade darker, since several of
 * the league's colours (Veteran, Legend, Amateur) are pale enough to vanish on white. Every
 * caller puts the colour into CSS, so the token is resolved there and follows the theme.
 */
export function tierColor(name) {
  const tier = tierOf(name);
  return tier ? `var(--tier-${tier.toLowerCase()}, ${TIER_COLORS[tier]})` : null;
}

const NAMES = [...Object.keys(TIER_COLORS), ...Object.keys(ALIASES)]
  .sort((a, b) => b.length - a.length).join("|");

// A tier name at the very start of a label. What follows has to be the end of the text, a
// separator ("Elite · R2 keeper", "Elite (S27)") or a number ("Elite 4 Dec", a tryout
// session) — never a further word, so a team called "Master Blasters" is left alone.
const LEADING = new RegExp(`^(\\s*)(${NAMES})(?=\\s*$|\\s*[·•|:,(\\-–—]|\\s+\\d)`, "i");

// A tier named somewhere in a sentence ("is on the Elite shortlist"). Capitalised as the
// league writes it, and the full name only: in running text "vet" or "master" is an ordinary
// word far more often than a tier.
const IN_TEXT = new RegExp(`(?<![\\w-])(${Object.keys(TIER_COLORS).join("|")})(?![\\w-])`, "g");

const STYLE = `
  span.tierc { color: var(--tierc) !important; }
  select.tierc-sel { color: var(--tierc) !important; }
`;

/**
 * Colours tier names on this page from now on, as it changes.
 *
 * @param {{ lead?: string[], text?: string[] }} where
 *   lead: elements whose text STARTS with a tier name — a tier label on its own ("Elite"), or
 *         one followed by more ("Elite · R2 keeper", "Elite" then a count). Only that first
 *         name is coloured.
 *   text: elements whose text may name a tier anywhere, such as a message. Every tier
 *         named in them is coloured.
 * Every <select> is also looked at: an option that is a tier is shown in its colour, and so
 * is the closed box while that option is chosen.
 */
export function paintTiers({ lead = [], text = [] } = {}) {
  addStyle();
  const leadSel = lead.join(", ");
  const textSel = text.join(", ");

  const paint = (root) => {
    if (!(root instanceof Element)) return;
    for (const el of within(root, leadSel)) paintLead(el);
    for (const el of within(root, textSel)) paintText(el);
    for (const el of within(root, "select")) paintSelect(el);
  };

  // Only what changed is looked at again: the element a change happened in, everything in
  // it, and the labels around it.
  let pending = new Set();
  let queued = false;
  const flush = () => {
    queued = false;
    const roots = pending;
    pending = new Set();
    for (const root of roots) if (root.isConnected) paint(root);
    // What was just wrapped changed the page too; that is not a change to look at again.
    observer.takeRecords();
  };
  const observer = new MutationObserver((records) => {
    for (const r of records) {
      const target = r.target.nodeType === Node.TEXT_NODE ? r.target.parentElement : r.target;
      if (target) pending.add(target);
    }
    if (!queued) { queued = true; queueMicrotask(flush); }
  });
  observer.observe(document.body, { childList: true, subtree: true, characterData: true });

  // A select's own box follows whichever option is chosen.
  document.addEventListener("change", (e) => { if (e.target instanceof HTMLSelectElement) paintSelect(e.target); }, true);

  paint(document.body);
  observer.takeRecords();
}

/**
 * Colours the tier named at `offset` in an element's text, for a line the server's own code
 * builds out of several parts ("Kirin · Elite · Solar"), where only one part is the tier.
 * Safe to call again and again: once coloured, nothing is left there to colour.
 */
export function colorTierAt(el, offset, name) {
  const node = el && firstText(el);
  if (!node || !tierColor(name) || node.nodeValue.substr(offset, name.length) !== name) return;
  const next = node.nodeValue.charAt(offset + name.length);
  if (next && /[\w-]/.test(next)) return;
  addStyle();
  wrap(node, offset, name);
}

function addStyle() {
  if (document.getElementById("tierc-style")) return;
  const style = document.createElement("style");
  style.id = "tierc-style";
  style.textContent = STYLE;
  document.head.append(style);
}

/** The root itself if it matches, whatever matches inside it, and the nearest matching
 * element around it (a change deep inside a label is a change to that label). */
function within(root, selector) {
  if (!selector) return [];
  const found = new Set(root.querySelectorAll(selector));
  const around = root.closest(selector);
  if (around) found.add(around);
  return found;
}

function paintLead(el) {
  const node = firstText(el);
  if (!node || node.parentElement?.closest("span.tierc")) return;
  const m = LEADING.exec(node.nodeValue);
  if (m) wrap(node, m[1].length, m[2]);
}

function paintText(el) {
  const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
  const nodes = [];
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    if (!n.parentElement?.closest("span.tierc, textarea, script, style")) nodes.push(n);
  }
  for (let node of nodes) {
    // Each wrap splits the text, so carry on in the part after the name just wrapped.
    for (;;) {
      IN_TEXT.lastIndex = 0;
      const m = IN_TEXT.exec(node.nodeValue);
      if (!m) break;
      node = wrap(node, m.index, m[1]);
      if (!node) break;
    }
  }
}

/** Puts the tier name found at `start` in `node` into a coloured span. Returns the text that
 * follows it, if any. */
function wrap(node, start, name) {
  const color = tierColor(name);
  if (!color) return null;
  // In a flex or grid box, every piece of text split off becomes an item of its own, with the
  // box's gap between them ("Against  Elite  peers"). There the text is first put in a plain
  // span of its own, so it stays one item.
  const splits = start > 0 || node.nodeValue.length > start + name.length;
  const parent = node.parentElement;
  if (splits && parent && !parent.classList.contains("tierc-run") && /flex|grid/.test(getComputedStyle(parent).display)) {
    const run = document.createElement("span");
    run.className = "tierc-run";
    node.replaceWith(run);
    run.append(node);
  }
  const middle = start ? node.splitText(start) : node;
  const after = middle.nodeValue.length > name.length ? middle.splitText(name.length) : null;
  const span = document.createElement("span");
  span.className = "tierc";
  span.style.setProperty("--tierc", color);
  middle.replaceWith(span);
  span.append(middle);
  return after;
}

function firstText(el) {
  const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
  for (let n = walker.nextNode(); n; n = walker.nextNode()) if (n.nodeValue.trim()) return n;
  return null;
}

function paintSelect(select) {
  let any = false;
  for (const option of select.options) {
    const color = tierColor(option.textContent);
    if (color) { option.style.color = color; any = true; }
    else if (option.style.color) option.style.color = "";
  }
  if (!any) return;
  // Options that are not tiers ("All tiers") keep the page's own colour in the open list.
  for (const option of select.options) if (!option.style.color) option.style.color = "var(--text, #e7ebee)";
  const chosen = tierColor(select.selectedOptions[0]?.textContent);
  select.classList.toggle("tierc-sel", !!chosen);
  if (chosen) select.style.setProperty("--tierc", chosen);
}
