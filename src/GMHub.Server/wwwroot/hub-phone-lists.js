// The Roster Planner and the Longlist on a phone — a browser-version addition.
//
// On a computer both are wide: the planner is a rail of teams beside one team's roster,
// shortlist and queue; the longlist is a wall of cards beside its filters. Neither folds
// into one column, so below a phone's width each gets a page of its own here, drawn in an
// element beside the hub's, which is hidden. They ask the server for the same things the
// hub's pages ask for, by the same names, so there is one set of answers and one set of rules.
//
// One card serves both pages, in the order the GM asked for: name, MMR and the button; then
// the round and the flags; then the scouts' ratings; then what each scout wrote.

const PHONE = window.matchMedia("(max-width: 720px)");
const SLOTS = 4;   // the hub's PLANNED_SLOTS
const CATS = [["POS", "Possession"], ["DEF", "Defensive rotations"], ["OFF", "Offensive rotations"], ["PER", "Personality"], ["DEC", "Decision making"]];
const FLAGS = [["draft", "Draft"], ["sign", "Sign"], ["dnd", "DND"]];

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const fmt = (v, d = 0) => (v == null ? "–" : Number(v).toFixed(d));
const num = (v) => (v == null ? "–" : Math.round(v).toLocaleString("en-US"));
let call = null;   // the hub's own way of asking the server, fetched when first needed
let dnd = null;    // the DND list (hub-dnd.js), a choice under Show on the longlist
let scoutRatings = null;   // every scout's rating of a longlist player (hub-ratings.js), opened from a card

/** A page of this file's, mounted beside the hub's own inside one of its views. */
function mount(viewId, hubId, cls) {
  const view = document.getElementById(viewId);
  if (!view || view.querySelector(`.${cls}`)) return null;
  const root = document.createElement("div");
  root.className = `ph-page ${cls}`;
  root.hidden = true;
  view.append(root);
  const hub = document.getElementById(hubId);
  const active = () => PHONE.matches && view.classList.contains("active");
  return { view, root, hub, active };
}

// ---- the shared card ----

function ratings(scores) {
  if (!scores?.some((v) => v != null)) return "";
  return `<div class="ph-rt">${CATS.map(([short, full], i) => {
    const v = scores[i];
    return `<div class="${v == null ? "" : v >= 8 ? "hi" : v < 6 ? "lo" : ""}" title="${full}">${v == null ? "–" : fmt(v, 1)}<small>${short}</small></div>`;
  }).join("")}</div>`;
}

// A note from a rating the GM or an AGM left out says so, and is shown fainter.
const comments = (notes) => (!notes?.length ? "" : `<div class="ph-cm">${notes.map((n) =>
  `<span class="${n.leftOut ? "out" : ""}"><b>${esc(n.scout)}</b>${n.leftOut ? ` <i>(left out)</i>` : ""} ${esc(n.note)}</span>`).join("")}</div>`);

/** A pressed-and-held bottom panel. One at a time; tapping outside closes it. */
function sheet(html, wire) {
  document.querySelector(".ph-scrim")?.remove();
  const scrim = document.createElement("div");
  scrim.className = "ph-scrim";
  scrim.innerHTML = `<div class="ph-sheet" role="dialog"><span class="ph-bar"></span>${html}</div>`;
  document.body.append(scrim);
  const close = () => scrim.remove();
  scrim.addEventListener("click", (e) => { if (e.target === scrim) close(); });
  wire?.(scrim.firstElementChild, close);
  return close;
}

// ============================ Roster Planner ============================

function planner() {
  const page = mount("view-roster", "roster-content", "ph-planner");
  if (!page) return;
  const { root } = page;
  let tiers = [], tierId = null, data = null, tab = "shortlist", flash = "", loading = false;

  const tier = () => tiers.find((t) => t.tierId === tierId);
  const say = (m) => { flash = m; const f = root.querySelector(".ph-flash"); if (f) f.textContent = m; };

  async function load(keepTab = true) {
    if (loading) return;
    loading = true;
    try {
      const { view } = await call("roster.get");
      tiers = view?.tiers ?? [];
      if (!tiers.length) { root.innerHTML = `<p class="ph-empty">Run a sync, and set your franchise in Settings, to plan a roster.</p>`; return; }
      if (!tiers.some((t) => t.tierId === tierId)) {
        let remembered = null;
        try { ({ tierId: remembered } = await call("ui.getSelectedTier")); } catch { /* first tier */ }
        tierId = tiers.some((t) => t.tierId === remembered) ? remembered : tiers[0].tierId;
      }
      data = await call("shortlist.get", { tierId });
      if (!keepTab) tab = "shortlist";
      draw();
    } catch (err) {
      root.innerHTML = `<p class="ph-empty">Could not load the planner — ${esc(err.message)}</p>`;
    } finally { loading = false; }
  }

  /** Does something, then shows the team as it now is. A refusal is said, not swallowed. */
  async function act(method, args, done) {
    try { const res = await call(method, args); if (done) say(typeof done === "function" ? done(res) : done); }
    catch (err) { say(err.message); }
    await load();
  }

  // Keeper rounds: whether the picks held cover the keepers planned, as the desktop shows.
  const demand = () => {
    const d = new Map();
    for (const e of data.entries) if (e.rosterSlot && e.keeperRound) d.set(Number(e.keeperRound), (d.get(Number(e.keeperRound)) ?? 0) + 1);
    return d;
  };
  function keeper(e) {
    if (!e.keeperRound) return "";
    const r = Number(e.keeperRound), have = Number(data.ownedRoundCounts?.[String(r)] ?? 0), want = demand().get(r) ?? 0;
    return `<span class="ph-keep ${have === 0 || want > have ? "short" : ""}" title="Keeper round">R${r}</span>`;
  }

  function flags(e) {
    const s = data.scouting?.[e.entryId];
    const parts = [];
    if (s?.targetRound) parts.push(`<span class="ph-fl rd">Round ${s.targetRound}</span>`);
    if (s?.designation) parts.push(`<span class="ph-fl ${s.designation}">${FLAGS.find(([k]) => k === s.designation)?.[1] ?? esc(s.designation)}</span>`);
    if (s?.priority) parts.push(`<span class="ph-fl pri">Priority</span>`);
    const k = keeper(e);
    if (k) parts.push(k);
    return parts.length ? `<div class="ph-flags">${parts.join("")}</div>` : "";
  }

  function card(e, rank, full) {
    const s = data.scouting?.[e.entryId];
    const button = e.rosterSlot
      ? `<button class="ph-btn" data-do="unplace" data-entry="${e.entryId}">in roster ×</button>`
      : `<button class="ph-btn go" data-do="place" data-entry="${e.entryId}" ${full ? "disabled" : ""}>↑ roster</button>`;
    return `<div class="ph-card" data-card="${e.entryId}" data-rank="${rank}">
      <div class="ph-row"><span class="ph-rk">${rank}</span><span class="ph-nm">${esc(e.playerName)}</span><span class="ph-sp"></span>
        <span class="ph-mmr">${num(e.currentMmr)}</span>${button}</div>
      ${flags(e)}${ratings(s?.scores)}${comments(s?.notes)}
      ${e.notes ? `<p class="ph-own">${esc(e.notes)}</p>` : ""}
    </div>`;
  }

  function draw() {
    const entries = data.entries;
    const rostered = entries.filter((e) => e.rosterSlot);
    const ranked = entries.filter((e) => e.placed);
    const unplaced = entries.filter((e) => !e.placed);
    const used = rostered.reduce((n, e) => n + (e.currentMmr ?? 0), 0);
    const cap = data.cap ?? 0, left = cap - used;
    const state = !cap ? "" : left < 0 ? "over" : left / cap < 0.05 ? "tight" : "ok";
    const full = rostered.length >= SLOTS;
    const t = tier();

    const counts = data.ownedRoundCounts ?? {};
    const need = [...demand().entries()].map(([r, want]) => [r, want - Number(counts[String(r)] ?? 0)]).filter(([, short]) => short > 0).sort((a, b) => a[0] - b[0]);
    const picks = Object.keys(counts).map(Number).sort((a, b) => a - b).map((r) => {
      const have = Number(counts[String(r)]), short = (demand().get(r) ?? 0) > have;
      return `<span class="ph-pk ${short ? "short" : ""}">R${r}${have > 1 ? `×${have}` : ""}</span>`;
    }).join("") || `<span class="ph-dim">no picks held</span>`;

    const body = tab === "roster" ? `
        <label class="ph-plan"><span class="ph-lbl">Plan</span>
          <textarea id="ph-plan" rows="2" placeholder="what you're trying to do with this team…">${esc(data.plan ?? "")}</textarea></label>
        <div class="ph-list">${Array.from({ length: SLOTS }, (_, i) => {
          const e = rostered.find((x) => Number(x.rosterSlot) === i + 1);
          return e ? `<button class="ph-line" data-open="${e.entryId}"><span class="ph-rk">${i + 1}</span><span class="ph-nm">${esc(e.playerName)}</span>${keeper(e)}<span class="ph-sp"></span><span class="ph-mmr">${num(e.currentMmr)}</span></button>`
            : `<button class="ph-line" data-tab="shortlist"><span class="ph-rk">${i + 1}</span><span class="ph-und">undecided</span><span class="ph-sp"></span><span class="ph-link">pick from shortlist ›</span></button>`;
        }).join("")}</div>`
      : tab === "shortlist" ? (ranked.length
        ? `<div class="ph-cards" id="ph-sortable">${ranked.map((e, i) => card(e, i + 1, full)).join("")}</div>
           <p class="ph-hint">Tap a player for their note and more. Press and hold a card to drag it up or down the list.</p>`
        : `<p class="ph-empty">Nothing ranked yet.${unplaced.length ? " Place someone from Not placed." : " Use ⌕ to add players."}</p>`)
      : (unplaced.length ? `<div class="ph-cards">${unplaced.map((e) => `
          <div class="ph-card" data-card="${e.entryId}">
            <div class="ph-row"><span class="ph-rk">–</span><span class="ph-nm">${esc(e.playerName)}</span><span class="ph-sp"></span><span class="ph-mmr">${num(e.currentMmr)}</span></div>
            ${flags(e)}${ratings(data.scouting?.[e.entryId]?.scores)}${comments(data.scouting?.[e.entryId]?.notes)}
            <div class="ph-row"><button class="ph-btn go" data-do="last" data-entry="${e.entryId}">↑ place at ${ranked.length + 1}</button>
              <label class="ph-at">or at <select data-at="${e.entryId}"><option value="">…</option>${Array.from({ length: ranked.length + 1 }, (_, i) => `<option>${i + 1}</option>`).join("")}</select></label></div>
          </div>`).join("")}</div>`
        : `<p class="ph-empty">Everyone on the shortlist has a position.</p>`);

    const at = root.querySelector(".ph-scroll")?.scrollTop ?? 0;
    root.innerHTML = `
      <div class="ph-pin">
        <div class="ph-row"><button class="ph-dd" id="ph-tier"><span class="ph-tier">${esc(data.tierName)}</span><span class="ph-nm">${esc(t?.teamName ?? "")}</span><span class="ph-sp"></span><span class="ph-dim">⌄</span></button>
          <button class="ph-icon" id="ph-search" aria-label="Add a player to the shortlist">⌕</button></div>
        ${cap ? `<div class="ph-capbar ${state}"><i style="width:${Math.min(100, (100 * used) / cap).toFixed(1)}%"></i></div>` : ""}
        <div class="ph-row ph-capline"><span><b>${num(used)}</b>/${cap ? num(cap) : "—"}</span><span class="ph-sp"></span>
          ${cap ? `<span class="ph-left ${state}">${left < 0 ? `${num(-left)} over` : `${num(left)} left`}</span>` : ""}</div>
        <div class="ph-row ph-picks"><span class="ph-dim">Picks</span>${picks}<span class="ph-sp"></span>
          ${need.length ? `<span class="ph-need">need ${need.map(([r, n]) => `${n}× R${r}`).join(", ")}</span>` : ""}</div>
        <div class="ph-seg">
          <button data-tab="roster" class="${tab === "roster" ? "on" : ""}">Roster ${rostered.length}/${SLOTS}</button>
          <button data-tab="shortlist" class="${tab === "shortlist" ? "on" : ""}">Shortlist ${ranked.length}</button>
          <button data-tab="unplaced" class="${tab === "unplaced" ? "on" : ""}">Not placed ${unplaced.length}</button>
        </div>
      </div>
      <div class="ph-scroll">${body}</div>
      <p class="ph-flash" role="status">${esc(flash)}</p>`;
    root.querySelector(".ph-scroll").scrollTop = at;
    wire();
  }

  function openPlayer(entryId) {
    const e = data.entries.find((x) => x.entryId === entryId);
    if (!e) return;
    const ranked = data.entries.filter((x) => x.placed);
    const rank = ranked.indexOf(e) + 1;
    const rostered = data.entries.filter((x) => x.rosterSlot);
    const used = rostered.reduce((n, x) => n + (x.currentMmr ?? 0), 0);
    const left = (data.cap ?? 0) - used;
    sheet(`
      <div class="ph-row"><span class="ph-nm big">${esc(e.playerName)}</span>${keeper(e)}<span class="ph-sp"></span><span class="ph-mmr">${num(e.currentMmr)} MMR</span></div>
      <p class="ph-dim">${[e.tier ?? "unrostered", e.sbv == null ? null : `${fmt(e.sbv, 1)} SBV`, e.contractStatus ?? e.franchiseName, rank ? `${rank} on the shortlist` : "not placed"].filter(Boolean).map(esc).join(" · ")}</p>
      <textarea class="pl-notes" data-entry="${e.entryId}" rows="2" placeholder="your note on ${esc(e.playerName)}…">${esc(e.notes ?? "")}</textarea>
      ${e.rosterSlot
        ? `<button class="ph-act" data-a="unplace">Take out of the roster</button>`
        : `<button class="ph-act go" data-a="place" ${rostered.length >= SLOTS ? "disabled" : ""}>↑ Put in the roster<small>${rostered.length >= SLOTS ? "the roster is full" : data.cap ? `uses ${num(e.currentMmr)} of ${num(left)} left` : ""}</small></button>`}
      ${rank ? `<label class="ph-act">Move to rank <select data-a="rank">${ranked.map((_, i) => `<option ${i + 1 === rank ? "selected" : ""}>${i + 1}</option>`).join("")}</select></label>` : ""}
      ${e.rscId ? `<button class="ph-act" data-a="card">Scouting card ›</button>` : ""}
      <button class="ph-act bad" data-a="remove">Remove from the shortlist</button>`,
    (panel, close) => {
      const box = panel.querySelector("textarea");
      box.addEventListener("change", async () => {
        try { await call("shortlist.setNotes", { entryId: e.entryId, notes: box.value }); e.notes = box.value; }
        catch (err) { say(err.message); box.value = e.notes ?? ""; }
      });
      panel.addEventListener("click", async (ev) => {
        const b = ev.target.closest("button[data-a]");
        if (!b) return;
        const a = b.dataset.a;
        if (a === "remove" && !b.dataset.sure) { b.dataset.sure = "1"; b.textContent = "Tap again to remove"; return; }
        close();
        if (a === "place") await act("roster.place", { entryId: e.entryId }, (res) => (res?.ok === false ? "No free roster slot. Take someone out first." : ""));
        else if (a === "unplace") await act("roster.unplace", { entryId: e.entryId });
        else if (a === "remove") await act("shortlist.remove", { entryId: e.entryId }, `${e.playerName} removed from the shortlist.`);
        else if (a === "card") { const { openScouting } = await import("./scouting.js"); openScouting(e.rscId); }
      });
      panel.querySelector('select[data-a="rank"]')?.addEventListener("change", async (ev) => {
        close();
        await act("shortlist.reorder", { entryId: e.entryId, newRank: Number(ev.target.value) });
      });
    });
  }

  function openTiers() {
    sheet(`<p class="ph-lbl">Your teams</p>${tiers.map((t) => {
      const used = t.roster.reduce((n, p) => n + (p.mmr ?? 0), 0), left = (t.cap ?? 0) - used;
      return `<button class="ph-act ${t.tierId === tierId ? "on" : ""}" data-tier="${t.tierId}"><span><span class="ph-tier">${esc(t.tier)}</span> ${esc(t.teamName ?? "unassigned")}</span>
        <small>${t.cap ? `${num(left)} left` : ""}${t.shortlistCount ? ` · ${t.shortlistCount} shortlisted` : ""}</small></button>`;
    }).join("")}`, (panel, close) => panel.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button[data-tier]");
      if (!b) return;
      close();
      tierId = Number(b.dataset.tier);
      call("ui.setSelectedTier", { tierId }).catch(() => {});
      flash = "";
      await load(false);
    }));
  }

  function openSearch() {
    sheet(`<p class="ph-lbl">Add to the ${esc(data.tierName)} shortlist</p>
      <input type="text" id="ph-q" placeholder="search players…" autocomplete="off" spellcheck="false">
      <div class="ph-results"></div>`, (panel, close) => {
      const q = panel.querySelector("#ph-q"), out = panel.querySelector(".ph-results");
      let timer = null;
      q.focus();
      q.addEventListener("input", () => {
        clearTimeout(timer);
        const text = q.value.trim();
        if (text.length < 2) { out.innerHTML = ""; return; }
        timer = setTimeout(async () => {
          try {
            const { results } = await call("shortlist.search", { query: text, tierId });
            if (q.value.trim() !== text) return;
            out.innerHTML = results.length ? results.map((p) => `<button class="ph-act" data-rsc="${esc(p.rscId)}" data-name="${esc(p.playerName)}">
              <span>${esc(p.playerName)}</span><small>${esc(p.tier ?? "—")} · ${num(p.currentMmr)}</small></button>`).join("")
              : `<p class="ph-dim">No player by that name.</p>`;
          } catch { /* the next keystroke tries again */ }
        }, 220);
      });
      out.addEventListener("click", async (ev) => {
        const b = ev.target.closest("button[data-rsc]");
        if (!b) return;
        close();
        tab = "unplaced";
        await act("shortlist.add", { tierId, rscId: b.dataset.rsc, playerName: b.dataset.name }, `${b.dataset.name} added. They are under Not placed.`);
      });
    });
  }

  function wire() {
    root.querySelector("#ph-tier")?.addEventListener("click", openTiers);
    root.querySelector("#ph-search")?.addEventListener("click", openSearch);
    root.querySelectorAll("[data-tab]").forEach((b) => b.addEventListener("click", () => { tab = b.dataset.tab; draw(); }));
    root.querySelectorAll("[data-open]").forEach((b) => b.addEventListener("click", () => openPlayer(Number(b.dataset.open))));
    root.querySelectorAll("button[data-do]").forEach((b) => b.addEventListener("click", (ev) => {
      ev.stopPropagation();
      const entryId = Number(b.dataset.entry), ranked = data.entries.filter((e) => e.placed).length;
      if (b.dataset.do === "place") act("roster.place", { entryId }, (res) => (res?.ok === false ? "No free roster slot. Take someone out first." : ""));
      else if (b.dataset.do === "unplace") act("roster.unplace", { entryId });
      else if (b.dataset.do === "last") act("shortlist.place", { entryId, rank: ranked + 1 });
    }));
    root.querySelectorAll("select[data-at]").forEach((s) => s.addEventListener("change", () => {
      if (s.value) act("shortlist.place", { entryId: Number(s.dataset.at), rank: Number(s.value) });
    }));
    const plan = root.querySelector("#ph-plan");
    plan?.addEventListener("change", () => call("plan.set", { tierId, notes: plan.value }).then(() => { data.plan = plan.value; }).catch((err) => say(err.message)));
    // A tap on a card opens the player. A press that became a drag does not.
    root.querySelectorAll(".ph-card[data-card]").forEach((c) => c.addEventListener("click", (ev) => {
      if (ev.target.closest("button, select, label, .ph-cm") || c.dataset.dragged) { delete c.dataset.dragged; return; }
      openPlayer(Number(c.dataset.card));
    }));
    const list = root.querySelector("#ph-sortable");
    if (list) sortable(list, root.querySelector(".ph-scroll"), (entryId, newRank) => act("shortlist.reorder", { entryId, newRank }));
  }

  const show = () => {
    const on = page.active();
    root.hidden = !PHONE.matches;
    page.view.toggleAttribute("data-phone", PHONE.matches);
    if (on && !loading) load();
  };
  new MutationObserver(show).observe(page.view, { attributes: true, attributeFilter: ["class"] });
  PHONE.addEventListener("change", show);
  show();
}

/**
 * Press and hold a card, then drag it to where it should go. A line shows where it will
 * land. Holding first is what tells this apart from scrolling: a finger that moves before
 * the hold has taken scrolls the page as usual.
 */
function sortable(list, scroller, drop) {
  const HOLD = 350, SLOP = 8;
  let timer = null, drag = null;
  const cards = () => [...list.querySelectorAll(".ph-card")];
  const line = document.createElement("div");
  line.className = "ph-dropline";

  const cancel = () => { clearTimeout(timer); timer = null; };
  const finish = (commit) => {
    if (!drag) return;
    const { el, index, from } = drag;
    el.classList.remove("lifted");
    el.style.transform = "";
    line.remove();
    clearInterval(drag.auto);
    drag = null;
    setTimeout(() => { delete el.dataset.dragged; }, 300);
    if (commit && index !== from) drop(Number(el.dataset.card), index + 1);
  };

  const place = (y) => {
    const others = cards().filter((c) => c !== drag.el);
    // The card lands before the first card whose middle is below the finger.
    let index = others.length;
    for (let i = 0; i < others.length; i++) {
      const r = others[i].getBoundingClientRect();
      if (y < r.top + r.height / 2) { index = i; break; }
    }
    drag.index = index;
    const before = others[index];
    if (before) list.insertBefore(line, before); else list.append(line);
  };

  list.addEventListener("pointerdown", (e) => {
    const el = e.target.closest(".ph-card");
    if (!el || e.target.closest("button, select, .ph-cm") || (e.pointerType === "mouse" && e.button !== 0)) return;
    const startY = e.clientY, startX = e.clientX;
    cancel();
    timer = setTimeout(() => {
      timer = null;
      drag = { el, from: cards().indexOf(el), index: cards().indexOf(el), startY, lastY: startY, id: e.pointerId, auto: null };
      el.classList.add("lifted");
      el.dataset.dragged = "1";
      try { el.setPointerCapture(e.pointerId); } catch { /* still follows through the list's own events */ }
      navigator.vibrate?.(10);
      place(startY);
      // Near the top or bottom edge the list scrolls under the held card.
      drag.auto = setInterval(() => {
        if (!drag) return;
        const box = scroller.getBoundingClientRect();
        const speed = drag.lastY < box.top + 50 ? -9 : drag.lastY > box.bottom - 50 ? 9 : 0;
        if (speed) { scroller.scrollTop += speed; place(drag.lastY); }
      }, 16);
    }, HOLD);
    const moved = (m) => {
      if (!drag && (Math.abs(m.clientY - startY) > SLOP || Math.abs(m.clientX - startX) > SLOP)) cancel();
    };
    const up = () => { cancel(); list.removeEventListener("pointermove", moved); };
    list.addEventListener("pointermove", moved);
    list.addEventListener("pointerup", up, { once: true });
    list.addEventListener("pointercancel", up, { once: true });
  });
  list.addEventListener("pointermove", (e) => {
    if (!drag || e.pointerId !== drag.id) return;
    drag.lastY = e.clientY;
    drag.el.style.transform = `translateY(${e.clientY - drag.startY}px)`;
    place(e.clientY);
  });
  list.addEventListener("pointerup", () => finish(true));
  list.addEventListener("pointercancel", () => finish(false));
  // While a card is held, the finger moves the card, not the page.
  list.addEventListener("touchmove", (e) => { if (drag) e.preventDefault(); }, { passive: false });
  list.addEventListener("contextmenu", (e) => { if (e.target.closest(".ph-card")) e.preventDefault(); });
}

// ============================== Longlist ==============================

function longlist() {
  const page = mount("view-longlist", "longlist-content", "ph-longlist");
  if (!page) return;
  const { root } = page;
  let state = null, tier = "", sort = 0, flash = "", loading = false;
  let find = "";                             // typed in the find box: only names containing it are shown
  let dndSort = "new", dndWaiting = false;   // tier "dnd" shows the DND list in place of the cards

  const SORTS = [
    // Entries are numbered as they are added, so the highest number is the latest arrival.
    ["Newest first", (a, b) => b.entryId - a.entryId],
    ["Highest overall", (a, b) => (b.adjustedOverall ?? -Infinity) - (a.adjustedOverall ?? -Infinity)],
    ["Lowest overall", (a, b) => (a.adjustedOverall ?? Infinity) - (b.adjustedOverall ?? Infinity)],
    ["Unscouted first", (a, b) => a.scoutCount - b.scoutCount],
    ["MMR", (a, b) => (b.mmr ?? 0) - (a.mmr ?? 0)],
  ];
  const FILTERS = [["", "All"], ["fa", "Free agents"], ["de", "Draft eligible"], ["mine", "Not scouted by me"], ["undecided", "Undecided"]];
  // The contract status is the sheet's own wording, matched loosely, as on a computer.
  const status = (e) => (e.contractStatus ?? "").toLowerCase();
  const isFreeAgent = (e) => /free agent|\bperm(anent)? ?fa\b/.test(status(e));
  const isDraftEligible = (e) => status(e).includes("draft eligible");
  const named = (e) => !find || e.playerName.toLowerCase().includes(find);
  const say = (m) => { flash = m; const f = root.querySelector(".ph-flash"); if (f) f.textContent = m; };

  // Asked again while a reading is under way (a change made meanwhile may have come after it
  // read), the longlist is read once more when that one is done.
  let loadAgain = false;
  async function load() {
    if (loading) { loadAgain = true; return; }
    loading = true;
    try { state = await call("longlist.get"); draw(); }
    catch (err) { root.innerHTML = `<p class="ph-empty">Could not load the longlist — ${esc(err.message)}</p>`; }
    finally {
      loading = false;
      if (loadAgain) { loadAgain = false; load(); }
    }
  }
  async function act(method, args, done) {
    let res = null;
    try { res = await call(method, args); if (done) say(typeof done === "function" ? done(res) : done); }
    catch (err) { say(err.message); }
    await load();
    return res;
  }

  const shown = () => (state.entries ?? []).filter((e) => named(e) && (
    tier === "fa" ? isFreeAgent(e)
      : tier === "de" ? isDraftEligible(e)
      : tier === "mine" ? !e.myRatings.some((r) => r != null)
      : tier === "undecided" ? !e.designation && !e.priority
      : tier ? e.tier === tier : true)).sort(SORTS[sort][1]);

  function card(e) {
    const facts = !e.rscId ? "not in the pool" : [e.tier, e.keeperRound ? `R${e.keeperRound} keeper` : null].filter(Boolean).join(" · ");
    // Scout (or Edit my scouting) and + shortlist are the card's last row, as on a computer:
    // the first at the bottom left, the second at the bottom right, and nothing below them.
    const out = e.leftOut ?? 0;
    return `<div class="ph-card" data-card="${e.entryId}">
      <div class="ph-row"><span class="ph-nm">${esc(e.playerName)}</span><span class="ph-dim">${esc(facts)}</span><span class="ph-sp"></span>
        <span class="ph-mmr">${e.mmr == null ? "" : num(e.mmr)}</span></div>
      <div class="ph-flags">
        <select class="ph-fl rd" data-round="${e.entryId}" aria-label="The round you would take ${esc(e.playerName)} at"><option value="">Round –</option>${[1, 2, 3, 4, 5, 6].map((n) => `<option value="${n}" ${e.targetRound === n ? "selected" : ""}>Round ${n}</option>`).join("")}</select>
        ${FLAGS.map(([k, label]) => `<button class="ph-fl ${e.designation === k ? k : ""}" data-flag="${k}" data-entry="${e.entryId}" aria-pressed="${e.designation === k}">${label}</button>`).join("")}
        <button class="ph-fl ${e.priority ? "pri" : ""}" data-flag="priority" data-entry="${e.entryId}" aria-pressed="${Boolean(e.priority)}" ${e.designation === "dnd" ? "disabled" : ""}>Priority</button>
      </div>
      ${ratings(e.adjustedScores)}${comments(e.notes)}
      <span class="ph-dim">${e.scoutCount ? `${e.adjustedOverall == null ? "" : `${fmt(e.adjustedOverall, 1)} overall · `}${e.scoutCount} scout${e.scoutCount === 1 ? "" : "s"}${out ? ` · <span class="ph-amb">${out} left out</span>` : ""}` : "not scouted yet"}</span>
      <div class="ph-row ph-foot">
        <button class="ph-link" data-do="scout" data-entry="${e.entryId}">${e.myRatings.some((r) => r != null) ? "Edit my scouting ›" : "Scout ›"}</button><span class="ph-sp"></span>
        ${e.onShortlist ? `<span class="ph-btn done">on shortlist ✓</span>` : `<button class="ph-btn go" data-do="shortlist" data-entry="${e.entryId}">+ shortlist</button>`}</div>
    </div>`;
  }

  const dndOk = () => Boolean(dnd) && !dnd.dndRefused();
  const dndLabel = () => { const n = dnd?.dndPlayers()?.length; return n == null ? "DND" : `DND (${n})`; };

  // The usual choices, each tier, then the DND list set apart at the end.
  function showOptions(tiers) {
    return FILTERS.map(([k, l]) => `<option value="${k}" ${tier === k ? "selected" : ""}>${l}</option>`).join("")
      + tiers.map((t) => `<option value="${esc(t)}" ${tier === t ? "selected" : ""}>${esc(t)}</option>`).join("")
      + (dndOk() ? `<option disabled>──────────</option><option value="dnd" ${tier === "dnd" ? "selected" : ""}>${dndLabel()}</option>` : "");
  }

  function draw() {
    if (!state?.franchiseName) { root.innerHTML = `<p class="ph-empty">Set your franchise in Settings to use the longlist.</p>`; return; }
    const tiers = [...new Set(state.entries.map((e) => e.tier).filter(Boolean))];
    if (tier === "dnd" && !dndOk()) tier = "";
    if (tier && tier !== "dnd" && !FILTERS.some(([k]) => k === tier) && !tiers.includes(tier)) tier = "";
    if (tier === "dnd") { drawDnd(tiers); return; }
    const list = shown();
    const at = root.querySelector(".ph-scroll")?.scrollTop ?? 0;
    root.innerHTML = `
      <div class="ph-pin">
        <div class="ph-row">
          <select id="ph-ll-show" aria-label="Show">${showOptions(tiers)}</select>
          <select id="ph-ll-sort" aria-label="Sort">${SORTS.map(([l], i) => `<option value="${i}" ${sort === i ? "selected" : ""}>${l}</option>`).join("")}</select>
          <button class="ph-icon" id="ph-ll-add" aria-label="Add a player to the longlist">⌕</button></div>
        <input type="text" id="ph-ll-find" class="ph-find" placeholder="find on the longlist…" autocomplete="off" spellcheck="false"
               aria-label="Find a player on the longlist" value="${esc(find)}">
        <span class="ph-dim" id="ph-ll-count">${list.length} of ${state.entries.length} on the longlist</span>
      </div>
      <div class="ph-scroll">${list.length ? `<div class="ph-cards">${list.map(card).join("")}</div>`
        : `<p class="ph-empty">${state.entries.length ? "Nobody matches that." : "Nobody on the longlist yet. Use ⌕ to add a player."}</p>`}</div>
      <p class="ph-flash" role="status">${esc(flash)}</p>`;
    root.querySelector(".ph-scroll").scrollTop = at;

    root.querySelector("#ph-ll-show").addEventListener("change", (e) => { tier = e.target.value; draw(); });
    root.querySelector("#ph-ll-sort").addEventListener("change", (e) => { sort = Number(e.target.value); draw(); });
    // Typing in the find box narrows the cards in place, so the keyboard stays up: a redraw
    // would take the box, and the focus, away. The next redraw draws the same narrowing.
    root.querySelector("#ph-ll-find").addEventListener("input", (e) => {
      find = e.target.value.trim().toLowerCase();
      const byId = (id) => state.entries.find((x) => x.entryId === id);
      let seen = 0;
      root.querySelectorAll(".ph-card[data-card]").forEach((c) => {
        const ok = named(byId(Number(c.dataset.card)) ?? { playerName: "" });
        c.hidden = !ok;
        if (ok) seen += 1;
      });
      const count = root.querySelector("#ph-ll-count");
      if (count) count.textContent = `${seen} of ${state.entries.length} on the longlist`;
    });
    root.querySelector("#ph-ll-add").addEventListener("click", openAdd);
    const entry = (id) => state.entries.find((e) => e.entryId === id);
    root.querySelectorAll("select[data-round]").forEach((s) => s.addEventListener("change", () =>
      act("longlist.setRound", { entryId: Number(s.dataset.round), round: s.value ? Number(s.value) : null })));
    root.querySelectorAll("button[data-flag]").forEach((b) => b.addEventListener("click", () => {
      const id = Number(b.dataset.entry), e = entry(id), k = b.dataset.flag;
      if (k === "priority") act("longlist.setPriority", { entryId: id, priority: !e.priority });
      else act("longlist.setDesignation", { entryId: id, designation: e.designation === k ? null : k });
    }));
    root.querySelectorAll("button[data-do]").forEach((b) => b.addEventListener("click", () => {
      const id = Number(b.dataset.entry);
      if (b.dataset.do === "shortlist") act("longlist.toShortlist", { entryId: id }, (res) => !res.ok ? `Could not shortlist — ${res.reason}`
        : res.added ? `${res.name} is on the ${res.tier} shortlist, in Not placed.` : `${res.name} was already on the ${res.tier} shortlist.`);
      else openScout(entry(id));
    }));
    // A tap on a card anywhere but its buttons opens every scout's rating of that player,
    // full screen. Selecting a note's text does not.
    root.querySelectorAll(".ph-card[data-card]").forEach((c) => c.addEventListener("click", (ev) => {
      if (ev.target.closest("button, select, label, input, textarea, a")) return;
      if (String(window.getSelection?.() ?? "").trim()) return;
      const e = entry(Number(c.dataset.card));
      if (scoutRatings) openRatingsFor(e); else openMore(e);
    }));
  }

  /**
   * Every scout's rating of one player, full screen, with "‹ Longlist" to come back. Removing
   * the player, which used to be in the panel a tap opened, is at its foot.
   */
  function openRatingsFor(e) {
    if (!e) return;
    scoutRatings.openRatings(e.entryId, {
      phone: true,
      returnTo: () => root.querySelector(`.ph-card[data-card="${e.entryId}"]`),
      extras: [{ key: "remove", label: "Remove from the longlist", bad: true, confirm: "Tap again to remove" }],
      onExtra: (key) => { if (key === "remove") act("longlist.remove", { entryId: e.entryId }, `${e.playerName} removed from the longlist.`); },
      onChange: () => load(),
    });
  }

  /** DND picked under Show: the DND list in place of the cards, with its own orders and search. */
  function drawDnd(tiers) {
    const n = dnd.dndPlayers()?.length;
    const at = root.querySelector(".ph-scroll")?.scrollTop ?? 0;
    root.innerHTML = `
      <div class="ph-pin">
        <div class="ph-row">
          <select id="ph-ll-show" aria-label="Show">${showOptions(tiers)}</select>
          <select id="ph-ll-sort" aria-label="Sort">${dnd.DND_SORTS.map(([k, l]) => `<option value="${k}" ${dndSort === k ? "selected" : ""}>${l}</option>`).join("")}</select>
          <button class="ph-icon ph-dndq" id="ph-ll-add" aria-label="Add a player to the DND list">⌕</button></div>
        <span class="ph-dim">${n == null ? "&nbsp;" : `${n} ${n === 1 ? "player" : "players"} the franchise will not draft`}</span>
      </div>
      <div class="ph-scroll"><div class="ph-dnd"></div></div>
      <p class="ph-flash" role="status">${esc(flash)}</p>`;
    dnd.drawDndList(root.querySelector(".ph-dnd"), { sort: dndSort, phone: true });
    root.querySelector(".ph-scroll").scrollTop = at;
    root.querySelector("#ph-ll-show").addEventListener("change", (e) => { tier = e.target.value; draw(); });
    root.querySelector("#ph-ll-sort").addEventListener("change", (e) => { dndSort = e.target.value; draw(); });
    root.querySelector("#ph-ll-add").addEventListener("click", openDndAdd);
  }

  function openDndAdd() {
    sheet(`<p class="ph-lbl">Add to the DND list</p>
      <input type="text" id="ph-q" placeholder="search players, or type a name…" autocomplete="off" spellcheck="false">
      <div class="ph-results"></div>`, (panel, close) => {
      const q = panel.querySelector("#ph-q"), out = panel.querySelector(".ph-results");
      let timer = null;
      q.focus();
      const onList = () => new Set((dnd.dndPlayers() ?? []).map((p) => p.rscId).filter(Boolean));
      q.addEventListener("input", () => {
        clearTimeout(timer);
        const text = q.value.trim();
        if (text.length < 2) { out.innerHTML = ""; return; }
        timer = setTimeout(async () => {
          try {
            const { results } = await call("tryout.search", { query: text });
            if (q.value.trim() !== text) return;
            const on = onList();
            const exact = (results ?? []).some((p) => p.playerName.toLowerCase() === text.toLowerCase());
            // Someone not in the pool yet can be added by the name typed.
            out.innerHTML = (results ?? []).map((p) => `<button class="ph-act" data-rsc="${esc(p.rscId)}" data-name="${esc(p.playerName)}" ${on.has(p.rscId) ? "disabled" : ""}>
              <span>${esc(p.playerName)}</span><small>${on.has(p.rscId) ? "on the list" : `${esc(p.tier ?? "—")} · ${num(p.mmr)}`}</small></button>`).join("")
              + (exact ? "" : `<button class="ph-act" data-rsc="" data-name="${esc(text)}"><span>Add “${esc(text)}” by name</span><small>not in the pool</small></button>`);
          } catch { /* the next keystroke tries again */ }
        }, 220);
      });
      out.addEventListener("click", (ev) => {
        const b = ev.target.closest("button[data-name]");
        if (!b || b.disabled) return;
        close();
        dnd.addToDnd({ rscId: b.dataset.rsc || null, name: b.dataset.name });
      });
    });
  }

  function openMore(e) {
    if (!e) return;
    sheet(`<div class="ph-row"><span class="ph-nm big">${esc(e.playerName)}</span><span class="ph-sp"></span><span class="ph-mmr">${e.mmr == null ? "" : `${num(e.mmr)} MMR`}</span></div>
      <p class="ph-dim">${esc([e.tier, e.keeperRound ? `R${e.keeperRound} keeper` : null, e.contractStatus].filter(Boolean).join(" · ") || "not in the player pool")}</p>
      <button class="ph-act" data-a="scout">${e.myRatings.some((r) => r != null) ? "Edit my scouting" : "Scout this player"}</button>
      <button class="ph-act bad" data-a="remove">Remove from the longlist</button>`, (panel, close) => panel.addEventListener("click", (ev) => {
      const b = ev.target.closest("button[data-a]");
      if (!b) return;
      if (b.dataset.a === "remove" && !b.dataset.sure) { b.dataset.sure = "1"; b.textContent = "Tap again to remove"; return; }
      close();
      if (b.dataset.a === "remove") act("longlist.remove", { entryId: e.entryId }, `${e.playerName} removed from the longlist.`);
      else openScout(e);
    }));
  }

  /** Your own ratings and note for one player. As on a computer, nobody else's numbers show. */
  function openScout(e) {
    if (!e) return;
    const keys = state.categories ?? ["possession", "defRotations", "offRotations", "personality", "decisionMaking"];
    const mine = [...e.myRatings];
    // A slider per category, as the scouts have on their phones. A slider always sits
    // somewhere, so one that has not been rated is greyed and shows a dash until it is
    // touched — otherwise "not rated" would look like a 5. Each can be undone.
    const rows = CATS.map(([, full], i) => { const v = mine[i]; return `<div class="ph-slide">
      <div class="ph-row"><span>${full}</span><span class="ph-sp"></span>
        <button class="ph-undo" data-undo="${i}" ${v == null ? "hidden" : ""} aria-label="Undo the ${full} rating">undo</button>
        <output id="ph-o${i}" class="${v == null ? "unset" : ""}">${v ?? "–"}</output></div>
      <input type="range" min="1" max="10" step="1" value="${v ?? 5}" class="${v == null ? "unset" : ""}" data-slide="${i}" aria-label="${full}, 1 to 10">
      <div class="ph-ticks"><span>1</span><span>10</span></div></div>`; }).join("");
    sheet(`<div class="ph-row"><span class="ph-nm big">Scout ${esc(e.playerName)}</span></div>
      <p class="ph-dim">Your own ratings, 1 to 10.</p>
      <div id="ph-rates">${rows}</div>
      <textarea id="ph-mynote" rows="3" maxlength="4000" placeholder="your notes…">${esc(e.myNote ?? "")}</textarea>
      <button class="ph-act go" data-a="done">Done</button>`, (panel, close) => {
      const save = async (i) => {
        try { await call("longlist.setRating", { entryId: e.entryId, category: keys[i], value: mine[i] }); } catch (err) { say(err.message); }
      };
      const show = (i) => {
        const slider = panel.querySelector(`[data-slide="${i}"]`), out = panel.querySelector(`#ph-o${i}`), v = mine[i];
        slider.classList.toggle("unset", v == null);
        out.classList.toggle("unset", v == null);
        out.textContent = v ?? "–";
        if (v == null) slider.value = "5";
        panel.querySelector(`[data-undo="${i}"]`).hidden = v == null;
      };
      // The number follows the thumb while it moves; it is saved when the finger lifts. That
      // also catches a tap that lands on an untouched slider's resting value, which moves
      // nothing and so sends no "input".
      panel.addEventListener("input", (ev) => {
        const i = ev.target.dataset?.slide;
        if (i == null) return;
        mine[Number(i)] = Number(ev.target.value);
        show(Number(i));
      });
      panel.addEventListener("change", (ev) => {
        const i = ev.target.dataset?.slide;
        if (i == null) return;
        mine[Number(i)] = Number(ev.target.value);
        show(Number(i));
        save(Number(i));
      });
      panel.addEventListener("click", async (ev) => {
        const undo = ev.target.closest("button[data-undo]");
        if (undo) {
          const i = Number(undo.dataset.undo);
          mine[i] = null;
          show(i);
          await save(i);
          return;
        }
        if (ev.target.closest('button[data-a="done"]')) {
          const note = panel.querySelector("#ph-mynote").value;
          close();
          if ((e.myNote ?? "") !== note.trim()) { try { await call("longlist.setNote", { entryId: e.entryId, note }); } catch (err) { say(err.message); } }
          await load();
        }
      });
    });
  }

  function openAdd() {
    sheet(`<p class="ph-lbl">Add to the longlist</p>
      <input type="text" id="ph-q" placeholder="search players…" autocomplete="off" spellcheck="false">
      <div class="ph-results"></div>`, (panel, close) => {
      const q = panel.querySelector("#ph-q"), out = panel.querySelector(".ph-results");
      let timer = null;
      q.focus();
      q.addEventListener("input", () => {
        clearTimeout(timer);
        const text = q.value.trim();
        if (text.length < 2) { out.innerHTML = ""; return; }
        timer = setTimeout(async () => {
          try {
            const { results } = await call("tryout.search", { query: text });
            if (q.value.trim() !== text) return;
            out.innerHTML = (results ?? []).length ? results.map((p) => `<button class="ph-act" data-rsc="${esc(p.rscId)}" data-name="${esc(p.playerName)}">
              <span>${esc(p.playerName)}</span><small>${esc(p.tier ?? "—")} · ${num(p.mmr)}</small></button>`).join("")
              : `<p class="ph-dim">No player by that name.</p>`;
          } catch { /* the next keystroke tries again */ }
        }, 220);
      });
      out.addEventListener("click", (ev) => {
        const b = ev.target.closest("button[data-rsc]");
        if (!b) return;
        close();
        act("longlist.add", { playerName: b.dataset.name, rscId: b.dataset.rsc }, (res) => (res.added ? `${b.dataset.name} added.` : `${b.dataset.name} is already on the longlist.`));
      });
    });
  }

  const show = () => {
    root.hidden = !PHONE.matches;
    page.view.toggleAttribute("data-phone", PHONE.matches);
    if (page.active() && !loading) load();
  };
  new MutationObserver(show).observe(page.view, { attributes: true, attributeFilter: ["class"] });
  PHONE.addEventListener("change", show);
  show();

  // Another manager left a rating out, or counted it again: the scores on the cards change.
  window.addEventListener("gmhub:ratings", () => { if (page.active() && state && tier !== "dnd") load(); });

  // The DND list was read again and is different. When someone came onto it or went off it,
  // their card left the longlist or came back, so the longlist is read again too; otherwise
  // only the list (or its count in the Show list) is drawn again. While a reason is being
  // typed, that waits until the box is left.
  let dndMembers = false;
  const dndCatchUp = (members) => {
    if (members) load(); else draw();
  };
  dnd?.onDndChange(({ members } = {}) => {
    if (!page.active() || !state) return;
    if (tier !== "dnd") {
      if (members) { load(); return; }
      const opt = root.querySelector('#ph-ll-show option[value="dnd"]');
      if (opt) opt.textContent = dndLabel(); else if (dndOk()) draw();
      return;
    }
    if (dnd.dndEditing(root.querySelector(".ph-dnd"))) { dndWaiting = true; dndMembers ||= members; return; }
    dndCatchUp(members);
  });
  root.addEventListener("focusout", () => setTimeout(() => {
    if (!dndWaiting || dnd?.dndEditing(root.querySelector(".ph-dnd"))) return;
    const members = dndMembers;
    dndWaiting = false; dndMembers = false;
    dndCatchUp(members);
  }, 0));
}

// ---- styles ----

const style = document.createElement("style");
style.textContent = `
  .ph-page { display: none; }
  @media (max-width: 720px) {
    #view-roster[data-phone] > #roster-content, #view-longlist[data-phone] > #longlist-content { display: none; }
    #view-roster[data-phone], #view-longlist[data-phone] { height: 100%; }
    .ph-page { display: flex; flex-direction: column; height: 100%; min-height: 0; }
    .ph-page[hidden] { display: none; }
  }
  .ph-pin { flex: none; display: flex; flex-direction: column; gap: 7px; padding: 10px 12px; background: var(--surface); border-bottom: 1px solid var(--line); }
  .ph-scroll { flex: 1; min-height: 0; overflow-y: auto; padding: 10px 10px 44px; display: flex; flex-direction: column; gap: 10px; }
  .ph-row { display: flex; align-items: center; gap: 8px; min-width: 0; }
  .ph-sp { flex: 1; }
  .ph-dim { color: var(--faint); font-size: 12px; margin: 0; }
  .ph-lbl { font-size: 10.5px; letter-spacing: .08em; text-transform: uppercase; color: var(--faint); font-weight: 600; margin: 0; }
  .ph-nm { font-weight: 600; font-size: 15px; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .ph-nm.big { font-family: var(--serif); font-weight: 500; font-size: 20px; }
  .ph-tier { font-size: 10px; letter-spacing: .08em; text-transform: uppercase; color: var(--accent); font-weight: 700; }
  .ph-mmr { font-variant-numeric: tabular-nums; color: var(--text); white-space: nowrap; }
  .ph-rk { width: 18px; flex: none; text-align: center; color: var(--faint); font-variant-numeric: tabular-nums; }
  button.ph-dd { flex: 1; min-width: 0; display: flex; align-items: center; gap: 8px; padding: 8px 10px; background: var(--raised); border: 1px solid var(--line); border-radius: 6px; color: var(--text); font: inherit; text-align: left; cursor: pointer; }
  button.ph-icon { width: 38px; height: 38px; flex: none; background: var(--raised); border: 1px solid var(--line); border-radius: 6px; color: var(--dim); font-size: 18px; cursor: pointer; }
  button.ph-icon.ph-dndq { border-color: #5a2f33; color: #c98a8f; }
  .ph-pin select { flex: 1; min-width: 0; font: inherit; padding: 8px 6px; background: var(--raised); color: var(--dim); border: 1px solid var(--line); border-radius: 6px; }
  .ph-pin .ph-find { width: 100%; font: inherit; font-size: 16px; padding: 8px 10px; background: var(--raised); color: var(--text); border: 1px solid var(--line); border-radius: 6px; }
  .ph-pin .ph-find::placeholder { color: var(--faint); }
  .ph-card[hidden] { display: none; }
  .ph-capbar { height: 6px; border-radius: 3px; background: var(--raised); overflow: hidden; }
  .ph-capbar i { display: block; height: 100%; background: var(--ok); }
  .ph-capbar.tight i { background: var(--warn); } .ph-capbar.over i { background: var(--crit); }
  .ph-capline { font-variant-numeric: tabular-nums; font-size: 13.5px; color: var(--dim); }
  .ph-capline b { color: var(--text); }
  .ph-left.ok { color: var(--ok); } .ph-left.tight { color: var(--warn); } .ph-left.over { color: var(--crit); }
  .ph-picks { flex-wrap: wrap; gap: 5px; font-size: 12px; }
  .ph-pk { padding: 2px 7px; border-radius: 3px; background: var(--raised); color: var(--dim); font-variant-numeric: tabular-nums; }
  .ph-pk.short { color: var(--crit); outline: 1px solid #5a3a3e; }
  .ph-need { color: var(--crit); font-size: 11.5px; }
  .ph-seg { display: grid; grid-auto-flow: column; grid-auto-columns: 1fr; border: 1px solid var(--line); border-radius: 6px; overflow: hidden; }
  .ph-seg button { padding: 9px 2px; background: none; border: 0; color: var(--dim); font: inherit; font-size: 12.5px; cursor: pointer; white-space: nowrap; }
  .ph-seg button.on { background: #1b2740; color: #bcd0f5; }
  .ph-cards { display: flex; flex-direction: column; gap: 9px; }
  .ph-card { background: var(--surface); border: 1px solid var(--line); border-radius: 7px; padding: 10px 11px; display: flex; flex-direction: column; gap: 8px;
    -webkit-touch-callout: none; -webkit-user-select: none; user-select: none; }
  .ph-card.lifted { position: relative; z-index: 5; border-color: var(--accent); box-shadow: 0 8px 22px rgba(0, 0, 0, .55); opacity: .96; }
  .ph-dropline { height: 3px; border-radius: 2px; background: var(--accent); margin: -3px 0; }
  .ph-btn { flex: none; font: inherit; font-size: 12px; padding: 6px 10px; border-radius: 5px; border: 1px solid var(--line); background: var(--raised); color: var(--dim); white-space: nowrap; cursor: pointer; }
  .ph-btn.go { border-color: #35507f; background: #1b2740; color: #bcd0f5; }
  .ph-btn.done { color: var(--ok); border-color: #2e5741; background: #16221b; }
  .ph-btn:disabled { opacity: .4; }
  .ph-flags { display: flex; flex-wrap: wrap; align-items: center; gap: 5px; }
  .ph-fl { font: inherit; font-size: 11.5px; padding: 4px 9px; border-radius: 99px; border: 1px solid var(--line); background: none; color: var(--faint); cursor: pointer; }
  span.ph-fl { cursor: default; }
  .ph-fl.rd { border-radius: 4px; color: var(--text); background: var(--raised); display: inline-flex; align-items: center; gap: 5px; }
  select.ph-fl.rd { font: inherit; font-size: 12.5px; padding: 6px 8px; border: 1px solid var(--line); }
  .ph-fl.draft { border-color: #35507f; color: #bcd0f5; background: #1b2740; }
  .ph-fl.sign { border-color: #2e5741; color: var(--ok); background: #16221b; }
  .ph-fl.dnd { border-color: #5a3a3e; color: var(--crit); background: #241517; }
  .ph-fl.pri { border-color: #4a3c22; color: #d9b775; background: #221d13; }
  .ph-fl:disabled { opacity: .35; }
  .ph-keep { font-size: 11px; padding: 2px 6px; border-radius: 3px; border: 1px solid #2e5741; color: var(--ok); flex: none; }
  .ph-keep.short { border-color: #5a3a3e; color: var(--crit); }
  .ph-rt { display: grid; grid-template-columns: repeat(5, 1fr); gap: 4px; }
  .ph-rt div { background: var(--raised); border-radius: 4px; padding: 5px 0 4px; text-align: center; font-variant-numeric: tabular-nums; font-size: 13.5px; }
  .ph-rt small { display: block; font-size: 9px; letter-spacing: .05em; color: var(--faint); }
  .ph-rt .hi { color: var(--ok); } .ph-rt .lo { color: var(--warn); }
  .ph-cm { max-height: 92px; overflow-y: auto; display: flex; flex-direction: column; gap: 6px; padding: 7px 9px; background: var(--bg); border: 1px solid var(--line); border-radius: 5px;
    font-size: 12.5px; color: var(--dim); -webkit-user-select: text; user-select: text; }
  .ph-cm b { color: var(--text); font-size: 12px; }
  .ph-cm span.out { opacity: .6; }
  .ph-cm i, .ph-amb { color: #d9b775; font-style: normal; }
  .ph-card > .ph-foot:last-child { margin-top: auto; }
  .ph-own { margin: 0; font-size: 12.5px; color: var(--dim); border-left: 2px solid var(--line); padding-left: 8px; }
  .ph-list { background: var(--surface); border: 1px solid var(--line); border-radius: 7px; }
  button.ph-line { display: flex; align-items: center; gap: 8px; width: 100%; padding: 12px 11px; background: none; border: 0; border-bottom: 1px solid var(--line); color: var(--text); font: inherit; text-align: left; cursor: pointer; }
  button.ph-line:last-child { border-bottom: 0; }
  .ph-und { color: var(--faint); font-style: italic; }
  .ph-link { background: none; border: 0; padding: 0; color: var(--accent); font: inherit; font-size: 12.5px; cursor: pointer; }
  .ph-plan { display: flex; flex-direction: column; gap: 5px; }
  .ph-page textarea, .ph-sheet textarea, .ph-sheet input[type="text"] { width: 100%; box-sizing: border-box; background: var(--bg); border: 1px solid var(--line); border-radius: 5px; color: var(--text); font: inherit; font-size: 16px; padding: 9px 10px; resize: none; }
  .ph-at { font-size: 12px; color: var(--faint); display: inline-flex; align-items: center; gap: 6px; }
  .ph-at select { font: inherit; padding: 6px; background: var(--raised); color: var(--dim); border: 1px solid var(--line); border-radius: 5px; }
  .ph-hint, .ph-empty { margin: 0; font-size: 12.5px; color: var(--faint); }
  .ph-empty { padding: 18px 6px; color: var(--dim); }
  .ph-flash { flex: none; margin: 0; padding: 0 12px; font-size: 12.5px; color: var(--warn); }
  .ph-flash:not(:empty) { padding: 8px 12px calc(8px + env(safe-area-inset-bottom, 0px)); border-top: 1px solid var(--line); background: var(--surface); }
  .ph-scrim { position: fixed; inset: 0; z-index: 50; background: rgba(0, 0, 0, .55); display: flex; align-items: flex-end; }
  .ph-sheet { width: 100%; max-height: 86%; overflow-y: auto; background: var(--surface); border-top: 1px solid var(--line); border-radius: 14px 14px 0 0;
    padding: 8px 14px calc(16px + env(safe-area-inset-bottom, 0px)); display: flex; flex-direction: column; gap: 9px; }
  .ph-bar { width: 36px; height: 4px; border-radius: 2px; background: var(--line); align-self: center; flex: none; }
  .ph-act { display: flex; align-items: center; justify-content: space-between; gap: 10px; width: 100%; padding: 13px 4px; background: none; border: 0; border-top: 1px solid var(--line);
    color: var(--text); font: inherit; font-size: 15px; text-align: left; cursor: pointer; }
  .ph-act small { color: var(--faint); font-size: 12px; }
  .ph-act.go { color: var(--accent); } .ph-act.bad { color: var(--crit); } .ph-act.on { color: var(--accent); }
  .ph-act:disabled { opacity: .45; }
  .ph-act select { font: inherit; padding: 6px 10px; background: var(--raised); color: var(--text); border: 1px solid var(--line); border-radius: 5px; }
  .ph-results { display: flex; flex-direction: column; min-height: 120px; }
  .ph-slide { display: flex; flex-direction: column; gap: 4px; padding: 7px 0; font-size: 13.5px; color: var(--dim); }
  .ph-slide output { min-width: 26px; text-align: right; font-size: 17px; font-weight: 700; color: var(--text); font-variant-numeric: tabular-nums; }
  .ph-slide output.unset { color: var(--faint); font-weight: 400; }
  .ph-slide input[type="range"] { width: 100%; height: 30px; margin: 0; accent-color: var(--accent); }
  .ph-slide input[type="range"].unset { accent-color: var(--faint); opacity: .55; }
  .ph-ticks { display: flex; justify-content: space-between; font-size: 10px; color: var(--faint); }
  .ph-undo { background: none; border: 0; color: var(--accent); font: inherit; font-size: 12px; padding: 2px 6px; cursor: pointer; }
  .ph-undo[hidden] { display: none; }
  .ph-page button:focus-visible, .ph-sheet button:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }`;
document.head.appendChild(style);

(async () => {
  ({ call } = await import("./bridge.js"));
  dnd = await import("./web-dnd.js").catch(() => null);
  scoutRatings = await import("./web-ratings.js").catch(() => null);
  planner();
  longlist();
})().catch(() => {});
