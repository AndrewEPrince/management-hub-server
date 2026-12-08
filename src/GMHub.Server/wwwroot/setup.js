/**
 * The first-time setup wizard. Once setup is done it hands over to team.js.
 *
 * The page keeps no step of its own. It asks the server where setup has got to and draws
 * that screen, so closing the tab and coming back always lands in the right place, and two
 * tabs cannot disagree.
 *
 * Order (the agreed walkthrough): home or hosted -> tunnel or port forwarding (home only)
 * -> sign in with Discord -> Google key -> sheet links -> franchise -> done.
 */

import { home, stop } from "./team.js";
import { loadBrand, currentBrand, logoImg } from "./brand.js";
// The reader's light or dark theme and the franchise's backdrop, as on the hub's pages.
import { themeToggle } from "./appearance.js";

const app = document.getElementById("app");

// The light/dark switch sits at the end of the signed-in line (.who), on whichever screen is
// drawn: the screens are drawn again often, so it is put back whenever the line is new.
new MutationObserver(() => {
  const who = app.querySelector(".who");
  if (who && !who.querySelector(".gm-theme-toggle")) who.append(themeToggle());
}).observe(app, { childList: true, subtree: true });
let state = null;
let pollTimer = null;

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

/** A request that changes something. The header is what the server checks to know the
 *  request came from this page and not from a form on another site. */
async function post(path, body, raw = false) {
  const res = await fetch(path, {
    method: "POST",
    headers: raw ? { "X-GMHub-Request": "1" } : { "X-GMHub-Request": "1", "Content-Type": "application/json" },
    body: raw ? body : JSON.stringify(body ?? {}),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error ?? `The server said no (${res.status}).`);
  return data;
}

async function get(path) {
  const res = await fetch(path);
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error ?? `The server said no (${res.status}).`);
  return data;
}

async function load() {
  clearTimeout(pollTimer);
  stop();
  app.classList.remove("wide");
  try {
    // The logo, if the GM has put one up, is asked for alongside: the sign-in card shows it.
    [state] = await Promise.all([get("/api/setup"), loadBrand()]);
  } catch (err) {
    app.innerHTML = card("", "Can't reach the server", `<p class="bad">${esc(err.message)}</p>`);
    return;
  }
  (SCREENS[state.step] ?? SCREENS.done)();
}

const STEP_NAMES = ["location", "reach", "signin", "key", "sheets", "franchise", "done"];

function card(eyebrow, title, body, above = "") {
  const who = state?.me
    ? `<div class="who">Signed in as ${esc(state.me.name)}<button id="logout">log out</button></div>` : "";
  return `${who}<section class="card">
      ${above}${eyebrow ? `<p class="eyebrow">${eyebrow}</p>` : ""}<h1>${title}</h1>${body}
    </section>`;
}

function draw(title, body) {
  // "Step 3 of 6" counts only the questions this server is actually asked: a hosted server
  // is never asked about tunnels.
  const steps = STEP_NAMES.filter((s) => s !== "done" && (s !== "reach" || state.location !== "hosted"));
  const at = steps.indexOf(state.step);
  app.innerHTML = card(at >= 0 ? `Set up your server · step ${at + 1} of ${steps.length}` : "", title, body);
  document.getElementById("logout")?.addEventListener("click", async () => { await post("/api/logout"); load(); });
}

function showError(err) {
  const el = document.getElementById("error");
  if (el) el.textContent = err.message;
}

/** Runs a click handler with the button disabled, and shows what went wrong if it fails. */
function on(id, handler) {
  const el = document.getElementById(id);
  el?.addEventListener("click", async () => {
    el.disabled = true;
    try { await handler(); } catch (err) { showError(err); el.disabled = false; }
  });
}

/** Two of the links are Drive folders, not sheets, and a sheet link pasted there is the
 *  easy mistake. The word is made to stand out wherever such a link is asked for. */
function folderBold(sheet, text) {
  const safe = esc(text);
  return sheet.isFolder ? safe.replace(/folder/gi, (w) => `<strong class="folder">${w}</strong>`) : safe;
}

const SCREENS = {
  location() {
    draw("Where is this server running?", `
      <button class="choice" id="home"><b>On a computer at home</b>
        <span>A PC or mini PC you own. The next step makes it reachable for your team.</span></button>
      <button class="choice" id="hosted"><b>On a hosting service</b>
        <span>It already has a public web address.</span></button>
      <div id="more"></div>
      <p class="bad" id="error"></p>`);
    on("home", async () => { await post("/api/setup/location", { location: "home" }); await load(); });

    // A hosted server is asked for its web address: scout links are built from it, and
    // Discord sign-ins come back to it. Filled in already when this page is open at it.
    document.getElementById("hosted").addEventListener("click", () => {
      const here = ["localhost", "127.0.0.1"].includes(window.location.hostname) ? "" : window.location.origin;
      document.getElementById("more").innerHTML = `
        <label class="field"><b>Your web address</b>
          <input type="text" id="address" value="${esc(here)}" placeholder="yourname.example.com" autocomplete="off" spellcheck="false"></label>
        <p class="dim">The address your team will open, starting with https://. Scout links use it. You can change it later on the Team page.</p>
        <div class="row"><span class="sp"></span><button class="go" id="hosted-go">Continue</button></div>`;
      on("hosted-go", async () => {
        await post("/api/setup/location", { location: "hosted", address: document.getElementById("address").value });
        await load();
      });
    });
  },

  reach() {
    draw("How should your team reach it?", `
      <button class="choice" id="tunnel"><b>Through a tunnel<em>recommended</em></b>
        <span>No router settings to change. Your PC connects outward and gets a fixed, secure web address.</span></button>
      <button class="choice" id="portforward"><b>Through port forwarding</b>
        <span>You change your router yourself and supply your own secure web address.</span></button>
      <div id="more"></div>
      <p class="bad" id="error"></p>`);

    on("tunnel", async () => { await post("/api/setup/reach", { reach: "tunnel" }); await load(); });

    document.getElementById("portforward").addEventListener("click", () => {
      document.getElementById("more").innerHTML = `
        <ul class="plain">
          <li>This server is on port <code>${state.port}</code> of this computer.</li>
          <li>On your router, forward port 443 to this computer, port ${state.port}.</li>
          <li>Your team's browsers need a secure (https) address, so you will need your own web address with a certificate in front of the server.</li>
          <li>After you continue, restart the server so it accepts connections from outside this computer.</li>
        </ul>
        <label class="field"><b>Your web address <i>you can add this later</i></b>
          <input type="text" id="address" placeholder="yourname.example.com" autocomplete="off" spellcheck="false"></label>
        <div class="row"><span class="sp"></span><button class="go" id="pf-go">Continue</button></div>`;
      on("pf-go", async () => {
        await post("/api/setup/reach", { reach: "portforward", address: document.getElementById("address").value });
        await load();
      });
    });
  },

  signin() {
    const waitingOnTunnel = state.location === "home" && state.reach === "tunnel";
    draw("Who owns this server?", `
      <p class="dim">Sign in with the Discord account that should be the GM. That account becomes this server's owner.</p>
      ${waitingOnTunnel ? `<p class="note">The tunnel isn't built into this version yet, so for now this server can only be reached from this computer. Your choice is saved and setup can carry on.</p>` : ""}
      <div class="row"><a class="button discord" href="/auth/discord/start">Log in with Discord</a></div>
      <p class="meta">The server only learns your Discord name and ID. It never sees your password and keeps nothing that could act as you.</p>`);
  },

  key() {
    draw("Let it read the league", `
      <p class="dim">Upload the league's Google key file (a <code>.json</code> service-account key). It stays on this server, and your team never needs it.</p>
      <input type="file" id="file" accept=".json,application/json">
      <p class="bad" id="error"></p>
      <div class="row"><span class="sp"></span><button class="go" id="upload">Upload key</button></div>`);
    on("upload", async () => {
      const file = document.getElementById("file").files[0];
      if (!file) throw new Error("Choose the key file first.");
      await post("/api/setup/google-key", await file.arrayBuffer(), true);
      await load();
    });
  },

  sheets() {
    draw("Which sheets should it read?", `
      <p class="dim">Paste the link for each. The server opens every one to check it can read it.</p>
      ${state.googleAccount ? `<p class="meta">Each sheet has to be shared, as a viewer, with <code>${esc(state.googleAccount)}</code></p>` : ""}
      ${state.sheets.map((s) => `
        <label class="field"><b>${folderBold(s, s.label)}<i>${s.required ? "needed" : "optional"}${s.set ? " · saved" : ""}</i></b>
          <input type="text" data-key="${esc(s.key)}" placeholder="${s.set ? "saved — paste a new link to replace it" : (s.isFolder ? "Drive FOLDER link" : "Google Sheets link")}" autocomplete="off" spellcheck="false">
          <span class="meta" id="r-${esc(s.key)}">${folderBold(s, s.hint)}</span></label>`).join("")}
      <p class="bad" id="error"></p>
      <div class="row"><span class="sp"></span><button class="go" id="check">Check and save</button></div>`);

    on("check", async () => {
      const links = {};
      for (const input of app.querySelectorAll("input[data-key]")) {
        const sheet = state.sheets.find((s) => s.key === input.dataset.key);
        // An empty box for a sheet that is already saved means "leave it alone".
        if (input.value.trim() || !sheet.set) links[input.dataset.key] = input.value;
      }
      const res = await post("/api/setup/sheets", { links });
      for (const r of res.results) {
        const line = document.getElementById(`r-${r.key}`);
        line.textContent = r.message;
        line.className = r.ok ? "meta ok" : "meta bad";
      }
      if (res.step !== "sheets") {
        document.getElementById("check").outerHTML = `<button class="go" id="next">Continue</button>`;
        document.getElementById("next").addEventListener("click", load);
      } else {
        document.getElementById("check").disabled = false;
        throw new Error("Some sheets that are needed couldn't be opened. Fix those and check again.");
      }
    });
  },

  async franchise() {
    draw("Which franchise is yours?", `<p class="dim">reading the franchise list…</p>`);
    let list;
    try {
      list = (await get("/api/setup/franchises")).franchises;
    } catch (err) {
      draw("Which franchise is yours?", `<p class="bad">${esc(err.message)}</p>`);
      return;
    }
    draw("Which franchise is yours?", `
      <label class="field"><b>Franchise</b>
        <select id="pick"><option value="">— choose —</option>
          ${list.map((f) => `<option value="${esc(f.name)}">${esc(f.gm ? `${f.gm} - ${f.name}` : f.name)}</option>`).join("")}</select></label>
      <p class="meta">The first sync starts as soon as you continue. It reads every season, so it takes a minute or two.</p>
      <p class="bad" id="error"></p>
      <div class="row"><span class="sp"></span><button class="go" id="go">Continue</button></div>`);
    on("go", async () => {
      await post("/api/setup/franchise", { name: document.getElementById("pick").value });
      await load();
    });
  },

  done() {
    if (!state.me) {
      // With a logo: the logo on top, and the franchise's name above the title.
      const brand = currentBrand();
      app.innerHTML = card(brand.hasLogo ? esc(brand.franchise ?? "") : "", brand.hasLogo ? "GM Hub" : "GM Hub Server", `
        <p class="dim">This server is set up. Sign in to use it.</p>
        <div class="row"><a class="button discord" href="/auth/discord/start">Log in with Discord</a></div>`,
        logoImg(48, "card-logo"));
      return;
    }

    // Straight after setup the server is still empty: the first sync is reading every
    // season. The GM watches that finish here, and then the Team page opens by itself.
    const sync = state.sync;
    if (sync?.running && !sync.lastFinishedUtc) {
      app.innerHTML = card("", "Getting your server ready", `
        ${state.franchise ? `<p class="dim">${esc(state.franchise)}</p>` : ""}
        <p class="dim">${esc(sync.label ?? "Syncing…")}</p><div class="bar"><i style="width:${Math.round(sync.fraction * 100)}%"></i></div>
        <p class="meta">This reads every season, so it takes a minute or two. The page moves on by itself.</p>`);
      document.getElementById("logout")?.addEventListener("click", async () => { await post("/api/logout"); load(); });
      pollTimer = setTimeout(load, 1500);
      return;
    }

    home({ app, esc, get, post, reload: load });
  },
};

// Which build this is, at the foot of every screen, so nobody mistakes it for finished.
get("/api/status")
  .then((s) => { document.getElementById("build").textContent = `${s.product} · ${s.stage} · v${s.version}`; })
  .catch(() => {});

load();
