// Tier names in their tier's colour across the GM's pages (see tier-colors.js). These are the
// places the hub's pages, and the server's own screens among them, put a tier's name. The
// server serves this file as scripts/web-tiers.js.
import { paintTiers } from "./tier-colors.js";

paintTiers({
  lead: [
    // Roster Planner, Current Rosters (rail, cards, phone) and the phone planner
    ".ri-tier", ".ph-who > h2", ".ph-tier", ".pl-tier", ".h-tier",
    // Season: My franchise's Tier column, and the selected team's header
    ".sn-row .tier", ".sn-head > .sn-meta",
    // Draft board
    ".bd-tier", ".bd-bandtier",
    // Tryouts
    ".ty-thead > span:first-child", ".ty-tag", ".ty-result .tr", ".ty-sess", ".ty-title", ".ty-meta",
    // Invites
    ".iv-th",
    // Longlist and the scouting view
    "button.ll-opt[data-filter^='tier:']", ".ll-meta", ".ll-result .tr", ".ll-hist td.dim",
    ".sc-head > .sc-meta", ".sc-tline > .sc-meta", ".sc-seasons > div.dim:not(.ell)",
    // Players: tier chips, pins, list rows, the profile, its seasons, and the table's tier columns
    ".pv-chip", ".pv-pinmeta", ".pv-meta", ".pv-head > .pv-sub", "td.pv-tier", ".tb-grid .tb-cell.t",
    // Trade board
    ".tc-tier", ".tp-tier",
    // Phone lists and the phone off season
    ".ph-dim", ".ph-act > small", ".po-dd > span",
  ],
  text: [
    // Lines that name a tier mid-sentence: "was Master", "added to Elite", "Add to the Elite
    // shortlist", "against Elite peers". Only lines with no player or team name in them:
    // someone called "Legend" is not a tier. (So not the messages after adding a player; the
    // phone Season title colours its tier itself, in web-more.js.)
    ".pl-prior", ".ty-sl", ".ph-lbl", ".sc-block > h2", ".pv-block > h2",
  ],
});
