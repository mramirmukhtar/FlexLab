// FlexLab AI's own window. The page is served by FlexLab's tools front (it lives through script reloads); Unity writes what it
// shows (state, chats as JSON) and takes what it asks from an outbox. The look follows the chat window in Unity (LiveAgent.cs).
"use strict";
const $ = id => document.getElementById(id);
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
// What the page remembers (the chat shown, drafts, what waits to go) is kept per project: the browser keeps it per address, and
// another project may get this port later — so every key carries the start of this project's token. Drafts, waiting asks and
// "sending…" messages have a key each, so two windows of the page never overwrite each other's.
const PRE = "flexlab." + (location.pathname.split("/")[2] || "").slice(0, 12) + ".";
const store = {
  get: (k, d) => { try { const v = localStorage.getItem(PRE + k); return v == null ? d : JSON.parse(v); } catch { return d; } },
  set: (k, v) => { try { localStorage.setItem(PRE + k, JSON.stringify(v)); } catch { } },
  del: k => { try { localStorage.removeItem(PRE + k); } catch { } },
  keys: prefix => { const out = []; try { for (let i = 0; i < localStorage.length; i++) { const k = localStorage.key(i); if (k.startsWith(PRE + prefix)) out.push(k.slice(PRE.length)); } } catch { } return out; },
};
// a set of things kept one key each: read whole, and written back only where this window changed something
function loadEach(prefix, saved) { const o = {}; for (const k of store.keys(prefix)) { const v = store.get(k, null); if (v != null) { o[k.slice(prefix.length)] = v; saved.set(k.slice(prefix.length), JSON.stringify(v)); } } return o; }
function saveEach(prefix, items, saved) {
  for (const [id, v] of Object.entries(items)) { const j = JSON.stringify(v); if (saved.get(id) !== j) { store.set(prefix + id, v); saved.set(id, j); } }
  for (const id of [...saved.keys()]) if (!(id in items)) { store.del(prefix + id); saved.delete(id); }
}
// (what an older page kept under shared names comes along once)
try {
  if (localStorage.getItem(PRE + "moved") == null) {
    localStorage.setItem(PRE + "moved", "1");
    const old = k => { try { return JSON.parse(localStorage.getItem("flexlab." + k)); } catch { return null; } };
    for (const k of ["shown", "side", "sideW", "expanded", "collapsed", "dismissed"]) { const v = old(k); if (v != null) store.set(k, v); }
    for (const [id, d] of Object.entries(old("drafts") || {})) store.set("d." + id, d);
    for (const a of old("outq") || []) if (a && a.id) store.set("q." + a.id, a);
    for (const x of old("pending") || []) if (x && x.id) store.set("p." + x.id, x);
    for (const k of ["shown", "side", "sideW", "expanded", "collapsed", "dismissed", "drafts", "outq", "pending"]) localStorage.removeItem("flexlab." + k);
  }
} catch { }

// ── icons: the chat window's 16-pt line drawings (FlexUI.cs) ──
const P = (d, extra = "") => `<svg class="i" viewBox="0 0 16 16"${extra}>${d}</svg>`;
const I = {
  sidebar: P('<rect x="0.7" y="1.5" width="14.6" height="13" rx="3" stroke-width="1.4"/><path d="M5.7 2.5V13.5" stroke-width="1.4"/>'),
  plus: P('<path d="M2 8H14M8 2V14" stroke-width="1.6"/>'),
  copy: P('<rect x="5.5" y="5.5" width="9" height="9" rx="2" stroke-width="1.3"/><path d="M3.5 10.5V3.5H10.5"/>'),
  pencil: P('<path d="M3 13L3.5 10L11 2.5L13.5 5L6 12.5Z"/><path d="M9.5 4L12 6.5"/>'),
  rewind: P('<path d="M3.11 6.72A5.2 5.2 0 1 1 3.11 10.28"/><path d="M2.6 3.6L2.9 6.9L6.2 6.6"/>'),
  fork: P('<path d="M2 8H6L12.5 3M6 8L12.5 13M9.3 3H12.5V6.2M9.3 13H12.5V9.8"/>'),
  chevR: P('<path d="M6.5 5L9.5 8L6.5 11"/>'),
  chevD: P('<path d="M5 6.5L8 9.5L11 6.5"/>'),
  chevBigD: P('<path d="M3.8 5.9L8 10.1L12.2 5.9"/>'),
  chevBigU: P('<path d="M3.8 10.1L8 5.9L12.2 10.1"/>'),
  file: P('<rect x="3" y="1.5" width="10" height="13" rx="2" stroke-width="1.3"/><path d="M5.5 6H10.5M5.5 9H10.5" stroke-width="1.2" stroke-linecap="butt"/>'),
  folder: P('<rect x="1" y="4.5" width="14" height="10" rx="2" stroke-width="1.3"/><rect x="1" y="2" width="6" height="3" rx="1.2" fill="currentColor" stroke="none"/>'),
  obj: P('<path d="M8 1.8L13.4 4.9V11.1L8 14.2L2.6 11.1V4.9Z M8 8V1.8 M8 8L2.6 11.1 M8 8L13.4 11.1" stroke-width="1.3"/>'),
  enter: P('<path d="M14 2V10H2M5.5 6.5L2 10L5.5 13.5" stroke-width="2"/>'),
  pin: P('<path fill="currentColor" stroke="none" fill-rule="evenodd" d="M8 14.8L4.45 7.6A4 4 0 1 1 11.55 7.6ZM8 4.3A1.45 1.45 0 1 0 8 7.2A1.45 1.45 0 0 0 8 4.3Z"/>'),
  path: P('<path d="M1.6 12L5.84 4.64L10 10.56L14.4 4" stroke-width="1.3"/><circle cx="1.6" cy="12" r="1.3" fill="currentColor" stroke="none"/><circle cx="14.4" cy="4" r="1.3" fill="currentColor" stroke="none"/>'),
  area: P('<path d="M8 1.6L14.09 6.02L11.76 13.18H4.24L1.91 6.02Z" fill="currentColor" fill-opacity="0.3" stroke-width="1.1"/>'),
  mic: P('<rect x="6.4" y="2.56" width="3.2" height="6.4" rx="1.6" fill="currentColor" stroke="none"/><path d="M4.48 6.4A3.52 3.52 0 0 0 11.52 6.4M8 9.92V12.64M6.08 12.8H9.92" stroke-width="1.04"/>'),
  commit: P('<path d="M0.8 8H4.2M11.8 8H15.2" stroke-width="1.6"/><circle cx="8" cy="8" r="3.4" stroke-width="1.6"/>'),
  close: P('<path d="M4 4L12 12M12 4L4 12" stroke-width="1.6"/>'),
  dots: '<svg viewBox="0 0 16 16" width="16" height="16" fill="currentColor"><circle cx="3.5" cy="8" r="1.25"/><circle cx="8" cy="8" r="1.25"/><circle cx="12.5" cy="8" r="1.25"/></svg>',
};
const TUBE = '<svg class="tube" viewBox="0 0 100 100"><g transform="rotate(-32 50 50)" fill="none" stroke="currentColor" stroke-linecap="round"><path d="M38 21 V75 A12 12 0 0 0 62 75 V21" stroke-width="6.5"/><path d="M33 19 H67" stroke-width="7"/><path d="M43.5 51 V75 A6.5 6.5 0 0 0 56.5 75 V51 Z" fill="currentColor" stroke="none"/><circle cx="51" cy="40" r="2.8" stroke-width="3"/></g></svg>';

// ── talking to the front ──
const base = location.pathname.endsWith("/") ? location.pathname : location.pathname + "/";
// an ask (send, stop, rewind…) waits here — also over a page reload — until the front has it; Unity says back what came of it ("did")
const newId = () => Date.now().toString(36) + Math.random().toString(36).slice(2, 8);
const PAGE = newId();             // this window: what Unity hands back for an ask of it (a chat to show, things to attach) comes here
// (asks another window is sending this moment aren't taken over: only ones left waiting; none past the time Unity would still do them)
let outq = [];
for (const k of store.keys("q.")) { const a = store.get(k, null), age = a ? Date.now() - (a.at || 0) : 0; if (!a || age > 11 * 60000) store.del(k); else if (age > 3000) outq.push(a); }
outq.sort((a, b) => (a.at || 0) - (b.at || 0));
const asked = new Map();          // ask id → the ask, until Unity says how it went (a refusal shows as a note)
for (const a of outq) if (a.id) asked.set(a.id, a);
function act(a) {
  a.id ||= newId(); a.at ||= Date.now(); a.page = PAGE;
  outq.push(a); store.set("q." + a.id, a); asked.set(a.id, a);
  flush();
  return a.id;
}
let flushing = false, flushTimer = 0;
async function flush() {
  if (flushing) return;
  flushing = true; clearTimeout(flushTimer);
  let again = false;
  try {
    while (outq.length) {
      let r = null;
      try { r = await fetch(base + "do", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(outq[0]) }); } catch { }
      if (!r || (!r.ok && r.status !== 400)) { again = true; break; }   // the front isn't there (Unity closed or restarting): later
      store.del("q." + outq.shift().id);
    }
  } finally { flushing = false; }
  if (again) flushTimer = setTimeout(flush, 1500);
}
// a question to Unity that only its answer in the state matters for ("@" matches): sent once, not kept, not answered by id
function query(a) { a.at = Date.now(); fetch(base + "do", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(a) }).catch(() => { }); }
async function post(path, body) { try { const r = await fetch(base + path, { method: "POST", body }); return r.ok ? r.text() : (r.status === 413 ? "\u0000" + await r.text() : ""); } catch { return ""; } }

let fails = 0;
let S = null, slowS = null, liveS = null, V = null, shown = store.get("shown", ""), sVer = 0, lVer = 0, cVer = 0, phase = "", closed = false, poll = null, first = true;
let seen = { open: 0, back: 0, add: 0, dict: 0, prev: 0, outside: 0 };
const views = {};                 // chat id → its last view (switching back shows it at once, also during a reload)
const expanded = new Set(store.get("expanded", []));
let expVer = 0, agoTick = 0;      // what is unfolded changed / "3 minutes ago" moved on: the chat's blocks are drawn again (else kept: a long chat isn't rebuilt at every poll)
for (const m of ["add", "delete"]) { const f = expanded[m].bind(expanded); expanded[m] = x => { expVer++; return f(x); }; }
const collapsed = new Set(store.get("collapsed", []));
const pendSaved = new Map(), draftSaved = new Map();
let pending = Object.values(loadEach("p.", pendSaved)).sort((a, b) => a.at - b.at);   // messages sent from here that Unity hasn't taken yet: "sending…" (or why not) under the chat
const savePending = () => saveEach("p.", Object.fromEntries(pending.map(p => [p.id, p])), pendSaved);
const drafts = loadEach("d.", draftSaved);   // chat id → { text, files }, kept over a page reload
let draftTimer = 0;
const flushDrafts = () => { clearTimeout(draftTimer); saveEach("d.", Object.fromEntries(Object.entries(drafts).filter(([, d]) => d.text || d.files.length)), draftSaved); };
const saveDrafts = () => { clearTimeout(draftTimer); draftTimer = setTimeout(flushDrafts, 300); };
// another window of the page changed one of these: this one has it too (but never over what is being typed here)
addEventListener("storage", e => {
  if (!e.key || !e.key.startsWith(PRE)) return;
  const k = e.key.slice(PRE.length); let v = null; try { v = e.newValue == null ? null : JSON.parse(e.newValue); } catch { }
  if (k.startsWith("p.")) {
    const id = k.slice(2); pending = pending.filter(p => p.id !== id);
    if (v) { pending.push(v); pending.sort((a, b) => a.at - b.at); pendSaved.set(id, e.newValue); } else pendSaved.delete(id);
    if (S) renderMsgs();
  } else if (k.startsWith("d.")) {
    const id = k.slice(2);
    if (id === shown && document.activeElement === $("input")) return;
    if (v) { drafts[id] = v; draftSaved.set(id, e.newValue); } else { delete drafts[id]; draftSaved.delete(id); }
    if (id === shown) loadDraft();
  }
});
addEventListener("pagehide", () => { try { saveDraft(); flushDrafts(); } catch { } });
const mdCache = new Map();        // Markdown → HTML, so a streaming answer doesn't re-parse the whole chat four times a second
let listMode = "";                // "", "archived", "other"
let stick = true, renaming = null, sideOpen = store.get("side", true), sideW = store.get("sideW", 250);
let drawer = false;                // too narrow for both: the list slides over the chat until a chat is picked (click outside, Esc)
const narrow = () => innerWidth <= 480;
// one more window of the page ("New window", Cmd/Ctrl+click on a chat): opened on "#new" (its own new chat) or "#chat=<id>",
// its list closed, as the chat window opens another of itself; it keeps its chat in its address, not in what the first window remembers
const opened = new URLSearchParams(location.hash.slice(1)), extra = opened.has("new") || opened.has("chat");
let wantNew = opened.has("new");
if (opened.get("chat")) shown = opened.get("chat");
if (extra) sideOpen = false;
if (wantNew) history.replaceState(null, "", location.pathname);
// opened from Unity's menu: where to stand (flush right of Unity's window, ChatPage.Beside), once — a reload stays put
{ const at = new URLSearchParams(location.search).get("at")?.split(",").map(Number);
  // size first: a window opened while Chrome already runs comes at its old size, and a move made then is cut short by the screen edge
  if (at?.length === 4 && at.every(Number.isFinite)) { try { resizeTo(at[2], at[3]); moveTo(at[0], at[1]); } catch { }
    history.replaceState(null, "", location.pathname + location.hash); } }
function openWindow(chat) { window.open(base + (chat ? "#chat=" + encodeURIComponent(chat) : "#new"), "_blank", "popup,width=900,height=1000"); }

async function loop() {
  for (;;) {
    poll = new AbortController();
    const t0 = Date.now(), had = sVer + ":" + lVer + ":" + cVer;
    try {
      const q = `state?chat=${encodeURIComponent(shown)}&s=${sVer}&l=${lVer}&c=${cVer}&ph=${encodeURIComponent(phase)}&seen=${front() ? 1 : 0}&w=${PAGE}`;
      const r = await fetch(base + q, { signal: poll.signal, cache: "no-store" });
      if (!r.ok) throw new Error(r.status);
      const j = await r.json();
      closed = false; phase = j.phase || "";
      // Unity's state comes in two parts: the lists (seldom) and what moves all the time (small); the page reads them as one
      if (j.state) { slowS = j.state; sVer = j.s; }
      if (j.live) { liveS = j.live; lVer = j.l; }
      if ((j.state || j.live) && slowS && liveS) { S = Object.assign({}, slowS, liveS); newBuild(); }
      if (j.chat && j.chat.id === shown) {
        let ch = j.chat;
        if (ch.from != null) {   // only what changed since the version this page has: its lines from "from" on
          ch = V && V.id === ch.id ? { ...ch, lines: V.lines.slice(0, ch.from).concat(ch.lines) } : null;
          if (ch) { delete ch.from; delete ch.prev; }
        }
        if (ch) { V = ch; views[V.id] = V; cVer = j.c; } else cVer = 0;   // (no chat to add it to: the whole chat next time)
      }
      take();
      render();
      fails = 0;
      // an answer with nothing new that came at once: never ask again in a tight loop
      if (Date.now() - t0 < 60 && sVer + ":" + lVer + ":" + cVer === had && !j.state && !j.live && !j.chat) await new Promise(r => setTimeout(r, 300));
    } catch (e) {
      if (e.name === "AbortError") continue;
      if (++fails >= 3) { closed = true; renderBanner(); }   // one failed read (a file caught mid-write) isn't Unity gone
      await new Promise(r => setTimeout(r, fails >= 3 ? 1500 : 200));
    }
  }
}
// FlexLab was updated under this page: it loads itself again, on the new files (what is typed and what waits to go are kept)
let builtOn = null;
function newBuild() {
  if (!S.build) return;
  if (builtOn == null) { builtOn = S.build; return; }
  if (S.build === builtOn) return;
  const last = +(sessionStorage.getItem("flexlab.reloaded") || 0);
  if (Date.now() - last < 15000) { builtOn = S.build; return; }   // (never in a loop)
  sessionStorage.setItem("flexlab.reloaded", String(Date.now()));
  saveDraft(); flushDrafts();
  location.reload();
}
const front = () => document.visibilityState === "visible" && document.hasFocus();
// in front or not: Unity is told at once (what you look at counts as seen; a hidden page's chat doesn't)
for (const ev of ["focus", "blur", "visibilitychange"]) addEventListener(ev, () => { if (poll) poll.abort(); if (S) renderMsgs(); });
// what came while the page was away: lines are seen while it is in front; a "New" line marks the rest when it comes back, until
// the next message is sent (as in the chat window)
// (kept per chat over a reload of the page, as the chat window keeps it over its own)
const seenCount = {}, newFrom = {}; let wasFront = false;
for (const k of store.keys("n.")) { const v = store.get(k, null), id = k.slice(2); if (v && v.seen >= 0) { seenCount[id] = v.seen; if (v.from > 0) newFrom[id] = v.from; } }
const seenSaved = {};
function saveSeen(id) {
  const j = (seenCount[id] ?? -1) + "|" + (newFrom[id] ?? 0);
  if (seenSaved[id] === j) return;
  seenSaved[id] = j;
  if (seenCount[id] == null) store.del("n." + id); else store.set("n." + id, { seen: seenCount[id], from: newFrom[id] || 0 });
}
// a new chat is made here, by its id (as Unity names them): Unity has it once this window shows it or sends in it
const pad2 = n => String(n).padStart(2, "0");
function blank(id) { return { id, title: "New chat", session: false, onBranch: true, branch: "", archived: false, ctx: 0, ctxMax: 0, compact: "", doneAt: "0", lines: [], blank: true }; }
function newChat() {
  const listed = S && [S.chats, S.archived, S.other].some(l => l.some(c => c.id === shown));
  const empty = V ? !V.lines.length : !listed;
  if (shown && empty && !pending.some(p => p.chat === shown) && !(S && S.busy[shown])) { $("input").focus(); return; }   // the open chat is still empty: it is the new one
  const d = new Date(), id = `${d.getFullYear()}${pad2(d.getMonth() + 1)}${pad2(d.getDate())}-${pad2(d.getHours())}${pad2(d.getMinutes())}${pad2(d.getSeconds())}-` + Math.random().toString(16).slice(2, 8).padEnd(6, "0");
  views[id] = blank(id);   // no answer from Unity is needed, so "+" works while it reloads
  show(id); $("input").focus();
}
function show(id) {
  if (!id || id === shown) return;
  saveDraft(); shown = id; V = views[id] || null;
  if (extra) history.replaceState(null, "", "#chat=" + encodeURIComponent(id)); else store.set("shown", id); cVer = 0; stick = true; loadDraft();
  if (poll) poll.abort();
  render();
}

// what Unity hands back: a chat to show (a new one, a fork), a message to edit again, things to attach
function take() {
  if (!S) return;
  const listed = id => [S.chats, S.archived, S.other].some(l => l.some(c => c.id === id));
  const gone = S.gone || [];
  if (first) { first = false; seen = { open: S.open?.seq || 0, back: S.back?.seq || 0, add: S.add?.seq || 0, dict: S.dict?.fin?.seq || 0, prev: S.preview?.seq || 0, outside: S.outside?.seq || 0 }; if (!shown) show(S.current || S.chats[0]?.id); }
  if (wantNew) { wantNew = false; newChat(); }
  // the chat shown was deleted (Unity says which were, lately): another one
  for (const g of gone) if (seenCount[g] != null) { delete seenCount[g]; delete newFrom[g]; saveSeen(g); }
  if (gone.includes(shown)) { delete drafts[shown]; delete views[shown]; const next = S.current && !gone.includes(S.current) ? S.current : S.chats.find(c => !gone.includes(c.id))?.id; if (next) show(next); else { shown = ""; V = null; newChat(); } }
  // a chat that has no view yet and isn't one of Unity's (made here; or shown before a restart, still empty then): an empty one
  if (shown && !V && !listed(shown)) { V = views[shown] = blank(shown); }
  const mine = document.visibilityState === "visible";   // two pages on one project: the one that asked takes what comes back (not from an ask: the one in view)
  const forMe = x => x.by ? x.by === PAGE : mine;
  if (S.open && S.open.seq > seen.open) { seen.open = S.open.seq; if (forMe(S.open)) show(S.open.chat); }
  if (S.back && S.back.seq > seen.back && !forMe(S.back)) seen.back = S.back.seq;
  if (S.add && S.add.seq > seen.add && !forMe(S.add)) seen.add = S.add.seq;
  if (S.outside && S.outside.seq > seen.outside) {
    seen.outside = S.outside.seq;
    if (forMe(S.outside) && outsideAt) {
      const its = S.outside.items;
      menu([{ head: "Open conversation from Claude app or terminal" }, ...(its.length ? its.map(o => ({ t: when(o.at) + " — " + o.title, do: () => act({ a: "openOutside", session: o.session }) })) : [{ t: "None for this project", off: true }])], outsideAt[0], outsideAt[1]);
      outsideAt = null;
    }
  }
  if (S.back && S.back.seq > seen.back) {
    seen.back = S.back.seq;
    const inp = $("input"); inp.value = inp.value ? inp.value + "\n" + S.back.text : S.back.text;
    for (const f of S.back.files) if (!draft().files.some(x => x.p === f.p)) draft().files.push(f);
    grow(); renderAttach(); inp.focus();
  }
  if (S.add && S.add.seq > seen.add) { seen.add = S.add.seq; for (const f of S.add.files) if (!draft().files.some(x => x.p === f.p)) draft().files.push(f); renderAttach(); }
  if (S.preview && S.preview.seq > seen.prev) { seen.prev = S.preview.seq; if (forMe(S.preview) && S.preview.file) openPreview(S.preview.file); }   // a file link clicked here: beside the chat
  takeDictation(mine);
  // what Unity did with each ask: a send leaves "sending…" once taken; one it couldn't do says why
  const did = S.did || {};
  let changed = false;
  // (the message's line in the chat carries the ask's id too: it has arrived whatever Unity still remembers of its asks)
  const here = V ? new Set(V.lines.map(l => l.ask).filter(Boolean)) : null;
  for (const p of pending) {
    if (here && p.chat === V.id && here.has(p.id)) { p.gone = true; changed = true; continue; }
    if (p.err || !(p.id in did)) continue;
    if (did[p.id]) { p.err = did[p.id]; changed = true; } else { p.gone = true; changed = true; }
  }
  for (const p of pending) if (!p.err && !p.gone && Date.now() - p.at > 11 * 60000 && !outq.some(a => a.id === p.id)) { p.err = "Not sent: Unity didn't take it."; changed = true; }
  if (changed) { pending = pending.filter(p => !p.gone); savePending(); }
  for (const [id, a] of asked) if (id in did) {
    asked.delete(id);
    if (a.a === "external") {   // the message for the person's own agent: said only once Unity has it; not taken — back in the input
      if (!did[id]) toast(a.now ? "Copied — paste it in your agent's chat" : "It is in Unity's FlexLab MCP window: send it from there.");
      else { if (a.from === shown) saveDraft(); const d = drafts[a.from] ||= { text: "", files: [] }; d.text = d.text ? d.text + "\n" + a.text : a.text; for (const f of a.tiles || []) if (!d.files.some(x => x.p === f.p)) d.files.push(f); if (a.from === shown) loadDraft(); saveDrafts(); }
    }
    if (did[id] && a.a !== "send") toast(did[id]);
  }
  saveDrafts();
}
let toastTimer = 0;
function toast(t) { const el = $("toast"); el.textContent = t; el.classList.add("on"); clearTimeout(toastTimer); toastTimer = setTimeout(() => el.classList.remove("on"), 7000); }

// ── drawing ──
function render() {
  if (!S) return;
  document.body.className = (S.dark ? "dark" : "light") + (S.update ? " upd" : "");
  // a new FlexLab: a bar at the very top until it is updated
  const ub = S.update ? `<span>${esc(S.update.text)}</span>${S.update.can ? `<button id="updateBtn">Update</button>` : ""}` : "", ue = $("update");
  if (ue.dataset.h !== ub) { ue.innerHTML = ub; ue.dataset.h = ub; }
  renderSide(); renderHead(); renderTasks(); renderMsgs(); renderComposer(); renderBanner(); renderChip(); renderModal(); renderCommit();
}

// over the input: Unity's last error ("Fix this"), or a big idle chat ("Compact"); ✕ hides it
const dismissed = new Set(store.get("dismissed", []));
const hash = t => { let h = 5381; for (let i = 0; i < t.length; i++) h = (h * 33 + t.charCodeAt(i)) | 0; return (h >>> 0).toString(36); };
function renderChip() {
  const el = $("chip");
  let h = "", cls = "";
  if (S.error && !dismissed.has("e:" + hash(S.errorKey))) { cls = "err"; h = `<span class="t">⚠  ${esc(S.error)}</span><button data-chip="fix">Fix this</button><button class="x" data-chip="x" data-key="e:${hash(S.errorKey)}">✕</button>`; }
  else if (V && V.compact && !dismissed.has("c:" + V.id + V.doneAt)) { cls = "big"; h = `<span class="t">${esc(V.compact)}</span><button data-chip="compact">Compact</button><button class="x" data-chip="x" data-key="c:${esc(V.id + V.doneAt)}">✕</button>`; }
  if (el.dataset.h !== h) { el.innerHTML = h; el.dataset.h = h; el.className = h ? "on " + cls : ""; }
}
// Rewind's question, asked here (Unity puts it in its state; the answer goes back as an ask)
// (also "Open in Claude" when FlexLab isn't connected, and what the page itself asks: askHere)
let answered = "", localAsk = null, askN = 0;
function askHere(title, msg, buttons, done, input) { localAsk = { title, msg, buttons, done, input, n: ++askN }; renderModal(); }   // buttons[0]: the main one; 1: cancel; input: a text to edit (done gets it second)
function answerHere(k) { const q = localAsk; if (!q) return; const v = $("mInput") ? $("mInput").value : undefined; localAsk = null; renderModal(); q.done(k, v); }
function renderModal() {
  const c = localAsk || (S?.confirm && (!S.confirm.by || S.confirm.by === PAGE) ? S.confirm : null), key = !c ? "" : localAsk ? "here:" + localAsk.n : c.chat + ":" + c.ms + (c.a || ""), m = $("modal");
  if (!c || key === answered) { m.classList.remove("on"); return; }
  if (m.dataset.key === key && m.classList.contains("on")) return;
  m.dataset.key = key;
  $("mTitle").textContent = c.title; $("mMsg").textContent = c.msg; $("mMsg").style.display = c.msg ? "" : "none";
  $("mField").innerHTML = c.input != null ? `<input id="mInput" value="${esc(c.input)}">` : "";
  $("mBtns").innerHTML = c.buttons.map((b, k) => ({ b, k })).filter(x => x.k !== 0).concat([{ b: c.buttons[0], k: 0 }])
    .map(x => `<button class="${x.k === 0 ? "first" : ""}" data-answer-undo="${x.k}">${esc(x.b)}</button>`).join("");
  m.classList.add("on");
  if (c.input != null) { $("mInput").focus(); $("mInput").select(); }
}

function renderBanner() {
  const b = $("banner");
  const t = closed ? "Unity is closed — this window comes back when it opens. What you type here stays."
    : phase ? phase + " · keep going: what you send goes when it's done" : "";
  b.textContent = t; b.classList.toggle("on", !!t);
}

// chat list: date sections, forks as a tree, a pulsing dot while a chat works, a steady one when it waits for you
function section(ms) {
  const d = new Date(ms); d.setHours(0, 0, 0, 0); const t = new Date(); t.setHours(0, 0, 0, 0);
  const days = Math.round((t - d) / 86400000);
  return days <= 0 ? "Today" : days === 1 ? "Yesterday" : days < 7 ? "This week" : "Older";
}
function treeRows(chats) {
  const byId = {}; for (const c of chats) byId[c.id] = c;
  const kids = {}, roots = [];
  for (const c of chats) if (c.parent && c.parent !== c.id && byId[c.parent]) (kids[c.parent] ||= []).push(c); else roots.push(c);
  for (const k in kids) kids[k].sort((a, b) => a.id < b.id ? -1 : 1);
  const anc = new Set();   // the shown chat's parents stay open, so a fresh fork isn't hidden in a folded tree
  for (let c = byId[shown], d = 0; c && c.parent && d < 64; c = byId[c.parent], d++) anc.add(c.parent);
  const latest = {};
  const L = (c, d) => { if (latest[c.id] != null) return latest[c.id]; let t = c.updated; latest[c.id] = t; if (d < 64) for (const k of kids[c.id] || []) t = Math.max(t, L(k, d + 1)); return latest[c.id] = t; };
  roots.sort((a, b) => L(b, 0) - L(a, 0));
  const rows = [], seenIds = new Set();
  const add = (c, depth) => { if (seenIds.has(c.id)) return; seenIds.add(c.id); const has = !!kids[c.id], open = !collapsed.has(c.id) || anc.has(c.id); rows.push({ c, depth, kids: has, open }); if (has && open) for (const k of kids[c.id]) add(k, Math.min(depth + 1, 6)); };
  for (const r of roots) add(r, 0);
  return rows;
}
function renderSide() {
  const open = narrow() ? drawer : sideOpen;
  const side = $("side"); side.classList.toggle("hidden", !open); side.style.width = (narrow() ? Math.min(sideW, innerWidth - 48) : sideW) + "px";
  layoutPreview();
  $("showSide").style.display = open ? "none" : "";
  $("showSide").classList.toggle("waits", !open && S.chats.some(c => c.id !== shown && c.needs));   // another chat waits for you
  if (listMode === "archived" && !S.archived.length || listMode === "other" && !S.other.length) listMode = "";
  let chats = listMode === "archived" ? S.archived : listMode === "other" ? S.other : S.chats;
  // the new chat made here, until Unity lists it (it may be reloading scripts)
  if (!listMode && shown && V && V.blank && ![S.chats, S.archived, S.other].some(l => l.some(c => c.id === shown)))
    chats = [{ id: shown, title: V.title, parent: "", updated: Date.now(), running: false, needs: false, empty: true, branch: "", now: "", forks: 0, kids: 0, session: false }, ...chats];
  const rows = treeRows(chats);
  let h = "", last = null;
  for (const r of rows) {
    if (r.depth === 0) { const s = section(r.c.updated); if (s !== last) { h += `<div class="sec">${s}</div>`; last = s; } }
    const c = r.c, sel = c.id === shown;
    let g = ""; for (let d = 1; d <= r.depth; d++) g += `<i class="guide" style="left:${10 + (d - 1) * 14 + 6}px"></i>`;
    const pad = 10 + r.depth * 14 + (r.kids || r.depth > 0 ? 0 : 0);
    const chev = r.kids ? `<span class="chev" data-fold="${esc(c.id)}">${r.open ? I.chevD : I.chevR}</span>` : (r.depth > 0 ? `<span style="width:18px;flex:none"></span>` : "");
    const title = r.depth > 0 ? c.title.replace(/^[↳ ]+/, "") : c.title;
    const tip = c.title + "\n" + (c.running ? (c.now || "working") + "…" : when(c.updated));
    const right = c.running ? `<i class="pulse"></i>` : c.needs ? `<i class="wait"></i>` : "";
    const name = renaming === c.id ? `<input id="ren" value="${esc(c.title)}">` : `<span class="t" title="${esc(tip)}">${esc(title)}</span>`;
    h += `<div class="crow${sel ? " sel" : ""}${r.depth ? " child" : ""}${c.running ? " running" : ""}" data-id="${esc(c.id)}" style="padding-left:${pad}px">${g}${chev}${name}<span class="dots" data-menu="${esc(c.id)}">${I.dots}</span>${right}</div>`;
  }
  // (while a chat is being renamed the list stays as it is: a redraw would put the old title back into the field)
  if ($("list").dataset.h !== h && !(renaming && $("ren"))) { $("list").innerHTML = h; $("list").dataset.h = h; const ren = $("ren"); if (ren) { ren.focus(); ren.select(); } }
  const feet = [];
  if (listMode) feet.push(["←  Back to chats", ""]);
  else { if (S.other.length) feet.push([`Other branches (${S.other.length})`, "other"]); if (S.archived.length) feet.push([`Archived (${S.archived.length})`, "archived"]); }
  const fh = feet.map(f => `<button data-mode="${f[1]}">${esc(f[0])}</button>`).join("");
  if ($("feet").dataset.h !== fh) { $("feet").innerHTML = fh; $("feet").dataset.h = fh; }
}
function when(ms) {
  const t = new Date(ms), d = new Date(); const hm = t.toTimeString().slice(0, 5);
  const day = x => new Date(x.getFullYear(), x.getMonth(), x.getDate()).getTime();
  if (day(t) === day(d)) return "today, " + hm;
  if (day(d) - day(t) === 86400000) return "yesterday, " + hm;
  return t.toLocaleString("en-US", { month: "short", day: "numeric" }) + ", " + hm;
}
function ago(l) {
  if (!l.ms) return l.at || "";
  const s = (Date.now() - l.ms) / 1000;
  if (s < 60) return "just now";
  if (s < 3600) { const m = Math.floor(s / 60); return m === 1 ? "1 minute ago" : m + " minutes ago"; }
  if (s < 86400) { const h = Math.floor(s / 3600); return h === 1 ? "1 hour ago" : h + " hours ago"; }
  return new Date(l.ms).toLocaleString("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" }).replace(",", "");
}

function renderHead() {
  const t = V ? V.title : (S.chats.find(c => c.id === shown)?.title || "New chat");
  if ($("chatTitle").textContent !== t) $("chatTitle").textContent = t;
  const dt = t + " — FlexLab AI" + (S.chats.some(c => c.needs) ? " •" : "");   // a chat waits for you, as on the chat window's tab
  if (document.title !== dt) document.title = dt;
  // right of the title, as in the chat window: Open in Claude (a chat with a conversation, not at work; not in a narrow window: the
  // chat's menu has it too), Replay while the recorder runs in Play / Last replay after, Commit
  let h = "";
  if (V && V.session && !S.busy[V.id] && $("main").clientWidth >= 420) h += `<button class="hbtn" data-head="claude" data-tip="Go on with this chat in the Claude app; what's said there shows here when you come back">Open in Claude</button>`;
  if (S.replay) h += `<button class="hbtn replay${S.replay.rec ? " rec" : ""}" data-head="replay"><i></i>${S.replay.rec ? "Replay" : "Last replay"}</button>`;
  const more = `<button class="icon" data-head="more" title="More">${I.dots}</button>`;
  h += `<button class="icon${commitOpen ? " on" : ""}" data-head="commit" data-tip="${S.canCommit ? "Commit" : "Commit — host only"}">${I.commit}</button>`;
  h += more;
  const hb = $("headBtns"); if (hb.dataset.h !== h) { hb.innerHTML = h; hb.dataset.h = h; }
}

// ── Commit, the chat window's popup: what was done in points — each its own commit, its title the message — ticked or not, one
// button makes the commits (local, never a push); under it the commits made before, one opens to its files and can be undone ──
let commitOpen = false, commitStray = false, commitHad = false, commitPlan = "", histOpen = "", histMore = false;
const commitUnfolded = new Set();
function toggleCommit() {
  commitOpen = !commitOpen; commitHad = false; commitPlan = ""; histOpen = ""; histMore = false; commitUnfolded.clear();
  act({ a: commitOpen ? "commitOpen" : "commitClose", chat: shown });
  renderHead(); renderCommit();
}
function renderCommit() {
  const el = $("commit");
  const c = S?.commit;
  if (commitOpen && c) commitHad = true;
  // Unity still has the popup open when this page starts (it was open before a page reload): close it, or every state carries it
  if (S && !commitStray) { commitStray = true; if (!commitOpen && c) act({ a: "commitClose" }); }   // once, at the page's first state
  else if (commitOpen && commitHad) { commitOpen = false; renderHead(); }   // Unity dropped it (a script reload)
  if (!commitOpen) { if (el.className) { el.className = ""; el.innerHTML = ""; el.dataset.h = ""; } return; }
  const items = c?.items || [], nOn = items.filter(x => x.on).length;
  // a short list shows its files right away: what goes in is plain to see
  const planKey = items.map(x => x.title).join("\u0001");
  if (planKey !== commitPlan) { commitPlan = planKey; commitUnfolded.clear(); if (items.reduce((n, x) => n + x.n, 0) <= 10) items.forEach(x => commitUnfolded.add(x.title)); }
  const say = (t, cls) => `<div class="say${cls ? " " + cls : ""}">${esc(t)}</div>`;
  const fileRow = f => { const k = f.lastIndexOf("/"); return `<div class="cf" title="${esc(f)}"><span class="n">${esc(f.slice(k + 1))}</span><span class="d">${esc(k > 0 ? f.slice(0, k) : "")}</span></div>`; };
  let h = `<div class="ct"><span class="t">Commit</span>${c?.sorting ? `<span class="so">sorting…</span>` : ""}<span class="sp"></span>${c?.canSave && items.length ? `<span class="all" data-commit="all" title="Tick or untick every change"><i class="cb${nOn === items.length ? " on" : ""}">${nOn === items.length ? "✓" : ""}</i>All</span>` : ""}</div>`;
  if (!c || c.canSave && c.reading) h += say("Reading changes…");
  else if (!c.canSave) h += say("In a team room only the host commits.");
  else if (!items.length) h += say(c.note, c.done ? "ok" : "");
  else {
    h += `<div class="cards">` + items.map((it, k) => {
      const open = commitUnfolded.has(it.title);
      return `<div class="cc"><div class="chd" data-commit="fold" data-k="${k}" title="${open ? "Hide the files" : "Show the files"}"><i class="cb${it.on ? " on" : ""}" data-commit="tick" data-k="${k}" title="${it.on ? "Leave this out of the commit" : "Put this in the commit"}">${it.on ? "✓" : ""}</i><span class="tt${it.on ? "" : " off"}">${esc(it.title)}</span><span class="cn">${it.n === 1 ? "1 file" : it.n + " files"}</span>${open ? I.chevD : I.chevR}</div>`
        + (open ? `<div class="cfs${it.on ? "" : " off"}">${it.files.map(fileRow).join("")}${it.n > it.files.length ? `<div class="cf"><span class="d">+${it.n - it.files.length} more</span></div>` : ""}</div>` : "") + `</div>`;
    }).join("") + `</div>`;
    const label = c.busy ? "Committing…" : nOn === 0 ? "Nothing ticked" : nOn === 1 ? "Commit" : `Make ${nOn} commits`;
    h += `<button class="go${nOn > 0 ? " first" : ""}"${nOn > 0 && !c.busy ? "" : " disabled"} data-commit="do" data-n="${nOn}" title="${nOn > 0 ? "One commit per ticked point (nothing is pushed)" : "Tick at least one change"}">${label}</button>`;
    if (c.last) h += `<div class="last" title="${esc(c.last)}">${esc(c.last)}</div>`;
  }
  h += `<div class="hsep"></div><div class="hh">History</div>`;
  const hist = c?.history;
  if (!hist) h += `<div class="hnote">Reading the commits…</div>`;
  else if (!hist.length) h += `<div class="hnote">No commits yet.</div>`;
  else {
    const n = Math.min(hist.length, histMore ? 20 : 6);
    h += `<div class="hist">` + hist.slice(0, n).map((x, i) => {
      const open = histOpen === x.sha;
      return `<div class="hr${open ? " open" : ""}${i === 0 ? " latest" : ""}" data-commit="hist" data-sha="${esc(x.sha)}"><i class="dot"></i><div class="hs" title="${esc(x.subject)}">${esc(x.subject)}</div><div class="hm">${esc(x.when + " · " + x.sha)}${x.plus > 0 ? `<span class="pl">+${x.plus}</span>` : ""}${x.minus > 0 ? `<span class="mi">−${x.minus}</span>` : ""}</div></div>`
        + (open ? `<div class="hf">${x.files.map(f => `<div class="cf" title="${esc(f[2])}"><span class="n">${esc(f[2].slice(f[2].lastIndexOf("/") + 1))}</span><span class="nums">${f[0] > 0 ? "+" + f[0] + " " : ""}${f[1] > 0 ? "−" + f[1] : ""}</span></div>`).join("")}${x.n > x.files.length ? `<div class="cf"><span class="d">+${x.n - x.files.length} more</span></div>` : ""}`
          + `<div class="hb"><button class="pill"${c.undoing || c.busy ? " disabled" : ""} data-commit="undo" data-sha="${esc(x.sha)}" title="A new commit takes this one's changes back (git revert). Commits after it stay.">${c.undoing ? "Undoing…" : "Undo this commit"}</button><button class="pill" data-copy="${esc(x.sha)}" title="Copy the commit's id (${esc(x.sha)})">Copy id</button></div></div>` : "");
    }).join("") + `</div>`;
    if (hist.length > 6) h += `<div class="hmore" data-commit="more">${histMore ? "Show fewer" : `Show ${Math.min(hist.length, 20) - 6} more`}</div>`;
  }
  if (c?.histMsg) h += `<div class="hnote" title="${esc(c.histMsg)}">${esc(c.histMsg)}</div>`;
  if (el.dataset.h !== h) { const top = el.scrollTop; el.innerHTML = h; el.dataset.h = h; el.scrollTop = top; }
  el.className = "on";
}
function commitClick(el) {
  const c = S?.commit, k = el.dataset.commit; if (!c) return;
  const items = c.items || [];
  if (k === "all") act({ a: "commitTick", all: true, on: items.some(x => !x.on) });
  else if (k === "tick") { const it = items[+el.dataset.k]; if (it) act({ a: "commitTick", k: +el.dataset.k, n: it.n, on: !it.on }); }
  else if (k === "fold") { const it = items[+el.dataset.k]; if (it) { commitUnfolded.has(it.title) ? commitUnfolded.delete(it.title) : commitUnfolded.add(it.title); renderCommit(); } }
  else if (k === "do") { if (!el.disabled) act({ a: "commitDo", count: +el.dataset.n }); }
  else if (k === "hist") { histOpen = histOpen === el.dataset.sha ? "" : el.dataset.sha; renderCommit(); }
  else if (k === "more") { histMore = !histMore; renderCommit(); }
  else if (k === "undo") {
    const x = (c.history || []).find(y => y.sha === el.dataset.sha); if (!x || el.disabled) return;
    askHere("Undo this commit?", `“${x.subject}”\n\nA new commit takes its changes back. Commits made after it stay, and nothing is pushed.`, ["Undo it", "Cancel"], a => { if (a === 0) act({ a: "commitUndo", sha: x.sha }); });
  }
}

// the agent's task list, pinned above the chat
function renderTasks() {
  const el = $("tasks");
  if (!V) { el.innerHTML = ""; return; }
  const lines = V.lines, busy = !!S.busy[V.id];
  let last = -1, lastMe = -1;
  lines.forEach((l, i) => { if (l.k === "Plan") last = i; if (l.k === "Me" && !l.queued && !l.midRun) lastMe = i; });
  const working = last >= 0 && busy && last > lastMe;
  const items = [];
  lines.forEach((pl, i) => {
    if (pl.k !== "Plan") return;
    for (const x of pl.t.split("\n")) {
      if (!x) continue;
      const k = x.indexOf("|"); let st = k > 0 ? x.slice(0, k) : ""; const tx = k > 0 ? x.slice(k + 1) : x;
      if (st === "in_progress" && !(working && i === last)) st = "pending";
      const pf = st === "completed" ? (pl.proof || []).find(p => p.startsWith(tx + "\u0001"))?.split("\u0001")[1] : null;
      items.push({ st, tx, pf, left: st !== "completed" && !(working && i === last) });
    }
  });
  if (!items.length) { el.innerHTML = ""; return; }
  const done = items.filter(x => x.st === "completed").length, all = expanded.has(V.id + ":tasks");
  const asks = waits();
  const rows = items.filter(x => all || x.st !== "completed").map(x => {
    const m = x.st === "completed" ? '<span class="m done">✓</span>' : x.st === "in_progress" ? '<span class="m now">●</span>' : '<span class="m next">○</span>';
    const pf = x.pf ? `<span class="pf${x.pf === "not checked" || x.pf.endsWith(" failing") ? " warn" : ""}">${esc(x.pf)}</span>` : "";
    const left = x.left ? `<span class="left">${asks ? "needs your input" : "not done"}</span>` : "";
    return `<div class="trow${x.st === "completed" ? " done" : ""}">${m}<span class="tx" title="${esc(x.tx)}">${esc(x.tx)}</span>${pf}${left}</div>`;
  }).join("");
  const h = `<div class="taskcard${done ? " folds" : ""}"><div class="th" data-tasks="1">Tasks<span class="n">${done}/${items.length}</span><span class="sp"></span>${done ? (all ? I.chevBigU : I.chevBigD) : ""}</div><div class="rows">${rows}</div></div>`;
  if (el.dataset.h !== h) { el.innerHTML = h; el.dataset.h = h; }
}
function waits() {
  if (!V) return false;
  if ((S.asks[V.id] || []).length) return true;
  if (S.busy[V.id]) return false;
  const l = [...V.lines].reverse().find(x => x.k === "Me" || x.k === "Ai");
  return !!(l && l.k === "Ai" && l.q);
}

// ── Markdown, like ChatText: headings, bold, italic, lists, code (coloured), tables, quotes, links, file:line ──
const KW = new Set("abstract as async await base bool break byte case catch char class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach function get goto if implicit in int interface internal is let lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed set short sizeof static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile while yield import export from def elif pass None True False self lambda local then end nil".split(" "));
function hl(code) {
  const re = /(\/\/[^\n]*|#[^\n]*(?=\n|$)|\/\*[\s\S]*?\*\/)|("(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'|`(?:\\.|[^`\\])*`)|(\b\d[\d_.]*[fFdDmMuUlL]?\b)|([A-Za-z_]\w*)/g;
  let out = "", at = 0, m;
  while ((m = re.exec(code))) {
    out += esc(code.slice(at, m.index)); at = re.lastIndex;
    if (m[1]) out += m[1].startsWith("#") && !/^#\s/.test(m[1]) && !/^#(region|endregion|if|else|endif|define|pragma)/.test(m[1]) ? esc(m[1]) : `<span class="co">${esc(m[1])}</span>`;
    else if (m[2]) out += `<span class="st">${esc(m[2])}</span>`;
    else if (m[3]) out += `<span class="nu">${esc(m[3])}</span>`;
    else if (KW.has(m[4])) out += `<span class="kw">${m[4]}</span>`;
    else if (/^[A-Z]/.test(m[4])) out += `<span class="ty">${m[4]}</span>`;
    else out += m[4];
  }
  return out + esc(code.slice(at));
}
const FILE_RE = /^(?:[A-Za-z]:)?[\w.@~\/\\ -]*[\w-]\.[A-Za-z0-9]{1,8}(?::\d+)?$/;
let linkFiles = null, linkObjs = null;   // the `code` spans of the message being drawn that Unity found to be files of the project, or objects of the scene
function inline(s) {
  const parts = []; let rest = s;
  // code spans first, so nothing inside them is touched
  rest = rest.replace(/`([^`\n]+)`/g, (_, c) => {
    // (Unity says which spans are files of the project; only a chat it hasn't looked up — none listed — goes by the look of a path)
    const file = linkFiles ? linkFiles.has(c) : FILE_RE.test(c) && /[\/\\]|\.\w+:\d+$/.test(c);
    parts.push(file ? `<code class="link" data-file="${esc(c)}">${esc(c)}</code>` : linkObjs?.has(c) ? `<code class="link" data-scene="${esc(c)}" title="Select in Unity">${esc(c)}</code>` : `<code>${esc(c)}</code>`);
    return `\u0000${parts.length - 1}\u0000`;
  });
  rest = rest.replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, (_, t, u) => { parts.push(/^https?:/.test(u) ? `<a href="${esc(u)}" target="_blank" rel="noopener">${esc(t)}</a>` : `<a data-file="${esc(u)}">${esc(t)}</a>`); return `\u0000${parts.length - 1}\u0000`; });
  rest = rest.replace(/\bhttps?:\/\/[^\s<>()]+[^\s<>().,;:!?'"]/g, u => { parts.push(`<a href="${esc(u)}" target="_blank" rel="noopener">${esc(u)}</a>`); return `\u0000${parts.length - 1}\u0000`; });
  let h = esc(rest);
  h = h.replace(/\*\*\*([^*\n]+)\*\*\*/g, "<strong><em>$1</em></strong>").replace(/\*\*([^*\n]+)\*\*/g, "<strong>$1</strong>").replace(/__([^_\n]+)__/g, "<strong>$1</strong>")
    .replace(/(^|[^*\w])\*([^*\n]+)\*(?!\w)/g, "$1<em>$2</em>").replace(/(^|[^_\w])_([^_\n]+)_(?!\w)/g, "$1<em>$2</em>").replace(/~~([^~\n]+)~~/g, "<s>$1</s>");
  return h.replace(/\u0000(\d+)\u0000/g, (_, i) => parts[+i]);
}
function mdc(text, l) {
  const links = l && l.k === "Ai", key = links ? text + "\u0001" + (l.lf || []).join("\u0002") + "\u0001" + (l.lo || []).join("\u0002") : text;
  let h = mdCache.get(key);
  if (h == null) {
    if (links) { linkFiles = new Set(l.lf || []); linkObjs = new Set(l.lo || []); }
    try { h = md(text); } finally { linkFiles = linkObjs = null; }
    if (mdCache.size > 600) mdCache.delete(mdCache.keys().next().value); mdCache.set(key, h);
  }
  return h;
}
function md(text) {
  const L = String(text ?? "").replace(/\r/g, "").split("\n");
  let out = "", i = 0, para = [];
  const flush = () => { if (para.length) { out += `<p>${para.map(inline).join("<br>")}</p>`; para = []; } };
  while (i < L.length) {
    const l = L[i];
    let m;
    if ((m = l.match(/^\s*(```|~~~)\s*([\w#+.-]*)/))) {
      flush(); const fence = m[1]; const code = []; i++;
      while (i < L.length && !L[i].trim().startsWith(fence)) code.push(L[i++]);
      i++;
      const c = code.join("\n");
      out += `<pre>${m[2] ? `<span class="lang">${esc(m[2])}</span>` : ""}<button class="copy" data-copy="${esc(c)}">Copy</button><code>${hl(c)}</code></pre>`;
      continue;
    }
    if (!l.trim()) { flush(); i++; continue; }
    if ((m = l.match(/^(#{1,6})\s+(.*)$/))) { flush(); const n = Math.min(3, m[1].length); out += `<h${n}>${inline(m[2])}</h${n}>`; i++; continue; }
    if (/^\s*([-*_])\s*(\1\s*){2,}$/.test(l)) { flush(); out += "<hr>"; i++; continue; }
    if (/^\s*\|.*\|\s*$/.test(l) && i + 1 < L.length && /^\s*\|?\s*:?-{2,}/.test(L[i + 1])) {
      flush();
      const cells = r => r.trim().replace(/^\||\|$/g, "").split("|").map(x => x.trim());
      let t = `<table><tr>${cells(l).map(c => `<th>${inline(c)}</th>`).join("")}</tr>`; i += 2;
      while (i < L.length && /^\s*\|.*\|\s*$/.test(L[i])) t += `<tr>${cells(L[i++]).map(c => `<td>${inline(c)}</td>`).join("")}</tr>`;
      out += t + "</table>"; continue;
    }
    if (/^\s*>/.test(l)) { flush(); const q = []; while (i < L.length && /^\s*>/.test(L[i])) q.push(L[i++].replace(/^\s*>\s?/, "")); out += `<blockquote>${md(q.join("\n"))}</blockquote>`; continue; }
    if ((m = l.match(/^(\s*)([-*+]|\d+[.)])\s+(.*)$/))) {
      flush();
      const list = (start, indent) => {
        const ordered = /\d/.test(L[start].trim()[0]);
        let h = ordered ? `<ol start="${parseInt(L[start].trim())}">` : "<ul>"; let j = start;
        while (j < L.length) {
          const mm = L[j].match(/^(\s*)([-*+]|\d+[.)])\s+(.*)$/);
          if (!mm) { if (L[j].trim() && /^\s{2,}/.test(L[j]) && h.endsWith("</li>")) { h = h.slice(0, -5) + "<br>" + inline(L[j].trim()) + "</li>"; j++; continue; } break; }
          const ind = mm[1].length;
          if (ind < indent) break;
          if (ind > indent) { const [sub, nj] = list(j, ind); h = h.endsWith("</li>") ? h.slice(0, -5) + sub + "</li>" : h + sub; j = nj; continue; }
          if (/\d/.test(mm[2][0]) !== ordered) break;
          h += `<li>${inline(mm[3])}</li>`; j++;
        }
        return [h + (ordered ? "</ol>" : "</ul>"), j];
      };
      const [h, j] = list(i, m[1].length); out += h; i = j; continue;
    }
    para.push(l.trim() === "" ? "" : l); i++;
  }
  flush();
  return out;
}

// ── the conversation ──
function stepKindSummary(lines, a, b) {
  const kinds = {};
  for (let i = a; i <= b; i++) { const k = lines[i].kind; if (!k) continue; (kinds[k] ||= []).push(lines[i].t); }
  const N = (k, distinct) => kinds[k] ? (distinct ? new Set(kinds[k]).size : kinds[k].length) : 0;
  const Pl = (n, one) => n === 1 ? one : one + "s";
  const parts = []; let n;
  if ((n = N("read", true))) parts.push(`read ${n} ${Pl(n, "file")}`);
  if ((n = N("edit", true))) parts.push(`edited ${n} ${Pl(n, "file")}`);
  if ((n = N("command"))) parts.push(`ran ${n} ${Pl(n, "command")}`);
  if ((n = N("search"))) parts.push(n === 1 ? "searched once" : `searched ${n} times`);
  if ((n = N("change"))) parts.push(n === 1 ? "changed the scene" : `changed the scene ${n} times`);
  if ((n = N("look"))) parts.push(n === 1 ? "looked at the game" : `looked at the game ${n} times`);
  if ((n = N("check"))) parts.push(n === 1 ? "checked in the game" : `checked in the game ${n} times`);
  if ((n = N("helper"))) parts.push(`used ${n} ${Pl(n, "helper")}`);
  if ((n = N("other"))) parts.push(`used ${n} ${Pl(n, "tool")}`);
  const all = b - a + 1;
  return parts.length ? parts.join(", ") : `${all} ${Pl(all, "step")}`;
}
const MARK = { pin: "#E8734A", path: "#5C9CF5", area: "#5CB873" };   // ScenePins.Tint
const fileUrl = p => base + "file?p=" + encodeURIComponent(p);
// The name each attachment goes by in the text after "@" (AttachStrip.Labels): a scene object's name as its path ends, two
// path parts when two attached objects share it; a file's name.
function atLabels(files) {
  const tail = (f, n) => { if (!f.p.startsWith("obj:")) return f.name; const parts = ((f.p.slice(4).split("|")[1] || "").split("@@")[0] || f.name).split("/"); return parts.slice(Math.max(0, parts.length - n)).join("/"); };
  const d = new Map(); for (const f of files) if (!d.has(f.p)) d.set(f.p, tail(f, 1));
  const seen = {}; for (const v of d.values()) seen[v] = (seen[v] || 0) + 1;
  for (const f of files) if (seen[d.get(f.p)] > 1) d.set(f.p, tail(f, 2));
  return d;
}
function tilesHtml(files, removable) {
  const at = removable ? atLabels((files || []).filter(f => f.kind !== "pin" || !f.mark)) : null;
  return (files || []).map((f, k) => {
    const x = removable ? `<span class="x" data-unattach="${k}">×</span>` : "";
    const drag = removable ? ` draggable="true" data-at="@${esc(f.kind === "pin" && f.mark ? f.name : at.get(f.p) || f.name)}"` : "";   // dragged into the text: its "@name" there
    if (f.kind === "img") return `<div class="tile"${drag} data-pic="${esc(f.p)}" title="${esc(f.name)}"><img src="${fileUrl(f.p)}" loading="lazy" draggable="false">${x}</div>`;
    if (f.kind === "pin" && f.mark) {
      const x2 = removable ? `<span class="x" data-unpin="${esc(f.n)}">×</span>` : "";
      return `<div class="tile chip mk"${drag} style="--mk:${MARK[f.mark] || MARK.pin}"${removable ? ` data-pin="${esc(f.n)}"` : ""} title="${esc(f.name)}"><div class="top">${I[f.mark] || I.pin}${esc(f.n)}</div><span>${esc(f.name)}</span>${x2}</div>`;
    }
    const icon = f.kind === "obj" || f.kind === "pin" ? I.obj : f.kind === "folder" ? I.folder : I.file;
    const tip = f.copy ? "A copy of " + f.name + ": it came without its path, so FlexLab AI gets this copy, not your file. To have the file itself changed, attach it with + → File…" : f.p.startsWith("obj:") ? f.name : f.p;
    return `<div class="tile chip${f.kind === "obj" || f.kind === "pin" ? " obj" : ""}${f.copy ? " copy" : ""}"${drag} data-reveal="${esc(f.p)}" title="${esc(tip)}">${icon}<span>${esc(f.name)}${f.copy ? '<i class="cp">copy</i>' : ""}</span>${x}</div>`;
  }).join("");
}
function shotsHtml(files) {
  const imgs = (files || []).filter(f => f.kind === "img");
  return imgs.length ? `<div class="shots">${imgs.map(f => `<img src="${fileUrl(f.p)}" data-pic="${esc(f.p)}" loading="lazy">`).join("")}</div>` : "";
}
function stepsHtml(lines, a, b, live) {
  const key = V.id + ":" + a, open = expanded.has(key), done = b + 1 < lines.length;
  const from = open ? a : done ? b + 1 : (b - a + 1 <= 8 ? a : b - 5);
  const head = from > a || open && (done || b - a + 1 > 8);
  let h = "";
  if (head) {
    let sum;
    if (open) sum = "Show fewer steps";
    else { const s = stepKindSummary(lines, a, from - 1); sum = (from > b ? (from - a === 1 ? "1 step · " : `${from - a} steps · `) : `${from - a} earlier steps · `) + s; }
    let extra = "";
    if (!open) {
      let nf = 0, pl = 0, mi = 0;
      for (let i = a; i < from; i++) { if (lines[i].failed) nf++; pl += lines[i].plus || 0; mi += lines[i].minus || 0; }
      if (nf) extra += `<span class="fl">&nbsp;· ${nf} failed</span>`;
      if (pl) extra += `<span class="pl">+${pl}</span>`;
      if (mi) extra += `<span class="mi">−${mi}</span>`;
    }
    h += `<div class="shead" data-steps="${esc(key)}">${esc(sum)}${extra}<span class="chev">${open ? I.chevD : I.chevR}</span></div>`;
    if (!open) { const hidden = []; for (let i = a; i < from; i++) for (const f of lines[i].files || []) if (f.kind === "img" && !hidden.some(x => x.p === f.p)) hidden.push(f); h += shotsHtml(hidden.slice(-8).reverse()); }
  }
  for (let i = from; i <= b; i++) {
    const l = lines[i];
    const running = live && i === b && !l.done;
    const can = !!(l.detail || l.result);
    const so = can && expanded.has(V.id + ":s:" + i);
    const dot = l.failed ? "bad" : running ? "run" : l.kind ? "ok" : "note";
    const label = (running ? l.now : l.past) + (running ? "…" : "");
    let tail = "";
    if (l.failed) tail += `<span class="fl">failed</span>`;
    if (l.diff && !l.failed) { if (l.plus) tail += `<span class="pl">+${l.plus}</span>`; if (l.minus) tail += `<span class="mi">−${l.minus}</span>`; }
    else if (l.extra) tail += `<span class="ex">${esc(l.extra)}</span>`;
    h += `<div class="srow${can ? " can" : ""}${so ? " open" : ""}${running ? " running" : ""}"${can ? ` data-step="${i}"` : ""}><i class="dot ${dot}"></i><span class="lab" title="${esc(label)}">${esc(label)}</span>${tail}${can ? `<span class="chev">${so ? I.chevD : I.chevR}</span>` : ""}</div>`;
    h += shotsHtml(l.files);
    if (!so) continue;
    let body = "";
    if (l.diff) {
      body += `<div class="path">${esc(l.path)}</div>`;
      for (const [k, t] of l.diff.slice(0, 40)) body += `<div class="dl ${k === "+" ? "add" : k === "-" ? "del" : "ctx"}"><span class="k">${k === "…" ? "⋯" : esc(k)}</span><span>${esc(t)}</span></div>`;
      if (l.diffMore) body += `<div class="faint">… ${l.diffMore} more lines</div>`;
      if (l.failed && l.result) body += `<div class="res bad" style="margin-top:6px">${esc(l.result)}</div>`;
    } else {
      if (l.detail) body += `<div>${esc(l.detail)}</div>`;
      if (l.detail && l.result) body += "<hr>";
      if (l.result) body += `<div class="res${l.failed ? " bad" : ""}">${esc(l.result)}</div>`;
    }
    h += `<div class="sbody">${body}</div>`;
  }
  return `<div class="steps">${h}</div>`;
}

function blocks(lines, busy) {
  const out = [];
  let newAt = newFrom[V.id] > 0 && newFrom[V.id] < lines.length ? newFrom[V.id] : -1;
  for (let i = 0; i < lines.length; i++) {
    const l = lines[i];
    if (newAt >= 0 && i >= newAt) { out.push({ gap: 14, html: `<div class="newline"><i></i><span>New</span><i></i></div>` }); newAt = -1; }
    if (l.k === "Step" || l.k === "Check") { let j = i; while (j + 1 < lines.length && (lines[j + 1].k === "Step" || lines[j + 1].k === "Check")) j++; out.push({ gap: 8, html: stepsHtml(lines, i, j, busy && lines.slice(j + 1).every(x => x.queued)) }); i = j; continue; }
    switch (l.k) {
      case "Me": out.push({ gap: 18, html: meHtml(l, i, busy) }); break;
      case "Ai": {
        const live = !!l.q && !lines.slice(i + 1).some(x => x.k === "Me" || x.k === "Ai");
        let nextMe = lines.findIndex((x, k) => k > i && x.k === "Me" && !x.queued); if (nextMe < 0) nextMe = lines.length;
        const acts = !lines.slice(i + 1, nextMe).some(x => x.k === "Ai") && !(busy && nextMe === lines.length) && l.body.length > 0;
        let h = l.body ? `<div class="md">${mdc(l.body, l)}</div>` : "";
        if (l.q) h += cardHtml(l, i, live);
        if (acts) {
          let me = -1; for (let k = i; k >= 0; k--) if (lines[k].k === "Me" && !lines[k].queued && !lines[k].midRun) { me = k; break; }
          h += `<div class="acts"><span class="a" data-copy="${esc(l.body)}" data-tip="Copy">${I.copy}</span>${me >= 0 ? `<span class="a${busy ? " off" : ""}" data-act="fork" data-i="${me}" data-ms="${lines[me].ms}" data-tip="Fork">${I.fork}</span>` : ""}<span class="when">${esc(ago(l))}</span></div>`;
        }
        out.push({ gap: 12, html: `<div class="ai" data-li="${i}">${h}</div>` }); break;
      }
      case "Plan": case "Files": break;
      case "Error":
        if (l.stopped) out.push({ gap: 8, html: `<div class="done"><i class="sq"></i><span class="t">Stopped</span></div>` });
        else out.push({ gap: 10, html: `<div class="err"><span class="mark">!</span><div class="h">Error</div><div class="b">${esc(l.t.startsWith("Failed: ") ? l.t.slice(8) : l.t)}</div></div>` });
        break;
      default: {
        if (l.hide) break;
        const fin = l.t.startsWith("Finished: ");
        let t = l.took ? "Done in " + l.t : l.t, pf = "";
        const pk = fin ? t.lastIndexOf("  · ") : -1;
        if (pk > 0) { const p = t.slice(pk + 4); t = t.slice(0, pk); pf = `<span class="pf${p === "not checked" || p.endsWith(" failing") ? " warn" : ""}">${esc(p)}</span>`; }
        out.push({ gap: 6, html: `<div class="done${fin ? " fin" : ""}">${l.took || fin ? '<span class="ok">✓</span>' : ""}<span class="t" title="${esc(t)}">${esc(t)}</span>${pf}</div>` });
      }
    }
  }
  return out;
}
function meHtml(l, i, busy) {
  const long = (l.t.match(/\n/g) || []).length > 7 || l.t.length > 700;
  const open = expanded.has(V.id + ":me:" + i);
  const tiles = l.files?.length ? `<div class="tiles"${l.t ? "" : ' style="margin-bottom:0"'}>${tilesHtml(l.files)}</div>` : "";
  const text = l.t ? `<div class="ut">${esc(l.t)}</div>` : "";
  const more = long ? `<span class="more" data-me="${i}">${open ? "show less ⌃" : "show all ⌄"}</span>` : "";
  let under;
  if (l.send === "sending") under = `<div class="note">sending…</div>`;
  else if (l.send === "failed") under = `<div class="failed"><span class="why" title="${esc(l.why)}">⚠ Not sent: ${esc((l.why || "").replace(/^Claude Code returned an error: /, ""))}</span><button data-act="editFailed" data-i="${i}" data-ms="${l.ms}">Edit</button><button data-act="resend" data-i="${i}" data-ms="${l.ms}">Resend</button></div>`;
  else if (l.queued) under = `<div class="note">queued</div>`;
  else {
    const point = !l.midRun, off = busy ? " off" : "";
    const at = `data-i="${i}" data-ms="${l.ms}"`;
    under = `<div class="acts"><span class="when">${esc(ago(l))}</span>` + (point ? `<span class="a${off}" data-act="fork" ${at} data-tip="Fork">${I.fork}</span><span class="a${off}" data-act="undo" ${at} data-tip="Rewind" data-sub="Undo this message's changes">${I.rewind}</span><span class="a${off}" data-act="edit" ${at} data-tip="Edit">${I.pencil}</span>` : "") + `<span class="a" data-copy="${esc(l.t)}" data-tip="Copy">${I.copy}</span></div>`;
  }
  return `<div class="me" data-li="${i}"><div class="bubble${long && !open ? " fold" : ""}">${tiles}${text}${more}</div>${under}</div>`;
}
function cardHtml(l, i, live) {
  const opts = l.opts.map((o, k) => `<div class="opt${/\(recommended\)/i.test(o) ? " rec" : ""}"${live ? ` data-answer="${esc(o.replace(/\(recommended\)/i, "").trim())}"` : ""}><span class="n">${k + 1}.</span><span>${esc(o)}</span></div>`).join("");
  const other = live ? `<div class="opt"><span class="n">${l.opts.length + 1}.</span><input data-other="1" placeholder="Something else…"></div>` : `<div class="opt"><span class="n">${l.opts.length + 1}.</span><span>Something else</span></div>`;
  return `<div class="card${live ? " live" : ""}"><div class="q">${esc(l.q)}</div>${opts}${other}</div>`;
}
function permitHtml(a) {
  const plan = a.tool === "ExitPlanMode", left = `<span data-left="${esc(a.id)}"></span>`;
  const labels = plan ? ["Start", "Change the plan"] : ["Allow", "Allow for this chat", "Deny"];
  const choices = plan ? [0, 2] : [0, 1, 2];
  return `<div class="permit"><div class="h">FlexLab AI asks: ${esc(a.title)}</div><div class="sum">${esc(a.summary)}</div><div class="meta">${plan ? `Or write what to change · ${left}` : `${esc(a.tool)} · ${esc(a.pattern)} · denies in ${left}`}</div><div class="btns">${labels.map((t, k) => `<button class="${k === 0 ? "first" : ""}" data-permit="${esc(a.id)}" data-choice="${choices[k]}"${k === 1 && !plan ? ` title="${esc(a.pattern)}"` : ""}>${esc(t)}</button>`).join("")}</div></div>`;
}

// The conversation is drawn block by block: each child of #msgs is one block (a message, a run of steps, a card…), and only a
// block whose HTML changed is put in again — a new step adds a block, it doesn't rebuild the chat. So a button isn't replaced
// under the mouse between press and release (a permission card's countdown is text set apart, below), a picture isn't loaded
// again, and a long chat costs what changed.
let blkFor = null, blkKey = "", blkList = [], drawn = [];
function syncMsgs(items) {
  const box = $("msgs");
  const sel = window.getSelection(), selNode = sel && !sel.isCollapsed ? sel.anchorNode : null;
  const next = items.slice();
  for (let i = 0; i < items.length; i++) {
    const old = box.children[i];
    if (old && drawn[i] === items[i]) continue;
    // text being selected in a block that barely changed ("2 minutes ago"): left as it is for now
    if (old && selNode && old.contains(selNode) && drawn[i] && Math.abs(items[i].length - drawn[i].length) < 40) { next[i] = drawn[i]; continue; }
    const t = document.createElement("template"); t.innerHTML = items[i];
    const el = t.content.firstElementChild;
    if (old) {
      // what is typed in a question card's last row stays
      const o = old.querySelector("input[data-other]"), n = el.querySelector("input[data-other]");
      const focus = o && document.activeElement === o;
      if (o && n) n.value = o.value;
      box.replaceChild(el, old);
      if (focus && n) n.focus();
    } else box.appendChild(el);
  }
  while (box.children.length > items.length) box.lastElementChild.remove();
  drawn = next;
}
const blkOf = (gap, html) => `<div class="blk" style="--gap:${gap}px">${html}</div>`;
function renderMsgs() {
  const sc = $("scroll");
  const keep = sc.scrollTop;
  if (!V) { syncMsgs([`<div class="empty">${TUBE.replace('class="tube"', 'class="tube" style="color:var(--accent)"')}</div>`]); return; }
  const busy = S.busy[V.id], mine = pending.filter(p => p.chat === V.id);
  const inFront = front();
  if (inFront && !wasFront && V.lines.length > (seenCount[V.id] ?? V.lines.length)) newFrom[V.id] = seenCount[V.id];
  if (inFront) seenCount[V.id] = V.lines.length;
  if (newFrom[V.id] > V.lines.length) delete newFrom[V.id];   // the chat got shorter (a rewind)
  saveSeen(V.id);
  wasFront = inFront;
  let items = [];
  if (S.setup) {
    const u = S.setup;
    items.push(`<div class="setup"><span style="color:var(--accent)">${TUBE}</span><div class="h">Claude Code not found</div><div>${u.searching ? "Looking…" : "Paste the prompt into your Claude Code — it connects itself."}</div>`
      + `<div class="sbtns"><button class="first" data-setup="copy">Copy prompt</button><button data-setup="again">Look again</button><button data-setup="choose"${u.choosing ? " disabled" : ""}>${u.choosing ? "Checking…" : "Choose claude…"}</button></div>`
      + (u.note ? `<div class="note2">${esc(u.note)}</div>` : "")
      + `<details><summary>Where FlexLab looked</summary><button data-copy="${esc(u.report)}">Copy</button><div class="places">${u.places.map(esc).join("<br>")}</div></details></div>`);
  }
  else if (!V.lines.length && !busy && !mine.length)
    items.push(`<div class="empty"><span style="color:var(--accent)">${TUBE}</span><div class="name">FlexLab AI</div><div class="sub">Builds and tests mechanics in your game.</div></div>`);
  else {
    const bk = [expVer, agoTick, !!busy, newFrom[V.id] ?? -1].join("|");
    if (blkFor !== V || blkKey !== bk) { blkList = blocks(V.lines, !!busy).map(b => blkOf(b.gap, b.html)); blkFor = V; blkKey = bk; }
    items = blkList.slice();
    for (const p of mine) {
      const under = p.err ? `<div class="failed local"><span class="why" title="${esc(p.err)}">⚠ ${esc(p.err)}</span><button data-pend="edit" data-pid="${esc(p.id)}">Edit</button><button data-pend="resend" data-pid="${esc(p.id)}">Resend</button></div>`
        : `<div class="note">sending…${phase || closed ? " (when Unity is back)" : ""}</div>`;
      items.push(blkOf(18, `<div class="me"><div class="bubble">${p.files.length ? `<div class="tiles"${p.text ? "" : ' style="margin-bottom:0"'}>${tilesHtml(p.files)}</div>` : ""}${p.text ? `<div class="ut">${esc(p.text)}</div>` : ""}</div>${under}</div>`));
    }
  }
  if (busy) {
    if (busy.partial) items.push(blkOf(12, `<div class="md live">${md(busy.partial)}</div>`));
    items.push(blkOf(10, `<div class="busy">${TUBE.replace('class="tube"', 'class="tube" style="color:var(--accent)"')}<span class="verb">${esc(busy.verb)}…</span><span class="tail">${esc(busy.tail)}</span></div>`));
  }
  const asks = S.asks[V.id] || [];
  for (const a of asks) items.push(blkOf(10, permitHtml(a)));
  syncMsgs(items);
  // the cards' countdowns: only their text moves
  for (const a of asks) {
    const el = $("msgs").querySelector(`[data-left="${CSS.escape(a.id)}"]`);
    const t = `${Math.floor(a.left / 60)}:${String(a.left % 60).padStart(2, "0")}`;
    if (el && el.textContent !== t) el.textContent = t;
  }
  if (stick) sc.scrollTop = sc.scrollHeight; else sc.scrollTop = keep;
  downBtn();
}
function downBtn() {
  const sc = $("scroll"), d = $("down");
  const show = !stick && sc.scrollHeight > sc.clientHeight + 40;
  d.style.display = show ? "block" : "none";
  if (show) d.style.top = (sc.offsetTop + sc.clientHeight - 48) + "px";
}

// ── a file beside the chat, as the chat window's side panel: Markdown as it reads, code with colours, a picture that zooms;
// Open = the code editor. A link in a message opens it (Unity finds the file; the front gives its text, read again when the file
// changes — the agent edits it while you look), and so does a click on a picture ──
let pv = null;   // { p, name, dir, line, kind: "text" | "img", text, m (the file's time), zoom, px, py }
function openPreview(f) {
  pv = { ...f, text: null, m: "", zoom: 1, px: 0, py: 0, first: true };
  renderPreview();
  if (pv.kind === "text") loadPreview();
}
function closePreview() { pv = null; renderPreview(); $("input").focus(); }
async function loadPreview() {
  const me = pv; if (!me || me.kind !== "text" || me.loading) return;
  me.loading = true;
  try {
    const r = await fetch(base + "text?p=" + encodeURIComponent(me.p) + "&m=" + me.m, { cache: "no-store" });
    if (pv !== me) return;
    if (r.status === 404) {   // gone since, or not a file the page may read (outside the project): the code editor has it
      if (me.text == null) act({ a: "openFile", path: me.p, line: me.line, editor: true });
      closePreview(); return;
    }
    if (!r.ok) return;
    const j = await r.json();
    if (pv === me && j.text != null) { me.text = j.text; me.m = j.m; renderPreviewBody(); }
  } catch { } finally { me.loading = false; }
}
setInterval(() => { if (pv && pv.kind === "text" && document.visibilityState === "visible" && !closed) loadPreview(); }, 1500);
// beside the chat when there is room for both (the chat window's sizes), else over it
function layoutPreview() {
  const el = $("preview"), main = $("main");
  if (!pv) { el.style.display = "none"; main.style.display = ""; return; }
  const side = $("side"), mainW = innerWidth - (!narrow() && !side.classList.contains("hidden") ? side.offsetWidth : 0);
  const beside = mainW >= 760;
  el.style.display = "flex"; el.style.width = (beside ? Math.round(Math.min(Math.max(mainW * 0.45, 340), mainW - 420)) : mainW) + "px";
  main.style.display = beside ? "" : "none";
}
function renderPreview() {
  layoutPreview();
  const el = $("preview");
  if (!pv) { el.innerHTML = ""; return; }
  el.innerHTML = `<div class="ph"><div class="nm"><div class="n" title="${esc(pv.p)}">${esc(pv.name)}</div><div class="d">${esc(pv.dir)}</div></div><button class="pill" data-pv="open">Open</button><button class="icon" data-pv="close" title="Close">${I.close}</button></div><div id="pvBody"></div>`;
  renderPreviewBody();
}
function renderPreviewBody() {
  const b = $("pvBody"); if (!b || !pv) return;
  if (pv.kind === "img") {
    b.className = "pic";
    b.innerHTML = `<div id="pvPic"><img id="pvImg" src="${fileUrl(pv.p)}"></div><div class="pbar"><button class="pill" data-pv="close">←&nbsp; Back to chat</button><div class="zoom"><button data-pv="out" title="Zoom out">−</button><span id="pvPct">100%</span><button data-pv="in" title="Zoom in">+</button><button class="fit" data-pv="fit">Fit</button></div></div>`;
    $("pvImg").onload = pvApply; pvApply();
    return;
  }
  b.className = "";
  if (pv.text == null) { b.innerHTML = ""; return; }
  const ext = (/\.([^.\/\\]+)$/.exec(pv.name)?.[1] || "").toLowerCase(), isMd = ext === "md";
  const lang = { cs: "csharp", asmdef: "json", sh: "bash", py: "python" }[ext] || ext;
  const top = b.scrollTop;
  // code: a mark a few lines over the linked line, to scroll to (long lines wrap, so its place isn't its number × the line height)
  let code = "";
  if (!isMd) {
    const src = pv.text.replace(/[\r\n]+$/, ""), at = pv.first && pv.line > 4 ? src.split("\n", pv.line - 4).join("\n").length : 0;
    code = at > 0 && at < src.length ? hl(src.slice(0, at)) + `<span id="pvLine"></span>` + hl(src.slice(at)) : hl(src);
  }
  b.innerHTML = `<div class="ptext md">${isMd ? md(pv.text) : `<pre><span class="lang">${esc(lang)}</span><button class="copy" data-pv="copy">Copy</button><code>${code}</code></pre>`}</div>`;
  const mark = $("pvLine");
  b.scrollTop = pv.first ? (mark ? mark.getBoundingClientRect().top - b.getBoundingClientRect().top + b.scrollTop : 0) : top;   // to its line the first time; then where it was
  pv.first = false;
}
// the picture: 1 = fits the panel; the wheel zooms around the cursor, dragging moves it when zoomed in, a double click
// switches between fit and 2×
function pvZoom(k, ax, ay) {   // (ax, ay): the point that stays put, from the middle of the picture's area
  if (!pv) return;
  const nz = Math.max(1, Math.min(8, pv.zoom * k)); k = nz / pv.zoom;
  pv.px = (pv.px - ax) * k + ax; pv.py = (pv.py - ay) * k + ay; pv.zoom = nz;
  if (nz <= 1.001) pv.px = pv.py = 0;
  pvApply();
}
function pvApply() {
  const box = $("pvPic"), img = $("pvImg"); if (!box || !img || !pv) return;
  const w = box.clientWidth, h = box.clientHeight, nw = img.naturalWidth || 1, nh = img.naturalHeight || 1;
  const fit = Math.min(w / nw, h / nh), mx = Math.max(0, (nw * fit * pv.zoom - w) / 2), my = Math.max(0, (nh * fit * pv.zoom - h) / 2);
  pv.px = Math.max(-mx, Math.min(mx, pv.px)); pv.py = Math.max(-my, Math.min(my, pv.py));   // it keeps covering the panel where it can
  img.style.transform = `translate(${pv.px}px, ${pv.py}px) scale(${pv.zoom})`;
  img.draggable = pv.zoom <= 1.001;   // zoomed out, dragging takes the picture out, as a file
  box.classList.toggle("zoomed", pv.zoom > 1.001);
  $("pvPct").textContent = Math.round(pv.zoom * 100) + "%";
}
const pvAt = e => { const r = $("pvPic").getBoundingClientRect(); return [e.clientX - r.left - r.width / 2, e.clientY - r.top - r.height / 2]; };
document.addEventListener("wheel", e => { if (!pv || !e.target.closest?.("#pvPic")) return; e.preventDefault(); pvZoom(e.deltaY > 0 ? 1 / 1.15 : 1.15, ...pvAt(e)); }, { passive: false });
document.addEventListener("dblclick", e => { if (!pv || !e.target.closest?.("#pvPic")) return; if (pv.zoom > 1.01) { pv.zoom = 1; pv.px = pv.py = 0; pvApply(); } else pvZoom(2, ...pvAt(e)); });
document.addEventListener("mousedown", e => {
  if (!pv || e.button !== 0 || pv.zoom <= 1.001 || !e.target.closest?.("#pvPic")) return;
  e.preventDefault();
  let x = e.clientX, y = e.clientY;
  const mv = ev => { pv.px += ev.clientX - x; pv.py += ev.clientY - y; x = ev.clientX; y = ev.clientY; pvApply(); };
  const up = () => { removeEventListener("mousemove", mv); removeEventListener("mouseup", up); };
  addEventListener("mousemove", mv); addEventListener("mouseup", up);
});

// ── dictation: Unity's (FlexDictation, as the chat window's mic), started from here; the words come into the input as they are
// heard, after what was already typed ──
let dictHere = false, dictBase = "", dictChat = "", dictAt = 0, dictLive = null, sendAfterDictation = false, dictWasOn = false, dictOffAt = 0;
const joinSaid = (a, b) => !b ? a : !a ? b : a + (/[ \n]$/.test(a) ? "" : " ") + b;
function setInput(t) { const inp = $("input"); inp.value = t; draft().text = t; saveDrafts(); grow(); inp.scrollTop = inp.scrollHeight; }
// what dictation heard goes to the chat it was started in: into the input when that chat is shown, else into its draft
function heard(text, thenSend) {
  dictHere = false; dictLive = null;
  const failed = !text && S.dict?.status;   // failed: the text stays, the problem shows
  if (shown === dictChat) { setInput(joinSaid(dictBase, text)); if (thenSend && !failed) send(); return; }
  const d = drafts[dictChat] ||= { text: "", files: [] };
  d.text = joinSaid(dictBase, text);
  if (thenSend && !failed && (d.text.trim() || d.files.length)) { sendText(dictChat, d.text.trim(), d.files.slice()); d.text = ""; d.files = []; }
  saveDrafts();
}
function takeDictation(mine) {
  const d = S.dict; if (!d) return;
  const here = dictHere && shown === dictChat;
  if (dictHere && d.on) { dictWasOn = true; dictOffAt = 0; }
  if (d.fin && d.fin.seq > seen.dict) {
    seen.dict = d.fin.seq;
    if (dictHere) { const go = sendAfterDictation; sendAfterDictation = false; heard(d.fin.text, go); }
  }
  else if (here && d.on && d.mine && d.live !== dictLive) { dictLive = d.live; setInput(joinSaid(dictBase, d.live)); }
  if (dictHere && !d.on) {
    if (dictWasOn) {
      // it went off and its last words never came (a script reload caught them): after a moment the message goes as it stands
      if (!dictOffAt) dictOffAt = Date.now();
      else if (Date.now() - dictOffAt > 4000) { const go = sendAfterDictation; sendAfterDictation = false; dictHere = false; dictLive = null; if (go) { const dr = drafts[dictChat]; if (shown === dictChat) send(); else if (dr && (dr.text.trim() || dr.files.length)) { sendText(dictChat, dr.text.trim(), dr.files.slice()); dr.text = ""; dr.files = []; saveDrafts(); } } }
    }
    else if (Date.now() - dictAt > 20000) { dictHere = false; sendAfterDictation = false; }   // it never started
  }
  renderMic();
}
function renderMic() {
  const d = S?.dict, b = $("mic"); if (!d) return;
  b.className = "icon" + (d.on ? " on" + (d.listening ? "" : " wait") : "");
  b.dataset.tip = d.on ? "Stop dictation" : "Dictate · " + (d.langs.find(l => l.v === d.lang)?.t || d.lang);
  $("composer").classList.toggle("dict", !!d.on);
  // grey for what is being heard
  const inp = $("input"), v = inp.value, grey = d.on && d.mine && dictHere && shown === dictChat && v.length > dictBase.length && v.startsWith(dictBase);
  $("inwrap").classList.toggle("heard", !!grey);
  if (grey) {
    const g = $("ghost"), h = esc(dictBase) + `<span class="heard">${esc(v.slice(dictBase.length))}</span>`;
    if (g.dataset.h !== h) { g.innerHTML = h; g.dataset.h = h; }
    g.style.paddingRight = (inp.offsetWidth - inp.clientWidth) + "px"; g.scrollTop = inp.scrollTop;
  }
}
function micClick() {
  const d = S?.dict; if (!d) return;
  if (d.on) { act({ a: "dictate", on: false }); return; }
  dictBase = $("input").value; dictHere = true; dictChat = shown; dictAt = Date.now(); dictLive = null; dictWasOn = false; dictOffAt = 0;
  act({ a: "dictate", on: true });
}
function languageMenu(x, y) {
  const d = S?.dict; if (!d) return;
  menu(d.langs.map(l => ({ t: l.t, on: l.v === d.lang, do: () => act({ a: "dictLang", v: l.v }) })), x, y, true);
}

// ── the row over the text: "@" — an object in the scene, then one of its components (or an asset by name); else what is
// selected in Unity, one click and it is in the message ("+ Player, Gun"; with one object selected, its components too) ──
const AT = /@([^\s@]*)$/;
let mentionObj = 0, mentionAsked = "", mentionTimer = 0, hintItems = [];
function addFile(f) { if (!draft().files.some(x => x.p === f.p)) draft().files.push(f); saveDrafts(); renderAttach(); }
function mentions() {
  const m = AT.exec($("input").value);
  if (!m) { mentionObj = 0; if (mentionAsked) { mentionAsked = ""; clearTimeout(mentionTimer); query({ a: "mention", off: true }); } return []; }
  const key = mentionObj ? "o:" + mentionObj : "q:" + m[1];
  // asked once typing rests a moment (a choice of object: at once), not at every letter
  if (key !== mentionAsked) { mentionAsked = key; clearTimeout(mentionTimer); const ask = mentionObj ? { a: "mention", obj: mentionObj } : { a: "mention", q: m[1] }; if (mentionObj) query(ask); else mentionTimer = setTimeout(() => query(ask), 120); }
  const M = S.mention;
  if (!M || !!M.obj !== !!mentionObj || M.obj && M.obj !== mentionObj) return [];   // (the last names stay while the next ones are on their way)
  return M.items.map(it => ({ label: it.label, tip: it.tip, pick: it.file
    ? () => { const inp = $("input"); setInput(inp.value.slice(0, AT.exec(inp.value)?.index ?? inp.value.length).trimEnd()); mentionObj = 0; addFile(it.file); inp.focus(); }
    : () => { mentionObj = it.obj; renderHint(); $("input").focus(); } }));
}
function selectionNew() {
  const sel = S.sel; if (!sel) return [];
  const files = draft().files;
  return sel.items.filter(it => !files.some(f => it.obj ? f.p.startsWith(it.key) && f.p.split("|").length === 4 : f.p === it.key));
}
// typing "/…": the matching skills of Claude Code; a click puts "/name " into the input
function skillMatches() {
  const t = $("input").value.trimStart();
  if (!t.startsWith("/") || /[ \n]/.test(t)) return [];
  const q = t.slice(1).toLowerCase();
  return (S.skills || []).filter(n => n.toLowerCase().includes(q)).map((n, k) => ({ n, k }))
    .sort((a, b) => (a.n.toLowerCase().startsWith(q) ? 0 : 1) - (b.n.toLowerCase().startsWith(q) ? 0 : 1) || a.n.length - b.n.length || a.k - b.k).slice(0, 8).map(x => x.n);
}
// the next step Claude Code guessed for this chat: only in its empty input after its turn; Tab takes it, Esc hides it, typing makes it go
let sugGone = "";
function suggestion() {
  const s = S?.sug;
  if (!s || !V || s.chat !== V.id || s.chat + s.text === sugGone || $("input").value.length || draft().files.length || S.busy[V.id]) return null;
  return s.text;
}
function dropSuggestion() { const s = S?.sug; if (!s || s.chat + s.text === sugGone) return; sugGone = s.chat + s.text; act({ a: "suggestDrop", chat: s.chat }); renderComposer(); }
function renderHint() {
  if (!S) return;
  const el = $("hint");
  let h = ""; hintItems = [];
  const sk = skillMatches(), ms = sk.length ? [] : mentions();
  if (sk.length) for (const n of sk) { hintItems.push(() => { setInput("/" + n + " "); $("input").focus(); }); h += `<button class="hc" data-hint="${hintItems.length - 1}">/${esc(n)}</button>`; }
  else if (ms.length) {
    if (mentionObj) h += `<span class="at">@</span>`;
    for (const m of ms) { hintItems.push(m.pick); h += `<button class="hc" data-hint="${hintItems.length - 1}" title="${esc(m.tip)}">${esc(m.label)}</button>`; }
  } else {
    const sel = selectionNew();
    if (sel.length) {
      const more = S.sel.n - S.sel.items.length + sel.length - 3;
      hintItems.push(() => act({ a: "selection" }));
      h += `<button class="hc add" data-hint="0" title="Add selection">+&nbsp; ${esc(sel.slice(0, 3).map(x => x.name).join(", "))}${more > 0 ? " +" + more : ""}</button>`;
    }
    // one object selected: its components, as their headers in the Inspector (a click attaches that component with its values)
    const key = S.sel?.items[0]?.key;
    for (const c of S.sel?.comps || []) { if (draft().files.some(f => f.p.startsWith(key) && f.p.split("|")[4] === c.name)) continue; hintItems.push(() => act({ a: "selection", comp: c.k, name: c.name })); h += `<button class="hc" data-hint="${hintItems.length - 1}" title="Add this component of ${esc(S.sel.items[0]?.name || "")}">${esc(c.name)}</button>`; }
  }
  if (el.dataset.h !== h) { el.innerHTML = h; el.dataset.h = h; el.classList.toggle("on", !!h); }
}

// ── the input ──
function draft() { return drafts[shown] ||= { text: "", files: [] }; }
function saveDraft() { if (shown) draft().text = $("input").value; }
function loadDraft() { $("input").value = draft().text; grow(); renderAttach(); }
function grow() { const t = $("input"); t.style.height = "auto"; t.style.height = Math.min(t.scrollHeight, Math.max(30, Math.min(260, innerHeight * 0.45))) + "px"; renderSendBtn(); renderMic(); renderHint(); renderPills(); }
// "@name" of an attachment or a Scene mark in the text gets a soft pill behind it, so it reads as a link (AttachStrip.LinkMarks):
// blue for attachments, a mark's own colour for marks; the longest name first, none inside another
function renderPills() {
  const el = $("pills"), inp = $("input"), v = inp.value;
  let h = "";
  if (v.includes("@") && S) {
    const names = [...new Set(atLabels(draft().files).values())].map(n => [n, ""]).concat(marks().map(m => [m.name, MARK[m.mark] || MARK.pin]));
    const uniq = []; for (const x of names) if (x[0] && !uniq.some(y => y[0] === x[0])) uniq.push(x);
    uniq.sort((a, b) => b[0].length - a[0].length);
    const taken = [];
    for (const [n, tint] of uniq)
      for (let i = v.indexOf("@" + n); i >= 0; i = v.indexOf("@" + n, i + 1)) {
        const end = i + n.length + 1;
        if (taken.some(t => i < t[1] && end > t[0])) continue;
        taken.push([i, end, tint]);
      }
    if (taken.length) {
      taken.sort((a, b) => a[0] - b[0]);
      let at = 0;
      for (const [a, b, tint] of taken) { h += esc(v.slice(at, a)) + `<span${tint ? ` style="--pill:color-mix(in srgb, ${tint} 28%, transparent)"` : ""}>${esc(v.slice(a, b))}</span>`; at = b; }
      h += esc(v.slice(at)) + " ";
    }
  }
  if (el.dataset.h !== h) { el.innerHTML = h; el.dataset.h = h; }
  if (h) { el.style.paddingRight = (inp.offsetWidth - inp.clientWidth) + "px"; el.scrollTop = inp.scrollTop; }
}
// attached things over the text; after them the pins and sketches made in the Scene (they go with the next message)
const marks = () => S?.pins?.marks || [];
function renderAttach() {
  const a = $("attach"), f = draft().files, h = tilesHtml(f, true) + tilesHtml(marks(), true);
  a.classList.toggle("on", !!h);
  if (a.dataset.h !== h) { a.innerHTML = h; a.dataset.h = h; }
  renderSendBtn(); renderHint(); renderPills();
}
function renderSendBtn() {
  const b = $("sendBtn"), has = $("input").value.trim().length > 0 || draft().files.length > 0 || marks().length > 0, busyHere = !!(V && S && S.busy[V.id]);
  b.className = "icon" + (has ? " on send" : busyHere ? " on stop" : "");
  const h = has ? I.enter : busyHere ? "<span></span>" : "";
  if (b.dataset.h !== h) { b.innerHTML = h; b.dataset.h = h; }
  b.title = has ? "Send · Enter" : busyHere ? "Stop" : "";
}
function renderComposer() {
  const ro = V && !V.onBranch && !S.busy[V.id];
  $("composer").style.display = ro || S.setup ? "none" : ""; $("readonly").classList.toggle("on", !!ro);
  renderAttach();
  const sug = suggestion();
  const ph = sug ?? (V && S.busy[V.id] ? "Add to the task…" : "Ask or describe a task");
  if ($("input").placeholder !== ph) $("input").placeholder = ph;
  $("inwrap").classList.toggle("sug", sug != null);
  if (ro) $("readonly").textContent = "On another branch: " + V.branch;
  renderSendBtn();
  // under the box: context and Play on the left; model, mode and limits on the right
  let left = "";
  const dict = S.dict || {};
  if (dict.on) { }   // dictating: the orange mic says it all, no words under the box
  else if (dict.status) left += `<span class="dstat" id="dstat" title="${esc(dict.status)}">${esc(dict.status)}</span>`;   // a problem with dictation: a click hides it
  else {
  if (V && V.ctx > 0 && V.ctxMax > 0) { const pct = Math.max(0, Math.min(100, Math.round(100 * V.ctx / V.ctxMax))); left += `<span class="ctx${pct >= 80 ? " hi" : pct >= 60 ? " mid" : ""}" id="ctx" title="${Math.floor(V.ctx / 1000)}k of ${Math.floor(V.ctxMax / 1000)}k">Context ${pct}%</span>`; }
  if (S.playing) left += `<span class="play" title="Live edits"><i></i>Play</span>`;
  }
  const lim = S.limits.find(x => x.name === "5-hour") || S.limits.find(x => x.name === "Week") || S.limits[0];
  const used = lim ? lim.used / 100 : 0, R = 6.5, C = 2 * Math.PI * R;
  const ring = `<button class="ring" id="ring" data-tip="${esc(S.limits.map(x => `${x.name} ${x.used}%`).join(" · ") || "Limits")}"><svg width="18" height="18" viewBox="0 0 18 18"><circle cx="9" cy="9" r="${R}" fill="none" stroke="var(--line)" stroke-width="3"/>${used > 0 ? `<circle cx="9" cy="9" r="${R}" fill="none" stroke="${lim.used >= 80 ? "var(--errText)" : "var(--accent)"}" stroke-width="3" stroke-dasharray="${C * Math.min(1, used)} ${C}" transform="rotate(-90 9 9)"/>` : ""}</svg></button>`;
  const eff = S.efforts.find(e => e.v === S.effort) || S.efforts[2], acc = S.accesses.find(a => a.v === S.access) || S.accesses[0];
  const right = `<button class="chipb" id="modelChip">${esc(S.modelTitle)}<span class="sub">${esc(eff.t)}</span></button><button class="chipb" id="accessChip">${esc(acc.t)}</button>${ring}`;
  if ($("barLeft").dataset.h !== left) { $("barLeft").innerHTML = left; $("barLeft").dataset.h = left; }
  if ($("barRight").dataset.h !== right) { $("barRight").innerHTML = right; $("barRight").dataset.h = right; }
}
function send() {
  if (!shown || !S) return;
  const text = $("input").value.trim(), files = draft().files.slice(), pins = marks().slice();
  if (!text && !files.length && !pins.length) return;
  if (V && !V.onBranch && !S.busy[shown]) return;
  // Groq dictation: the words come only after the recording ends — stop it, wait for the text, then send everything
  const d = S.dict;
  if (d?.on && d.mine && dictHere && d.batch) { sendAfterDictation = true; act({ a: "dictate", on: false }); return; }
  if (d?.on) { act({ a: "dictate", on: false, drop: true }); dictHere = false; $("inwrap").classList.remove("heard"); }   // sent right away: dictation goes off
  sendText(shown, text, files, pins);
  $("input").value = ""; draft().text = ""; draft().files = []; saveDrafts(); grow(); renderAttach();
}
// pins: the Scene's marks go with it (a message from the input; Unity adds them as they are then) — here only their tiles
function sendText(chat, text, files, pins) {
  const real = files.filter(f => !(f.kind === "pin" && /^mark:\d+$/.test(f.p)));   // (a resend: the tiles of marks that went, or are gone)
  const id = act({ a: "send", chat, text, files: real.map(f => f.p), pins: !!pins });
  pending.push({ id, chat, text, files: real.concat(pins || []), at: Date.now() }); savePending();
  delete newFrom[chat]; saveSeen(chat);   // a new message: the "New" line has done its job
  stick = true; renderMsgs();
}
function addPaths(paths, copyOf) {   // copyOf: the name of the file this is only a copy of (dropped without its path)
  for (const p of paths) {
    if (!p || draft().files.some(x => x.p === p)) continue;
    const name = copyOf || p.split(/[\/\\]/).pop();
    const img = /\.(png|jpe?g|gif|bmp|webp)$/i.test(p);
    const f = { p, name, kind: img ? "img" : /\.[A-Za-z0-9]{1,8}$/.test(name) ? "file" : "folder" };
    if (copyOf) f.copy = true;
    draft().files.push(f);
  }
  saveDrafts(); renderAttach(); $("input").focus();
}
const MAX_UPLOAD = 50 * 1048576;   // the front's limit (a copy of the file is kept in the project's Library)
async function upload(file) {
  if (file.size > MAX_UPLOAD) { toast(`${file.name || "That file"} is too big to drop here (over 50 MB): use + → File…, which attaches it where it is.`); return; }
  let p = "", copy = false;
  try {
    const r = await fetch(base + "upload?name=" + encodeURIComponent(file.name || "pasted.png"), { method: "POST", body: file });
    if (r.status === 413) { toast(`${file.name || "That file"} is too big to drop here (${await r.text()}): use + → File…, which attaches it where it is.`); return; }
    if (r.ok) { p = await r.text(); copy = r.headers.get("X-FlexLab-Copy") === "1"; }
  } catch { }
  if (!p) { toast(`${file.name || "That file"} couldn't be attached.`); return; }
  // no path came with it and the project has no such file: the agent gets a copy — said on the tile of anything but a picture
  addPaths([p], copy && !/\.(png|jpe?g|gif|bmp|webp)$/i.test(p) ? (file.name || "") : null);
}

// ── menus (FlexMenu's look) ──
function menu(items, x, y, up) { setTimeout(() => openMenu(items, x, y, up)); }   // after the click that opened it has closed the last one
function openMenu(items, x, y, up) {
  const m = $("menu");
  $("tip").style.display = "none";
  if (items.html) { m.innerHTML = items.html; m.className = "on " + (items.cls || ""); }
  else {
    let n = 0;
    m.className = "on";
    m.innerHTML = items.map((it, k) => it === "-" ? '<div class="sepm"></div>' : it.head ? `<div class="hd">${esc(it.head)}</div>`
      : it.desc != null ? `<div class="mi tall${it.off ? " off" : ""}" data-k="${k}"><span class="ck">${it.on ? "✓" : ""}</span><span class="col"><span>${esc(it.t)}${it.badge ? `<span class="badge">${esc(it.badge)}</span>` : ""}</span><span class="desc">${esc(it.desc)}</span></span><span class="num">${++n}</span></div>`
      : `<div class="mi${it.off ? " off" : ""}" data-k="${k}"${it.hint ? ` title="${esc(it.hint)}"` : ""}><span class="ck">${it.on ? "✓" : ""}</span>${esc(it.t)}${it.sub ? `<span class="sub">${esc(it.sub)}</span>` : ""}</div>`).join("");
    m.keys = items.filter(it => it.desc != null);
  }
  const r = m.getBoundingClientRect();
  m.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 4)) + "px";
  m.style.top = (up ? Math.max(4, y - r.height - 4) : Math.min(y, innerHeight - r.height - 4)) + "px";
  m.onclick = e => { const el = e.target.closest(".mi"); if (!el || el.classList.contains("off")) return; closeMenu(); items[+el.dataset.k].do?.(); };
}
function closeMenu() { const m = $("menu"); m.className = ""; m.keys = null; }
// the chat window's own menu (its tab's ⋮): another window, FlexLab MCP, the outside agent's last turn taken back, a conversation
// of the Claude app or a terminal opened here
let outsideAt = null;
function windowMenu(x, y) {
  menu([
    { t: "New window", do: () => openWindow() },
    { t: "FlexLab MCP", do: () => { act({ a: "mcpWindow" }); toast("FlexLab MCP is open in Unity."); } },
    { t: "Rewind outside agent's last turn…", do: () => act({ a: "rewindOutside" }) },
    { t: "Open conversation from Claude app or terminal", sub: "▸", do: () => { outsideAt = [x, y]; act({ a: "outside" }); } },
  ], x, y);
}
function chatMenu(id, x, y) {
  const c = [...S.chats, ...S.archived, ...S.other].find(c => c.id === id); if (!c) return;
  const archived = S.archived.some(a => a.id === id);
  menu([
    { t: "Rename", do: () => { renaming = id; renderSide(); } },
    { t: "Open in new window", do: () => openWindow(id) },
    { t: "Open in Claude", off: !c.session || c.running, do: () => act({ a: "openClaude", chat: id }) },
    { t: "Fork", off: c.empty, do: () => act({ a: "forkChat", chat: id }) },
    { t: (archived ? "Unarchive" : "Archive") + (c.forks > 0 ? ` + ${c.forks} fork${c.forks > 1 ? "s" : ""}` : ""), off: c.running, do: () => act({ a: "archive", chat: id, on: !archived }) },
    "-",
    { t: "Delete", off: c.running, do: () => askHere("Delete chat?", `“${c.title}” — for good. Project changes stay.${c.kids > 0 ? " Forks stay." : ""}`, ["Delete", "Cancel"], k => { if (k === 0) act({ a: "delete", chat: id }); }) },
  ], x, y);
}

// ── events ──
document.addEventListener("click", e => {
  const t = e.target;
  if (!t.closest("#menu")) closeMenu();
  if (commitOpen && !t.closest("#commit") && !t.closest('[data-head="commit"]') && !t.closest("#modal") && document.contains(t)) toggleCommit();   // a click elsewhere closes it, like a popup
  if (narrow() && drawer && !t.closest("#side") && !t.closest("#showSide") && !t.closest("#menu")) { drawer = false; renderSide(); return; }
  let el;
  if ((el = t.closest("[data-fold]"))) { const id = el.dataset.fold; collapsed.has(id) ? collapsed.delete(id) : collapsed.add(id); store.set("collapsed", [...collapsed]); renderSide(); return; }
  if ((el = t.closest("[data-menu]"))) { const r = el.getBoundingClientRect(); chatMenu(el.dataset.menu, r.left, r.bottom + 2); return; }
  if ((el = t.closest(".crow")) && !t.closest("input") && (e.metaKey || e.ctrlKey)) { openWindow(el.dataset.id); return; }   // Cmd/Ctrl+click: in a window of its own
  if ((el = t.closest(".crow")) && !t.closest("input")) { show(el.dataset.id); if (narrow()) { drawer = false; renderSide(); } $("input").focus(); return; }
  if ((el = t.closest("[data-mode]"))) { listMode = el.dataset.mode; renderSide(); return; }
  if ((el = t.closest("[data-steps]"))) { const k = el.dataset.steps; expanded.has(k) ? expanded.delete(k) : expanded.add(k); store.set("expanded", [...expanded].slice(-300)); renderMsgs(); return; }
  if ((el = t.closest("[data-step]"))) { if (getSelection().toString()) return; const k = V.id + ":s:" + el.dataset.step; expanded.has(k) ? expanded.delete(k) : expanded.add(k); store.set("expanded", [...expanded].slice(-300)); renderMsgs(); return; }
  if ((el = t.closest("[data-me]"))) { const k = V.id + ":me:" + el.dataset.me; expanded.has(k) ? expanded.delete(k) : expanded.add(k); renderMsgs(); return; }
  if ((el = t.closest("[data-tasks]"))) { const k = V.id + ":tasks"; expanded.has(k) ? expanded.delete(k) : expanded.add(k); renderTasks(); return; }
  if ((el = t.closest("[data-hint]"))) { hintItems[+el.dataset.hint]?.(); return; }
  if ((el = t.closest("[data-unpin]"))) { act({ a: "pinRemove", n: +el.dataset.unpin }); return; }
  if ((el = t.closest("[data-pin]"))) { act({ a: "pinShow", n: +el.dataset.pin }); return; }
  if ((el = t.closest("[data-unattach]"))) { draft().files.splice(+el.dataset.unattach, 1); renderAttach(); return; }
  if ((el = t.closest("[data-pic]"))) { const p = el.dataset.pic, k = Math.max(p.lastIndexOf("/"), p.lastIndexOf("\\")); openPreview({ p, name: p.slice(k + 1), dir: p.slice(0, Math.max(0, k)).replace(/\\/g, "/"), line: 0, kind: "img" }); return; }   // the side panel, as in the chat window
  if ((el = t.closest("[data-pv]"))) {
    const k = el.dataset.pv; if (!pv) return;
    if (k === "close") closePreview();
    else if (k === "open") act({ a: "openFile", path: pv.p, line: pv.line, editor: true });
    else if (k === "copy") { navigator.clipboard.writeText(pv.text || ""); el.textContent = "Copied"; setTimeout(() => el.textContent = "Copy", 1200); }
    else if (k === "in") pvZoom(1.5, 0, 0);
    else if (k === "out") pvZoom(1 / 1.5, 0, 0);
    else if (k === "fit") { pv.zoom = 1; pv.px = pv.py = 0; pvApply(); }
    return;
  }
  if ((el = t.closest("[data-scene]"))) { act({ a: "sceneObj", path: el.dataset.scene }); return; }
  if ((el = t.closest("[data-reveal]"))) { if (!el.dataset.reveal.startsWith("obj:")) act({ a: "reveal", path: el.dataset.reveal }); return; }
  if ((el = t.closest("[data-copy]"))) { navigator.clipboard.writeText(el.dataset.copy); if (el.classList.contains("copy")) { el.textContent = "Copied"; setTimeout(() => el.textContent = "Copy", 1200); } return; }
  if ((el = t.closest("[data-file]"))) { const m = el.dataset.file.match(/^(.*?)(?::(\d+)(?::\d+)?)?$/); act({ a: "openFile", path: m[1], line: +(m[2] || 0) }); return; }
  if ((el = t.closest("[data-act]"))) { if (el.classList.contains("off")) return; act({ a: el.dataset.act, chat: V.id, i: +el.dataset.i, ms: +el.dataset.ms }); return; }
  if ((el = t.closest("[data-answer]"))) { sendText(V.id, el.dataset.answer, []); return; }   // the draft in the input stays
  if ((el = t.closest("[data-answer-undo]"))) {
    const k = +el.dataset.answerUndo;
    if (localAsk) { answerHere(k); return; }
    const c = S.confirm; answered = c.chat + ":" + c.ms + (c.a || ""); act({ a: c.a || "undoAnswer", chat: c.chat, i: c.i, ms: c.ms, turn: c.turn, answer: k }); renderModal(); return;
  }
  if (t.closest("#updateBtn")) { act({ a: "update" }); return; }
  if ((el = t.closest("[data-head]"))) {
    const k = el.dataset.head;
    if (k === "claude") { if (V) act({ a: "openClaude", chat: V.id }); }
    else if (k === "replay") { act({ a: "replay" }); toast(S.replay?.rec ? "The game is paused: its last 20 seconds are open in Unity's Replay window." : "The last replay is open in Unity's Replay window."); }
    else if (k === "commit") toggleCommit();
    else if (k === "more") { const r = el.getBoundingClientRect(); windowMenu(r.right - 180, r.bottom + 2); }
    return;
  }
  if ((el = t.closest("[data-commit]"))) { commitClick(el); return; }
  if ((el = t.closest("[data-pend]"))) {
    const p = pending.find(x => x.id === el.dataset.pid); if (!p) return;
    pending = pending.filter(x => x !== p); savePending();
    if (el.dataset.pend === "resend") sendText(p.chat, p.text, p.files);
    else { show(p.chat); const inp = $("input"); inp.value = inp.value ? inp.value + "\n" + p.text : p.text; for (const f of p.files) if (!/^mark:\d+$/.test(f.p) && !draft().files.some(x => x.p === f.p)) draft().files.push(f); saveDrafts(); grow(); renderAttach(); inp.focus(); renderMsgs(); }
    return;
  }
  if ((el = t.closest("[data-chip]"))) {
    const k = el.dataset.chip;
    if (k === "x") { dismissed.add(el.dataset.key); store.set("dismissed", [...dismissed].slice(-100)); }
    else if (k === "fix") { dismissed.add("e:" + hash(S.errorKey)); store.set("dismissed", [...dismissed].slice(-100)); act({ a: "fixError", chat: V?.id, err: S.errorKey }); }
    else if (k === "compact") { dismissed.add("c:" + V.id + V.doneAt); store.set("dismissed", [...dismissed].slice(-100)); act({ a: "compact", chat: V.id }); }
    renderChip(); return;
  }
  if ((el = t.closest("[data-setup]"))) {
    const k = el.dataset.setup;
    if (k === "copy") { navigator.clipboard.writeText(S.setup.prompt); el.textContent = "Copied"; setTimeout(() => el.textContent = "Copy prompt", 3000); }
    else if (k === "again") act({ a: "lookAgain" });
    else post("pick", "").then(p => { const f = p.split("\n")[0]; if (f) act({ a: "useClaude", path: f }); });
    return;
  }
  if ((el = t.closest("[data-permit]"))) { act({ a: "permit", id: el.dataset.permit, choice: +el.dataset.choice }); return; }
});
document.addEventListener("contextmenu", e => {
  const el = e.target.closest(".crow"); if (el) { e.preventDefault(); chatMenu(el.dataset.id, e.clientX, e.clientY); return; }
  // on a message's text, the chat window's menu: Copy (what is selected), Copy Message, Copy Link / Copy Path on a link, Select All
  const tx = e.target.closest(".ai .md, .bubble .ut, .md.live, #pvBody .ptext"); if (!tx) return;
  e.preventDefault();
  const sel = getSelection(), picked = sel && !sel.isCollapsed && tx.contains(sel.anchorNode) ? sel.toString() : "";
  const li = tx.closest("[data-li]")?.dataset.li, l = li != null && V ? V.lines[+li] : null;
  const raw = tx.closest("#pvBody") ? pv?.text || "" : l ? (l.k === "Ai" ? l.body : l.t) : tx.innerText;
  const a = e.target.closest("a[href]"), f = e.target.closest("[data-file]");
  const copy = t => navigator.clipboard.writeText(t);
  menu([
    { t: "Copy", off: !picked, do: () => copy(picked) },
    { t: "Copy Message", do: () => copy(raw) },
    ...(a ? [{ t: "Copy Link", do: () => copy(a.href) }] : []),
    ...(f ? [{ t: "Copy Path", do: () => act({ a: "copyPath", path: f.dataset.file.replace(/:\d+(?::\d+)?$/, "") }) }] : []),
    "-",
    { t: "Select All", do: () => getSelection().selectAllChildren(tx) },
  ], e.clientX, e.clientY);
});
document.addEventListener("dblclick", e => {
  let el;
  if ((el = e.target.closest(".crow")) && !e.target.closest("input, [data-fold], [data-menu]")) { renaming = el.dataset.id; renderSide(); return; }   // a double click renames the chat
  if ((el = e.target.closest("[data-pin]")) && !e.target.closest("[data-unpin]")) {   // …and names a mark made in the Scene
    const m = marks().find(x => x.n === el.dataset.pin); if (!m) return;
    askHere("Name this " + (m.mark === "pin" ? "pin" : m.mark === "area" ? "area" : "path"), "", ["OK", "Cancel"], (k, name) => { if (k === 0) act({ a: "pinRename", n: +m.n, name: name || "" }); }, m.own || "");
  }
});
document.addEventListener("keydown", e => {
  // Tab takes the suggestion into the input (the cursor at its end, to edit or send with Enter); Escape hides it
  if ((e.key === "Tab" || e.key === "Escape") && !e.shiftKey && !e.altKey && !e.ctrlKey && !e.metaKey && (e.target.id === "input" || e.target === document.body) && !$("menu").classList.contains("on")) {
    const sug = suggestion();
    if (sug != null) { e.preventDefault(); dropSuggestion(); if (e.key === "Tab") { setInput(sug); $("input").focus(); } return; }
  }
  if (e.key === "Escape" && localAsk) { answerHere(1); e.preventDefault(); return; }
  if (e.key === "Enter" && e.target.id === "mInput" && !e.isComposing) { answerHere(0); e.preventDefault(); return; }
  if (e.key === "Escape" && commitOpen && !$("menu").classList.contains("on")) { toggleCommit(); e.preventDefault(); return; }
  if (e.key === "Escape") { closeMenu(); if (renaming) { renaming = null; renderSide(); } }
  if (e.target.id === "ren" && e.key === "Enter") { act({ a: "rename", chat: renaming, title: e.target.value }); renaming = null; renderSide(); }
  if (e.target.dataset?.other && e.key === "Enter" && e.target.value.trim()) { sendText(V.id, e.target.value.trim(), []); e.target.value = ""; }
  // the mode menu takes 1–5, like the chat window's
  const m = $("menu");
  if (m.keys && /^[1-9]$/.test(e.key) && m.keys[+e.key - 1]) { e.preventDefault(); const it = m.keys[+e.key - 1]; closeMenu(); it.do?.(); }
  if (e.key === "Escape" && narrow() && drawer) { drawer = false; renderSide(); }
  else if (e.key === "Escape" && pv && !e.defaultPrevented && e.target.id !== "ren" && !$("modal").classList.contains("on")) closePreview();
});
document.addEventListener("focusout", e => { if (e.target.id === "ren" && renaming) { act({ a: "rename", chat: renaming, title: e.target.value }); renaming = null; setTimeout(renderSide); } });
// hover cards over the small buttons, like the chat window's
document.addEventListener("mouseover", e => {
  const el = e.target.closest("[data-tip]"), tip = $("tip");
  if (!el || $("menu").classList.contains("on") || $("commit").classList.contains("on")) { tip.style.display = "none"; return; }
  tip.innerHTML = esc(el.dataset.tip) + (el.dataset.sub ? `<div class="s">${esc(el.dataset.sub)}</div>` : "");
  tip.style.display = "block";
  const r = el.getBoundingClientRect(), tr = tip.getBoundingClientRect();
  tip.style.left = Math.max(4, Math.min(r.left + r.width / 2 - tr.width / 2, innerWidth - tr.width - 4)) + "px";
  tip.style.top = (r.top - tr.height - 6 < 4 ? r.bottom + 6 : r.top - tr.height - 6) + "px";
});

$("mic").innerHTML = I.mic;
$("mic").onclick = micClick;
$("mic").addEventListener("contextmenu", e => { e.preventDefault(); languageMenu(e.clientX, e.clientY); });   // right-click: the language
$("input").addEventListener("scroll", () => { $("ghost").scrollTop = $("pills").scrollTop = $("input").scrollTop; });
// a tile dragged from the strip into the text puts its "@name" where it is dropped (anywhere else on the page: at the end),
// a space on each side where there is none; typing goes on after it
const REF = "application/x-flexlab-ref";
let refDrop = "";
addEventListener("dragstart", e => { const t = e.target.closest?.("#attach .tile[data-at]"); if (!t) return; e.dataTransfer.setData(REF, t.dataset.at); e.dataTransfer.setData("text/plain", t.dataset.at); e.dataTransfer.effectAllowed = "copy"; });
function putRef(name, a, b) {   // over [a, b) of the input's text
  const inp = $("input"), v = inp.value, before = v.slice(0, a), after = v.slice(b);
  const ins = (before && !/\s$/.test(before) ? " " : "") + name + (!after || !/^\s/.test(after) ? " " : "");
  setInput(before + ins + after);
  const caret = before.length + ins.length + (after.startsWith(" ") ? 1 : 0);
  inp.focus(); inp.setSelectionRange(caret, caret);
}
$("input").addEventListener("drop", e => { if ([...e.dataTransfer.types].includes(REF)) refDrop = e.dataTransfer.getData(REF); });   // the field puts the text in at the drop point itself; the spaces come right after (its "input")
$("input").addEventListener("input", e => {
  if (!refDrop || e.inputType !== "insertFromDrop") return;
  const name = refDrop, inp = $("input"); refDrop = "";
  let a = inp.selectionStart, b = inp.selectionEnd;
  if (inp.value.slice(a, b) !== name) { if (inp.value.slice(b - name.length, b) === name) a = b - name.length; else { a = inp.value.lastIndexOf(name); b = a + name.length; } }
  if (a >= 0) putRef(name, a, b);
});
$("hideSide").innerHTML = I.sidebar; $("showSide").innerHTML = I.sidebar; $("newChat").innerHTML = I.plus; $("plus").innerHTML = I.plus;
$("hideSide").onclick = () => { if (narrow()) drawer = false; else { sideOpen = false; store.set("side", false); } renderSide(); };
$("showSide").onclick = () => { if (narrow()) drawer = true; else { sideOpen = true; store.set("side", true); } renderSide(); };
$("newChat").onclick = newChat;
$("scroll").addEventListener("scroll", () => { const sc = $("scroll"); stick = sc.scrollTop >= sc.scrollHeight - sc.clientHeight - 24; downBtn(); });
$("down").onclick = () => { stick = true; $("scroll").scrollTop = $("scroll").scrollHeight; downBtn(); };
$("input").addEventListener("input", () => { if ($("input").value.length) dropSuggestion(); grow(); draft().text = $("input").value; saveDrafts(); });
$("input").addEventListener("focus", () => $("composer").classList.add("focus"));
$("input").addEventListener("blur", () => $("composer").classList.remove("focus"));
$("input").addEventListener("keydown", e => { if (e.key === "Enter" && !e.shiftKey && !e.altKey && !e.isComposing) { e.preventDefault(); send(); } });
$("sendBtn").onclick = () => { if ($("sendBtn").classList.contains("stop")) act({ a: "stop", chat: shown }); else send(); };
$("plus").onclick = e => {
  const r = $("plus").getBoundingClientRect();
  // the chat window's + menu: what is selected in Unity, marks in the Scene, the person's play recorded, files
  const sel = S.sel || { n: 0, items: [] }, mode = S.pins?.mode || "";
  const any = $("input").value.trim().length > 0 || draft().files.length > 0;
  // the message goes to the person's own agent outside Unity (Claude Code, Claude Desktop, Cursor) instead of FlexLab AI
  const external = now => {
    const d = S.dict; if (d?.on) { act({ a: "dictate", on: false, drop: true }); dictHere = false; $("inwrap").classList.remove("heard"); }
    const text = $("input").value.trim(), tiles = draft().files.slice(), files = tiles.map(f => f.p);
    if (!text && !files.length) return;
    act({ a: "external", now, text, files, tiles, from: shown });
    $("input").value = ""; draft().text = ""; draft().files = []; saveDrafts(); grow(); renderAttach(); $("input").focus();
    if (phase || closed) toast("It goes when Unity is back.");
  };
  menu([
    { t: sel.n > 0 ? `Selected objects (${sel.n})` : "Selected objects", hint: sel.n > 0 ? sel.items.slice(0, 3).map(x => x.name).join(", ") + (sel.n > 3 ? "…" : "") : "Nothing selected", off: !sel.n, do: () => act({ a: "selection" }) },
    "-",
    { t: "Pins", hint: "Mark spots in the Scene", on: mode === "pin", do: () => { act({ a: "pins", mode: "pin" }); if (mode !== "pin") toast("Pins: click spots in Unity's Scene view. They go with your next message."); } },
    { t: "Sketch", hint: "Draw a path or area in the Scene", on: mode === "sketch", do: () => { act({ a: "pins", mode: "sketch" }); if (mode !== "sketch") toast("Sketch: draw a path or an area in Unity's Scene view. It goes with your next message."); } },
    "-",
    S.recording ? { t: "Stop recording my input", hint: "Attach what was recorded", on: true, do: () => act({ a: "record" }) }
      : { t: "Record my input", hint: S.playing ? "Keys and mouse, while you play" : "In Play", off: !S.playing, do: () => act({ a: "record" }) },
    { t: "File…", hint: "Picture, document, model", do: async () => addPaths((await post("pick", "")).split("\n")) },
    { t: "Folder…", hint: "A whole folder", do: async () => addPaths((await post("pick?folder=1", "")).split("\n")) },
    "-",
    { t: "Copy for another agent", hint: any ? "Message and attachments, to paste in its chat" : "Type a message first", off: !any, do: () => external(true) },
    { t: "Send via FlexLab MCP…", hint: any ? "Your agent outside Unity picks it up" : "Type a message first", off: !any, do: () => external(false) },
  ], r.left, r.top, true);
};
$("barRight").addEventListener("click", e => {
  const r = e.target.closest("button")?.getBoundingClientRect(); if (!r) return;
  if (e.target.closest("#modelChip"))
    menu([{ head: "Model" }, ...S.models.map(m => ({ t: m.t, on: m.v === S.model, do: () => act({ a: "model", v: m.v }) })), "-", { head: "Effort" },
      ...S.efforts.map(x => ({ t: x.t, on: x.v === S.effort, do: () => act({ a: "effort", v: x.v }) })),
      ...(S.older?.length ? ["-", { head: "More models" }, ...S.older.map(m => ({ t: m.t, on: m.v === S.model, do: () => act({ a: "model", v: m.v }) }))] : [])], r.left, r.top, true);
  else if (e.target.closest("#accessChip"))
    menu([{ head: "Mode" }, ...S.accesses.map((x, k) => ({ t: x.t, desc: x.tip || "", badge: k === 0 ? "Recommended" : "", on: x.v === S.access, do: () => act({ a: "access", v: x.v }) }))], r.left, r.top, true);
  else if (e.target.closest("#ring")) {
    act({ a: "limits" });   // a click asks again, like the chat window's
    const when = s => s.replace(/\s*\([^)]*\/[^)]*\)$/, "");
    const html = S.limits.length ? S.limits.map(x => `<div class="lim"><div class="r"><span>${esc(x.name)}</span><span>${x.resets ? "Resets " + esc(when(x.resets)) + "&nbsp;&nbsp; " : ""}${x.used}%</span></div><div class="bar"><i style="width:${Math.max(0, Math.min(100, x.used))}%"></i></div></div>`).join("")
      : `<div class="lim" style="color:var(--muted);font-size:12px">Checking the limits…</div>`;
    menu({ html, cls: "usage" }, r.left, r.top, true);
  }
});
$("barLeft").addEventListener("click", e => {
  if (e.target.closest("#dstat")) { act({ a: "dictClear" }); return; }
  if (!e.target.closest("#ctx")) return;
  const r = e.target.getBoundingClientRect();
  menu([{ t: e.target.textContent + ` (${e.target.title})`, off: true }, "-", { t: "Compact", off: !V.session || !!S.busy[V.id], do: () => act({ a: "compact", chat: V.id }) }, { t: "New chat", do: newChat }], r.left, r.top, true);
});
// pasting: things copied in Unity (Cmd/Ctrl+C in Hierarchy, Scene, Project) become chips over the text, as in the chat window;
// files copied in Finder / Explorer come with their real paths (the front reads the clipboard); a picture is kept as a file
$("input").addEventListener("paste", async e => {
  const copied = !phase && !closed && S?.copied || [];
  if (copied.length) { e.preventDefault(); for (const f of copied) addFile(f); $("input").focus(); return; }
  const types = [...(e.clipboardData?.types || [])];
  if (!types.includes("Files")) return;
  // text copied in a program that also puts a picture of it on the clipboard (a spreadsheet's cells, a slide's text) is text
  if ((types.includes("text/html") || types.includes("text/rtf")) && (e.clipboardData.getData("text/plain") || "").trim()) return;
  e.preventDefault();
  const files = [...e.clipboardData.files];
  const got = (await post("clip", "")).split("\n").filter(Boolean);
  if (got.length) { addPaths(got); return; }
  for (const f of files) await upload(f);
});
// dropping: the page gets a file's name and bytes, not its path. On macOS the front reads the real paths off the system's drag
// pasteboard (asked as the drag comes over the page, and again at the drop), so the agent gets the project's own file, and a
// folder can be dropped too; a file it has no path for (Windows; a picture dragged out of a browser) is kept as a copy in
// FlexLab's media folder
let dragDepth = 0, dragPeek = null;
addEventListener("dragenter", e => { if ([...e.dataTransfer.types].includes("Files")) { if (!dragDepth++) dragPeek = post("drag", ""); $("drop").classList.add("on"); } });
addEventListener("dragleave", () => { if (--dragDepth <= 0) { dragDepth = 0; $("drop").classList.remove("on"); } });
addEventListener("dragover", e => e.preventDefault());
addEventListener("drop", async e => {
  if ([...e.dataTransfer.types].includes(REF)) {   // a tile of the strip: the field takes it (above); dropped elsewhere, its name goes at the end
    if (e.target.id !== "input") { e.preventDefault(); const v = $("input").value; putRef(e.dataTransfer.getData(REF), v.length, v.length); }
    return;
  }
  e.preventDefault(); dragDepth = 0; $("drop").classList.remove("on");
  const got = [];   // read at once: the drop's data is gone after the first await
  for (const it of [...e.dataTransfer.items]) {
    if (it.kind !== "file") continue;
    const en = it.webkitGetAsEntry?.(), f = it.getAsFile();
    if (en?.isDirectory) got.push({ name: en.name, size: -1 }); else if (f) got.push({ name: f.name, size: f.size, file: f });
  }
  if (!got.length) return;
  await dragPeek; dragPeek = null;
  const paths = (await post("drag", got.map(g => g.name + "\t" + g.size).join("\n"))).split("\n");
  let folders = 0;
  for (let k = 0; k < got.length; k++) {
    if (paths[k]) addPaths([paths[k]]);
    else if (got[k].file) await upload(got[k].file);
    else folders++;
  }
  if (folders) toast("That folder couldn't come in by dropping it here: use + → Folder…, or copy it in Finder / Explorer and paste.");
});
// the list's width, dragged by its edge
$("divider").addEventListener("mousedown", e => {
  const x0 = e.clientX, w0 = sideW;
  $("divider").classList.add("drag");
  const mv = ev => { sideW = Math.max(160, Math.min(innerWidth - 320, w0 + ev.clientX - x0)); $("side").style.width = sideW + "px"; };
  const up = () => { removeEventListener("mousemove", mv); removeEventListener("mouseup", up); $("divider").classList.remove("drag"); store.set("sideW", sideW); };
  addEventListener("mousemove", mv); addEventListener("mouseup", up);
});
$("divider").addEventListener("dblclick", () => { sideW = 250; store.set("sideW", sideW); renderSide(); });   // back to its width
addEventListener("resize", () => { if (S) renderSide(); layoutPreview(); pvApply(); });
setInterval(() => { if (S && V) { agoTick++; renderMsgs(); } }, 30000);   // "3 minutes ago" moves on
flush();
loadDraft();
loop();

// a click hides the tooltip (what it named has just opened or happened)
document.addEventListener("mousedown", () => { $("tip").style.display = "none"; }, true);
