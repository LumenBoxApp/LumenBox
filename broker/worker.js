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

const VERSION = 1;
const RULE_PREFIX = 'LumenBox group ';

const MAX_GROUPS = 400;          // Gateway allows 500 network rules per account
const MAX_MEMBERS = 24;          // IPs per group (the user, their other users and their friends)
const EMPTY_DAYS = 7;            // a group with no devices is deleted after 7 days
const PLACEHOLDER = '192.0.2.1'; // TEST-NET: the traffic of an empty group needs some IP
const MAX_BANNED = 60;            // removed invitations remembered per group (so their program can't get back in)
const MAX_OTHER_FIXES = 10;       // other groups cleaned up on each join (the free plan allows 50 subrequests)
const TAG_RE = /^(vm|inv):[a-z0-9_-]{1,32}$/;   // who each IP of the group is (the rule description keeps m: {ip: tag})
export default {
  async fetch(request, env) {
    try {
      const url = new URL(request.url);
      if (request.method === 'GET' && url.pathname === '/v1/info')
        return json({ ok: true, version: VERSION, org: env.ORG });
      if (request.method !== 'POST') return fail(404, 'Not found.');
      const body = await readBody(request);
      switch (url.pathname) {
        case '/v1/group': return await createGroup(request, env);
        case '/v1/join': return await join(env, body);
        case '/v1/leave': return await leave(env, body);
        case '/v1/members': return await members(env, body);
        default: return fail(404, 'Not found.');
      }
    } catch (e) {
      if (e instanceof HttpError) return fail(e.status, e.message);
      console.log('error', e && e.stack || e);
      return fail(500, 'Internal broker error.');
    }
  },
};

// ---------- operaciones ----------

async function createGroup(request, env) {
  if (env.RL) {
    const ip = request.headers.get('CF-Connecting-IP') || 'x';
    const { success } = await env.RL.limit({ key: ip });
    if (!success) throw new HttpError(429, 'Too many requests. Try again in a minute.');
  }
  const rules = await groupRules(env);
  await pruneEmpty(env, rules);
  if (rules.filter(r => !r._deleted).length >= MAX_GROUPS) throw new HttpError(503, 'The broker is full.');

  const groupId = randomHex(8);
  const secret = randomHex(24);
  const meta = { v: VERSION, h: await sha256(secret), c: new Date().toISOString() };
  const precedence = 10000 + (crypto.getRandomValues(new Uint32Array(1))[0] % 800000);   // above "isolate" (900000)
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
  const { rule, meta: gmeta } = await openGroup(env, b);
  if (tag && (gmeta.b || []).includes(tag)) throw new HttpError(410, 'The owner of this PC has removed your access.');

  // The IP must belong to that device (active registration in the organization).
  const regs = await cf(env, 'GET', `/devices/registrations?device.id=${encodeURIComponent(deviceId)}&per_page=50`);
  const mine = (regs || []).some(r => r.virtual_ipv4 === ip && !r.revoked_at && !r.deleted_at);
  if (!mine) throw new HttpError(403, 'That WARP IP does not belong to this device (or it is not registered yet). Try again in a few seconds.');

  // An IP can be in several groups (a friend who plays with two owners): isolation still holds, because each rule
  // requires source and destination inside the same group. What does get cleaned up are the IPs of registrations no longer active,
  // so an IP reassigned to another device doesn't inherit other people's groups.
  const active = await activeIps(env);
  active.add(ip);
  let others = 0;
  // Own group first; then at most MAX_OTHER_FIXES other groups (Worker subrequest limit).
  const all = await groupRules(env);
  all.sort((a, b) => (a.id === rule.id ? -1 : b.id === rule.id ? 1 : 0));
  for (const r of all) {
    if (!r._meta) continue;
    const own = r.id === rule.id;
    const cur = parseIps(r.traffic);
    let next = cur.filter(x => active.has(x));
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

// ---------- groups (Gateway rules) ----------

async function openGroup(env, b) {
  const groupId = str(b.groupId, 16, /^[0-9a-f]{16}$/, 'groupId');
  const secret = str(b.groupSecret, 48, /^[0-9a-f]{48}$/, 'groupSecret');
  const rule = (await groupRules(env)).find(r => r._gid === groupId);
  if (!rule || !rule._meta) throw new HttpError(404, 'That group no longer exists on the broker.');
  if (!timingSafeEqual(await sha256(secret), rule._meta.h)) throw new HttpError(403, 'Wrong group secret.');
  return { rule, meta: rule._meta, ips: parseIps(rule.traffic) };
}

async function groupRules(env) {
  const all = await cf(env, 'GET', '/gateway/rules');
  return (all || []).filter(r => typeof r.name === 'string' && r.name.startsWith(RULE_PREFIX)).map(r => {
    r._gid = r.name.slice(RULE_PREFIX.length);
    try { r._meta = JSON.parse(r.description || ''); } catch { r._meta = null; }
    return r;
  });
}

// WARP IPs of every active registration in the organization.
async function activeIps(env) {
  const set = new Set();
  let cursor = '';
  for (let page = 0; page < 200; page++) {   // the API gives at most 100 per page
    const res = await cfRaw(env, 'GET', `/devices/registrations?per_page=100${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`);
    for (const r of res.result || []) if (r.virtual_ipv4 && !r.revoked_at && !r.deleted_at) set.add(r.virtual_ipv4);
    cursor = res.result_info && res.result_info.cursor;
    if (!cursor || !(res.result || []).length) break;
  }
  return set;
}

async function pruneEmpty(env, rules) {
  const limit = Date.now() - EMPTY_DAYS * 86400000;
  for (const r of rules) {
    if (!r._meta || parseIps(r.traffic).length) continue;
    const created = Date.parse(r._meta.c || '');
    if (created && created < limit) {
      await cf(env, 'DELETE', `/gateway/rules/${r.id}`);
      r._deleted = true;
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

// ---------- utilidades ----------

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
  if (p[1] < 96 || p[1] > 111 || p[2] > 255 || p[3] > 255) throw new HttpError(400, 'The IP is not a WARP one (100.96.0.0/12).');
  return s;
}

function str(v, max, re, name) {
  if (typeof v !== 'string' || v.length > max || !re.test(v)) throw new HttpError(400, `Invalid value: ${name}.`);
  return v;
}

async function readBody(request) {
  if (request.method !== 'POST') return {};
  const text = await request.text();
  if (text.length > 4096) throw new HttpError(413, 'Request too large.');
  if (!text) return {};
  try { return JSON.parse(text); } catch { throw new HttpError(400, 'Invalid JSON.'); }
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
