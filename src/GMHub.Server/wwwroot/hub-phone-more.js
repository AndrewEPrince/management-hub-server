// Season and Settings on a phone — a browser-version addition.
//
// Like the Off Season pages, these keep the hub's own pages and rearrange them: a bar beside
// the page (outside what the hub redraws) holds the choices, and what is open is a class on
// the page's outer element.
//
// Season opens on the standings. Tapping a team opens that team on its own, with a tab each
// for its squad, its schedule and its results, and a way back.
//
// Settings becomes a menu of its sections, each opening on its own screen. Players and
// Player profiles are not offered on a phone at all: those are set on a computer.

import { colorTierAt } from "./tier-colors.js";
// The Settings section that is open is kept through a reload (see hub-stay.js).
import { keep, kept } from "./web-stay.js";

const PHONE = window.matchMedia("(max-width: 760px)");

const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
};
const say = (node, text) => { if (node && node.textContent !== text) node.textContent = text; };

function watch(name, run) {
  const view = document.getElementById(`view-${name}`);
  const host = document.getElementById(`${name}-content`) ?? view;
  if (!view || !host) return null;
  let queued = false;
  const go = () => { queued = false; view.toggleAttribute("data-phone", PHONE.matches); if (PHONE.matches) run(view, host); };
  const later = () => { if (!queued) { queued = true; setTimeout(go, 0); } };
  new MutationObserver(later).observe(host, { childList: true, subtree: true, attributes: true, attributeFilter: ["class", "style", "hidden"] });
  host.addEventListener("change", later);
  PHONE.addEventListener("change", go);
  go();
  return { view, host };
}

// ================================ Season ================================

(() => {
  const view = document.getElementById("view-season");
  const host = document.getElementById("season-content");
  if (!view || !host) return;

  const bar = el("div", "pm-bar pm-season");
  const back = el("button", "pm-back", "‹ All teams");
  const seg = el("div", "pm-seg");
  const TABS = [["sq", "Squad"], ["fx", "Schedule"], ["res", "Results"]];
  for (const [key, label] of TABS) {
    const b = el("button", null, label);
    b.dataset.tab = key;
    b.addEventListener("click", () => choose(key));
    seg.append(b);
  }
  const title = el("div", "pm-title");
  bar.append(back, title, seg);
  host.before(bar);

  function choose(key) {
    for (const [k] of TABS) view.classList.toggle(`pms-${k}`, k === key);
    for (const b of seg.children) b.classList.toggle("on", b.dataset.tab === key);
  }
  choose("sq");

  const open = (on) => {
    view.classList.toggle("pms-team", on);
    bar.classList.toggle("team", on);
    if (on) choose("sq");
    document.getElementById("content").scrollTop = 0;
  };
  back.addEventListener("click", () => open(false));
  // Any row of the standings is a team: tapping one opens it. The hub does the selecting.
  host.addEventListener("click", (e) => { if (PHONE.matches && e.target.closest(".sn-row")) open(true); }, true);

  watch("season", () => {
    const head = host.querySelector(".sn-head h1")?.textContent ?? "";
    const meta = [...host.querySelectorAll(".sn-head .sn-meta")].map((m) => m.textContent.trim()).filter(Boolean).join(" · ");
    say(title, view.classList.contains("pms-team") ? `${head}${meta ? ` · ${meta}` : ""}` : "");
    // The tier, the part after the team's name, in its colour.
    if (view.classList.contains("pms-team") && meta) colorTierAt(title, head.length + 3, meta.split(" · ")[0]);
    // With no schedule published the tab would be empty, so it is not offered.
    seg.querySelector('[data-tab="fx"]').hidden = !host.querySelector(".sn-fx");
    if (view.classList.contains("pms-team") && !host.querySelector(".sn-head")) say(title, "Pick a team");
  });
})();

// ================================ Settings ================================

(() => {
  const view = document.getElementById("view-settings");
  if (!view) return;

  const menu = el("div", "pm-menu");
  const back = el("div", "pm-bar pm-setbar");
  const backBtn = el("button", "pm-back", "‹ Settings");
  const label = el("div", "pm-title");
  back.append(backBtn, label);
  back.hidden = true;
  view.prepend(back, menu);

  const OFF = new Set(["web-set-players", "web-set-profiles"]);   // set on a computer
  const blocks = () => [...view.querySelectorAll(".set-block")].filter((b) => !OFF.has(b.id) && b.style.display !== "none");

  const summary = (block) => {
    const h = block.querySelector("h2")?.textContent.trim();
    const box = block.querySelector('input[type="checkbox"]');
    if (h === "Sync") return `${box?.checked ? "Automatic" : "Manual"}${view.querySelector("#sync-status, .status-sync")?.textContent ? "" : ""}`;
    if (h === "Server updates") return block.querySelector("input[type=checkbox]")?.checked ? "Installed automatically" : "Notified, installed by you";
    if (h === "My franchise") return block.querySelector("select")?.selectedOptions?.[0]?.textContent ?? "";
    if (h === "Off season") return box?.checked ? "On" : "Off";
    if (h === "Franchise logo") return block.dataset.brand ? "Shown on every page" : "None yet";
    // How many criteria scouts rate on (hub-criteria.js writes it on the section).
    if (h === "Scouting") return block.dataset.criteria ?? "";
    if (h === "Theme") return document.documentElement.dataset.theme === "light" ? "Light" : "Dark";
    if (h === "Backdrop") {
      // The GM sees the chosen kind's button; everyone else sees "The GM has chosen <b>…</b>".
      const pick = block.querySelector('.gm-kinds button[aria-pressed="true"] b, .gm-now b')?.textContent.trim();
      return pick ?? "";
    }
    if (h === "Source sheets") {
      const boxes = [...block.querySelectorAll("input[type=text]")];
      return boxes.length ? `${boxes.filter((i) => i.value.trim()).length} of ${boxes.length} linked` : "";
    }
    return "";
  };

  // The open section by its heading, which is what is kept through a reload. The sections
  // are numbered afresh each time (below) and more arrive as the page loads, so a number
  // alone would come to mean another section; the heading always means the same one. A
  // section this person is not shown (the GM's, for an AGM) is simply never found: the menu
  // stays.
  const titleOf = (block) => block?.querySelector("h2")?.textContent.trim() ?? "";
  let openTitle = typeof kept("ph-settings") === "string" ? kept("ph-settings") : null;

  function run() {
    // Re-built each time: the hub fills these sections in as it loads them.
    const list = blocks();
    list.forEach((b, i) => { b.dataset.pmId = String(i); });
    if (openTitle) {
      const block = list.find((b) => titleOf(b) === openTitle);
      if (block) view.dataset.pmOpen = block.dataset.pmId; else delete view.dataset.pmOpen;
    }
    const open = view.dataset.pmOpen ?? null;
    if (open != null && !list.some((b) => b.dataset.pmId === open)) delete view.dataset.pmOpen;
    back.hidden = view.dataset.pmOpen == null;
    say(label, list.find((b) => b.dataset.pmId === view.dataset.pmOpen)?.querySelector("h2")?.textContent ?? "");
    menu.hidden = view.dataset.pmOpen != null;
    const want = list.map((b) => `${b.dataset.pmId}|${b.querySelector("h2")?.textContent}|${summary(b)}`).join("\n");
    if (menu.dataset.sig === want) return;
    menu.dataset.sig = want;
    menu.textContent = "";
    for (const b of list) {
      const item = el("button", "pm-item");
      item.dataset.pmId = b.dataset.pmId;
      const text = el("span", "pm-it");
      text.append(el("b", null, b.querySelector("h2")?.textContent ?? ""), el("small", null, summary(b)));
      item.append(text, el("i", null, "›"));
      item.addEventListener("click", () => {
        view.dataset.pmOpen = item.dataset.pmId;
        openTitle = titleOf(b) || null;
        keep("ph-settings", openTitle);
        run(); document.getElementById("content").scrollTop = 0;
      });
      menu.append(item);
    }
    const note = el("p", "pm-note", "Column presets and profile layouts are set on a computer.");
    menu.append(note);
  }
  backBtn.addEventListener("click", () => { delete view.dataset.pmOpen; openTitle = null; keep("ph-settings", null); run(); });

  watch("settings", run);
})();

const style = document.createElement("style");
style.textContent = `
  .pm-bar, .pm-menu { display: none; }
  @media (max-width: 760px) {
    /* ---- shared: the way back, a title, segmented tabs ---- */
    .pm-back { align-self: flex-start; display: inline-flex; align-items: center; gap: 6px; min-height: 0; height: 40px; padding: 0 4px; margin: 0 -4px; background: none; border: 0;
      color: var(--accent); font: inherit; font-size: .9rem; font-weight: 500; white-space: nowrap; cursor: pointer; }
    .pm-back:hover:not(:disabled) { background: none; border-color: transparent; color: var(--accent-soft); text-decoration: underline; text-underline-offset: 2px; }
    .pm-title { font-size: 1.05rem; font-weight: 650; letter-spacing: -.03em; color: var(--text); min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .pm-seg { display: flex; gap: 4px; padding: 3px; border-radius: 9px; background: rgba(0, 0, 0, .2); }
    .pm-seg button { flex: 1; min-height: 0; padding: 8px 6px; background: transparent; border: 0; border-radius: 7px; color: var(--faint); font: inherit; font-size: .75rem; font-weight: 550; cursor: pointer; }
    .pm-seg button.on { color: var(--seg-on-tx); background: var(--seg-on); box-shadow: inset 0 0 0 1px rgba(var(--tint), .05); }
    .pm-seg button[hidden] { display: none; }
    /* A black wash on a white page reads as a heavy grey slab; a faint ink wash keeps the white chosen button standing out. */
    :root[data-theme="light"] .pm-seg { background: rgba(var(--tint), .06); }

    /* ---- Season ---- */
    #view-season[data-phone] { padding: 0; height: auto; }
    #view-season[data-phone] > #season-content { height: auto; padding: 0 14px 40px; }
    #view-season[data-phone] > .pm-season { display: flex; flex-direction: column; gap: 8px; padding: 10px 14px 0; }
    .pm-season .pm-back, .pm-season .pm-seg, .pm-season .pm-title { display: none; }
    .pm-season.team { position: sticky; top: 0; z-index: 10; padding-bottom: 10px; background: rgba(var(--ground), .86); backdrop-filter: blur(14px); border-bottom: 1px solid var(--line); }
    .pm-season.team .pm-back { display: inline-flex; } .pm-season.team .pm-title { display: block; white-space: normal; } .pm-season.team .pm-seg { display: flex; }
    #view-season[data-phone] .sn-bar { gap: 8px; padding: 10px 0; }
    /* The desktop's small selects (30px, chevron pinned 12px from the top) are too short to tap;
       these are the main way to change tier and season, so they get a phone-sized box, and the
       chevron is centred the way the shell's own selects do it. The League / My franchise track
       around 34px buttons comes out the same 40px. */
    #view-season[data-phone] .sn-bar select { flex: 1 1 40%; min-width: 0; font-size: 16px; min-height: 40px; padding: 8px 30px 8px 11px; border-radius: 10px;
      background-position: calc(100% - 14px) calc(50% - 2px), calc(100% - 9px) calc(50% - 2px); }
    #view-season[data-phone] .sn-bar .sn-sp, #view-season[data-phone] .sn-bar .sn-own { display: none; }
    #view-season[data-phone] .sn-scope { flex: 1 1 100%; width: 100%; display: flex; }
    #view-season[data-phone] .sn-scope button { flex: 1; text-align: center; min-height: 34px; padding: 8px 6px; }
    /* The panel keeps its card look on a phone, so what is in it needs an inset or it runs into
       the rounded edges. The standings rows pad their own cells, so that list needs only a
       little; the team panes get the full inset, and a gap below the sticky bar. */
    #view-season[data-phone] .sn-split { display: block; border: 0; }
    #view-season[data-phone] .sn-left { border: 0; padding: 4px 8px 12px; }
    #view-season[data-phone] .sn-left > .sn-tot, #view-season[data-phone] .sn-left > .hint { padding: 0 5px; }
    #view-season[data-phone] .sn-right { display: none; padding: 14px 14px 16px; }
    #view-season[data-phone].pms-team .sn-left, #view-season[data-phone].pms-team .sn-bar { display: none; }
    #view-season[data-phone].pms-team .sn-right { display: block; }
    #view-season[data-phone].pms-team .sn-split { margin-top: 12px; }
    /* That inset costs the tables some width, so the figure columns (sized for the desktop's
       smaller text) give back their slack to the team and opponent names. In the standings the
       W-L and win % columns hug their widest figure, with a floor that fits the usual "41–15"
       and "73.2%", so the team and franchise names keep the desktop's split and come out a
       little wider than before the inset; an unbeaten "100.0%" widens its column, not clips. */
    #view-season[data-phone] .sn-tbl.league { grid-template-columns: 28px minmax(0, 1.15fr) minmax(0, .85fr) minmax(52px, max-content) minmax(54px, max-content); }
    #view-season[data-phone] .sn-tbl.mine { grid-template-columns: 108px minmax(0, 1fr) 54px 60px 56px; }
    #view-season[data-phone] .sn-m { grid-template-columns: 34px minmax(0, 1.15fr) minmax(0, 1fr) 40px 48px; }
    #view-settings[data-phone] select { min-height: 40px; }
    #view-season[data-phone] .sn-row .c { padding: 10px 5px; font-size: .88rem; }
    #view-season[data-phone] .sn-head { display: none; }
    #view-season[data-phone]:not(.pms-sq) .sn-sq, #view-season[data-phone]:not(.pms-fx) .sn-fx, #view-season[data-phone]:not(.pms-res) .sn-res { display: none; }
    #view-season[data-phone] .sn-sq { overflow-x: auto; }
    /* One tab shows at a time here, so the gaps that space the desktop's stacked sections would
       only leave an empty band at the bottom of the card. */
    #view-season[data-phone] .sn-sq, #view-season[data-phone] .sn-fx { margin-bottom: 0; }
    #view-season[data-phone] .sn-res { margin-top: 0; }
    #view-season[data-phone] .sn-sqt { min-width: 560px; }

    /* ---- Settings: a menu of sections, one open at a time ---- */
    #view-settings[data-phone] { padding: 0; }
    #view-settings[data-phone] > h1 { display: none; }
    #view-settings[data-phone] .web-settabs { display: none !important; }
    #view-settings[data-phone] .set-block { display: none !important; }
    #view-settings[data-phone][data-pm-open="0"] .set-block[data-pm-id="0"], #view-settings[data-phone][data-pm-open="1"] .set-block[data-pm-id="1"],
    #view-settings[data-phone][data-pm-open="2"] .set-block[data-pm-id="2"], #view-settings[data-phone][data-pm-open="3"] .set-block[data-pm-id="3"],
    #view-settings[data-phone][data-pm-open="4"] .set-block[data-pm-id="4"], #view-settings[data-phone][data-pm-open="5"] .set-block[data-pm-id="5"],
    #view-settings[data-phone][data-pm-open="6"] .set-block[data-pm-id="6"], #view-settings[data-phone][data-pm-open="7"] .set-block[data-pm-id="7"],
    #view-settings[data-phone][data-pm-open="8"] .set-block[data-pm-id="8"], #view-settings[data-phone][data-pm-open="9"] .set-block[data-pm-id="9"] {
      display: block !important; margin: 0; padding: 16px 14px 40px; max-width: none; border: 0; border-radius: 0; background: none; box-shadow: none; }
    /* Over a franchise backdrop the open section needs its own ground, or the pattern and logo
       run through the text; on a desktop the same section already sits in a solid card. Under
       glass --surface is part see-through, so the glass look still carries. */
    :root.gm-has-backdrop #view-settings[data-phone] .set-block[data-pm-id] { background: var(--surface); }
    :root.gm-has-backdrop #view-settings[data-phone] > .pm-setbar { background: rgb(var(--ground)); }
    #view-settings[data-phone] .set-block h2 { display: none; }
    #view-settings[data-phone] > .pm-setbar { position: sticky; top: 0; z-index: 10; display: flex; align-items: center; gap: 10px; height: 56px; padding: 0 14px;
      border-bottom: 1px solid var(--line); background: rgba(var(--ground), .86); backdrop-filter: blur(14px); }
    .pm-setbar .pm-back { flex: none; align-self: center; }
    .pm-setbar .pm-title { flex: 1; }
    #view-settings[data-phone] > .pm-setbar[hidden], #view-settings[data-phone] > .pm-menu[hidden] { display: none; }
    #view-settings[data-phone] > .pm-menu { display: grid; gap: 6px; padding: 14px 14px 40px; }
    .pm-item { display: flex; align-items: center; gap: 12px; width: 100%; min-height: 0; padding: 14px 16px; border: 1px solid var(--line); border-radius: 12px;
      background: var(--surface); color: var(--text); font: inherit; text-align: left; cursor: pointer; }
    .pm-item:hover:not(:disabled) { background: var(--hover); border-color: var(--line-strong); color: var(--text); }
    .pm-it { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 2px; }
    .pm-it b { font-size: .9rem; font-weight: 650; } .pm-it small { font-size: .76rem; color: var(--faint); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .pm-it small:empty { display: none; }
    .pm-item i { font-style: normal; color: var(--faint); font-size: 1.2rem; line-height: 1; }
    .pm-note { margin: 8px 2px 0; font-size: .78rem; color: var(--faint); }
    #view-settings[data-phone] :is(input[type="text"], select, textarea) { font-size: 16px; }
    #view-settings[data-phone] .set-block button { min-height: 40px; }
    /* The logo crop slider gets the same finger-tall band as the Backdrop sliders; the
       background stays on the content box so the track still draws 4px thick. */
    #view-settings[data-phone] .wbs-slide { height: 4px; padding: 18px 0; margin: 0; box-sizing: content-box; background-clip: content-box; }
    #view-settings[data-phone] .sheet-row input { width: 100%; box-sizing: border-box; }

    /* ---- the profile and scouting pop-ups: full screen, one column ---- */
    /* Stretching would hold the panel to one screen and let a long card spill onto the veil;
       starting at the top lets it grow with its content while min-height still fills a short one. */
    .pc-scrim, .sc-scrim { padding: 0; align-items: flex-start; }
    .pc-panel, .sc-panel { width: 100%; min-height: 100%; border: 0; border-radius: 0; box-shadow: none;
      padding-top: env(safe-area-inset-top, 0px); padding-bottom: env(safe-area-inset-bottom, 0px); }
    .sc-panel { padding: max(14px, env(safe-area-inset-top, 0px)) 14px max(28px, env(safe-area-inset-bottom, 0px)); }
    /* Full screen, these cards are two or three screens long, and their only way out was at the very top. The
       close is pinned to the corner of the screen instead, so it is there however far down the card is read. The
       backdrop's blur goes (the card covers it whole): a blurred box would hold the pinned button to itself, and
       it would scroll away with the rest. The heads leave room so nothing runs under the button. */
    .pc-scrim, .sc-scrim { backdrop-filter: none; overscroll-behavior: contain; }
    .pc-panel, .sc-panel { animation: none; transform: none; }
    .pc-panel button.pc-close, .sc-panel button.sc-close { position: fixed; z-index: 3; top: calc(8px + var(--vv-top, 0px) + env(safe-area-inset-top, 0px)); right: calc(10px + env(safe-area-inset-right, 0px));
      width: 40px; height: 40px; min-height: 0; padding: 0; display: grid; place-items: center; border-radius: 50%; border: 1px solid var(--line-strong);
      background: var(--raised); color: var(--text-2); box-shadow: var(--shadow-pop); font-size: 15px; line-height: 1; }
    .pc-panel .pv-head, .sc-panel .sc-head { padding-right: 48px; }
    .pc-panel .pv-main { padding: 14px 14px 40px; }
    .pc-panel .pv-top { grid-template-columns: 1fr; gap: 14px; }
    .pc-panel .pv-block, .sc-panel table { overflow-x: auto; display: block; }
    .sc-panel .sc-seasons, .sc-panel table, .pc-panel .pv-block { overscroll-behavior-x: contain; }
  }`;
document.head.appendChild(style);
