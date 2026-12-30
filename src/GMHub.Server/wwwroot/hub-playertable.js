// The hub's Players table, as an elevated scout sees it — a browser-version addition.
//
// The table is the hub's own (playertable.js, reached here as desk-playertable.js) and is not
// changed. This file is served under its name and hands on everything it exports. For the GM
// and AGMs that is all it does.
//
// While the "Off season" box is checked an elevated scout is sent no MMR, nor the count and
// keeper rounds that are worked out from one, so those four columns would only be dashes.
// For them the columns are then not drawn and are not offered where columns are chosen. Their
// rows come from the server in name order, and stay in it until a heading is pressed: the
// hub's first sort is by a column that is no longer there, and with nothing in it that sort
// moves nothing. In season they have the table an AGM has (see hub-access.js).
import * as desk from "./desk-playertable.js";
import { hidesMmr } from "./web-access.js";

export * from "./desk-playertable.js";

const NEVER = new Set(["baseMmr", "effectiveMmr", "countRound", "keeperRound"]);
const shown = (keys) => keys.filter((k) => !NEVER.has(k));

/** Every column that can be shown or hidden. */
export function columnChoices() {
  const all = desk.columnChoices();
  return hidesMmr() ? all.filter((c) => !NEVER.has(c.key)) : all;
}

/** The default layout: the league's tier-hub columns, in the league's order. */
export function defaultColumns() {
  return hidesMmr() ? shown(desk.defaultColumns()) : desk.defaultColumns();
}

/** The movable columns on screen now, left to right. */
export function tableColumns() {
  return hidesMmr() ? shown(desk.tableColumns()) : desk.tableColumns();
}

/** Sets which movable columns show, and their order; null goes back to the default. */
export function setTableColumns(keys) {
  desk.setTableColumns(hidesMmr() ? shown(Array.isArray(keys) ? keys : desk.defaultColumns()) : keys);
}

// The table's own default is every column, so it is set once here, before anything is drawn.
if (hidesMmr()) desk.setTableColumns(shown(desk.defaultColumns()));
