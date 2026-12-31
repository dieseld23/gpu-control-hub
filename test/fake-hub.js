'use strict';
/**
 * An in-memory twin of the hub's HTTP contract (the hub program's src\Hub.Core: HubHttp.cs, HubRules.cs, StateView.cs) for
 * the clients' tests and any other app's. Same JSON shapes (camelCase); the rules that matter to the helpers: strict ranks
 * (opts.ranks; a new app joins the bottom), several grants from one app, a higher rank takes over
 * (the old holder's grants become "stopping"), onlyIfFree, reservations (the reserved app takes over from anyone),
 * check-in answers (unknown id -> askAgain; stopping -> stop), money holds and the limit.
 *
 * startFakeHub({ranks?, apps?, machines?, stopTakes?, limitUsd?, spentUsd?, problem?, requireKey?}) -> Promise<{url, port, close(), stopGrant(id), forget(id),
 *   reserveByUser(app, machine, minutes), setLimit(usd), state(), grants(), asks, checkins, nextWaitSec, requireKey}>
 * requireKey (a text; also POST /_test/require-key {key}): every write must carry it in X-Hub-Key, else 401 (the hub's AppKey).
 * liveWait (true; also POST /_test/live-wait {on, answers, notYetSec}): /ask answers carry liveWait and /wait for a granted
 *   turn answers from waitAnswers [{waitSec, why?, askAgain?, delayMs?, drop?}], then notYetSec (0: start now); waits lists
 *   the /wait calls.
 *
 * Over HTTP, for the Python and PowerShell suites (stand-ins.js prints the port; none of these needs the key; a POST answers
 * {ok: true}). The two above, and:
 *   POST /_test/stop {id}                         the owner stops this turn: its next check-in says stop (GET /_test/grants has the ids)
 *   POST /_test/forget {id}                       the hub does not know this turn any more: its next check-in says askAgain
 *   POST /_test/reserve {app, machine, minutes}   the owner keeps the system for this app (no minutes: 60)
 *   POST /_test/wait {sec}                        the waitSec of the next turn, once
 *   POST /_test/problem {text, limitUsd}          what /api says is wrong with the day limit (null: nothing), and the limit
 *   POST /_test/address {<key>: {address, via}}   what /address answers for this target
 *   POST /_test/apps-down {down}                  true: /apps answers 503
 *   POST /_test/checkin-delay {ms}                every check-in is answered this much later
 *   POST /_test/done-drops {n}                    the next n calls of /done get no answer
 *   GET  /_test/asks, /_test/checkins             what was sent, each body
 *   GET  /_test/keys                              the X-Hub-Key of each write (null: none)
 *   GET  /_test/address-queries, /_test/waits     the query of each /address, {id, at} of each /wait
 *   GET  /_test/grants, /_test/waiters            the turns, and those in line
 *   GET  /_test/apps-gets, /_test/done-tries      {n}: how often /apps was read, /done was called (since the last done-drops)
 */
const http = require('http');
const crypto = require('crypto');
const { lists } = require('./made-up.js');

function startFakeHub(opts = {}) {
    // the caller's own apps, ranks, systems and how long a stop takes on each; what it leaves out is made up (made-up.js)
    const madeUp = lists();
    const machineKeys = Array.isArray(opts.machines) && opts.machines.length ? [...opts.machines] : madeUp.machines;
    const stopTakes = opts.stopTakes || madeUp.stopTakes;
    const badMachine = `machine must be ${machineKeys.slice(0, -1).join(', ')}${machineKeys.length > 1 ? ' or ' : ''}${machineKeys.at(-1)}`;
    const ranks = [...(opts.ranks || madeUp.ranks)];
    let grants = [];            // {id, app, detail, machine, since, stopping, stopWhy, stop:{pids,units}}
    let reservations = [];      // {machine, app, until (ms), byUser}
    let holds = [];             // {id, app, what, usd, until (ms)}
    let limitUsd = opts.limitUsd ?? 8, spentUsd = opts.spentUsd ?? 0, problem = opts.problem ?? null;
    const fake = { asks: [], checkins: [], nextWaitSec: null, appsGets: 0, keys: [], addresses: {}, addressQueries: [], requireKey: opts.requireKey || null, closed: false,
        doneDrops: 0, doneTries: 0,
        // liveWait: every /ask answer says liveWait (the hub after 12-22); waits: every /wait call {id, at}
        liveWait: opts.liveWait === true, waitAnswers: [], notYetSec: 0, waits: [] };
    // Registrations (POST /register): the hub itself starts with none, a test wants some.
    let apps = (opts.apps || madeUp.apps).map(a => ({ ...a, kinds: a.kinds.map(k => ({ ...k })) }));
    const appsView = () => ranks.map((name, i) => { const a = apps.find(x => same(x.name, name));
        return { name, about: a ? a.about : null, kinds: a ? a.kinds : [], machines: a ? a.machines : [], services: a ? a.services || [] : [], lastSeen: null, rank: i + 1 }; });
    const id = () => crypto.randomBytes(6).toString('hex');
    const rank = app => { let i = ranks.findIndex(r => r.toLowerCase() === app.toLowerCase()); if (i < 0) { ranks.push(app); i = ranks.length - 1; } return i; };
    const same = (a, b) => a.toLowerCase() === b.toLowerCase();
    const liveRes = m => reservations.find(r => r.machine === m && r.until > Date.now()) || null;
    const hm = ms => new Date(ms).toTimeString().slice(0, 5);
    const liveHolds = () => (holds = holds.filter(h => h.until > Date.now()));
    const api = () => {
        const held = liveHolds().reduce((s, h) => s + h.usd, 0);
        return { day: '2026-12-13', limitUsd, spentUsd, leftUsd: Math.max(0, limitUsd - spentUsd - held), limitReadOnly: false,
            problem, recent: [], heldUsd: held, holds: liveHolds().map(h => ({ id: h.id, app: h.app, what: h.what, usd: h.usd, until: new Date(h.until).toISOString() })) };
    };

    // the hub's waiting line (12-20), simply: an ask with wait that is busy or reserved waits; /wait grants it once nobody else
    // holds (or keeps) one of its machines; /done with a waiting id leaves the line.
    let waiters = [];
    function ask(b) {
        const list = Array.isArray(b.anyOf) && b.anyOf.length ? b.anyOf : [b.machine];
        let first = null;
        for (const m of list) {
            const [code, out] = askOne({ ...b, machine: m });
            if (code !== 200 || out.ok) return [code, out.ok && b.anyOf ? { ...out, machine: m } : out];
            first = first || out;
        }
        if (b.wait === true && (first.busy || first.reservedBy)) {
            const w = { id: id(), b: { ...b }, machines: list };
            waiters.push(w);
            return [200, { ...first, ok: false, waiting: true, id: w.id, place: waiters.length,
                why: 'waiting - ' + String(first.why || '').replace(/^busy - /, '') + '; first in line', checkInSec: 30 }];
        }
        return [200, first];
    }
    function waitTurn(b) {
        const w = waiters.find(x => x.id === b.id);
        if (!w) {
            const g = grants.find(x => x.id === b.id);
            if (!g) return [200, { ok: false, waiting: false, askAgain: true, why: "the hub doesn't know this id - ask again" }];
            // the hub's live take-over wait (12-22): /wait for a turn already granted says when the work may start. The answers
            // come from the test's queue (waitAnswers: {waitSec, why?, askAgain?, delayMs?, drop?}), then notYetSec, then 0.
            const q = fake.waitAnswers.shift();
            if (q && q.askAgain) return [200, { ok: false, waiting: false, askAgain: true, why: "the hub doesn't know this id - ask again" }];
            return [200, { ok: true, waiting: false, machine: g.machine, waitSec: q ? Number(q.waitSec) || 0 : fake.notYetSec || 0,
                why: (q && q.why) || null, checkInSec: 30 }];
        }
        for (const m of w.machines) {
            const res = liveRes(m);
            if (grants.some(g => g.machine === m && !same(g.app, w.b.app)) || (res && !same(res.app, w.b.app))) continue;
            waiters = waiters.filter(x => x !== w);
            const stop = (w.b.stops && w.b.stops[m]) || w.b.stop || {};
            grants.push({ id: w.id, app: w.b.app, detail: String(w.b.detail || ''), machine: m, since: new Date().toISOString(), stopping: false,
                stopWhy: null, onlyIfFree: false, stop: { pids: stop.pids || [], units: stop.units || [] } });
            const startWaitSec = fake.nextWaitSec ?? 0;   // a test's estimate for the next turn: also one that starts from the line
            fake.nextWaitSec = null;
            return [200, { ok: true, waiting: false, machine: m, waitSec: startWaitSec, checkInSec: 30 }];
        }
        return [200, { ok: true, waiting: true, place: waiters.indexOf(w) + 1, why: 'waiting - ' + w.machines.join(' or ') + ' is busy; first in line' }];
    }

    function askOne(b) {
        const app = String(b.app || '').trim(), m = b.machine, detail = String(b.detail || '');
        if (!app || app.length > 40) return [400, { ok: false, why: 'app must be 1 to 40 characters' }];
        if (!machineKeys.includes(m)) return [400, { ok: false, why: badMachine }];
        if (detail.length > 80) return [400, { ok: false, why: 'detail must be at most 80 characters' }];
        if (typeof b.by === 'string' && b.by.trim().length > 40) return [400, { ok: false, why: 'by must be at most 40 characters' }];   // the hub's HubHttp
        fake.asks.push({ ...b });
        rank(app);
        const res = liveRes(m);
        if (res && !same(res.app, app)) return [200, { ok: false, id: null, waitSec: 0, busy: null, reservedBy: res.app, until: new Date(res.until).toISOString(), why: `reserved by ${res.app} until ${hm(res.until)}` }];
        if (b.onlyIfFree) {
            const other = grants.find(g => g.machine === m && !same(g.app, app));
            if (other) return [200, { ok: false, id: null, waitSec: 0, busy: other.app, reservedBy: null, until: null, why: `busy - ${other.app} has it` }];
        }
        const holders = grants.filter(g => g.machine === m && !g.stopping);
        const reserved = res && same(res.app, app);
        if (holders.length && !same(holders[0].app, app)) {
            const givesWay = holders.every(g => g.onlyIfFree);   // only-if-free holders give way to any other app
            if (!reserved && !givesWay && rank(holders[0].app) <= rank(app)) {
                return [200, { ok: false, id: null, waitSec: 0, busy: holders[0].app, reservedBy: null, until: null, why: `busy - ${holders[0].app} has it` }];
            }
            for (const g of holders) { g.stopping = true; g.stopWhy = `${app} took over` + (reserved ? ' (reserved)' : givesWay ? ' (only if free)' : ''); }
        }
        const stopping = grants.some(g => g.machine === m && g.stopping);
        const g = { id: id(), app, detail, machine: m, since: new Date().toISOString(), stopping: false, stopWhy: null, onlyIfFree: b.onlyIfFree === true,
            stop: { pids: (b.stop && b.stop.pids) || [], units: (b.stop && b.stop.units) || [] } };
        grants.push(g);
        const waitSec = fake.nextWaitSec ?? (stopping ? 20 + (stopTakes[m] ?? 10) : 0);
        fake.nextWaitSec = null;
        return [200, { ok: true, id: g.id, waitSec, busy: null, reservedBy: null, until: null, why: null, checkInSec: 30 }];
    }

    function checkin(b) {
        fake.checkins.push({ ...b });
        const g = grants.find(x => x.id === b.id);
        if (!g) return [200, { ok: false, stop: false, askAgain: true, why: "the hub doesn't know this id - ask again" }];
        if (b.stop && (b.stop.pids || []).some(p => p <= 1)) return [400, { ok: false, why: 'pid 0 and 1 are protected' }];   // the hub's RecipeCheck
        // the hub Report.Problem (12-17): a report out of limits is a 400
        if (b.etaSec !== undefined && !(Number.isInteger(b.etaSec) && b.etaSec >= 0 && b.etaSec <= 604800)) return [400, { ok: false, why: 'etaSec must be 0 to 604800' }];
        if (b.next !== undefined && !(Array.isArray(b.next) && b.next.length <= 5 && b.next.every(j => j && typeof j.detail === 'string' && j.detail.trim() && j.detail.length <= 80)))
            return [400, { ok: false, why: 'next may list at most 5 jobs, each with a detail of 1 to 80 characters' }];
        if (b.stop) g.stop = { pids: b.stop.pids || [], units: b.stop.units || [] };
        return g.stopping ? [200, { ok: false, stop: true, askAgain: false, why: g.stopWhy }] : [200, { ok: true, stop: false, askAgain: false, why: null }];
    }

    function state() {
        const machines = {};
        for (const m of machineKeys) {
            const gs = grants.filter(g => g.machine === m);
            const res = liveRes(m);
            machines[m] = {
                app: (gs.find(g => !g.stopping) || {}).app || null,
                grants: gs.map(g => ({ id: g.id, app: g.app, detail: g.detail, since: g.since, stopping: g.stopping, stopFailed: null,
                    pids: g.stop.pids, canForceStop: g.stop.pids.length > 0 || g.stop.units.length > 0 })),
                reservation: res ? { app: res.app, until: new Date(res.until).toISOString(), byUser: res.byUser } : null,
                reading: null, notAsked: [],
            };
        }
        return { machines, ranks: [...ranks], apps: appsView(), ignored: {}, api: api() };
    }

    // Test-only controls over HTTP (/_test/..., listed in the head), for the Python and PowerShell suites that run stand-ins.js.
    function testRoute(method, p, b) {
        if (method === 'POST' && p === '/_test/stop') { fake.stopGrant(b.id); return [200, { ok: true }]; }
        if (method === 'POST' && p === '/_test/forget') { fake.forget(b.id); return [200, { ok: true }]; }
        if (method === 'POST' && p === '/_test/reserve') { fake.reserveByUser(b.app, b.machine, b.minutes ?? 60); return [200, { ok: true }]; }
        if (method === 'POST' && p === '/_test/wait') { fake.nextWaitSec = b.sec ?? null; return [200, { ok: true }]; }
        if (method === 'POST' && p === '/_test/problem') { problem = b.text ?? null; if (b.limitUsd !== undefined) limitUsd = b.limitUsd; return [200, { ok: true }]; }
        if (method === 'GET' && p === '/_test/asks') return [200, fake.asks];
        if (method === 'POST' && p === '/_test/apps-down') { fake.appsDown = b.down === true; return [200, { ok: true }]; }
        if (method === 'GET' && p === '/_test/apps-gets') return [200, { n: fake.appsGets }];
        if (method === 'GET' && p === '/_test/keys') return [200, fake.keys];
        if (method === 'GET' && p === '/_test/checkins') return [200, fake.checkins];
        if (method === 'GET' && p === '/_test/grants') return [200, fake.grants()];
        if (method === 'POST' && p === '/_test/checkin-delay') { fake.checkinDelayMs = Number(b.ms) || 0; return [200, { ok: true }]; }
        if (method === 'POST' && p === '/_test/require-key') { fake.requireKey = b.key || null; return [200, { ok: true }]; }
        if (method === 'POST' && p === '/_test/live-wait') {   // {on?, answers?, notYetSec?}: the live take-over wait (and forgets the /wait calls seen)
            if (b.on !== undefined) fake.liveWait = b.on === true;
            fake.waitAnswers = Array.isArray(b.answers) ? b.answers.map(x => ({ ...x })) : [];
            fake.notYetSec = Number(b.notYetSec) || 0;
            fake.waits = [];
            return [200, { ok: true }];
        }
        if (method === 'GET' && p === '/_test/waits') return [200, fake.waits];
        if (method === 'POST' && p === '/_test/done-drops') { fake.doneDrops = Number(b.n) || 0; fake.doneTries = 0; return [200, { ok: true }]; }   // the next n dones get no answer
        if (method === 'GET' && p === '/_test/done-tries') return [200, { n: fake.doneTries }];
        return null;
    }

    function route(method, p, q, b) {
        if (p.startsWith('/_test/')) { const r = testRoute(method, p, b); if (r) return r; }
        if (method === 'POST' && p === '/ask') {
            const [code, out] = ask(b);
            return [code, fake.liveWait && code === 200 ? { ...out, liveWait: true } : out];
        }
        if (method === 'POST' && p === '/checkin') return checkin(b);
        if (method === 'POST' && p === '/done') {
            const n = grants.length + waiters.length;
            grants = grants.filter(g => g.id !== b.id);
            waiters = waiters.filter(w => w.id !== b.id);   // a waiting id leaves the line
            return [200, { ok: grants.length + waiters.length < n }];
        }
        if (method === 'POST' && p === '/wait') return waitTurn(b);
        if (method === 'GET' && p === '/_test/waiters') return [200, waiters];
        if (method === 'POST' && p === '/reserve') {
            const m = b.machine, app = String(b.app || '').trim(), min = b.minutes;
            if (!machineKeys.includes(m)) return [400, { ok: false, why: badMachine }];   // the hub's ParseMachine
            if (!app || app.length > 40) return [400, { ok: false, why: 'app must be 1 to 40 characters' }];   // the hub's AppName
            if (!(min >= 1 && min <= 480)) return [400, { ok: false, why: 'minutes must be 1 to 480' }];
            const holders = grants.filter(g => g.machine === m && !g.stopping);
            const res = liveRes(m);
            if (res && !same(res.app, app)) return [200, { ok: false, why: `reserved by ${res.app}`, until: null }];
            if (holders.length && !same(holders[0].app, app)) return [200, { ok: false, why: `busy - ${holders[0].app} has it`, until: null }];
            reservations = reservations.filter(r => r.machine !== m);
            const r = { machine: m, app, until: Date.now() + min * 60000, byUser: false };
            reservations.push(r);
            return [200, { ok: true, why: null, until: new Date(r.until).toISOString() }];
        }
        let mm;
        if (method === 'DELETE' && (mm = /^\/reserve\/([\w-]+)$/.exec(p))) {
            const res = liveRes(mm[1]);
            const ok = !!res && same(res.app, q.get('app') || '');
            if (ok) reservations = reservations.filter(r => r !== res);
            return [200, { ok }];
        }
        if (method === 'POST' && p === '/_test/address') { Object.assign(fake.addresses, b); return [200, { ok: true }]; }
        if (method === 'GET' && p === '/_test/address-queries') return [200, fake.addressQueries];
        if (method === 'GET' && p === '/address') {
            fake.addressQueries.push(q.toString());
            const a = fake.addresses[q.get('target') || ''];
            return a ? [200, { ok: true, ...a }] : [400, { ok: false, why: 'no such system: ' + (q.get('target') || '') }];
        }
        if (method === 'GET' && p === '/state') return [200, state()];
        if (method === 'GET' && p === '/apps') { fake.appsGets++; if (fake.appsDown) return [503, { why: 'down' }]; return [200, { apps: appsView() }]; }
        if (method === 'POST' && p === '/register') {
            const name = String(b.app || '').trim();
            if (!name || name.length > 40) return [200, { ok: false, rank: null, why: 'app must be 1 to 40 characters' }];
            const ks = (b.kinds || []).map(k => ({ kind: String(k.kind || '').trim().toLowerCase(), background: k.background === true, ownOrder: k.ownOrder === true }));
            const owner = apps.find(a => !same(a.name, name) && a.kinds.some(k => ks.some(x => x.kind === k.kind)));
            if (owner) return [200, { ok: false, rank: null, why: `kind ${ks.find(x => owner.kinds.some(k => k.kind === x.kind)).kind} belongs to ${owner.name}` }];
            apps = apps.filter(a => !same(a.name, name)).concat([{ name, about: String(b.about || ''), kinds: ks, machines: b.machines || [], services: b.services || [] }]);
            return [200, { ok: true, rank: rank(name) + 1, why: null }];
        }
        if (method === 'GET' && p === '/api') return [200, api()];
        if (method === 'POST' && p === '/api/hold') {
            const usd = Number(b.usd), ttl = Number(b.ttlSec);
            if (!(usd > 0 && usd <= 100)) return [200, { ok: false, why: 'usd must be more than 0 and at most 100', spentUsd, heldUsd: api().heldUsd, limitUsd }];
            if (!(ttl >= 60 && ttl <= 7200)) return [200, { ok: false, why: 'ttlSec must be 60 to 7200', spentUsd, heldUsd: api().heldUsd, limitUsd }];
            const left = api().leftUsd;
            if (usd > left) return [200, { ok: false, why: `only $${left.toFixed(2)} left today`, spentUsd, heldUsd: api().heldUsd, limitUsd }];
            const h = { id: id(), app: b.app, what: b.what || '', usd, until: Date.now() + ttl * 1000 };
            holds.push(h);
            return [200, { ok: true, id: h.id, leftUsd: left - usd, until: new Date(h.until).toISOString() }];
        }
        if (method === 'DELETE' && (mm = /^\/api\/hold\/(\w+)$/.exec(p))) { const n = holds.length; holds = holds.filter(h => h.id !== mm[1]); return [200, { ok: holds.length < n }]; }
        if (method === 'POST' && p === '/api/limit') {
            if (!(b.usd >= 0 && b.usd <= 100)) return [400, { ok: false, why: 'the limit must be 0 to 100' }];
            limitUsd = Math.floor(b.usd * 100 + 1e-9) / 100;   // the hub keeps whole cents
            return [200, { ok: true }];
        }
        if (method === 'POST' && p === '/api/spend') { spentUsd += Number(b.usd) || 0; return [200, { ok: true }]; }
        return [404, { error: 'not found' }];
    }

    const server = http.createServer((req, res) => {
        const chunks = [];
        req.on('data', c => chunks.push(c));
        req.on('end', () => {
            let body = {};
            try { if (chunks.length) body = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { body = {}; }
            const u = new URL(req.url, 'http://x');
            const write = req.method !== 'GET' && !u.pathname.startsWith('/_test/');
            if (write) fake.keys.push(req.headers['x-hub-key'] ?? null);   // the app key each write sent (12-14)
            // requireKey (the hub's AppKey, requireAppKey true): a write without the key is a 401 and changes nothing
            const refused = write && fake.requireKey && req.headers['x-hub-key'] !== fake.requireKey;
            // test hook: the next doneDrops /done calls get no answer (the connection is cut); doneTries counts them all
            if (req.method === 'POST' && u.pathname === '/done') {
                fake.doneTries++;
                if (fake.doneDrops > 0) { fake.doneDrops--; req.socket.destroy(); return; }
            }
            const answer = () => {
                const [status, out] = refused ? [401, { ok: false, why: "this needs the app key in the X-Hub-Key header (app-key.txt in the hub's data folder)" }]
                    : route(req.method, u.pathname, u.searchParams, body);
                const text = JSON.stringify(out);
                res.writeHead(status, { 'content-type': 'application/json', 'content-length': Buffer.byteLength(text) });
                res.end(text);
            };
            // test hook: a /wait for a granted turn that is cut (no answer) or held open a while, as its queued answer says
            if (req.method === 'POST' && u.pathname === '/wait' && !refused) {
                fake.waits.push({ id: body.id, at: Date.now() });
                const q = fake.waitAnswers[0];
                if (q && grants.some(g => g.id === body.id)) {
                    if (q.drop) { fake.waitAnswers.shift(); req.socket.destroy(); return; }
                    if (q.delayMs > 0) { setTimeout(answer, q.delayMs); return; }
                }
            }
            // test hook: a check-in answered late (worked out after the delay, so a /done meanwhile makes it "ask again")
            if (u.pathname === '/checkin' && fake.checkinDelayMs > 0) setTimeout(answer, fake.checkinDelayMs);
            // test hook: a /state worked out now but sent late (a poll that began before a /done and ends after it)
            else if (u.pathname === '/state' && fake.stateDelayMs > 0) {
                const [status, out] = route(req.method, u.pathname, u.searchParams, body);
                const text = JSON.stringify(out);
                setTimeout(() => { res.writeHead(status, { 'content-type': 'application/json', 'content-length': Buffer.byteLength(text) }); res.end(text); }, fake.stateDelayMs);
            } else answer();
        });
    });
    return new Promise(resolve => server.listen(0, '127.0.0.1', () => {
        const port = server.address().port;
        Object.assign(fake, {
            port, url: `http://127.0.0.1:${port}`,
            close: () => { fake.closed = true; return new Promise(r => { server.close(() => r()); server.closeAllConnections?.(); }); },
            stopGrant: gid => { const g = grants.find(x => x.id === gid); if (g) { g.stopping = true; g.stopWhy = 'stopped from the window'; } },
            forget: gid => { grants = grants.filter(g => g.id !== gid); },
            reserveByUser: (app, machine, minutes = 60) => { reservations = reservations.filter(r => r.machine !== machine); reservations.push({ machine, app, until: Date.now() + minutes * 60000, byUser: true }); },
            setLimit: usd => { limitUsd = usd; },
            state,
            grants: () => grants.map(g => ({ ...g })),
        });
        resolve(fake);
    }));
}

if (require.main === module) {
    startFakeHub().then(f => console.log(`PORT ${f.port}`));
}

module.exports = { startFakeHub };
