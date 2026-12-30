// The hub's Players page, as an elevated scout sees it — a browser-version addition.
//
// The page is the hub's own (players.js, reached here as desk-players.js) and is not changed.
// This file is served under its name and hands on everything it exports. For the GM and AGMs
// that is all it does.
//
// While the "Off season" box is checked an elevated scout is sent no MMR or keeper round (in
// season they are, and none of this is done: see hub-access.js). The spreadsheet's columns for
// them are dealt with where the table is (hub-playertable.js). What is left is the page's own
// text that names an MMR whether or not there is one: the figure after a pinned player's
// tier, the one in the side list beside a profile, "— MMR" in a profile's header, and the MMR
// line of the career trend. Each is taken out as the page draws it, and the career trend's
// MMR is left out of what a profile can be set to show. And an empty page tells the GM to run
// a sync from Settings: an elevated scout has neither, so theirs says whose players it shows.
import * as desk from "./desk-players.js";
import { ELEVATED, hidesMmr } from "./web-access.js";

export * from "./desk-players.js";

/** The sections and the stats inside each, for whoever offers the choice. */
export function profileParts() {
  const parts = desk.profileParts();
  if (!hidesMmr()) return parts;
  return parts.map((p) => (p.key === "trend" ? { ...p, stats: p.stats.filter((s) => s.key !== "mmr") } : p));
}

if (ELEVATED) {
  const host = document.getElementById("players-content");
  const noMmr = () => {
    for (const el of host.querySelectorAll(".pv-mmr")) el.remove();
    for (const el of host.querySelectorAll(".pv-pinmeta")) {
      const tier = el.textContent.split(" · ")[0];
      if (el.textContent !== tier) el.textContent = tier;
    }
    for (const el of host.querySelectorAll(".pv-head .pv-sub"))
      if (/\bMMR$/.test(el.textContent.trim())) el.remove();
    for (const el of host.querySelectorAll(".pv-crow .pv-ck"))
      if (el.textContent.trim() === "MMR") el.closest(".pv-crow").remove();
  };
  const tidy = () => {
    if (hidesMmr()) noMmr();
    const empty = host.querySelector(":scope > p.hint");
    if (empty?.textContent.includes("run a sync")) empty.textContent = "There are no players in your tiers to show yet.";
  };
  if (host) new MutationObserver(tidy).observe(host, { childList: true, subtree: true });
}
