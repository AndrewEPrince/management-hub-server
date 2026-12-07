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

const PHONE = window.matchMedia("(max-width: 720px)");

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
    if (h === "Source sheets") {
      const boxes = [...block.querySelectorAll("input[type=text]")];
      return boxes.length ? `${boxes.filter((i) => i.value.trim()).length} of ${boxes.length} linked` : "";
    }
    return "";
  };

  function run() {
    // Re-built each time: the hub fills these sections in as it loads them.
    const list = blocks();
    const open = view.dataset.pmOpen ?? null;
    list.forEach((b, i) => { b.dataset.pmId = String(i); });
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
      item.addEventListener("click", () => { view.dataset.pmOpen = item.dataset.pmId; run(); document.getElementById("content").scrollTop = 0; });
      menu.append(item);
    }
    const note = el("p", "pm-note", "Column presets and profile layouts are set on a computer.");
    menu.append(note);
  }
  backBtn.addEventListener("click", () => { delete view.dataset.pmOpen; run(); });

  watch("settings", run);
})();

const style = document.createElement("style");
style.textContent = `
  .pm-bar, .pm-menu { display: none; }
  @media (max-width: 720px) {
    /* ---- Season ---- */
    #view-season[data-phone] { padding: 0; height: auto; }
    #view-season[data-phone] > #season-content { height: auto; padding: 0 12px 40px; }
    #view-season[data-phone] > .pm-season { display: flex; flex-direction: column; gap: 8px; padding: 10px 12px 0; }
    .pm-season .pm-back, .pm-season .pm-seg, .pm-season .pm-title { display: none; }
    .pm-season.team .pm-back { display: block; } .pm-season.team .pm-title { display: block; } .pm-season.team .pm-seg { display: grid; }
    .pm-back { align-self: flex-start; background: none; border: 1px solid var(--line); border-radius: 5px; color: var(--dim); font: inherit; font-size: 13px; padding: 6px 12px; cursor: pointer; }
    .pm-title { font-family: var(--serif); font-size: 19px; color: var(--text); }
    .pm-seg { display: grid; grid-auto-flow: column; grid-auto-columns: 1fr; border: 1px solid var(--line); border-radius: 6px; overflow: hidden; }
    .pm-seg button { padding: 9px 2px; background: none; border: 0; color: var(--dim); font: inherit; font-size: 12.5px; cursor: pointer; }
    .pm-seg button.on { background: #1b2740; color: #bcd0f5; }
    .pm-seg button[hidden] { display: none; }
    #view-season[data-phone] .sn-bar { gap: 8px; padding: 10px 0; }
    #view-season[data-phone] .sn-bar select { flex: 1 1 40%; min-width: 0; font: inherit; padding: 8px 6px; }
    #view-season[data-phone] .sn-bar .sn-sp, #view-season[data-phone] .sn-bar .sn-own { display: none; }
    #view-season[data-phone] .sn-scope { flex: 1 1 100%; }
    #view-season[data-phone] .sn-scope button { flex: 1; padding: 9px 0; }
    #view-season[data-phone] .sn-split { display: block; border: 0; }
    #view-season[data-phone] .sn-left { border: 0; padding: 0; }
    #view-season[data-phone] .sn-right { display: none; padding: 0; }
    #view-season[data-phone].pms-team .sn-left, #view-season[data-phone].pms-team .sn-bar { display: none; }
    #view-season[data-phone].pms-team .sn-right { display: block; }
    #view-season[data-phone] .sn-row .c { padding: 10px 5px; font-size: 14px; }
    #view-season[data-phone] .sn-head { display: none; }
    #view-season[data-phone]:not(.pms-sq) .sn-sq, #view-season[data-phone]:not(.pms-fx) .sn-fx, #view-season[data-phone]:not(.pms-res) .sn-res { display: none; }
    #view-season[data-phone] .sn-sq { overflow-x: auto; }
    #view-season[data-phone] .sn-sqt { min-width: 560px; }

    /* ---- Settings ---- */
    #view-settings[data-phone] { padding: 0; }
    #view-settings[data-phone] > h1 { display: none; }
    #view-settings[data-phone] .web-settabs { display: none !important; }
    #view-settings[data-phone] .set-block { display: none !important; }
    #view-settings[data-phone][data-pm-open="0"] .set-block[data-pm-id="0"], #view-settings[data-phone][data-pm-open="1"] .set-block[data-pm-id="1"],
    #view-settings[data-phone][data-pm-open="2"] .set-block[data-pm-id="2"], #view-settings[data-phone][data-pm-open="3"] .set-block[data-pm-id="3"],
    #view-settings[data-phone][data-pm-open="4"] .set-block[data-pm-id="4"], #view-settings[data-phone][data-pm-open="5"] .set-block[data-pm-id="5"],
    #view-settings[data-phone][data-pm-open="6"] .set-block[data-pm-id="6"], #view-settings[data-phone][data-pm-open="7"] .set-block[data-pm-id="7"],
    #view-settings[data-phone][data-pm-open="8"] .set-block[data-pm-id="8"], #view-settings[data-phone][data-pm-open="9"] .set-block[data-pm-id="9"] { display: block !important; padding: 12px 14px 40px; }
    #view-settings[data-phone] .set-block h2 { display: none; }
    #view-settings[data-phone] > .pm-setbar { display: flex; flex-direction: column; gap: 8px; padding: 10px 12px; border-bottom: 1px solid var(--line); }
    #view-settings[data-phone] > .pm-setbar[hidden], #view-settings[data-phone] > .pm-menu[hidden] { display: none; }
    #view-settings[data-phone] > .pm-menu { display: flex; flex-direction: column; gap: 10px; padding: 12px 12px 40px; }
    .pm-item { display: flex; align-items: center; gap: 10px; width: 100%; padding: 14px 12px; background: var(--surface); border: 1px solid var(--line); border-radius: 7px;
      color: var(--text); font: inherit; text-align: left; cursor: pointer; }
    .pm-it { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 2px; }
    .pm-it b { font-size: 15px; font-weight: 600; } .pm-it small { font-size: 12px; color: var(--faint); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .pm-item i { font-style: normal; color: var(--faint); }
    .pm-note { margin: 4px 2px; font-size: 12px; color: var(--faint); }
    #view-settings[data-phone] :is(input[type="text"], select, textarea) { font-size: 16px; }
    #view-settings[data-phone] .set-block button { padding: 10px 14px; }
    #view-settings[data-phone] .sheet-row input { width: 100%; box-sizing: border-box; }

    /* ---- the profile and scouting pop-ups: full screen, one column ---- */
    .pc-scrim, .sc-scrim { padding: 0; align-items: stretch; }
    .pc-panel, .sc-panel { width: 100%; min-height: 100%; border: 0; border-radius: 0; box-shadow: none;
      padding-top: env(safe-area-inset-top, 0px); padding-bottom: env(safe-area-inset-bottom, 0px); }
    .sc-panel { padding-left: 12px; padding-right: 12px; }
    .pc-panel .pv-main { padding: 12px 12px 40px; }
    .pc-panel .pv-top { grid-template-columns: 1fr; gap: 14px; }
    .pc-panel .pv-block, .sc-panel table { overflow-x: auto; display: block; }
    button.pc-close { padding: 8px 14px; font-size: 14px; }
  }`;
document.head.appendChild(style);
