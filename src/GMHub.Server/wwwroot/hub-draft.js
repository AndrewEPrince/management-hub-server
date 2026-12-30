// The hub's Draft board, as an elevated scout sees it — a browser-version addition.
//
// The board is the hub's own (draft.js, reached here as desk-draft.js) and is not changed.
// This file is served under its name and hands on what it exports. An elevated scout has no
// Invites page, so the lines that speak of it, or of the desktop's "Roster Planner", are put
// in words that suit them. And while the "Off season" box is checked they are sent no MMR or
// keeper round and their "Still available" list comes from the server in name order: then,
// as the board is drawn, the two empty columns are taken out of each row (hub-elevated.css
// closes the gap they leave) and the heading says the order the list is really in. In season
// the board's figures and order are an AGM's. For the GM and AGMs nothing is touched.
import { ELEVATED, hidesMmr } from "./web-access.js";

export * from "./desk-draft.js";

if (ELEVATED) {
  const host = document.getElementById("draft-content");
  // Text is only written when it differs, so tidying never sets itself off again.
  const say = (el, text) => { if (el.textContent !== text) el.textContent = text; };
  const tidy = () => {
    if (hidesMmr()) {
      for (const el of host.querySelectorAll(".df-mmr, .df-kpr")) el.remove();
      for (const el of host.querySelectorAll(".df-hn"))
        if (el.textContent.includes("best MMR first")) say(el, "everyone else undrafted in this tier, by name");
    }
    for (const el of host.querySelectorAll(".hint.quiet"))
      if (el.textContent.includes("Roster Planner")) say(el, "Nothing on this tier's shortlist yet. Add candidates in Team Builder.");
    const status = host.querySelector(".df-status");
    if (status && !status.querySelector(".err")) {
      const words = status.textContent;
      // Their page does not read the Contracts sheet (that is a sync, the GM's and AGMs'):
      // watching reads the board again from the server, which has whatever those have brought in.
      if (words.includes("Invites tab")) status.innerHTML = words.replace(/\s*[—-]\s*it refreshes the Invites tab too\./, ".").replace("check the Contracts sheet", "read this board again").replace("Watch draft", "<strong>Watch draft</strong>");
      else if (words.includes("Invites are updating too.")) say(status, words.replace(/\s*Invites are updating too\./, "").replace(/^Checked /, "Read again at "));
    }
    // The count beside the tiers is theirs: over the tiers they hold, not the whole league.
    const pool = host.querySelector(".df-pool");
    if (pool && pool.textContent.includes("league-wide")) {
      const n = parseInt(pool.textContent, 10);
      say(pool, Number.isFinite(n) ? `${n} draft eligible in your tiers` : "");
    }
  };
  if (host) new MutationObserver(tidy).observe(host, { childList: true, subtree: true });
}
