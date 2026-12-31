'use strict';
// A stand-in for an app's own-order helper: the small program that orders one app's own parts before they ask the hub
// (docs/CLIENTS.md, "An app's own-order helper"). It keeps the books by rule, the way a real helper does; helper-contract.js is the
// list of cases both must pass. It writes no file, has no timer, loads nothing of this folder and names nobody: apps,
// kinds and systems come from its options. Tests start it with stand-ins.js, which gives it the made-up lists:
//
//   const { fake, helper } = await useStandIns(t);      // both stand-ins, both addresses set, stopped after the test
//   await client.claim({ machine: 'pc', by: 'suite', what: 'a job', level: 'alpha-night' });    // by the rules
//   helper.bodies('/precheck')[0].quietOk               // what it was sent; helper.seen: every request {method, path, body, key}
//   helper.precheckNext({ refuse: 'waiting first: chat (-)', first: { by: 'chat', level: 100 } });    // the next ask is refused
//   helper.advise(fake.grants()[0].id, { stop: 'at-next-save', why: 'wanted by chat (-)' });          // the holder's advice
//
// By rule: every 400, 403, 404 and 409; who holds (the app's own turns that were noted, and tickets of 15 s); reservations,
// stops, wants, waiters; the quiet kinds (nobody is ever away long enough: only quietOk passes); the hub not
// answering. Scripted only: advice, "waiting first", any other refusal. It never does these by itself: tell a holder to
// stop, let a higher number among those waiting go first, end a want or a waiter by the clock,
// write a hand-over note (machines.<key>.want stays null). It asks for the hub's state at each request (a real one looks
// every 2 s), so nothing has to be polled; a turn noted as done is hidden for 2 s, as until a real one's next look: after a
// release the hub never heard, it is back. While the hub is silent a real one also keeps a holder whose noted end is past.
//
// Options: machines (the systems it knows), levels ({kind: number}), app (whose helper it is; none: no turn counts), quiet
//   ({kind: minutes}), hubState (() -> the hub's /state body, null while the hub does not answer), hubUrl
//   (shown in /state), port, now (its clock).
// Gives: url, port, close(), seen, bodies(path), state() (the /state body now), and
//   precheckNext(answers, {by, repeat})  the next well-formed asks (of that by) get these, in order; repeat: the last one
//       stays. {refuse: '<reason>', ...} is completed as a real refusal: holder null unless given, a waiter and its waiterId
//       unless the ask said queue: false. {status, body} goes out as it is. null: this one by the rules. A new call for the
//       same by (or for anyone) takes the place of the old one, [] ends it.
//   advise(id, {stop, why})   what /state.advice says of a turn (the hub's id): stop 'now' or 'at-next-save'; null takes it away
//   patchState(patch)         laid over each /state: a top key replaces, machines.<key> is merged in; the next patch takes its place, null ends it
//   reset()                   forgets all but the options
// The same over HTTP, for the Python and PowerShell suites (neither recorded nor refused; the answer is {ok: true}):
//   GET /_test/seen                             POST /_test/precheck {answers, by, repeat}   POST /_test/advice {id, stop, why}
//   POST /_test/state {patch}                   POST /_test/reset
const http = require('node:http');
const crypto = require('node:crypto');

const TICKET_MS = 15e3, LOOK_MS = 2000, HOLDER_SEC = 600;
const iso = ms => new Date(ms).toISOString();
const has = (o, k) => Object.prototype.hasOwnProperty.call(o, k);
const same = (a, b) => String(a).toLowerCase() === String(b).toLowerCase();
const text = (v, max) => typeof v === 'string' && v.trim() !== '' && v.length <= max;
const newId = () => crypto.randomBytes(8).toString('hex');
/** An answer that is thrown: it ends the request wherever it is found out. */
class Answer extends Error { constructor(status, body) { super(JSON.stringify(body)); Object.assign(this, { status, body }); } }
const bad = error => { throw new Answer(400, { error }); };
const objectOnly = b => { if (!b || typeof b !== 'object') bad('body must be a JSON object'); };
const recordOnly = b => { objectOnly(b); if (Array.isArray(b)) bad('body must be a JSON object'); };

function startFakeHelper(opts = {}) {
    const { machines = [], levels = {}, app = null, quiet = {}, hubState = () => null, hubUrl = null, port = 0, now = Date.now } = opts;
    const startedAt = iso(now());
    const seen = [];
    let notes, tickets, wants, waiters, over, advice, scripts, patch, hub;
    function reset() {
        notes = new Map();      // the hub's id -> what was noted for that turn
        tickets = new Map();    // ticket -> {id, machine, by, what, level, untilMs, linked}
        wants = [];             // {id, machine, by, what, level, since, last}: POST /want
        waiters = [];           // the same and ready: refused asks
        over = new Map();       // turns said done or replaced -> until when they are hidden though the hub still lists them
        advice = {}; scripts = new Map(); patch = null;
        hub = { up: false, at: null, machines: {}, apps: [] };   // the hub as last seen; up: it answered this time
        seen.length = 0;
    }
    reset();

    // ---- what the hub says ----
    function look() {
        const s = hubState();
        hub = s && s.machines ? { up: true, at: now(), machines: s.machines, apps: s.apps || [] } : { ...hub, up: false };
        for (const [id, x] of tickets) if (x.linked && hub.up) tickets.delete(id);   // the turn itself is seen from here on
    }
    const turns = m => ((hub.machines[m] || {}).grants || []).filter(g => !(over.get(g.id) > now()));
    const kindsOf = name => ((hub.apps.find(a => same(a.name, name)) || {}).kinds || []).map(k => k.kind);
    const firstKind = name => kindsOf(name)[0] ?? name.toLowerCase();
    const levelName = level => Object.keys(levels).find(k => levels[k] === level);

    /** The hub's first turn on m that is not being stopped, with what was noted for it on top; null when its noted end is past. */
    function holderOf(m) {
        const g = turns(m).find(x => !x.stopping);
        if (!g) return null;
        const detail = String(g.detail || ''), said = /^([a-z][a-z-]*): /.exec(detail), n = notes.get(g.id) || {};
        const kind = said && has(levels, said[1]) ? said[1] : null, rest = kind ? detail.slice(said[0].length) : detail;
        const own = kindsOf(g.app).map(k => levels[k]).filter(Number.isFinite);
        const h = { id: g.id, app: g.app, by: rest || g.app, what: rest, level: kind ? levels[kind] : own.length ? Math.max(...own) : 50, levelName: kind,
            until: iso(n.untilMs ?? now() + HOLDER_SEC * 1000), leaseSec: n.leaseSec ?? HOLDER_SEC, progress: n.progress ?? null, grantedAt: g.since ?? null, host: 'hub' };
        if (n.untilMs < now()) return null;
        if (!n.by) return h;
        const level = n.level ?? h.level;
        return { ...h, by: n.by, what: n.what ?? h.what, level, levelName: levelName(level) };
    }
    function pinOf(m) {
        const r = hub.up && (hub.machines[m] || {}).reservation;
        if (!r) return null;
        return { machine: m, app: firstKind(r.app), kinds: kindsOf(r.app), hubApp: r.app, by: r.byUser ? 'you' : r.app, at: iso(hub.at), until: r.until,
            text: `reserved for ${r.app} until ${new Date(r.until).toTimeString().slice(0, 5)}`, stopping: [] };
    }
    /** {reason, pin} when m is reserved for another app and this kind is none of that app's; else null. */
    function pinned(m, kind) {
        const pin = pinOf(m);
        return !pin || (app && same(pin.hubApp, app)) || kind === pin.app || pin.kinds.includes(kind) ? null : { reason: `pinned to ${pin.app} by ${pin.by}`, pin };
    }

    // ---- asks ----
    function parseAsk(b) {
        objectOnly(b);
        if (typeof b.machine !== 'string' || !machines.includes(b.machine)) bad(`unknown machine: ${b.machine}`);
        if (typeof b.by !== 'string' || !b.by.trim()) bad('by is required');
        if (typeof b.level !== 'string' || !has(levels, b.level)) bad(`unknown level: ${b.level}`);
        return { machine: b.machine, by: b.by, what: b.what === undefined ? undefined : String(b.what), level: levels[b.level] };
    }
    /** One entry per system and by: asking again keeps its id. */
    function enter(list, ask, more) {
        let w = list.find(x => x.machine === ask.machine && x.by === ask.by);
        if (!w) list.push(w = { id: newId(), since: now() });
        return Object.assign(w, ask, more, { last: now() }).id;
    }
    function dropAsks(gone) { wants = wants.filter(w => !gone(w)); waiters = waiters.filter(w => !gone(w)); }

    /** The next scripted answer for this by: his own first, then anyone's. */
    function scripted(by) {
        const s = [scripts.get(by), scripts.get(null)].find(x => x && x.answers.length);
        return !s ? null : s.repeat && s.answers.length === 1 ? s.answers[0] : s.answers.shift();
    }
    function precheck(b) {
        const ask = parseAsk(b);
        if (b.leaseSec !== undefined && !(Number.isFinite(b.leaseSec) && b.leaseSec > 0)) bad('leaseSec must be > 0');
        for (const [id, x] of tickets) if (x.untilMs <= now()) tickets.delete(id);
        const pin = pinned(ask.machine, b.level);
        const noisy = has(quiet, b.level) && b.quietOk !== true ? `user active (0 of ${quiet[b.level]} min quiet)` : null;
        const refuse = (reason, more) => [200, { ok: false, reason, holder: null, ...more,
            ...(b.queue === false ? {} : { waiterId: enter(waiters, ask, { ready: !pin && !noisy }) }) }];

        const s = scripted(ask.by);
        if (s && s.status) return [s.status, s.body];
        if (s) { const { refuse: reason, ...more } = s; return refuse(reason, more); }

        // who holds: the app's own first turn when somebody noted it, and the tickets of the others; the highest number first
        const turn = holderOf(ask.machine);
        const holders = [...(turn && app && same(turn.app, app) && notes.has(turn.id) ? [turn] : []),
            ...[...tickets.values()].filter(t => t.machine === ask.machine && t.by !== ask.by)
                .map(t => ({ id: t.id, machine: t.machine, by: t.by, what: t.what, level: t.level, until: iso(t.untilMs), ticket: true }))]
            .sort((x, y) => y.level - x.level);
        if (pin) return refuse(pin.reason, { holder: holders[0] || null, pin: pin.pin });
        const other = holders.find(h => h.by !== ask.by);
        if (other) return refuse(`held by ${other.by}`, { holder: other });
        if (!holders.length && noisy) return refuse(noisy);
        const id = 'tk' + newId();
        tickets.set(id, { id, ...ask, untilMs: now() + TICKET_MS });
        return [200, { ok: true, ticket: id }];
    }
    function want(b) {
        const ask = parseAsk(b);
        if (b.ttlSec !== undefined && b.ttlSec !== null && !Number.isFinite(b.ttlSec)) bad('ttlSec must be a number of seconds');
        const pin = pinned(ask.machine, b.level);
        if (pin) return [409, { granted: false, ...pin }];
        return [200, { id: enter(wants, ask, { since: now() }), asked: null }];
    }
    function note(b) {
        objectOnly(b);
        if (b.drop === true) { tickets.delete(b.ticket); return [200, { ok: true }]; }
        const isId = v => typeof v === 'string' && /^[\w-]{1,40}$/.test(v);
        if (!isId(b.id)) bad('id is required');
        const forget = id => { notes.delete(id); over.set(id, now() + LOOK_MS); };
        if (b.done === true) { forget(b.id); return [200, { ok: true }]; }
        if (isId(b.replaces) && b.replaces !== b.id) forget(b.replaces);
        const n = notes.get(b.id) || {}, t = tickets.get(b.ticket);
        if (t) {   // the ticket's record goes to the turn; the ticket (at the next look) and that asker's waiting for this system end
            Object.assign(n, { by: t.by, what: t.what, level: t.level });
            t.linked = true;
            dropAsks(w => w.machine === t.machine && w.by === t.by);
        }
        // quietOk and an app's own fields change no answer here: read them in what was recorded
        if (typeof b.by === 'string' && b.by.trim()) n.by = b.by.trim().slice(0, 80);
        for (const k of ['what', 'progress']) if (typeof b[k] === 'string') n[k] = b[k].slice(0, 200);
        if (typeof b.level === 'string' && has(levels, b.level)) n.level = levels[b.level];
        const untilMs = typeof b.until === 'string' ? Date.parse(b.until) : NaN;
        if (Number.isFinite(untilMs) && typeof b.leaseSec === 'number' && b.leaseSec > 0) Object.assign(n, { untilMs, leaseSec: b.leaseSec });
        notes.set(b.id, n);
        return [200, { ok: true }];
    }

    // ---- the rest ----
    /** Who waits for m, highest number first; who both wants and waits shows once, with the words of the higher number. */
    function waitingFor(m) {
        const byAsker = new Map();
        for (const [kind, list] of [['want', wants], ['waiter', waiters]]) for (const w of list.filter(x => x.machine === m)) {
            const e = { by: w.by, what: w.what, level: w.level, ready: kind === 'want' || w.ready, since: iso(w.since), kind, lastAt: iso(w.last) };
            const cur = byAsker.get(w.by);
            byAsker.set(w.by, !cur ? e : { ...(e.level > cur.level ? e : cur), ready: cur.ready || e.ready,
                since: [cur.since, e.since].sort()[0], lastAt: [cur.lastAt, e.lastAt].sort()[1] });
        }
        return [...byAsker.values()].sort((a, b) => b.level - a.level);
    }
    function state() {
        look();
        const all = hub.up ? Object.keys(hub.machines) : [];
        const body = {
            machines: Object.fromEntries(machines.map(m => [m, { holder: hub.up ? holderOf(m) : null, want: null,
                implicit: hub.up ? [] : [{ machine: m, by: 'Control hub not answering', level: 100, unknown: true }], waiting: waitingFor(m), pin: pinOf(m), unclaimed: null }])),
            advice: hub.up ? { ...advice } : {}, pins: all.map(pinOf).filter(Boolean),
            stops: all.flatMap(m => turns(m).filter(g => g.stopping).map(g => ({ id: g.id, machine: m, target: g.id, app: firstKind(g.app), hubApp: g.app,
                by: 'Control hub', at: iso(hub.at), until: null, status: 'stopping', text: `Stopping ${g.app} on ${m}` }))),
            pinApps: Object.entries(levels).map(([kind, level]) => ({ app: kind, name: kind, level })),
            hub2: { ok: hub.up, url: hubUrl, at: hub.at === null ? null : iso(hub.at) },
            startedAt,
        };
        const { machines: per = {}, ...top } = patch || {};
        Object.assign(body, top);
        for (const [m, more] of Object.entries(per)) body.machines[m] = { ...body.machines[m], ...more };
        return JSON.parse(JSON.stringify(body));   // as it reads over HTTP, and nobody's to change
    }

    // ---- the test's side ----
    const scripting = {
        precheckNext(answers, { by = null, repeat = false } = {}) {
            const list = answers === undefined ? [] : [].concat(answers);
            for (const a of list) if (a !== null && !(a && (typeof a.refuse === 'string' || Number.isInteger(a.status)))) throw new TypeError(`precheckNext takes {refuse: '<reason>', ...}, {status, body} or null, not ${JSON.stringify(a)}`);
            scripts.set(by ?? null, { answers: list, repeat: repeat === true });
        },
        advise(id, a) {
            if (typeof id !== 'string' || !(a === null || ['now', 'at-next-save'].includes(a && a.stop))) throw new TypeError(`advise takes a turn's id and {stop: 'now' | 'at-next-save', why} or null, not ${JSON.stringify([id, a])}`);
            if (a) advice[id] = { stop: a.stop, why: a.why ?? null }; else delete advice[id];
        },
        patchState(p) { patch = p ?? null; },
        reset,
    };
    const testRoutes = {
        'GET /_test/seen': () => seen,
        'POST /_test/precheck': b => scripting.precheckNext(b.answers, { by: b.by, repeat: b.repeat }),
        'POST /_test/advice': b => scripting.advise(b.id, b.stop ? b : null),
        'POST /_test/state': b => scripting.patchState(b.patch),
        'POST /_test/reset': () => reset(),
    };
    const routes = { 'GET /health': () => [200, { ok: true }], 'GET /state': () => [200, state()], 'POST /precheck': precheck, 'POST /note': note,
        'POST /want': want };

    /** A page in the browser must not ask: JSON only, this helper's own address as Host, and as Origin if there is one. */
    function gate(method, { host, origin, 'content-type': type }) {
        const mine = [`127.0.0.1:${helper.port}`, `localhost:${helper.port}`];
        const hostOk = mine.includes(String(host || '').toLowerCase());
        const originOk = origin === undefined || mine.some(h => String(origin).toLowerCase() === `http://${h}`);
        const json = String(type || '').split(';')[0].trim().toLowerCase() === 'application/json';
        if (method === 'POST' && !(json && hostOk && originOk)) throw new Answer(403, { error: 'POST needs Content-Type application/json, Host 127.0.0.1 or localhost, and no other page as its Origin' });
        if (!hostOk || (method === 'DELETE' && !originOk)) throw new Answer(403, { error: 'the hub answers only Host 127.0.0.1 or localhost, and a DELETE only with no other page as its Origin' });
    }
    /** One request in one step, nothing awaited in between. -> [status, body]; a body left out: none is sent. */
    function handle(method, path, headers, raw) {
        let body = null, broken = false;
        if (raw) try { body = JSON.parse(raw); } catch { broken = true; }
        const controls = testRoutes[`${method} ${path}`];
        if (controls) return [200, controls(body || {}) ?? { ok: true }];
        seen.push({ method, path, body: broken ? raw : body, key: headers['x-hub-key'] ?? null });
        gate(method, headers);
        if (broken) bad('body is not JSON');
        look();
        const fn = routes[`${method} ${path}`];
        if (fn) return fn(body);
        const gone = method === 'DELETE' && /^\/want\/([\w-]+)$/.exec(path);
        if (!gone) return [404, { error: 'not found' }];
        dropAsks(w => w.id === gone[1]);
        return [204];
    }

    const server = http.createServer((req, res) => {
        const parts = [];
        req.on('data', c => parts.push(c));
        req.on('end', () => {
            let status, body;
            try { [status, body] = handle(req.method, new URL(req.url, 'http://x').pathname, req.headers, Buffer.concat(parts).toString('utf8')); } catch (err) {
                [status, body] = err instanceof Answer ? [err.status, err.body] : [500, { error: err.message }];
            }
            if (body === undefined) { res.writeHead(status); res.end(); return; }
            const out = JSON.stringify(body);
            res.writeHead(status, { 'content-type': 'application/json', 'content-length': Buffer.byteLength(out) });
            res.end(out);
        });
    });
    let closing = null;
    const helper = { ...scripting, seen, state, bodies: path => seen.filter(r => r.path === path).map(r => r.body),
        close: () => closing || (closing = new Promise(done => { server.close(() => done()); server.closeAllConnections(); })) };
    return new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(port, '127.0.0.1', () => {
            helper.port = server.address().port;
            helper.url = `http://127.0.0.1:${helper.port}`;
            resolve(helper);
        });
    });
}

module.exports = { startFakeHelper };
