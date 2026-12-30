// The hub's scouting card, as an elevated scout sees it — a browser-version addition.
//
// The card is the hub's own (scouting.js, reached here as desk-scouting.js) and is not
// changed. This file is served under its name and hands on what it exports. While the "Off
// season" box is checked an elevated scout is sent no MMR, so the card's header would read
// "— MMR" for them: that one item is taken out as the card is drawn. In season, and for the
// GM and AGMs, nothing is touched.
import { hidesMmr } from "./web-access.js";

export * from "./desk-scouting.js";

if (hidesMmr()) {
  const tidy = (card) => {
    for (const el of card.querySelectorAll(".sc-head .sc-meta"))
      if (/\bMMR$/.test(el.textContent.trim())) el.remove();
  };
  // The card is one element, put at the end of the page the first time a card is opened and
  // filled again each time after. So the page is watched only for that element arriving, and
  // from then on the element itself for being filled.
  const watched = new WeakSet();
  const look = () => {
    for (const card of document.querySelectorAll("body > .sc-scrim")) {
      if (watched.has(card)) continue;
      watched.add(card);
      new MutationObserver(() => tidy(card)).observe(card, { childList: true, subtree: true });
      tidy(card);
    }
  };
  new MutationObserver(look).observe(document.body, { childList: true });
  look();
}
