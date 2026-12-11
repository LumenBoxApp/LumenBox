using System.Net;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>The web panel page: HTML, script and style (without anything from outside, for the CSP).</summary>
static class WebPanelAssets
{
    /// <summary>Texts the script uses (English is the key, like the app's catalogs).</summary>
    private static readonly string[] ScriptTexts =
    [
        "Start", "Shut down", "Restart", "Force shutdown", "On", "Off", "Starting Windows…", "Playing: {0}", "since {0}",
        "Nobody is playing", "Shuts down at {0} if nobody plays", "Force the shutdown of {0}? Whatever isn’t saved inside is lost.",
        "No users yet.", "Connection lost. Retrying…", "In Moonlight: {0}", "Wrong password.", "Sign in again.",
    ];

    public static string Page(Catalog cat)
    {
        string H(string en) => WebUtility.HtmlEncode(cat.T(en));
        var texts = ScriptTexts.ToDictionary(t => t, cat.T);
        // A JSON data block isn't run: the CSP (script-src 'self') allows it. "<" escaped so it can't close the tag.
        var json = JsonSerializer.Serialize(texts).Replace("<", "\\u003c");
        var langs = string.Join("", L.Languages.Select(l =>
            $"<option value=\"{l.Code}\"{(l.Code == cat.Code ? " selected" : "")}>{WebUtility.HtmlEncode(l.Name)}</option>"));
        return $$"""
<!DOCTYPE html>
<html lang="{{cat.Code}}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex">
<title>LumenBox</title>
<link rel="stylesheet" href="/app.css">
</head>
<body>
<header>
  <div class="brand"><span class="logo"></span>LumenBox</div>
  <button id="logout" class="ghost" hidden>{{H("Sign out")}}</button>
</header>
<main>
  <form id="login" hidden>
    <h1>{{H("Web panel")}}</h1>
    <p class="muted">{{H("Type the password you chose in the LumenBox app.")}}</p>
    <input id="password" type="password" autocomplete="current-password" placeholder="{{H("Password")}}" required>
    <button type="submit">{{H("Sign in")}}</button>
    <p id="login-error" class="error"></p>
  </form>
  <p id="status" class="muted"></p>
  <section id="users"></section>
</main>
<footer>
  <select id="lang" aria-label="Language">{{langs}}</select>
</footer>
<script id="texts" type="application/json">{{json}}</script>
<script src="/app.js"></script>
</body>
</html>
""";
    }

    public const string Script = """
'use strict';
const T = JSON.parse(document.getElementById('texts').textContent);
const t = (k, ...a) => (T[k] || k).replace(/\{(\d+)\}/g, (_, i) => a[+i] ?? '');
const $ = id => document.getElementById(id);
let timer = null, thumbs = {}, busy = false;

async function api(path, body) {
  const opt = body === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-LB': '1' }, body: JSON.stringify(body) };
  const r = await fetch(path, opt);
  let data = null;
  try { data = await r.json(); } catch { }
  return { status: r.status, data };
}

function showLogin(msg) {
  clearInterval(timer); timer = null;
  $('login').hidden = false; $('logout').hidden = true; $('users').innerHTML = ''; $('status').textContent = '';
  $('login-error').textContent = msg || '';
  $('password').focus();
}

$('login').addEventListener('submit', async e => {
  e.preventDefault();
  const r = await api('/api/login', { password: $('password').value });
  $('password').value = '';
  if (r.status === 200) { $('login').hidden = true; start(); }
  else $('login-error').textContent = (r.data && r.data.error) || t('Wrong password.');
});

$('logout').addEventListener('click', async () => { await api('/api/logout', {}); showLogin(); });

$('lang').addEventListener('change', () => {
  document.cookie = 'lang=' + $('lang').value + '; Path=/; Max-Age=31536000; SameSite=Strict';
  location.reload();
});

function fmtTime(iso) { return new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }); }
function pct(v) { return v == null ? '–' : Math.round(v) + ' %'; }
function gb(mb) { return mb == null ? '–' : (mb / 1024).toFixed(1) + ' GB'; }

function el(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }

function card(u, hosts) {
  const c = el('article', 'card');
  const on = u.state === 'Running';
  const head = el('div', 'head');
  const dot = el('span', 'dot ' + (u.op ? 'busy' : on ? (u.ready ? 'on' : 'busy') : 'off'));
  head.append(dot, el('h2', null, u.display));
  head.append(el('span', 'state muted', u.op || (on ? (u.ready ? t('On') : t('Starting Windows…')) : t('Off'))));
  c.append(head);

  if (on) {
    if (u.backend !== 'Session') {
      const img = el('img', 'thumb');
      img.alt = '';
      img.src = '/api/thumb?name=' + encodeURIComponent(u.name) + '&t=' + (thumbs[u.name] || 0);
      img.onerror = () => img.classList.add('none');
      c.append(img);
    }
    const s = u.stream;
    if (s) {
      const bits = [s.resolution, s.fps ? s.fps + ' fps' : null, s.app].filter(Boolean).join(' · ');
      const p = el('p', 'playing', t('Playing: {0}', bits));
      if (s.sinceUtc) p.append(el('span', 'muted', ' ' + t('since {0}', fmtTime(s.sinceUtc))));
      c.append(p);
    } else {
      c.append(el('p', 'muted', t('Nobody is playing')));
    }
    if (u.idleStop) c.append(el('p', 'muted small', t('Shuts down at {0} if nobody plays', fmtTime(u.idleStop))));
    const m = el('div', 'meters');
    m.append(el('span', null, 'CPU ' + pct(u.cpu)), el('span', null, 'GPU ' + pct(u.gpu)), el('span', null, 'RAM ' + gb(u.ramMB)));
    c.append(m);
  }
  if (u.port && hosts && hosts.length) c.append(el('p', 'muted small', t('In Moonlight: {0}', hosts[0] + ':' + u.port)));
  if (u.error) c.append(el('p', 'error', u.error));
  else if (u.last && !u.last.ok && !u.op) c.append(el('p', 'error', u.last.message));

  const actions = el('div', 'actions');
  const add = (label, action, cls, confirmText) => {
    const b = el('button', cls, label);
    b.disabled = !!u.op || busy;
    b.addEventListener('click', async () => {
      if (confirmText && !confirm(confirmText)) return;
      busy = true; refresh(false);
      const r = await api('/api/action', { name: u.name, action });
      busy = false;
      if (r.status === 401) return showLogin(t('Sign in again.'));
      if (r.data && !r.data.ok && r.data.message) alert(r.data.message);
      refresh(false);
    });
    actions.append(b);
  };
  if (!on) add(t('Start'), 'start', 'primary');
  else {
    add(t('Shut down'), 'stop', '');
    add(t('Restart'), 'restart', 'ghost');
    add(t('Force shutdown'), 'kill', 'danger', t('Force the shutdown of {0}? Whatever isn’t saved inside is lost.', u.display));
  }
  if (!u.error) c.append(actions);
  return c;
}

let last = null, tick = 0;
async function refresh(newThumbs) {
  let r;
  try { r = await api('/api/state'); } catch { $('status').textContent = t('Connection lost. Retrying…'); return; }
  if (r.status === 401) return showLogin();
  if (r.status !== 200 || !r.data) { $('status').textContent = t('Connection lost. Retrying…'); return; }
  $('status').textContent = '';
  last = r.data;
  if (newThumbs) for (const u of last.users) thumbs[u.name] = Date.now();
  const box = $('users');
  box.replaceChildren(...last.users.map(u => card(u, last.hosts)));
  if (!last.users.length) box.append(el('p', 'muted', t('No users yet.')));
}

function start() {
  $('logout').hidden = false;
  refresh(true);
  clearInterval(timer);
  timer = setInterval(() => { tick++; if (!busy) refresh(tick % 3 === 0); }, 3000);
}

api('/api/state').then(r => { if (r.status === 401) showLogin(); else start(); }).catch(() => showLogin());
""";

    public const string Style = """
:root { color-scheme: dark; --bg: #0B0E17; --card: #141A2A; --line: #232B42; --text: #E8ECF8; --muted: #8A93B2; --cyan: #2EE6F2; --green: #2EF2B8; --amber: #FFB547; --red: #FF5C7A; }
* { box-sizing: border-box; }
body { margin: 0; background: var(--bg); color: var(--text); font: 15px/1.45 "Segoe UI", system-ui, sans-serif; }
header { display: flex; align-items: center; justify-content: space-between; padding: 14px 18px; border-bottom: 1px solid var(--line); }
.brand { font-weight: 700; letter-spacing: .3px; display: flex; align-items: center; gap: 10px; }
.logo { width: 18px; height: 18px; border-radius: 5px; background: linear-gradient(135deg, var(--cyan), #7A5CFF); }
main { max-width: 720px; margin: 0 auto; padding: 16px; }
h1 { font-size: 20px; margin: 8px 0; }
h2 { font-size: 17px; margin: 0; flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
[hidden] { display: none !important; }
form { display: grid; gap: 12px; max-width: 360px; margin: 40px auto; }
input, select { background: #0F1422; color: var(--text); border: 1px solid var(--line); border-radius: 8px; padding: 10px 12px; font: inherit; }
button { background: #1D2540; color: var(--text); border: 1px solid var(--line); border-radius: 8px; padding: 9px 14px; font: inherit; cursor: pointer; }
button:disabled { opacity: .45; cursor: default; }
button.primary, form button { background: var(--cyan); color: #04121A; border-color: var(--cyan); font-weight: 600; }
button.ghost { background: transparent; }
button.danger { background: transparent; color: var(--red); border-color: #4A2333; }
.card { background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 14px; margin-bottom: 14px; display: grid; gap: 8px; }
.head { display: flex; align-items: center; gap: 10px; }
.dot { width: 10px; height: 10px; border-radius: 50%; flex: none; }
.dot.on { background: var(--green); box-shadow: 0 0 8px var(--green); }
.dot.busy { background: var(--amber); }
.dot.off { background: #5A6384; }
.thumb { width: 100%; aspect-ratio: 16 / 9; object-fit: contain; background: #000; border-radius: 8px; }
.thumb.none { display: none; }
.playing { color: var(--cyan); margin: 0; }
.meters { display: flex; gap: 14px; color: var(--muted); font-size: 13px; }
.actions { display: flex; flex-wrap: wrap; gap: 8px; }
p { margin: 0; }
.muted { color: var(--muted); }
.small { font-size: 13px; }
.error { color: var(--red); }
footer { text-align: center; padding: 20px; }
""";
}
