import http from "node:http";
import { createHash, randomBytes } from "node:crypto";
import { existsSync, readFileSync, writeFileSync, rmSync } from "node:fs";

if (existsSync(".env")) process.loadEnvFile(".env");
const env = process.env;
const PORT = Number(env.PORT ?? 3000);
const BASE = `http://localhost:${PORT}`;
const REDIRECT = `${BASE}/callback`;
const AUTH = env.KICK_AUTH_URL ?? "https://id.kick.com";
const API = env.KICK_API_URL ?? "https://api.kick.com";
const TAG = "";
const MIN_SECONDS = 5;
const AUTO_LABEL = "";
const FAST_BELOW = 30;
const FAST_MAX = 20;
const TOKEN_FILE = "tokens.json";
const CHANNELS_FILE = "channels.json";

const slugify = (s: string) => s.trim().toLowerCase().replace(/^(https?:\/\/)?(www\.)?kick\.com\//, "").replace(/[/?#].*$/, "");
let added: string[] = existsSync(CHANNELS_FILE) ? JSON.parse(readFileSync(CHANNELS_FILE, "utf8")) : [];

if (!env.KICK_CLIENT_ID || !env.KICK_CLIENT_SECRET) {
  console.error("Missing KICK_CLIENT_ID or KICK_CLIENT_SECRET. Copy env.example to .env and fill it in.");
  process.exit(1);
}

type Tokens = { access_token: string; refresh_token: string; expires_at: number };
type Channel = {
  slug: string;
  broadcaster_user_id: number;
  stream_title?: string;
  category?: { name?: string };
  stream?: { is_live?: boolean; viewer_count?: number; start_time?: string };
};
type Run = { channel: string; min: number; max: number; limit: number; once: string[]; messages: string[]; loop: boolean; next: number; sent: number; last: string };

class KickError extends Error {
  status: number;
  retryAfter: number;
  constructor(status: number, message: string, retryAfter = 0) {
    super(message);
    this.status = status;
    this.retryAfter = retryAfter;
  }
}

let tokens: Tokens | null = existsSync(TOKEN_FILE) ? JSON.parse(readFileSync(TOKEN_FILE, "utf8")) : null;
let me: { name: string; slug: string } | null = null;
let run: Run | null = null;
let timer: NodeJS.Timeout | undefined;
let nextAt = 0;
let login: { state: string; verifier: string } | null = null;
const log: { time: string; text: string }[] = [];

function note(text: string) {
  log.unshift({ time: new Date().toLocaleTimeString(), text });
  log.length = Math.min(log.length, 100);
  console.log(text);
}

async function requestToken(fields: Record<string, string>) {
  const res = await fetch(`${AUTH}/oauth/token`, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      client_id: env.KICK_CLIENT_ID!,
      client_secret: env.KICK_CLIENT_SECRET!,
      ...fields,
    }),
    signal: AbortSignal.timeout(15_000),
  });
  if (!res.ok) throw new KickError(res.status, `Kick login failed (${res.status}): ${(await res.text()).slice(0, 200)}`);
  const t = (await res.json()) as any;
  tokens = {
    access_token: t.access_token,
    refresh_token: t.refresh_token,
    expires_at: Date.now() + Number(t.expires_in) * 1000,
  };
  writeFileSync(TOKEN_FILE, JSON.stringify(tokens), { mode: 0o600 });
}

let refreshing: Promise<void> | null = null;
function refresh() {
  refreshing ??= requestToken({ grant_type: "refresh_token", refresh_token: tokens!.refresh_token }).finally(() => {
    refreshing = null;
  });
  return refreshing;
}

async function kick(path: string, body?: unknown, retried = false): Promise<any> {
  if (!tokens) throw new KickError(401, "Log in with Kick first.");
  if (Date.now() > tokens.expires_at - 60_000) await refresh();
  const res = await fetch(API + path, {
    method: body ? "POST" : "GET",
    headers: { Authorization: `Bearer ${tokens!.access_token}`, "Content-Type": "application/json" },
    body: body ? JSON.stringify(body) : undefined,
    signal: AbortSignal.timeout(15_000),
  });
  if (res.status === 401 && !retried) {
    await refresh();
    return kick(path, body, true);
  }
  const json = (await res.json().catch(() => ({}))) as any;
  if (!res.ok) {
    throw new KickError(res.status, `Kick said ${res.status}: ${json.message ?? "no details"}`, Number(res.headers.get("retry-after")) || 0);
  }
  return json.data;
}

async function loadMe() {
  const [user] = await kick("/public/v1/users");
  const [own] = await kick("/public/v1/channels");
  me = { name: user.name, slug: slugify(own?.slug ?? user.name) };
}

const allowedChannels = () => [...new Set([...(me ? [me.slug] : []), ...added])];

async function getChannel(slug: string): Promise<Channel> {
  const [channel] = await kick(`/public/v1/channels?slug=${encodeURIComponent(slug)}`);
  if (!channel) throw new KickError(404, `Channel "${slug}" was not found.`);
  return channel;
}

async function addChannel(input: any) {
  const slug = slugify(String(input.channel ?? ""));
  if (!/^[a-z0-9_-]{1,25}$/.test(slug)) throw new KickError(400, "Enter a channel name or its kick.com link.");
  if (input.agreed !== true) throw new KickError(400, "Tick the box to confirm the streamer agreed.");
  if (allowedChannels().includes(slug)) return slug;
  const found = slugify((await getChannel(slug)).slug);
  if (!allowedChannels().includes(found)) {
    added.push(found);
    writeFileSync(CHANNELS_FILE, JSON.stringify(added));
    note(`Added channel ${found}.`);
  }
  return found;
}

function removeChannel(input: any) {
  const slug = slugify(String(input.channel ?? ""));
  if (!added.includes(slug)) throw new KickError(400, "Only channels added on this page can be removed here.");
  if (run?.channel === slug) stop("channel removed");
  added = added.filter((c) => c !== slug);
  writeFileSync(CHANNELS_FILE, JSON.stringify(added));
  note(`Removed channel ${slug}.`);
}

function fill(template: string, c: Channel): string | null {
  const live = c.stream?.is_live;
  const started = Date.parse(c.stream?.start_time ?? "");
  const mins = live && started > 0 ? Math.max(0, Math.floor((Date.now() - started) / 60_000)) : null;
  const values: Record<string, string | undefined> = {
    channel: c.slug,
    title: c.stream_title || undefined,
    game: c.category?.name || undefined,
    viewers: live ? String(c.stream?.viewer_count ?? 0) : undefined,
    uptime: mins === null ? undefined : mins >= 60 ? `${Math.floor(mins / 60)}h ${mins % 60}m` : `${mins}m`,
    time: new Date().toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }),
  };
  let missing = false;
  const text = template.replace(/\{(\w+)\}/g, (whole, key) => {
    if (!(key in values)) return whole;
    if (values[key] === undefined) missing = true;
    return values[key] ?? "";
  });
  return missing ? null : text;
}

function pick(r: Run, c: Channel): string | null {
  if (r.loop) {
    for (let i = 0; i < r.messages.length; i++) {
      const at = (r.next + i) % r.messages.length;
      const text = fill(r.messages[at], c);
      if (text !== null) {
        r.next = at;
        return text;
      }
    }
    return null;
  }
  const ready = r.messages.map((m) => fill(m, c)).filter((m): m is string => m !== null);
  const fresh = ready.filter((m) => m !== r.last);
  const from = fresh.length ? fresh : ready;
  return from.length ? from[Math.floor(Math.random() * from.length)] : null;
}

function stop(reason: string) {
  clearTimeout(timer);
  if (run) note(`Stopped: ${reason}`);
  run = null;
  nextAt = 0;
}

function schedule(seconds: number) {
  nextAt = Date.now() + seconds * 1000;
  timer = setTimeout(tick, seconds * 1000);
}

async function tick() {
  const r = run;
  if (!r) return;
  let wait = r.min + Math.random() * (r.max - r.min);
  try {
    const channel = await getChannel(r.channel);
    if (run !== r) return;
    while (r.once.length && fill(r.once[0], channel) === null) note(`Skipped send-once line, no live info: ${r.once.shift()}`);
    const single = r.once.length > 0;
    if (!single && !r.messages.length) return stop("send-once messages are done");
    const text = single ? fill(r.once[0], channel) : pick(r, channel);
    if (!text) {
      note("Skipped: every message needs live stream info and the channel is offline.");
    } else {
      const body = [...`${TAG} ${text}`.trim()].slice(0, 490).join("");
      const content = r.channel === me?.slug ? body : `${body} ${AUTO_LABEL}`;
      const result = await kick("/public/v1/chat", {
        type: "user",
        broadcaster_user_id: channel.broadcaster_user_id,
        content,
      });
      if (result?.is_sent === false) throw new KickError(403, "Kick did not accept the message.");
      r.sent++;
      if (single) {
        r.once.shift();
      } else {
        r.last = text;
        r.next = (r.next + 1) % r.messages.length;
      }
      note(`${me?.name} in ${r.channel}: ${content}`);
    }
  } catch (e) {
    if (run !== r) return;
    const err = e as KickError;
    if (err.status === 429) {
      wait = Math.max(wait * 2, err.retryAfter, 60);
      note(`Rate limited. Waiting ${Math.round(wait)}s.`);
    } else if (err.status >= 400 && err.status < 500) {
      return stop(err.message);
    } else {
      wait = Math.max(wait, 30);
      note(`Temporary problem, will try again: ${err.message}`);
    }
  }
  if (run !== r) return;
  if (!r.once.length && !r.messages.length) return stop("send-once messages are done");
  if (r.sent >= r.limit) return stop(`reached ${r.limit} messages`);
  schedule(wait);
}

async function start(input: any) {
  if (!me) await loadMe();
  const channel = slugify(String(input.channel ?? ""));
  if (!allowedChannels().includes(channel)) throw new KickError(400, "Add that channel first.");
  const min = Number(input.min);
  const max = Number(input.max);
  const typed = String(input.limit ?? "").trim();
  const limit = typed ? Math.floor(Number(typed)) : Infinity;
  if (!(min >= MIN_SECONDS) || !(max >= min) || max > 86_400) {
    throw new KickError(400, `Shortest wait must be at least ${MIN_SECONDS}s, and longest wait can't be lower than it.`);
  }
  if (!(limit >= 1)) throw new KickError(400, "Stop after must be 1 or more, or blank for no limit.");
  const lines = (v: unknown) => String(v ?? "").split("\n").map((m) => m.trim()).filter(Boolean);
  const messages = lines(input.messages);
  const once = lines(input.once);
  if (!messages.length && !once.length) throw new KickError(400, "Write at least one message.");
  stop("settings changed");
  const capped = min < FAST_BELOW && channel !== me!.slug;
  run = { channel, min, max, once, messages, limit: capped ? Math.min(limit, FAST_MAX) : limit, loop: input.order !== "random", next: 0, sent: 0, last: "" };
  note(`Started in ${channel}, ${run.limit === Infinity ? "no message limit" : `up to ${run.limit} messages`}.`);
  schedule(1);
}

const PAGE = `<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Kick Auto Chat</title><style>
:root{color-scheme:dark;--bg:#0e1110;--panel:#161a18;--field:#0e1110;--line:#2a312d;--text:#e9eeea;--dim:#9ba79f;--green:#53fc18}
*{box-sizing:border-box}[hidden]{display:none!important}
body{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
header{position:sticky;top:0;z-index:1;display:flex;flex-wrap:wrap;align-items:center;gap:10px 16px;padding:14px 24px;background:var(--panel);border-bottom:1px solid var(--line)}
.status{flex:1 1 260px;min-width:0}#who{display:flex;align-items:center;gap:9px;font-size:17px;font-weight:600}
#who::before{content:"";flex:none;width:9px;height:9px;border-radius:50%;background:#5d6861}.on #who::before{background:var(--green)}
#upNext{color:var(--dim);overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.actions{display:flex;flex-wrap:wrap;gap:8px}
button,.btn{padding:9px 16px;border:1px solid var(--line);border-radius:8px;background:#212724;color:inherit;font:inherit;font-weight:600;cursor:pointer;text-decoration:none}
button:hover{background:#2a312d}.go{background:var(--green);border-color:var(--green);color:#0b1a04}.go:hover{background:#74ff43}
button:disabled{opacity:.4;cursor:default}:focus-visible{outline:1px solid var(--text);outline-offset:2px}
#error{color:#ff9c8f;padding:12px 24px 0}#error:empty{display:none}
main{display:grid;grid-template-columns:minmax(0,3fr) minmax(0,2fr);gap:20px;max-width:1160px;margin:auto;padding:20px 24px}
section{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:18px 20px}.side{display:grid;gap:20px;align-content:start}
h2{margin:0 0 14px;font-size:16px}label{display:block;margin-bottom:14px;font-weight:600}.hint{margin:0;color:var(--dim);font-size:13px}
input,select,textarea{display:block;width:100%;margin-top:6px;padding:9px 12px;background:var(--field);color:inherit;border:1px solid #3a443e;border-radius:8px;font:inherit;font-weight:400;transition:border-color .12s}
input:not([type=checkbox]),select{height:42px}::placeholder{color:#829086}
input:hover,select:hover,textarea:hover{border-color:#5a675f}
input:focus-visible,select:focus-visible,textarea:focus-visible{outline:0;border-color:var(--green)}
input[type=number]{appearance:textfield}input::-webkit-inner-spin-button{display:none}
input[type=checkbox]{flex:none;width:18px;height:18px;accent-color:var(--green)}
select{cursor:pointer}select,::picker(select){appearance:base-select}
select{display:flex;align-items:center;justify-content:space-between}select::picker-icon{color:var(--dim);font-size:11px;transition:rotate .12s}select:open::picker-icon{rotate:180deg}
::picker(select){margin-top:6px;padding:5px;background:#1c211e;border:1px solid #3a443e;border-radius:10px;box-shadow:0 12px 28px rgb(0 0 0/.5)}
option{display:flex;align-items:center;justify-content:space-between;padding:8px 10px;border-radius:6px;min-height:0}option:hover,option:focus{background:#2a312d;outline:0}option:checked{color:var(--green);font-weight:600}option::checkmark{order:1;color:var(--green)}
@media(prefers-reduced-motion:reduce){*{transition:none!important}}
textarea{resize:vertical}.insert{display:flex;gap:8px;align-items:end;margin-bottom:14px}.insert label{flex:1;min-width:0;margin:0}.insert button{height:42px}
details{margin-bottom:14px}summary{cursor:pointer;font-weight:600;margin-bottom:10px}.check{display:flex;gap:10px;align-items:center;font-weight:400}.check input{width:auto;margin:0}
.row{display:grid;grid-template-columns:1fr 1fr;gap:12px}
#log{list-style:none;margin:0;padding:0;max-height:300px;overflow:auto;font-size:13px}#log li{display:grid;grid-template-columns:auto 1fr;gap:10px;padding:7px 0;border-top:1px solid var(--line);overflow-wrap:anywhere}#log li:first-child{border:0}#log time{color:var(--dim)}#log:empty::after{content:"Nothing sent yet.";color:var(--dim)}
footer{display:flex;justify-content:flex-end;gap:8px;max-width:1160px;margin:auto;padding:0 24px 24px}
.welcome{max-width:420px;margin:12vh auto;text-align:center}.welcome p{margin:0 0 20px;color:var(--dim)}
@media(max-width:760px){main{grid-template-columns:1fr}}</style>
<header id="bar"><div class="status"><div id="who" role="status">Loading…</div><div id="upNext" hidden></div></div>
<div class="actions" id="actions" hidden><button class="go" id="start" form="form">Start</button><button type="button" id="stop">Stop</button><button type="button" id="hide" hidden>Minimize to background</button></div></header>
<div id="error" role="alert"></div>
<div class="welcome" id="welcome" hidden><h2>Connect your Kick account</h2><p>Messages are sent from your account.</p><a class="btn go" href="/login">Log in with Kick</a></div>
<form id="insert"></form><form id="add"></form><form id="form" hidden><main>
<section><h2>Messages</h2>
<label>Repeat these, one per line<textarea id="messages" rows="9">What do you think of {game} so far?
Live for {uptime} now, who was here from the start?
Welcome to {channel}'s chat!</textarea></label>
<div class="insert"><label>Insert a message<input id="nextText" form="insert" autocomplete="off" required></label><button id="insertButton" form="insert">Send next</button></div>
<label>Send once at the start (optional)<textarea id="once" rows="2"></textarea></label>
<p class="hint">You can use {channel} {title} {game} {viewers} {uptime} {time}.${TAG ? ` Every message starts with ${TAG}.` : ""}</p></section>
<div class="side"><section><h2>Channel</h2>
<div class="insert"><label>Send to<select id="channel"></select></label><button type="button" id="remove" hidden>Remove</button></div>
<details><summary>Add a channel</summary><label>Channel name or kick.com link<input id="newChannel" form="add" autocomplete="off" required></label>
<label class="check"><input id="agreed" type="checkbox" form="add" required>The streamer agreed to automated messages</label><button form="add">Add channel</button></details>
<p class="hint">In other people's channels, messages end with ${AUTO_LABEL}, and waits under ${FAST_BELOW}s stop after ${FAST_MAX} messages.</p></section>
<section><h2>Timing</h2>
<div class="row"><label>Shortest wait (s)<input id="min" type="number" min="${MIN_SECONDS}" value="60"></label><label>Longest wait (s)<input id="max" type="number" min="${MIN_SECONDS}" value="120"></label></div>
<div class="row"><label>Order<select id="order"><option value="loop">In order</option><option value="random">Random</option></select></label><label>Stop after<input id="limit" type="number" min="1" placeholder="No limit"></label></div>
<p class="hint">Your messages and settings are saved on this PC.</p></section>
<section><h2>Activity</h2><ul id="log"></ul></section></div></main></form>
<footer><button type="button" id="logout" hidden>Log out</button><button type="button" id="quit" hidden>Quit app</button></footer><script>
const $=id=>document.getElementById(id),fields=["messages","once","order","min","max","limit"];let shown="",channels="",added=[];
function picked(){localStorage.setItem("channel",$("channel").value);$("remove").hidden=!added.includes($("channel").value)}
for(const k of fields){const v=localStorage.getItem(k);if(v!==null)$(k).value=v;$(k).addEventListener("input",()=>localStorage.setItem(k,$(k).value))}
async function post(path,body={}){try{const r=await fetch(path,{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(body)});const j=await r.json();$("error").textContent=j.error||"";show(j.state);return j}catch{$("error").textContent="The server is not running. Quit the app and open it again.";return{error:true}}}
function show(s){if(!s)return;const r=s.run;$("welcome").hidden=!!s.user;$("form").hidden=$("actions").hidden=$("logout").hidden=!s.user;$("bar").className=r?"on":"";
$("who").textContent=!s.user?"Not logged in":r?"Running in "+r.channel+"'s chat: "+r.sent+(r.limit?" of "+r.limit:"")+" sent, next in "+s.next+"s":"Stopped. Ready to chat as "+s.user;
$("upNext").hidden=$("insertButton").disabled=!r;$("upNext").textContent=r?"Next: "+r.upNext:"";$("nextText").placeholder=r?"Goes out next, one time only":"Press Start first";
$("start").textContent=r?"Apply changes":"Start";$("stop").disabled=!r;
added=s.added;if(s.channels.join()!==channels){channels=s.channels.join();const was=localStorage.getItem("channel");$("channel").replaceChildren(...s.channels.map(c=>new Option(c,c)));if(s.channels.includes(was))$("channel").value=was;$("remove").hidden=!added.includes($("channel").value)}
const now=JSON.stringify(s.log);if(now!==shown){shown=now;$("log").replaceChildren(...s.log.map(l=>{const li=document.createElement("li"),t=document.createElement("time"),d=document.createElement("span");t.textContent=l.time;d.textContent=l.text;li.append(t,d);return li}))}}
$("form").onsubmit=e=>{e.preventDefault();post("/start",Object.fromEntries(["channel",...fields].map(k=>[k,$(k).value])))};
$("channel").onchange=picked;$("remove").onclick=()=>post("/channels/remove",{channel:$("channel").value});
$("add").onsubmit=async e=>{e.preventDefault();const j=await post("/channels/add",{channel:$("newChannel").value,agreed:$("agreed").checked});if(j.channel){$("add").reset();$("channel").value=j.channel;picked()}};
$("insert").onsubmit=async e=>{e.preventDefault();const j=await post("/next",{text:$("nextText").value});if(!j.error)$("insert").reset()};
$("stop").onclick=()=>post("/stop");$("logout").onclick=()=>post("/logout");
if(window.chrome?.webview)for(const k of["hide","quit"]){$(k).hidden=false;$(k).onclick=()=>window.chrome.webview.postMessage(k)}
async function poll(){try{show(await(await fetch("/state")).json())}catch{$("bar").className="";$("who").textContent="The server is not running"}setTimeout(poll,1000)}poll()</script></html>`;

const state = () => ({
  user: tokens && me ? me.name : null,
  channels: allowedChannels(),
  added,
  run: run && { channel: run.channel, sent: run.sent, limit: run.limit === Infinity ? null : run.limit, upNext: run.once.length ? `${run.once[0]} (once)` : run.loop ? run.messages[run.next] : "a random line" },
  next: Math.max(0, Math.ceil((nextAt - Date.now()) / 1000)),
  log,
});

async function readJson(req: http.IncomingMessage) {
  let raw = "";
  for await (const chunk of req) {
    raw += chunk;
    if (raw.length > 100_000) throw new KickError(413, "Too much text.");
  }
  return JSON.parse(raw || "{}");
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url ?? "/", BASE);
  const json = (code: number, body: unknown) => {
    res.writeHead(code, { "Content-Type": "application/json" }).end(JSON.stringify(body));
  };
  const redirect = (to: string) => res.writeHead(302, { Location: to }).end();
  if (req.headers.host !== `localhost:${PORT}`) return json(403, { error: `Open ${BASE}` });
  if (req.method === "POST" && req.headers.origin !== BASE) return json(403, { error: "Blocked." });
  try {
    switch (`${req.method} ${url.pathname}`) {
      case "GET /":
        return res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" }).end(PAGE);
      case "GET /state":
        return json(200, state());
      case "GET /login": {
        login = { state: randomBytes(16).toString("hex"), verifier: randomBytes(32).toString("base64url") };
        const query = new URLSearchParams({
          response_type: "code",
          client_id: env.KICK_CLIENT_ID!,
          redirect_uri: REDIRECT,
          scope: "user:read channel:read chat:write",
          code_challenge: createHash("sha256").update(login.verifier).digest("base64url"),
          code_challenge_method: "S256",
          state: login.state,
        });
        return redirect(`${AUTH}/oauth/authorize?${query}`);
      }
      case "GET /callback": {
        const code = url.searchParams.get("code");
        if (!login || !code || url.searchParams.get("state") !== login.state) {
          note("Login was cancelled or expired. Try again.");
          return redirect("/");
        }
        const { verifier } = login;
        login = null;
        stop("logged in again");
        try {
          await requestToken({ grant_type: "authorization_code", code, redirect_uri: REDIRECT, code_verifier: verifier });
          await loadMe();
          note(`Logged in as ${me!.name}.`);
        } catch (e) {
          note((e as Error).message);
        }
        return redirect("/");
      }
      case "POST /start":
        await start(await readJson(req));
        return json(200, { state: state() });
      case "POST /channels/add": {
        const channel = await addChannel(await readJson(req));
        return json(200, { channel, state: state() });
      }
      case "POST /channels/remove":
        removeChannel(await readJson(req));
        return json(200, { state: state() });
      case "POST /next": {
        const text = String((await readJson(req)).text ?? "").trim();
        if (!run) throw new KickError(400, "Press Start first.");
        if (!text) throw new KickError(400, "Write a message to send next.");
        run.once.push(text);
        return json(200, { state: state() });
      }
      case "POST /stop":
        stop("you pressed Stop");
        return json(200, { state: state() });
      case "POST /quit":
        stop("the app was closed");
        res.once("finish", () => process.exit(0));
        return json(200, {});
      case "POST /logout":
        stop("logged out");
        tokens = null;
        me = null;
        rmSync(TOKEN_FILE, { force: true });
        return json(200, { state: state() });
      default:
        return json(404, { error: "Not found" });
    }
  } catch (e) {
    return json(400, { error: (e as Error).message, state: state() });
  }
});

if (tokens) await loadMe().catch((e) => note(`Please log in again. ${e.message}`));
server.listen(PORT, "localhost", () => console.log(`Open ${BASE}`));
