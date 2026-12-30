// Settings > Elevated scouts — a browser-version addition, for the GM alone.
//
// An elevated scout is a scout the GM trusts with more of the hub: they use these pages in
// place of the scouts' page, each one cut down to the tiers they hold, and they are shown no
// MMR while the "Off season" box is checked. This section is where the GM switches the role on, and chooses which of the
// hub's pages it has. Which tiers each elevated scout holds is not here: that is on the Team
// page, beside the person.
//
// The server keeps both choices (GET and POST /api/elevated-scouts) and applies them to every
// request an elevated scout makes; this file is only the ticks.

// The pages, in the sidebar's order, by the server's names for them.
const PAGES = [
  ["roster", "Team Builder", "Their tiers' teams. The cap and MMR figures are shown only in season, not while Off season is checked."],
  ["players", "Players", "The players in their tiers, with profiles and stats."],
  ["scheduler", "Scheduler", "The whole calendar. They can add and change entries, and tryouts for their own tiers."],
  ["longlist", "Longlist", "The cards for their tiers, with every scout's ratings and notes, as an AGM sees them."],
  ["tryout", "Tryouts", "Sessions for their tiers, which they can run."],
  ["draft", "Draft", "The draft board for their tiers."],
];

const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
};

async function ask(body) {
  const res = await fetch("/api/elevated-scouts", body === undefined ? { cache: "no-store" } : {
    method: "POST", headers: { "X-GMHub-Request": "1", "Content-Type": "application/json" }, body: JSON.stringify(body),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error ?? "That could not be saved.");
  return data;
}

/** Called by the bridge once the Settings section exists. */
export async function mountElevatedSettings(box) {
  let state;
  try { state = await ask(); }
  catch { box.append(el("p", "set-hint", "This could not be loaded. Reload the page to try again.")); return; }

  const said = el("p", "set-hint wes-said");
  said.setAttribute("role", "status");
  const ticks = new Map();   // page -> its tick

  const tick = (text, checked, hint) => {
    const label = el("label", "checkline");
    const input = el("input");
    input.type = "checkbox";
    input.checked = checked;
    label.append(input, el("span", null, text));
    const wrap = el("div", "wes-row");
    wrap.append(label);
    if (hint) wrap.append(el("p", "set-hint", hint));
    return { wrap, input };
  };

  const describe = () => {
    note.textContent = on.input.checked
      ? "On. Make someone an elevated scout on the Team page, and give them their tiers there."
      : "Off. Nobody is an elevated scout: anyone you had made one is an ordinary scout until this is switched back on, and keeps their tiers.";
    pages.classList.toggle("off", !on.input.checked);
  };

  // What the server has now is what the ticks show, whether or not a save went through.
  const show = (now) => {
    state = now;
    on.input.checked = now.enabled;
    for (const [page, input] of ticks) input.checked = Boolean(now.tabs?.[page]);
    describe();
  };

  const save = async (body, done) => {
    said.textContent = "";
    said.classList.remove("bad");
    try { show(await ask(body)); said.textContent = done; }
    catch (err) { show(state); said.textContent = err.message; said.classList.add("bad"); }
  };

  const on = tick("Allow elevated scouts", state.enabled);
  const note = el("p", "set-hint");
  on.wrap.append(note);
  on.input.addEventListener("change", () =>
    save({ enabled: on.input.checked }, on.input.checked ? "Elevated scouts are on." : "Elevated scouts are off."));

  const pages = el("div", "wes-pages");
  pages.append(el("h3", "wes-h", "Pages an elevated scout can open"));
  pages.append(el("p", "set-hint", "Each page shows only the tiers that elevated scout holds, except the Scheduler. A page switched off is gone from their sidebar and refused by the server."));
  for (const [page, name, hint] of PAGES) {
    const t = tick(name, Boolean(state.tabs?.[page]), hint);
    ticks.set(page, t.input);
    t.input.addEventListener("change", () =>
      save({ tabs: { [page]: t.input.checked } }, `${name} is ${t.input.checked ? "on" : "off"} for elevated scouts.`));
    pages.append(t.wrap);
  }

  const more = el("p", "set-hint");
  more.append("While Off season is checked, the tier an elevated scout sees a player in comes from the Rolling Tier List (Source sheets), and a player who is not on it is not shown to them. Give each elevated scout their tiers on the ");
  const team = el("a", null, "Team page");
  team.href = "/?team";
  more.append(team, ".");

  box.append(on.wrap, pages, more, said);
  describe();
}

const style = document.createElement("style");
style.textContent = `
  #web-set-elevated .wes-row { margin: 0 0 10px; }
  #web-set-elevated .wes-row .set-hint { margin: 2px 0 0 28px; }
  #web-set-elevated .wes-pages { margin: 18px 0 14px; padding-top: 16px; border-top: 1px solid var(--line); }
  #web-set-elevated .wes-pages.off { opacity: .6; }
  #web-set-elevated .wes-h { font-size: .82rem; font-weight: 650; margin: 0 0 4px; color: var(--text-2); }
  #web-set-elevated .wes-said { min-height: 1.2em; margin: 10px 0 0; color: var(--ok); }
  #web-set-elevated .wes-said.bad { color: var(--crit); }
  #web-set-elevated a { color: var(--accent-soft); }`;
document.head.appendChild(style);
