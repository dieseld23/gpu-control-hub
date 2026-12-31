// JS client for the Control hub. Since the cut-over (12-13) it talks to two places, with the same functions and answer shapes
// as before:
//  - the Control hub (env CONTROL_HUB_URL, default http://127.0.0.1:8070): claims (/ask, /checkin, /done) and the
//    paid API money (/api, /api/hold, /api/limit);
//  - an app's own-order helper, a small server of that app (env CONTROL_HUB_STATUS_URL, default http://127.0.0.1:8072): the
//    app's own order before a claim (/precheck, for kinds it registered with ownOrder), the stop advice and notes, /state, the end of a waiter.
//    A claim of any other kind never reaches it: such an app deals with the hub alone (12-31).
// Every call gives up after 1 s (the hub's /ask after 5 s); a dead hub never throws: the caller keeps what it holds and takes
// nothing new. A claim is kept alive by a keeper that checks in with the hub every 5 s until release() or the lease end.
const fs = require('fs');
const path = require('path');
const hubApps = require('./hub-apps.js');
const { appFor, detailFor, oldApp } = hubApps;
const { env, place, surePlace } = require('./hub-env.js');
const TIMEOUT_MS = 1000;
const ASK_TIMEOUT_MS = 5000;
const WAIT_TIMEOUT_MS = 30000;   // the hub's /wait holds up to 25 s
const MAX_WAIT_SEC = 60;
const DEFAULT_LEASE_SEC = 180;
const STOP_WHY = 'stopped from the control hub';   // only when the hub's stop says no why of its own
/** The hub's own words for a stop ("<App> took over", "stopped from the window"), 200 characters at most; else null. */
const whyOf = b => (b && typeof b.why === 'string' && b.why.trim() ? b.why.trim().slice(0, 200) : null);
const DOWN = Object.freeze({ granted: false, reason: 'hub down' });
const NO_KEY = "the app key is missing or wrong: the hub refused this ask (CONTROL_HUB_KEY, CONTROL_HUB_KEY_FILE, or app-key.txt in the hub's data folder)";
// The same on a check-in of a turn already held (12-23). Nobody is checking the turn in then, so the hub will take it away:
// the app is told to stop now, with this reason - never "hub down", the hub answered.
const NO_KEY_CHECKIN = NO_KEY.replace('this ask', 'this check-in');

/** The addresses. Under node --test (NODE_TEST_CONTEXT) with an env var unset it is a dead one, so a test that forgot to
 *  start its own hub can never claim a machine on the live hub (12-09: a test run left 4 claims on the live hub). */
const dead = () => (process.env.NODE_TEST_CONTEXT ? 'http://127.0.0.1:1' : null);
const base = () => (env('URL') || dead() || 'http://127.0.0.1:8070').replace(/\/+$/, '');
const statusBase = () => (env('STATUS_URL') || dead() || 'http://127.0.0.1:8072').replace(/\/+$/, '');

/** The app key the hub wants with every write (12-14): CONTROL_HUB_KEY, else the file in CONTROL_HUB_KEY_FILE, else - only for
 *  the hub at its usual address - app-key.txt in CONTROL_HUB_DATA, %LOCALAPPDATA%\ControlHub or data\ beside this file. Read on every
 *  call (a tiny file), so a new key is picked up without a restart. */
function hubKey() {
    const direct = env('KEY').trim();
    if (direct) return direct;
    const files = env('KEY_FILE') ? [env('KEY_FILE')]
        : env('URL') || dead() ? []
        : [process.env.CONTROL_HUB_DATA, process.env.LOCALAPPDATA && path.join(process.env.LOCALAPPDATA, 'ControlHub'), path.join(__dirname, 'data')]
            .filter(Boolean).map(d => path.join(d, 'app-key.txt'));
    for (const f of files) { try { const k = fs.readFileSync(f, 'utf8').trim(); if (k) return k; } catch { /* next */ } }
    return null;
}

/** A claim id as a path part; something unencodable becomes one the hub doesn't know (404), never a throw. */
const enc = id => { try { return encodeURIComponent(String(id)); } catch { return 'invalid'; } };
const iso = ms => new Date(ms).toISOString();

/** {status, body} or null when that place is down or slow. Every POST sends JSON (R16). */
async function call(where, method, url, body, ms = TIMEOUT_MS) {
    try {
        const r = await fetch(where() + url, {
            method,
            headers: headersFor(where, body),
            body: body === undefined ? undefined : JSON.stringify(body),
            signal: AbortSignal.timeout(ms),
        });
        const text = await r.text();
        let json = null;
        try { json = text ? JSON.parse(text) : null; } catch { json = null; }
        return { status: r.status, body: json };
    } catch {
        return null;
    }
}
const hub = (method, url, body, ms) => call(base, method, url, body, ms);

/** JSON for a body; the app key to the hub only (never to the status helper). */
function headersFor(where, body) {
    const h = body === undefined ? {} : { 'content-type': 'application/json' };
    const k = where === base ? hubKey() : null;
    if (k) h['x-hub-key'] = k;
    return h;
}
const status = (method, url, body, ms) => call(statusBase, method, url, body, ms);

/** waiterId (a queued claim's refusal): the waiter the status helper keeps for you; unwant(waiterId) ends it when you stop
 *  waiting (else it lasts 90 s after your last try). first {by, level}: who goes first in line, as data. */
const refusal = (r, fallback) => ({ granted: false, reason: (r.body && (r.body.reason || r.body.why || r.body.error)) || fallback,
    ...(r.body && r.body.holder !== undefined ? { holder: r.body.holder } : {}),
    ...(r.body && typeof r.body.waiterId === 'string' && r.body.waiterId ? { waiterId: r.body.waiterId } : {}),
    ...(r.body && r.body.first && typeof r.body.first === 'object' ? { first: r.body.first } : {}),
    ...(r.body && r.body.pin && typeof r.body.pin === 'object' ? { pin: r.body.pin } : {}),     // kept off by a reservation {machine, app, hubApp, by, at, text}
    ...(r.body && r.body.stop && typeof r.body.stop === 'object' ? { stop: r.body.stop } : {}),
    ...(r.status === 400 ? { permanent: true } : {}) });

// ---- claims: grants kept alive by a keeper ----

/** caller id (the first hub id) -> {hubId, ask (the /ask body), own (a kind registered with ownOrder: it passes its app's own order), by, what, level, quietOk, fields (for its helper), leaseMs,
 *  leaseEnd, timer, stopSeen, reasking, busy} */
const keepers = new Map();

function drop(id) {
    const k = keepers.get(id);
    if (!k) return null;
    clearInterval(k.timer);
    keepers.delete(id);
    k.ended = true;   // released or ended: a check-in still in flight must not ask again (a ghost grant nobody checks in for)
    return k;
}
/** Has this claim's keeper heard a stop from the hub? A seat looks here between its renewals. */
const stopHeard = id => { const k = keepers.get(String(id)); return !!(k && k.stopSeen); };
/** Does this claim deal with the own-order helper? Its keeper knows; without one, a registered kind's ownOrder does.
 *  undefined: not known here. */
const ownOrderOf = (id, level) => {
    const k = keepers.get(String(id));
    return k ? k.own : hubApps.knows(level) ? appFor(level).ownOrder : undefined;
};
/** For tests: forgets every claim this process keeps and tells nobody (the hub ends a turn nobody checks in for). */
const dropAll = () => { for (const id of [...keepers.keys()]) drop(id); };

/** Fields for an app's own-order helper alone (claim's own): sent on as they are, but never in place of the claim's own words. */
const CLAIMS_WORDS = new Set(['id', 'ticket', 'drop', 'done', 'replaces', 'until', 'leaseSec', 'progress', 'machine', 'by', 'what', 'level', 'quietOk', 'queue']);
const ownFields = own => (own && typeof own === 'object' && !Array.isArray(own) ? Object.fromEntries(Object.entries(own).filter(([k]) => !CLAIMS_WORDS.has(k))) : {});

/** What the status helper keeps about a grant of an own-order kind: its precheck ticket (the real by, what, level), quietOk,
 *  progress - so its /state and its stop advice match the claim. Never throws. */
const note = (hubId, more) => status('POST', '/note', { id: hubId, ...more });
/** The keeper's lease end for the status helper (kinds with their own order): its until is the claim's, not a rolling 10 min. */
const leaseNote = k => ({ until: iso(k.leaseEnd), leaseSec: k.leaseMs / 1000 });

/** The hub forgot the grant (it restarted): ask again with the stored request; the caller keeps its id. Never after a stop. */
function reask(k) {
    if (k.stopSeen || k.ended) return Promise.resolve(false);
    if (!k.reasking) {
        k.reasking = (async () => {
            const r = await hub('POST', '/ask', k.ask, ASK_TIMEOUT_MS);
            if (!(r && r.status === 200 && r.body && r.body.ok && typeof r.body.id === 'string')) return false;
            if (k.ended) { await hub('POST', '/done', { id: r.body.id }); return false; }   // released while asking: hand it back
            const old = k.hubId;
            k.hubId = r.body.id;
            // replaces: the status helper drops the forgotten grant now, not at its next look at the hub
            if (k.own) await note(k.hubId, { by: k.by, what: k.what, level: k.level, quietOk: k.quietOk, ...k.fields, replaces: old, ...leaseNote(k) });
            return true;
        })().finally(() => { k.reasking = null; });
    }
    return k.reasking;
}

/** One keeper look: the lease ended -> done; else check in (a stop is remembered, a forgotten grant asked again). */
async function tick(id, k) {
    if (k.busy) return;
    k.busy = true;
    try {
        if (Date.now() >= k.leaseEnd) {
            drop(id);
            await hub('POST', '/done', { id: k.hubId });
            if (k.own) await note(k.hubId, { done: true });
            return;
        }
        const r = await hub('POST', '/checkin', { id: k.hubId });
        if (r && r.status === 401) { k.stopSeen = true; k.stopWhy = NO_KEY_CHECKIN; return; }   // remembered: the next renew says stop now
        if (!(r && r.status === 200 && r.body)) return;
        if (r.body.stop) { k.stopSeen = true; k.stopWhy = whyOf(r.body); }
        else if (r.body.askAgain && !(await reask(k))) drop(id);
    } finally { k.busy = false; }
}

function keep(id, k) {
    keepers.set(id, k);
    k.timer = setInterval(() => { tick(id, k).catch(() => {}); }, module.exports.CHECKIN_MS);
    k.timer.unref?.();
}

/** The hub's by for an ask (12-22, hub rule 13 "say who you are"): who of the app asks, shown as "App (by)". A leading app
 *  name is dropped (the whole word, any case, before a space, ":" or "-": "Echo render 3 on lab1" read "Echo (Echo
 *  render 3 on lab1)"), then it is cut to the 40 characters the hub takes (400 above that). '' = send none: nothing to say, or it
 *  only named the app (an asker without a kind is named by its by). */
function whoAsks(by, app) {
    if (typeof by !== 'string') return '';
    let who = by.trim();
    const name = String(app || '').trim();
    if (name && who.toLowerCase().startsWith(name.toLowerCase())) {
        const rest = who.slice(name.length);
        if (rest === '' || /^[\s:-]/.test(rest)) who = rest.replace(/^[\s:-]+/, '');
    }
    return who.slice(0, 40).trim();
}

/** -> {granted, id?, until?, reason?, holder?, pin?, waiterId?, first?, permanent?}. quietOk skips the quiet gap (R6).
 *  level is a kind an app registered with the hub (an unknown one: one fresh look at the hub's /apps, then refused for good;
 *  a cache older than 60 s is looked at again first).
 *  A kind registered with ownOrder first passes its app's own order at the status helper (/precheck), then asks the hub;
 *  stop {pids, units}: how the hub may force-stop this work (none unless given). */
async function claim(opts) {
    const { machine, by, what, level, leaseSec, quietOk, queue, stop, uses, vramGb, ramGb, wait, anyOf } = opts || {};
    const fields = ownFields((opts || {}).own);
    // No level: the asker is an app of its own (its by). A kind no app registered: refused for good, as the old hub did - a
    // typo must never take a machine as an unranked app.
    // A cache older than 60 s: one fresh look first (a kind may have moved to another app); the hub not answering keeps the old copy.
    const hasLevel = level !== undefined && level !== null;
    let looked = hasLevel && hubApps.stale() ? await refreshApps() : null;
    if (hasLevel && !hubApps.knows(level)) {
        if (looked === null) looked = await refreshApps();
        if (!looked) return { ...DOWN };
        if (!hubApps.knows(level)) return { granted: false, reason: `no app has registered "${level}"`, permanent: true };
    }
    const { app, onlyIfFree, ownOrder } = appFor(level, by);
    const own = ownOrder;
    let ticket = null;   // a passed precheck holds the machine for us until the grant is noted (or dropped below)
    if (own) {
        const p = await status('POST', '/precheck', { machine, by, what, level, leaseSec, quietOk: quietOk === true,
            queue: queue === false ? false : undefined, ...fields });
        if (!p) return { ...DOWN };
        if (!(p.status === 200 && p.body && p.body.ok === true)) return refusal(p, `hub answered ${p.status}`);
        if (typeof p.body.ticket === 'string') ticket = p.body.ticket;
    }
    const dropTicket = async () => { if (ticket) await status('POST', '/note', { ticket, drop: true }); };
    // anyOf (12-20): whichever of these machines is free first; wait: a busy one puts the ask in the hub's waiting line (not for
    // kinds with their own order - the status helper keeps their line)
    const many = Array.isArray(anyOf) && anyOf.length > 1;
    const who = whoAsks(by, app);
    const ask = { app, detail: detailFor(level, what, by), ...(many ? { anyOf: [...anyOf] } : { machine }), onlyIfFree,
        ...(who ? { by: who } : {}),
        ...(wait === true && !own ? { wait: true } : {}),
        ...(stop && typeof stop === 'object' ? { stop: { pids: stop.pids || [], units: stop.units || [] } } : {}),
        // only the GPU or only the CPU, with the VRAM / RAM it needs (docs/API.md): shares the machine with a job on the other part
        ...(uses !== undefined && uses !== null ? { uses } : {}), ...(vramGb !== undefined && vramGb !== null ? { vramGb } : {}),
        ...(ramGb !== undefined && ramGb !== null ? { ramGb } : {}) };
    const r = await hub('POST', '/ask', ask, ASK_TIMEOUT_MS);
    if (!r) { await dropTicket(); return { ...DOWN }; }
    const b = r.body || {};
    if (!(r.status === 200 && b.ok === true && typeof b.id === 'string')) {
        await dropTicket();
        // 401 (12-22): the hub wants the app key with every write and this one had none or a wrong one. Asking again won't
        // help until someone sets it right, so it is a refusal for good that says so (never "hub down": the hub answered).
        if (r.status === 401) return { granted: false, permanent: true, reason: NO_KEY };
        if (r.status !== 200) return refusal(r, `hub answered ${r.status}`);
        if (b.waiting === true && typeof b.id === 'string') {
            waiting.set(b.id, { ask, own, ticket: null, by, what, level, quietOk, fields, leaseSec, liveWait: b.liveWait === true });
            return { granted: false, waiting: true, hubWaitId: b.id, place: Number.isInteger(b.place) ? b.place : null, reason: b.why || 'waiting',
                ...(b.busy ? { holder: b.busy } : {}) };
        }
        return { granted: false, reason: b.why || 'refused',
            ...(b.busy ? { holder: b.busy } : {}),
            ...(b.reservedBy ? { pin: { machine, app: oldApp(b.reservedBy), hubApp: b.reservedBy, until: b.until || null, text: b.why || '' } } : {}) };
    }
    return finishGrant(b, { ask, own, ticket, by, what, level, quietOk, fields, leaseSec });
}

/** Asks waiting in the hub's line (12-20): the hub id -> what claim() needs to finish the grant when the turn comes. */
const waiting = new Map();

const sleep = ms => new Promise(res => setTimeout(res, ms));
const LIVE_WAIT_PAUSE_MS = 1000;

/** A turn granted with a wait (the hub is stopping a lower app's work first) on a hub that answers liveWait (12-22): resolves
 *  when the work may start. waitSec is only the hub's estimate; POST /wait with the id is held open (up to 25 s) and answers
 *  waitSec 0 the moment the old holder is really gone (with a why: its stop failed, its programs may still be there), or
 *  the time left. "Not yet" is asked again - after 1 s when it came at once, so never in a tight loop; so is a /wait that
 *  got no answer. It ends when the hub forgot the turn (the keeper's next check-in asks again), when the keeper heard a stop
 *  for this turn, and LIVE_WAIT_EXTRA_MS after the estimate (then the work starts as with an older hub). The keeper
 *  checks in all along. */
async function untilStart(k, waitSec) {
    const giveUp = Date.now() + waitSec * 1000 + module.exports.LIVE_WAIT_EXTRA_MS;
    while (Date.now() < giveUp && !k.stopSeen && !k.ended) {
        const asked = Date.now();
        // the lease has not begun: the keeper's own end stays the lease and its margin ahead, as at the grant
        k.leaseEnd = asked + k.leaseMs + module.exports.MAX_WAIT_SEC * 1000;
        const r = await hub('POST', '/wait', { id: k.hubId }, WAIT_TIMEOUT_MS);
        const w = r && r.status === 200 && r.body ? r.body : null;
        if (!w) { await sleep(LIVE_WAIT_PAUSE_MS); continue; }
        if (w.askAgain === true || w.ok === false) return;
        if (w.waiting !== true && !(Number(w.waitSec) > 0)) return;
        if (Date.now() - asked < LIVE_WAIT_PAUSE_MS) await sleep(LIVE_WAIT_PAUSE_MS);
    }
}

/** A grant from the hub (b: {id, waitSec, machine?, liveWait?}) becomes a kept claim: check-ins, the lease, the status helper's
 *  note. The ask kept for a re-ask after a hub restart names the machine granted and doesn't wait. */
async function finishGrant(b, c) {
    const { anyOf: _any, wait: _wait, ...plain } = c.ask;
    const ask = { ...plain, machine: b.machine || plain.machine };
    const { own, ticket, by, what, level, quietOk, fields, leaseSec } = c;
    const leaseMs = (Number.isFinite(leaseSec) && leaseSec > 0 ? leaseSec : DEFAULT_LEASE_SEC) * 1000;
    const maxWaitSec = module.exports.MAX_WAIT_SEC;
    const k = { hubId: b.id, ask, own, by, what, level, quietOk: quietOk === true, fields, leaseMs, leaseEnd: Date.now() + leaseMs + maxWaitSec * 1000,
        stopSeen: false, stopWhy: null, reasking: null, busy: false };
    keep(b.id, k);   // the keeper checks in while the hub stops the holder before us
    if (own) await note(b.id, { ...(ticket ? { ticket } : { by, what, level, ...fields }), quietOk: k.quietOk });
    const waitSec = Math.min(Math.max(Number(b.waitSec) || 0, 0), maxWaitSec);
    if (waitSec > 0 && b.liveWait === true) await untilStart(k, waitSec);
    else if (waitSec > 0) await new Promise(res => setTimeout(res, waitSec * 1000));   // an older hub: its estimate is all there is
    k.leaseEnd = Date.now() + leaseMs;
    if (own) await note(b.id, leaseNote(k));
    return { granted: true, id: b.id, until: iso(k.leaseEnd), machine: ask.machine };
}

/** In the hub's waiting line: holds up to 25 s (POST /wait). -> {granted:true, id, until, machine} once the turn starts |
 *  {granted:false, waiting:true, place, reason} | {granted:false, askAgain:true, reason} (the hub forgot it: claim again) |
 *  {granted:false, reason:'hub down'}. */
async function waitTurn(id) {
    const r = await hub('POST', '/wait', { id }, WAIT_TIMEOUT_MS);
    if (!r) return { ...DOWN };
    const b = r.body || {};
    if (r.status === 200 && b.ok === true && b.waiting === false) {
        const c = waiting.get(id);
        waiting.delete(id);
        if (!c) { await hub('POST', '/done', { id }, ASK_TIMEOUT_MS); return { granted: false, askAgain: true, reason: 'not waited for by this process' }; }
        return finishGrant({ id, waitSec: b.waitSec, machine: b.machine, liveWait: c.liveWait }, c);   // liveWait: as the ask's answer said
    }
    if (r.status === 200 && b.waiting === true) return { granted: false, waiting: true, place: Number.isInteger(b.place) ? b.place : null, reason: b.why || 'waiting' };
    if (r.status === 200 && b.askAgain === true) { waiting.delete(id); return { granted: false, askAgain: true, reason: b.why || 'ask again' }; }
    return { ...DOWN };   // a failed answer (the hub restarting): try again
}

/** Leaves the hub's waiting line (POST /done with the waiting id). -> true when the hub knew it. */
async function leaveLine(id) {
    waiting.delete(id);
    const r = await hub('POST', '/done', { id }, ASK_TIMEOUT_MS);
    return !!(r && r.body && r.body.ok === true);
}

/** -> {ok, stop:null|string, why?, until?, lost?}. Hub down -> {ok:false, stop:null}: keep going until the claim's until.
 *  stopRecipe {pids, units} (optional): how the hub may force-stop this work from now on (a seat's child started after the claim);
 *  a recipe the hub refuses (a protected program) is left out and named in recipeRefused - the claim goes on.
 *  stop 'now' when the Control hub stops this work; 'at-next-save'/'now' advice from the app's own order (a higher part wants
 *  the machine, the claim's quiet time is over) comes from the status helper.
 *  report {etaSec, next} (optional, 12-17): what the app knows about the job, sent with the hub check-in (docs/API.md
 *  "Reporting progress"); a report the hub refuses is left out and named in reportRefused - the claim goes on. */
async function renew(id, progress, stopRecipe, report) {
    const key = String(id);
    const k = keepers.get(key);
    const recipe = stopRecipe && typeof stopRecipe === 'object' ? { pids: stopRecipe.pids || [], units: stopRecipe.units || [] } : null;
    if (k && recipe) k.ask = { ...k.ask, stop: recipe };   // a re-ask after a hub restart carries it too
    if (k && k.own && progress !== undefined) await note(k.hubId, { progress: String(progress) });
    if (k && k.stopSeen) return { ok: true, stop: 'now', until: iso(k.leaseEnd), why: k.stopWhy || STOP_WHY };
    // progress goes to the hub too (its machine card), cut to the 80 characters the hub takes
    const rep = { ...(progress !== undefined ? { progress: String(progress).slice(0, 80) } : {}), ...reportFields(report) };
    // a check-in that carries a recipe gets the ask's 5 s (12-22): the hub may ssh to the other system inside it to check the pids
    const ms = recipe ? ASK_TIMEOUT_MS : undefined;
    let r = await hub('POST', '/checkin', { id: k ? k.hubId : key, ...(recipe ? { stop: recipe } : {}), ...rep }, ms);
    let recipeRefused = null, reportRefused = null;
    if (Object.keys(rep).length && r && r.status === 400) {   // the hub refused the report: no 'hub down' - check in without it
        reportRefused = (r.body && r.body.why) || 'the report was refused';
        r = await hub('POST', '/checkin', { id: k ? k.hubId : key, ...(recipe ? { stop: recipe } : {}) }, ms);
    }
    if (recipe && r && r.status === 400) {   // the hub refused the recipe (a protected program): no 'hub down' - check in without it
        recipeRefused = (r.body && r.body.why) || 'the stop recipe was refused';
        if (k) { const { stop: _drop, ...rest } = k.ask; k.ask = rest; }
        r = await hub('POST', '/checkin', { id: k ? k.hubId : key });
    }
    if (r && r.status === 401) {   // the app key is missing or wrong (NO_KEY_CHECKIN): stop now, and it stays so
        if (k) { k.stopSeen = true; k.stopWhy = NO_KEY_CHECKIN; }
        return { ok: false, stop: 'now', ...(k ? { until: iso(k.leaseEnd) } : {}), why: NO_KEY_CHECKIN, permanent: true };
    }
    if (!r || r.status !== 200 || !r.body) return { ok: false, stop: null };
    if (r.body.stop) {
        if (k) { k.stopSeen = true; k.stopWhy = whyOf(r.body); }
        return { ok: true, stop: 'now', ...(k ? { until: iso(k.leaseEnd) } : {}), why: whyOf(r.body) || STOP_WHY };
    }
    if (r.body.askAgain || r.body.ok !== true) {
        if (!k || !(await reask(k))) { drop(key); return { ok: false, stop: null, lost: true }; }
        if (k.own && progress !== undefined) await note(k.hubId, { progress: String(progress) });
    }
    // The status helper is for kinds with their own order: another kind sends it nothing and reads nothing there (12-31). No
    // keeper here (a claim another process made): the kind isn't known, so its stop advice is read.
    const plain = !!k && !k.own;
    if (k) {
        k.leaseEnd = Date.now() + k.leaseMs;
        if (k.own) await note(k.hubId, leaseNote(k));
    }
    const s = plain ? null : await status('GET', '/state');
    const a = s && s.status === 200 && s.body && s.body.advice ? s.body.advice[k ? k.hubId : key] : null;
    return { ok: true, stop: a && a.stop ? a.stop : null, ...(k ? { until: iso(k.leaseEnd) } : {}), ...(a && a.why ? { why: a.why } : {}),
        ...(recipeRefused ? { recipeRefused } : {}), ...(reportRefused ? { reportRefused } : {}) };
}

/** The report fields given (etaSec, next); 0 and [] are kept: they clear the value at the hub. */
function reportFields(report) {
    const out = {};
    for (const f of ['etaSec', 'next']) if (report && report[f] !== undefined && report[f] !== null) out[f] = report[f];
    return out;
}

/** A release's done. One that gets no answer (the hub busy for a moment, or restarting) is sent again, up to DONE_RETRIES more
 *  times, DONE_RETRY_MS apart (12-22): without a done the turn ends only after 90 s of silence. -> the answer, or null. */
const DONE_RETRIES = 3;
async function sendDone(hubId) {
    for (let i = 0; ; i++) {
        const r = await hub('POST', '/done', { id: hubId });
        if (r || i >= DONE_RETRIES) return r;
        await new Promise(res => setTimeout(res, module.exports.DONE_RETRY_MS));
    }
}

/** -> {ok:true} or {ok:false, reason}. The keeper stops either way (a grant nobody checks in for ends at the hub). */
async function release(id) {
    const key = String(id);
    const k = drop(key);
    const r = await sendDone(k ? k.hubId : key);
    if (!k || k.own) await note(k ? k.hubId : key, { done: true });   // the app's own order: the machine is free for its other parts at once
    if (!r) return { ok: false, reason: 'hub down' };
    if (r.status === 200 && r.body && r.body.ok === true) return { ok: true };
    return { ok: false, reason: r.status === 200 ? 'the hub does not know this claim' : `hub answered ${r.status}` };
}

// ---- the status helper ----

/** Ends the waiter a refused claim named (its waiterId). -> {ok:true} or {ok:false, reason}; never throws. */
async function unwant(id) {
    const r = await status('DELETE', `/want/${enc(id)}`);
    if (!r) return { ok: false, reason: 'hub down' };
    return r.status === 204 ? { ok: true } : { ok: false, reason: `hub answered ${r.status}` };
}

/** Which address to use for a system (links 12-15): from This PC ('pc', the default) or from another system (a cable between
 *  two systems). -> {address, via}, or null when the hub says no or is down (the caller keeps its own fallback, e.g. `ssh <key>`).
 *  Ask before each new connection: it changes when a cable goes down or comes back. */
async function addressOf(target, from = 'pc') {
    const r = await hub('GET', `/address?target=${enc(target)}&from=${enc(from)}`);
    return r && r.status === 200 && r.body && r.body.ok && r.body.address ? { address: r.body.address, via: r.body.via ?? null } : null;
}

/** -> the /state object of the app's own-order helper, or null when it is down. The hub's own state is its GET /state. */
async function helperState() {
    const r = await status('GET', '/state');
    return r && r.status === 200 ? r.body : null;
}

// ---- the paid API day limit and money (the hub) ----
// the hub is the only writer of hub-settings.json (places.json settingsFile says where it is); env CONTROL_HUB_SETTINGS_FILE points the hub-down read at
// another file (tests). Under node --test with no CONTROL_HUB_SETTINGS_FILE it is a file that doesn't exist, like the dead
// address above (AP1 review M7c: a test never reads the real limit).
const settingsFile = () => env('SETTINGS_FILE') || (process.env.NODE_TEST_CONTEXT
    ? path.join(__dirname, '.no-settings-under-node-test', 'hub-settings.json')
    : place('settingsFile', 'data', 'api-limit.json'));
/** The spending record: the one file all paid API use on this PC is counted in (docs/API.md, "The spending record"). For an app
 *  that writes in it itself: ask at every use, never keep the answer - the file may move while the app runs. Throws when
 *  places.json can't be read: a wrong place would look like "nothing spent yet". Under node --test with no
 *  CONTROL_HUB_SPEND_FILE it is a file no program can make (its folder doesn't exist). */
const spendFile = () => env('SPEND_FILE') || (process.env.NODE_TEST_CONTEXT
    ? path.join(__dirname, '.no-spend-under-node-test', 'api-spend.json')
    : surePlace('the spending record', 'spendRecord', 'data', 'api-spend.json'));
const usdOk = v => typeof v === 'number' && Number.isFinite(v) && v >= 0 && v <= 100;
/** Cut down to whole cents, as the hub keeps a limit (not required from the hub: that would load its modules into every app). */
const cents = v => Math.floor(v * 100 + 1e-9) / 100;

/** Exported as _readSettingsFile: the one place for the hub-down file rule (the apps' readers call it, AP2).
 *  The limit from the hub's file, or null when it can't be read or doesn't hold a number from 0 to 100. Cut to cents. */
function readSettingsFile() {
    try {
        const v = JSON.parse(fs.readFileSync(settingsFile(), 'utf8').replace(/^\uFEFF/, ''));
        return v && usdOk(v.apiDayMaxUsd) ? cents(v.apiDayMaxUsd) : null;
    } catch { return null; }
}

/** The most all paid API use together may spend per budget day (23:00 to 23:00). -> {ok, apiDayMaxUsd, source, problem?}:
 *  source 'hub' (the hub answered); 'file' when it gives no usable answer: the hub's own file, read only; 'none' with
 *  apiDayMaxUsd 0 and ok false when neither answers: make no paid call without a known limit. Never throws. */
async function getSettings() {
    const r = await hub('GET', '/api');
    if (r && r.status === 200 && r.body && usdOk(r.body.limitUsd)) {
        const p = r.body.problem;
        return { ok: true, apiDayMaxUsd: r.body.limitUsd, source: 'hub', ...(typeof p === 'string' && p ? { problem: p.slice(0, 200) } : {}) };
    }
    const v = readSettingsFile();
    if (v !== null) return { ok: true, apiDayMaxUsd: v, source: 'file' };
    return { ok: false, apiDayMaxUsd: 0, source: 'none' };
}

/** Sets the limit (dollars, 0 to 100, kept to the cent). Only screens the user drives call this. by: who, 1 to 40 characters.
 *  -> {ok:true, apiDayMaxUsd, at, by} | {ok:false, reason} ('hub down' when nothing answers: nothing is written then). */
async function setSettings({ apiDayMaxUsd, by } = {}) {
    const r = await hub('POST', '/api/limit', { usd: apiDayMaxUsd, by });
    if (!r) return { ok: false, reason: 'hub down' };
    if (r.status === 200 && r.body && r.body.ok === true) return { ok: true, apiDayMaxUsd: cents(apiDayMaxUsd), at: iso(Date.now()), by: String(by).trim() };
    return { ok: false, reason: (r.body && (r.body.why || r.body.reason)) || `hub answered ${r.status}` };
}

/** Sets usd aside for a paid run (ttlSec: 60 s .. 2 h, left out 1 h; it ends by itself then). Granted only while today's
 *  Paid API spend + every hold + usd stays within the day limit.
 *  -> {ok:true, id, usd, until} | {ok:false, reason, spentUsd?, heldUsd?, apiDayMaxUsd?} (refused: no paid run on it) |
 *  {ok:false, noHub:true, reason} when the hub is down or has no holds (404): keep your own limit checks then. Never throws. */
async function holdSpend({ usd, by, what, ttlSec } = {}) {
    const r = await hub('POST', '/api/hold', { app: typeof by === 'string' ? by.trim().slice(0, 40) : by, usd, what,
        ttlSec: ttlSec === undefined ? 3600 : ttlSec });
    if (!r) return { ok: false, noHub: true, reason: 'hub down' };
    if (r.status === 404) return { ok: false, noHub: true, reason: 'the control hub has no spend holds' };
    const b = r.body || {};
    if (r.status === 200 && b.ok === true && typeof b.id === 'string') return { ok: true, id: b.id, usd, until: b.until };
    const out = { ok: false, reason: b.why || b.reason || `hub answered ${r.status}` };
    if (b.spentUsd !== undefined) out.spentUsd = b.spentUsd;
    if (b.heldUsd !== undefined) out.heldUsd = b.heldUsd;
    if (b.limitUsd !== undefined) out.apiDayMaxUsd = b.limitUsd;
    return out;
}

/** Ends a spend hold (call it once the run's cost is in the record). -> {ok:true} | {ok:false, reason} |
 *  {ok:false, noHub:true, reason} (down: the hold ends at its ttl). An unknown id is no error (it has ended). Never throws. */
async function unholdSpend(id) {
    const r = await hub('DELETE', `/api/hold/${enc(id)}`);
    if (!r) return { ok: false, noHub: true, reason: 'hub down' };
    if (r.status === 200) return { ok: true };
    return { ok: false, reason: `hub answered ${r.status}`, ...(r.status === 404 && /^[\w-]+$/.test(String(id)) ? { noHub: true } : {}) };
}

/** -> today's money in the old /spend shape {day, spentUsd, apiDayMaxUsd, heldUsd, leftUsd, holds, problem?}, or null when
 *  the hub is down. */
async function spend() {
    const r = await hub('GET', '/api');
    if (!(r && r.status === 200 && r.body)) return null;
    const b = r.body;
    return { day: b.day, spentUsd: b.spentUsd, apiDayMaxUsd: b.limitUsd, heldUsd: b.heldUsd, leftUsd: b.leftUsd, holds: b.holds || [],
        ...(b.problem ? { problem: b.problem } : {}) };
}

/** One look at the hub's registrations (GET /apps) into the kind cache. -> true when the hub answered. */
async function refreshApps() {
    const r = await hub('GET', '/apps');
    if (!(r && r.status === 200 && r.body && Array.isArray(r.body.apps))) return false;
    hubApps.load(r.body.apps);
    return true;
}

/** An app tells the hub who it is (POST /register): {app, about, kinds: [{kind, background, ownOrder}], machines, services}.
 *  services: [{machine, unit}] - systemd units it keeps running (their programs show as its own on the cards, 12-14).
 *  -> {ok: true, rank} or {ok: false, reason}. Safe to call at every start: the same registration again changes nothing. */
async function register(opts) {
    const { app, about, kinds, machines, services } = opts || {};
    const r = await hub('POST', '/register', { app, about: about ?? '', kinds: Array.isArray(kinds) ? kinds : [], machines: Array.isArray(machines) ? machines : [],
        services: Array.isArray(services) ? services : [] });
    if (!r) return { ok: false, reason: 'hub down' };
    const b = r.body || {};
    if (r.status === 200 && b.ok === true) { await refreshApps(); return { ok: true, rank: b.rank }; }
    return { ok: false, reason: b.why || `hub answered ${r.status}` };
}

/** The hub id a caller's claim id has now (it changes when the hub restarted and the keeper asked again). */
const hubIdOf = id => { const k = keepers.get(String(id)); return k ? k.hubId : String(id); };

module.exports = { _base: base, _statusBase: statusBase, _appFor: appFor, _hubIdOf: hubIdOf, _stopHeard: stopHeard, _ownOrderOf: ownOrderOf, _settingsFile: settingsFile, NO_KEY_CHECKIN, _readSettingsFile: readSettingsFile,
    _hubKey: hubKey,   // keep.js sends the same key
    _dropAll: dropAll,
    register, claim, waitTurn, leaveLine, renew, release, unwant, helperState, addressOf, getSettings, setSettings, holdSpend, unholdSpend, spend, spendFile,
    TIMEOUT_MS, CHECKIN_MS: 5000, DONE_RETRY_MS: 1000,
    // the keeper's margin before the work starts, and the most an older hub's waitSec is slept (s); how long past the hub's
    // estimate a live take-over wait goes on before the work starts anyway (ms). Tests make them short.
    MAX_WAIT_SEC, LIVE_WAIT_EXTRA_MS: 60000 };
