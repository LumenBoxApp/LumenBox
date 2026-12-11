// LumenBox: Cloudflare WARP broker.
//
// Lets people "Play with friends" without anyone creating a Cloudflare Zero Trust account: every LumenBox uses the
// organization of whoever deploys this Worker, and each PC with LumenBox is a "group" isolated from the others.
//
// - Isolation is done by Gateway with network (L4) rules:
//     * a "LumenBox: isolate" rule (deployed by Deploy-Broker.ps1) blocks 100.96.0.0/12 -> 100.96.0.0/12;
//       the source WARP IP is read from net.src.internal_src_ip (net.src.ip is the public IP);
//     * each group has a "LumenBox group <id>" rule that allows traffic only between its WARP IPs.
//   The state lives in those same rules (no database): the IPs in the traffic field and the hash of the group
//   secret in the description.
// - To join a group, the device sends its WARP IP and its device id. The Worker checks with the Cloudflare API
//   that the IP belongs to that device (active registrations), so nobody can add someone else's IP.
// - Every device enrolls in WARP with the same "public" service token. Outside a group they reach nothing:
//   the organization only routes 100.96.0.0/12 and the isolate rule blocks it.
//
// Variables (wrangler / Workers API):
//   ACCOUNT_ID, ORG                      text
//   API_TOKEN, ENROLL_ID, ENROLL_SECRET  secrets
//   RL (optional)                        rate limiting binding for POST /v1/group
//   LINKS (optional)                     KV namespace for invitation links (/i/<id>): the invitation for 7 days
//                                        and the friend program (always the same .exe, stored once per version)
//   FRIEND_EXE_SHA256 (optional)         SHA-256 of the friend programs the links may hand out (comma separated)

const VERSION = 1;
const RULE_PREFIX = 'LumenBox group ';

const MAX_GROUPS = 400;          // Gateway allows 500 network rules per account
const MAX_MEMBERS = 24;          // IPs per group (the user, their other users and their friends)
const EMPTY_DAYS = 7;            // a group with no devices is deleted after 7 days
const PLACEHOLDER = '192.0.2.1'; // TEST-NET: the traffic of an empty group needs some IP
const MAX_BANNED = 60;            // removed invitations remembered per group (so their program can't get back in)
const MAX_OTHER_FIXES = 10;       // other groups cleaned up on each join (the free plan allows 50 subrequests)
const MAX_PRUNE = 15;             // max expired empty groups deleted per createGroup (stays within subrequest budget)
const MAX_REG_PAGES = 25;         // max /devices/registrations pages fetched per join (stays within subrequest budget)
const TAG_RE = /^(vm|inv):[a-z0-9_-]{1,32}$/;   // who each IP of the group is (the rule description keeps m: {ip: tag})
export default {
  async fetch(request, env) {
    try {
      const url = new URL(request.url);
      if (request.method === 'GET' && url.pathname === '/v1/info')
        return json({ ok: true, version: VERSION, org: env.ORG, links: !!env.LINKS });
      // Invitation links: the page the friend opens, and the .zip it downloads.
      const page = url.pathname.match(/^\/i\/([0-9a-f]{32})(\/download)?$/);
      if (request.method === 'GET' && page) return await (page[2] ? linkZip(env, page[1]) : linkPage(request, env, page[1]));
      if (request.method === 'PUT' && url.pathname === '/v1/exe') return await uploadExe(request, env);
      if (request.method !== 'POST') return fail(404, 'Not found.');
      const body = await readBody(request);
      switch (url.pathname) {
        case '/v1/group': return await createGroup(request, env);
        case '/v1/join': return await join(env, body);
        case '/v1/leave': return await leave(env, body);
        case '/v1/members': return await members(env, body);
        case '/v1/link': return await createLink(env, body);
        default: return fail(404, 'Not found.');
      }
    } catch (e) {
      if (e instanceof HttpError) return fail(e.status, e.message);
      console.log('error', e && e.stack || e);
      return fail(500, 'Internal broker error.');
    }
  },
};

// ---------- operations ----------

async function createGroup(request, env) {
  if (env.RL) {
    const ip = request.headers.get('CF-Connecting-IP') || 'x';
    const { success } = await env.RL.limit({ key: ip });
    if (!success) throw new HttpError(429, 'Too many requests. Try again in a minute.');
  }
  const allRules = (await cf(env, 'GET', '/gateway/rules')) || [];
  const rules = parseGroupRules(allRules);
  await pruneEmpty(env, rules);
  if (rules.filter(r => !r._deleted).length >= MAX_GROUPS) throw new HttpError(503, 'The broker is full.');

  const groupId = randomHex(8);
  const secret = randomHex(24);
  const meta = { v: VERSION, h: await sha256(secret), c: new Date().toISOString() };
  const usedPrecedences = new Set(allRules.filter(r => !r._deleted).map(r => r.precedence));
  let precedence = 10000;
  for (let i = 0; i < 50; i++) {
    const candidate = 10000 + (crypto.getRandomValues(new Uint32Array(1))[0] % 800000);   // above "isolate" (900000)
    if (!usedPrecedences.has(candidate)) { precedence = candidate; break; }
  }
  await cf(env, 'POST', '/gateway/rules', ruleBody(groupId, meta, [], precedence));
  return json({
    ok: true, groupId, groupSecret: secret,
    organization: env.ORG, clientId: env.ENROLL_ID, clientSecret: env.ENROLL_SECRET,
  });
}

async function join(env, b) {
  const ip = warpIp(b.ip);
  const deviceId = str(b.deviceId, 64, /^[0-9a-fA-F-]{8,64}$/, 'deviceId');
  const tag = b.tag === undefined ? null : str(b.tag, 40, TAG_RE, 'tag');
  const { rule, meta: gmeta, rules: all } = await openGroup(env, b);
  if (tag && (gmeta.b || []).includes(tag)) throw new HttpError(410, 'The owner of this PC has removed your access.');

  // The IP must belong to that device (active registration in the organization).
  const regs = await cf(env, 'GET', `/devices/registrations?device.id=${encodeURIComponent(deviceId)}&per_page=50`);
  const mine = (regs || []).some(r => r.virtual_ipv4 === ip && !r.revoked_at && !r.deleted_at);
  if (!mine) throw new HttpError(403, 'That WARP IP does not belong to this device (or it is not registered yet). Try again in a few seconds.');

  // An IP can be in several groups (a friend who plays with two owners): isolation still holds, because each rule
  // requires source and destination inside the same group. What does get cleaned up are the IPs of registrations no longer active,
  // so an IP reassigned to another device doesn't inherit other people's groups (only when full pagination completed).
  const { set: active, complete: activeComplete } = await activeIps(env);
  active.add(ip);
  let others = 0;
  // Own group first; then at most MAX_OTHER_FIXES other groups (Worker subrequest limit).
  all.sort((a, b) => (a.id === rule.id ? -1 : b.id === rule.id ? 1 : 0));
  for (const r of all) {
    if (!r._meta) continue;
    const own = r.id === rule.id;
    const cur = parseIps(r.traffic);
    let next = activeComplete ? cur.filter(x => active.has(x)) : [...cur];
    const meta = { ...r._meta, m: { ...(r._meta.m || {}) } };
    if (own) {
      // A tag is a device: if it joins with another IP (WARP reinstalled, new IP), the old one leaves.
      if (tag) next = next.filter(x => x === ip || meta.m[x] !== tag);
      if (!next.includes(ip)) {
        if (next.length >= MAX_MEMBERS) throw new HttpError(409, `The group already has ${MAX_MEMBERS} devices.`);
        next = [...next, ip];
      }
      if (tag) meta.m[ip] = tag; else delete meta.m[ip];
    }
    for (const k of Object.keys(meta.m)) if (!next.includes(k)) delete meta.m[k];
    const body = ruleBody(r._gid, meta, next, r.precedence);
    if (body.traffic === r.traffic && body.description === r.description && body.name === r.name) continue;   // also rewrites rules from an older format
    if (!own && ++others > MAX_OTHER_FIXES) break;
    await cf(env, 'PUT', `/gateway/rules/${r.id}`, body);
  }
  return json({ ok: true });
}

// Removes an IP ({ip}) or all the ones with a tag ({tag}: "inv:<id>" of an invitation, "vm:<name>" of a user).
// With {tag, ban: true}, that tag also can't join again (invitation removed or deleted).
async function leave(env, b) {
  const ip = b.ip === undefined ? null : warpIp(b.ip);
  const tag = b.tag === undefined ? null : str(b.tag, 40, TAG_RE, 'tag');
  if (!ip && !tag) throw new HttpError(400, 'Missing ip or tag.');
  const ban = tag !== null && b.ban === true;
  const { rule, meta, ips } = await openGroup(env, b);
  if (ban) await deleteLink(env, b.groupId, tag);   // its link stops working too
  const m = { ...(meta.m || {}) };
  const out = ips.filter(x => x === ip || (tag && m[x] === tag));
  const banned = meta.b || [];
  const newBan = ban && !banned.includes(tag);
  if (!out.length && !newBan) return json({ ok: true, members: ips.length, removed: [] });
  const next = ips.filter(x => !out.includes(x));
  for (const x of out) delete m[x];
  const nmeta = { ...meta, m };
  if (newBan) nmeta.b = [...banned, tag].slice(-MAX_BANNED);
  await cf(env, 'PUT', `/gateway/rules/${rule.id}`, ruleBody(rule._gid, nmeta, next, rule.precedence));
  return json({ ok: true, members: next.length, removed: out });
}

// IPs of the group and the tag of each one (if it joined with a tag).
async function members(env, b) {
  const { meta, ips } = await openGroup(env, b);
  const m = meta.m || {};
  return json({ ok: true, ips, tags: Object.fromEntries(ips.filter(x => m[x]).map(x => [x, m[x]])) });
}


// ---------- invitation links ----------
//
// The app uploads the invitation (.lumenbox text, a few hundred bytes) and gets https://<broker>/i/<id>. Whoever opens it
// downloads a .zip with "LumenBox Friend.exe" (always the same program: stored once per version, by its SHA-256) and the
// invitation, built on the fly. The link lives until the invitation expires, and is deleted when the owner removes it
// (leave with ban, below).

const LINK_MAX_DAYS = 7;
const EXE_MAX = 4 * 1024 * 1024;

function needLinks(env) {
  if (!env.LINKS) throw new HttpError(501, 'This broker has no invitation links (KV namespace missing).');
}

// Only the published friend programs: otherwise anyone could create a group and use the invitation page to hand out
// any .exe. FRIEND_EXE_SHA256 lists their SHA-256 (comma or space separated); without it, any program is accepted.
function checkExeAllowed(env, hash) {
  const allowed = String(env.FRIEND_EXE_SHA256 || '').toLowerCase().split(/[\s,]+/).filter(Boolean);
  if (allowed.length && !allowed.includes(hash)) throw new HttpError(403, 'This broker only hands out the published LumenBox Friend program.');
}

// PUT /v1/exe, headers X-Group, X-Secret and X-Sha256, body = the .exe. Only groups can upload it.
async function uploadExe(request, env) {
  needLinks(env);
  await openGroup(env, { groupId: request.headers.get('X-Group') || '', groupSecret: request.headers.get('X-Secret') || '' });
  const hash = str(request.headers.get('X-Sha256') || '', 64, /^[0-9a-f]{64}$/, 'sha256');
  checkExeAllowed(env, hash);
  const len = Number(request.headers.get('Content-Length') || 0);
  if (!Number.isFinite(len) || len < 0 || len > EXE_MAX) throw new HttpError(413, 'File too large.');
  const data = new Uint8Array(await request.arrayBuffer());
  if (data.length > EXE_MAX) throw new HttpError(413, 'File too large.');
  if (data.length < 1024) throw new HttpError(400, 'Invalid file.');
  if (data[0] !== 0x4d || data[1] !== 0x5a) throw new HttpError(400, 'It is not a program.');
  const real = await sha256Bytes(data);
  if (real !== hash) throw new HttpError(400, 'The SHA-256 does not match.');
  await env.LINKS.put('exe:' + hash, data, { metadata: { crc: crc32(data), size: data.length } });
  return json({ ok: true });
}

// POST /v1/link {groupId, groupSecret, tag: "inv:<id>", invite, file, friend, machine, owner, expires, exe: sha256}
async function createLink(env, b) {
  needLinks(env);
  await openGroup(env, b);
  const tag = str(b.tag, 40, /^inv:[a-z0-9_-]{1,32}$/, 'tag');
  const invite = str(b.invite, 3000, /^[\s\S]*#LUMENBOX-INVITE-V1#[A-Za-z0-9+/=]+#END#[\s\S]*$/, 'invite');
  const file = str(b.file, 120, /^(?![.\s])[^\\/:*?"<>|\x00-\x1f\x7f]+\.lumenbox$/, 'file');
  const exe = str(b.exe, 64, /^[0-9a-f]{64}$/, 'exe');
  checkExeAllowed(env, exe);
  const text = (v, name) => str(v, 60, /^[^<>\x00-\x1f]{1,60}$/, name);
  const friend = text(b.friend, 'friend'), machine = text(b.machine, 'machine'), owner = text(b.owner, 'owner');
  const expires = Date.parse(b.expires);
  const now = Date.now();
  if (!(expires > now + 60000)) throw new HttpError(400, 'The invitation has already expired.');
  const until = Math.min(expires, now + LINK_MAX_DAYS * 86400000);
  const exeStream = await env.LINKS.get('exe:' + exe, { type: 'stream' });
  if (!exeStream) return json({ ok: false, needExe: true, error: 'Upload the program first.' }, 409);
  try { await exeStream.cancel(); } catch { }
  const id = randomHex(16);
  // Cloudflare KV requires expiration to be at least 60 s in the future.
  const expiration = Math.max(Math.floor(until / 1000), Math.floor(Date.now() / 1000) + 65);
  await env.LINKS.put('link:' + id, JSON.stringify({ invite, file, exe, friend, machine, owner, expires: new Date(until).toISOString() }), { expiration });
  // So "Remove access" can find it: one link per invitation.
  const idx = `tag:${b.groupId}:${tag}`;
  const old = await env.LINKS.get(idx);
  if (old) await env.LINKS.delete('link:' + old);
  await env.LINKS.put(idx, id, { expiration });
  return json({ ok: true, id, expires: new Date(until).toISOString() });
}

async function deleteLink(env, groupId, tag) {
  if (!env.LINKS || !tag.startsWith('inv:')) return;
  const idx = `tag:${groupId}:${tag}`;
  const id = await env.LINKS.get(idx);
  if (id) await env.LINKS.delete('link:' + id);
  await env.LINKS.delete(idx);
}

const PAGE_TEXT = {
  en: { title: '{owner} invites you to play', lead: '{owner} invites you to play on “{machine}” with Moonlight, from your home.', step1: 'Download the invitation (a .zip, Windows).', step2: 'Right-click the .zip → “Extract All”, and open “LumenBox Friend” from the extracted folder. It installs and sets up everything by itself.', button: 'Download', until: 'This link works until {date}.', gone: 'This invitation no longer exists: it expired or {owner} removed it. Ask for a new one.', gone0: 'This invitation no longer exists: it expired or was removed. Ask for a new one.', smart: 'If Windows warns about an unknown program, click “More info” → “Run anyway”.' },
  es: { title: '{owner} te invita a jugar', lead: '{owner} te invita a jugar en «{machine}» con Moonlight, desde tu casa.', step1: 'Descarga la invitación (un .zip, para Windows).', step2: 'Clic derecho en el .zip → «Extraer todo», y abre «LumenBox Friend» desde la carpeta extraída. Instala y configura todo solo.', button: 'Descargar', until: 'Este enlace funciona hasta el {date}.', gone: 'Esta invitación ya no existe: caducó o {owner} la quitó. Pide una nueva.', gone0: 'Esta invitación ya no existe: caducó o la quitaron. Pide una nueva.', smart: 'Si Windows avisa de un programa desconocido, pulsa «Más información» → «Ejecutar de todas formas».' },
  pt: { title: '{owner} convida você para jogar', lead: '{owner} convida você para jogar em “{machine}” com o Moonlight, da sua casa.', step1: 'Baixe o convite (um .zip, para Windows).', step2: 'Clique com o botão direito no .zip → “Extrair tudo” e abra “LumenBox Friend” na pasta extraída. Ele instala e configura tudo sozinho.', button: 'Baixar', until: 'Este link funciona até {date}.', gone: 'Este convite não existe mais: expirou ou {owner} o removeu. Peça um novo.', gone0: 'Este convite não existe mais: expirou ou foi removido. Peça um novo.', smart: 'Se o Windows avisar sobre um programa desconhecido, clique em “Mais informações” → “Executar assim mesmo”.' },
  fr: { title: '{owner} vous invite à jouer', lead: '{owner} vous invite à jouer sur « {machine} » avec Moonlight, depuis chez vous.', step1: 'Téléchargez l’invitation (un .zip, pour Windows).', step2: 'Clic droit sur le .zip → « Extraire tout », puis ouvrez « LumenBox Friend » dans le dossier extrait. Il installe et configure tout seul.', button: 'Télécharger', until: 'Ce lien fonctionne jusqu’au {date}.', gone: 'Cette invitation n’existe plus : elle a expiré ou {owner} l’a retirée. Demandez-en une nouvelle.', gone0: 'Cette invitation n’existe plus : elle a expiré ou a été retirée. Demandez-en une nouvelle.', smart: 'Si Windows signale un programme inconnu, cliquez sur « Informations complémentaires » → « Exécuter quand même ».' },
  de: { title: '{owner} lädt dich zum Spielen ein', lead: '{owner} lädt dich ein, von zu Hause aus mit Moonlight auf „{machine}“ zu spielen.', step1: 'Lade die Einladung herunter (eine .zip, für Windows).', step2: 'Rechtsklick auf die .zip → „Alle extrahieren“ und „LumenBox Friend“ im entpackten Ordner öffnen. Es installiert und richtet alles selbst ein.', button: 'Herunterladen', until: 'Dieser Link funktioniert bis {date}.', gone: 'Diese Einladung gibt es nicht mehr: Sie ist abgelaufen oder {owner} hat sie entfernt. Bitte um eine neue.', gone0: 'Diese Einladung gibt es nicht mehr: Sie ist abgelaufen oder wurde entfernt. Bitte um eine neue.', smart: 'Wenn Windows vor einem unbekannten Programm warnt, klicke auf „Weitere Informationen“ → „Trotzdem ausführen“.' },
  ru: { title: '{owner} приглашает вас поиграть', lead: '{owner} приглашает вас играть на «{machine}» через Moonlight из дома.', step1: 'Скачайте приглашение (.zip, для Windows).', step2: 'Щёлкните .zip правой кнопкой → «Извлечь все» и откройте «LumenBox Friend» из распакованной папки. Он сам всё установит и настроит.', button: 'Скачать', until: 'Ссылка действует до {date}.', gone: 'Этого приглашения больше нет: оно истекло или {owner} его удалил(а). Попросите новое.', gone0: 'Этого приглашения больше нет: оно истекло или было удалено. Попросите новое.', smart: 'Если Windows предупредит о неизвестной программе, нажмите «Подробнее» → «Выполнить в любом случае».' },
  zh: { title: '{owner} 邀请你一起玩', lead: '{owner} 邀请你在家里用 Moonlight 玩“{machine}”。', step1: '下载邀请（Windows 用的 .zip）。', step2: '右键单击 .zip → “全部解压缩”，然后在解压出的文件夹中打开“LumenBox Friend”。它会自动安装并设置好一切。', button: '下载', until: '此链接有效期至 {date}。', gone: '此邀请已不存在：已过期或已被 {owner} 删除。请向对方要一个新的。', gone0: '此邀请已不存在：已过期或已被删除。请向对方要一个新的。', smart: '如果 Windows 提示未知程序，请点击“更多信息”→“仍要运行”。' },
};

function pickLang(request) {
  for (const part of (request.headers.get('Accept-Language') || '').split(',')) {
    const c = part.split(';')[0].trim().slice(0, 2).toLowerCase();
    if (PAGE_TEXT[c]) return c;
  }
  return 'en';
}

const esc = s => String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fill = (t, v) => t.replace(/\{(\w+)\}/g, (_, k) => esc(v[k] ?? ''));

async function linkPage(request, env, id) {
  const lang = pickLang(request);
  const T = PAGE_TEXT[lang];
  const rec = env.LINKS ? await env.LINKS.get('link:' + id, { type: 'json' }) : null;
  const head = `<!DOCTYPE html><html lang="${lang}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="robots" content="noindex"><title>LumenBox</title><style>
body{margin:0;background:#070912;color:#EAF0FF;font:16px/1.5 "Segoe UI",system-ui,sans-serif;display:flex;min-height:100vh;align-items:center;justify-content:center}
main{max-width:520px;margin:24px;padding:28px;border-radius:18px;background:#0E1220;border:1px solid #222A44}
h1{font-size:22px;margin:0 0 8px}.logo{width:36px;height:36px;border-radius:10px;background:linear-gradient(135deg,#1EE8FF,#9B4DFF);margin-bottom:14px}
p{color:#8A93B2;margin:8px 0}ol{padding-left:20px;margin:14px 0}li{margin:6px 0}
a.btn{display:inline-block;margin:12px 0;padding:12px 22px;border-radius:12px;background:linear-gradient(90deg,#1EE8FF,#9B4DFF);color:#fff;font-weight:600;text-decoration:none}
small{color:#5A6384}</style></head><body><main><div class="logo"></div>`;
  if (!rec || (rec.expires && Date.parse(rec.expires) <= Date.now())) return new Response(head + `<h1>LumenBox</h1><p>${esc(T.gone0)}</p></main></body></html>`, { status: 404, headers: htmlHeaders() });
  const date = new Date(rec.expires).toLocaleString(lang === 'zh' ? 'zh-CN' : lang, { dateStyle: 'long', timeStyle: 'short', timeZone: 'UTC' }) + ' UTC';
  const v = { owner: rec.owner, machine: rec.machine, date };
  return new Response(head + `<h1>${fill(T.title, v)}</h1><p>${fill(T.lead, v)}</p><ol><li>${esc(T.step1)}</li><li>${esc(T.step2)}</li></ol>` +
    `<a class="btn" href="/i/${id}/download">${esc(T.button)}</a><p><small>${esc(T.smart)}</small></p><p><small>${fill(T.until, v)}</small></p></main></body></html>`,
    { headers: htmlHeaders() });
}

function htmlHeaders() {
  return { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store', 'X-Frame-Options': 'DENY', 'X-Content-Type-Options': 'nosniff', 'Referrer-Policy': 'no-referrer',
           'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'" };
}

async function linkZip(env, id) {
  needLinks(env);
  const rec = await env.LINKS.get('link:' + id, { type: 'json' });
  if (!rec || (rec.expires && Date.parse(rec.expires) <= Date.now())) return new Response('This invitation no longer exists.', { status: 404 });
  checkExeAllowed(env, rec.exe);
  const { value: exe, metadata } = await env.LINKS.getWithMetadata('exe:' + rec.exe, { type: 'arrayBuffer' });
  if (!exe) return new Response('The program is missing on the broker.', { status: 500 });
  const inv = new TextEncoder().encode(rec.invite);
  const zip = storedZip([
    { name: 'LumenBox Friend.exe', data: new Uint8Array(exe), crc: metadata && metadata.crc },
    { name: rec.file, data: inv },
  ]);
  const name = `LumenBox - ${rec.machine}.zip`.replace(/[^\w .()-]/g, '_');
  return new Response(zip, { headers: {
    'Content-Type': 'application/zip', 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff',
    'Content-Disposition': `attachment; filename="${name}"; filename*=UTF-8''${encodeURIComponent(`LumenBox - ${rec.machine}.zip`)}`,
  } });
}

// .zip without compression (method 0: "stored"), names in UTF-8.
function storedZip(files) {
  const enc = new TextEncoder();
  const parts = [], central = [];
  let offset = 0;
  const now = new Date();
  const time = (now.getUTCHours() << 11) | (now.getUTCMinutes() << 5) | (now.getUTCSeconds() >> 1);
  const date = ((now.getUTCFullYear() - 1980) << 9) | ((now.getUTCMonth() + 1) << 5) | now.getUTCDate();
  for (const f of files) {
    const name = enc.encode(f.name);
    const crc = f.crc !== undefined && f.crc !== null ? f.crc : crc32(f.data);
    const local = new DataView(new ArrayBuffer(30));
    local.setUint32(0, 0x04034b50, true); local.setUint16(4, 20, true); local.setUint16(6, 0x0800, true); local.setUint16(8, 0, true);
    local.setUint16(10, time, true); local.setUint16(12, date, true); local.setUint32(14, crc, true);
    local.setUint32(18, f.data.length, true); local.setUint32(22, f.data.length, true); local.setUint16(26, name.length, true); local.setUint16(28, 0, true);
    parts.push(new Uint8Array(local.buffer), name, f.data);
    const c = new DataView(new ArrayBuffer(46));
    c.setUint32(0, 0x02014b50, true); c.setUint16(4, 20, true); c.setUint16(6, 20, true); c.setUint16(8, 0x0800, true); c.setUint16(10, 0, true);
    c.setUint16(12, time, true); c.setUint16(14, date, true); c.setUint32(16, crc, true); c.setUint32(20, f.data.length, true); c.setUint32(24, f.data.length, true);
    c.setUint16(28, name.length, true); c.setUint32(42, offset, true);
    central.push(new Uint8Array(c.buffer), name);
    offset += 30 + name.length + f.data.length;
  }
  const cdSize = central.reduce((n, p) => n + p.length, 0);
  const end = new DataView(new ArrayBuffer(22));
  end.setUint32(0, 0x06054b50, true); end.setUint16(8, files.length, true); end.setUint16(10, files.length, true);
  end.setUint32(12, cdSize, true); end.setUint32(16, offset, true);
  const all = [...parts, ...central, new Uint8Array(end.buffer)];
  const out = new Uint8Array(all.reduce((n, p) => n + p.length, 0));
  let pos = 0;
  for (const p of all) { out.set(p, pos); pos += p.length; }
  return out;
}

let CRC_TABLE = null;
function crc32(data) {
  if (!CRC_TABLE) {
    CRC_TABLE = new Uint32Array(256);
    for (let n = 0; n < 256; n++) { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xEDB88320 ^ (c >>> 1) : c >>> 1; CRC_TABLE[n] = c >>> 0; }
  }
  let crc = 0xFFFFFFFF;
  for (let i = 0; i < data.length; i++) crc = CRC_TABLE[(crc ^ data[i]) & 0xFF] ^ (crc >>> 8);
  return (crc ^ 0xFFFFFFFF) >>> 0;
}

async function sha256Bytes(data) {
  const d = await crypto.subtle.digest('SHA-256', data);
  return [...new Uint8Array(d)].map(x => x.toString(16).padStart(2, '0')).join('');
}

// ---------- groups (Gateway rules) ----------

async function openGroup(env, b) {
  const groupId = str(b.groupId, 16, /^[0-9a-f]{16}$/, 'groupId');
  const secret = str(b.groupSecret, 48, /^[0-9a-f]{48}$/, 'groupSecret');
  const rules = await groupRules(env);
  const rule = rules.find(r => r._gid === groupId);
  if (!rule || !rule._meta) throw new HttpError(404, 'That group no longer exists on the broker.');
  if (!timingSafeEqual(await sha256(secret), rule._meta.h)) throw new HttpError(403, 'Wrong group secret.');
  return { rule, meta: rule._meta, ips: parseIps(rule.traffic), rules };
}

function parseGroupRules(all) {
  return (all || []).filter(r => typeof r.name === 'string' && r.name.startsWith(RULE_PREFIX)).map(r => {
    r._gid = r.name.slice(RULE_PREFIX.length);
    try { r._meta = JSON.parse(r.description || ''); } catch { r._meta = null; }
    return r;
  });
}

async function groupRules(env) {
  return parseGroupRules(await cf(env, 'GET', '/gateway/rules'));
}

// WARP IPs of every active registration in the organization.
// Returns { set, complete }; callers must only evict inactive IPs when complete === true.
async function activeIps(env) {
  const set = new Set();
  let cursor = '';
  let complete = false;
  for (let page = 0; page < MAX_REG_PAGES; page++) {   // the API gives at most 100 per page
    const res = await cfRaw(env, 'GET', `/devices/registrations?per_page=100${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`);
    for (const r of res.result || []) if (r.virtual_ipv4 && !r.revoked_at && !r.deleted_at) set.add(r.virtual_ipv4);
    cursor = res.result_info && res.result_info.cursor;
    if (!cursor || !(res.result || []).length) { complete = true; break; }
  }
  return { set, complete };
}

async function pruneEmpty(env, rules) {
  const limit = Date.now() - EMPTY_DAYS * 86400000;
  let pruned = 0;
  for (const r of rules) {
    if (pruned >= MAX_PRUNE) break;
    if (!r._meta || parseIps(r.traffic).length) continue;
    const created = Date.parse(r._meta.c || '');
    if (created && created < limit) {
      await cf(env, 'DELETE', `/gateway/rules/${r.id}`);
      r._deleted = true;
      pruned++;
    }
  }
}

function ruleBody(groupId, meta, ips, precedence) {
  const set = ips.length ? ips.join(' ') : PLACEHOLDER;
  return {
    name: RULE_PREFIX + groupId,
    description: JSON.stringify(meta),
    action: 'allow',
    enabled: true,
    filters: ['l4'],
    precedence,
    // Careful: in Gateway, net.src.ip is the home's public IP; the source's WARP IP (100.96.x.x) is internal_src_ip.
    traffic: `net.src.internal_src_ip in {${set}} and net.dst.ip in {${set}}`,
  };
}

function parseIps(traffic) {
  const m = /net\.src\.(?:internal_src_ip|ip) in \{([^}]*)\}/.exec(traffic || '');
  return m ? m[1].split(/\s+/).filter(x => x && x !== PLACEHOLDER) : [];
}

// ---------- utilities ----------

async function cf(env, method, path, body) {
  return (await cfRaw(env, method, path, body)).result;
}

async function cfRaw(env, method, path, body) {
  const res = await fetch(`https://api.cloudflare.com/client/v4/accounts/${env.ACCOUNT_ID}${path}`, {
    method,
    headers: { Authorization: `Bearer ${env.API_TOKEN}`, 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  });
  let data = null;
  try { data = await res.json(); } catch { }
  if (!res.ok || !data || data.success === false) {
    const msg = data && data.errors && data.errors.map(e => e.message).join('; ');
    console.log('cloudflare', method, path, res.status, msg);
    throw new HttpError(502, 'The Cloudflare API answered with an error' + (msg ? `: ${msg}` : '.'));
  }
  return data;
}

function warpIp(v) {
  const s = str(v, 15, /^100\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/, 'ip');
  const p = s.split('.').map(Number);
  if (s !== p.join('.') || p[1] < 96 || p[1] > 111 || p[2] > 255 || p[3] > 255) throw new HttpError(400, 'The IP is not a WARP one (100.96.0.0/12).');
  return s;
}

function str(v, max, re, name) {
  if (typeof v !== 'string' || v.length > max || !re.test(v)) throw new HttpError(400, `Invalid value: ${name}.`);
  return v;
}

async function readBody(request) {
  if (request.method !== 'POST') return {};
  const text = await request.text();
  if (text.length > 8192) throw new HttpError(413, 'Request too large.');
  if (!text) return {};
  let parsed;
  try { parsed = JSON.parse(text); } catch { throw new HttpError(400, 'Invalid JSON.'); }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new HttpError(400, 'Invalid JSON.');
  return parsed;
}

function randomHex(bytes) {
  const a = new Uint8Array(bytes);
  crypto.getRandomValues(a);
  return [...a].map(x => x.toString(16).padStart(2, '0')).join('');
}

async function sha256(s) {
  const d = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(s));
  return [...new Uint8Array(d)].map(x => x.toString(16).padStart(2, '0')).join('');
}

function timingSafeEqual(a, b) {
  if (typeof a !== 'string' || typeof b !== 'string' || a.length !== b.length) return false;
  let r = 0;
  for (let i = 0; i < a.length; i++) r |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return r === 0;
}

class HttpError extends Error { constructor(status, message) { super(message); this.status = status; } }
const json = (o, status = 200) => new Response(JSON.stringify(o), { status, headers: { 'Content-Type': 'application/json; charset=utf-8' } });
const fail = (status, error) => json({ ok: false, error }, status);
