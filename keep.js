'use strict';
// The check-in keeper for PowerShell callers (Hub.psm1, cut-over 12-13). A PowerShell script doesn't stay running between its
// Update-HubClaim calls, so Request-HubClaim starts this hidden: node keep.js <hub id> <leaseSec> [<keep dir>]
//   - every 5 s it checks the grant in with the hub (env CONTROL_HUB_KEEP_CHECKIN_MS: tests); its hub calls carry the app key,
//     read as client.js reads it (CONTROL_HUB_KEY, CONTROL_HUB_KEY_FILE, else app-key.txt for the hub at its usual address);
//   - the lease end lives in <keep dir>\<id>.json {until, hub, status, own, ask, note}: written by Hub.psm1 only
//     (Update-HubClaim moves until); this keeper only reads it;
//   - its own <keep dir>\<id>.hub.json {pid, hubId, stop?, stopWhy?, lost?} is written by this keeper only: the hub id now (it
//     changes when the hub restarted and the keeper asked again) and whether the hub said stop, and why;
//   - at the lease end, or when <id>.json is deleted (Remove-HubClaim), it sends /done (again when it got no answer: up to 3
//     more times, 1 s apart; env CONTROL_HUB_KEEP_DONE_RETRY_MS: tests) and for an own-order kind tells the status helper the
//     grant is done, removes its files and exits.
// Never throws; a hub that doesn't answer is waited out until the lease end.
const fs = require('fs');
const path = require('path');

const [, , ID, LEASE_ARG, DIR_ARG] = process.argv;
const { env, place } = require('./hub-env.js');
const { _hubKey: hubKey, NO_KEY_CHECKIN } = require('./client.js');   // one place for where the app key comes from
const DIR = DIR_ARG || env('KEEP_DIR') || place('keepDir', 'data', 'keep');
const FILE = path.join(DIR, `${ID}.json`);
const MINE = path.join(DIR, `${ID}.hub.json`), MINE_TMP = `${MINE}.tmp`;
const CHECKIN_MS = Number(env('KEEP_CHECKIN_MS')) > 0 ? Number(env('KEEP_CHECKIN_MS')) : 5000;
const TIMEOUT_MS = 1000, ASK_TIMEOUT_MS = 5000, MAX_WAIT_SEC = 60;
const DONE_RETRIES = 3, DONE_RETRY_MS = Number(env('KEEP_DONE_RETRY_MS')) > 0 ? Number(env('KEEP_DONE_RETRY_MS')) : 1000;   // env: tests
const WRITE_TRIES = 5, WRITE_RETRY_MS = 40;
const leaseSec = Number(LEASE_ARG) > 0 ? Number(LEASE_ARG) : 180;

let k = null;                                         // the last <id>.json that parsed
let untilMs = Date.now() + (leaseSec + MAX_WAIT_SEC) * 1000;   // until the file is read once
const me = { pid: process.pid, hubId: ID };           // what <id>.hub.json says
let unwritten = false;                                // <id>.hub.json does not say yet what me says
let quiet = false;                                    // lost, or stopped and forgotten: no more check-ins, wait for the end

async function call(base, method, url, body, ms = TIMEOUT_MS) {
    if (!base) return null;
    const ctl = new AbortController();
    const t = setTimeout(() => ctl.abort(), ms);
    try {
        const headers = body ? { 'content-type': 'application/json' } : {};
        // the app key the hub wants with every write (12-22): client.js's own rule, to the hub only - never to the status helper
        const key = k && base === k.hub ? hubKey() : null;
        if (key) headers['x-hub-key'] = key;
        const r = await fetch(base.replace(/\/+$/, '') + url, { method, signal: ctl.signal, headers,
            ...(body ? { body: JSON.stringify(body) } : {}) });
        let b = null;
        try { b = await r.json(); } catch { }
        return { status: r.status, body: b };
    } catch { return null; } finally { clearTimeout(t); }
}

/** Writes its own file. Windows refuses to replace a file that somebody has open, and Update-HubClaim opens this one at
 *  every call: so a few tries, a moment apart, and when all are refused, again at every later look (tick) - a stop, another
 *  id or a lost turn is news only once. */
async function writeMine() {
    for (let i = 0; i < WRITE_TRIES; i++) {
        if (i) await new Promise(res => setTimeout(res, WRITE_RETRY_MS));
        try { fs.writeFileSync(MINE_TMP, JSON.stringify(me)); fs.renameSync(MINE_TMP, MINE); unwritten = false; return; } catch { }
    }
    unwritten = true;
}

/** -> 'gone' (deleted), or true (read; k and untilMs updated), or false (half-written: keep the last). */
function readFile() {
    let text;
    try { text = fs.readFileSync(FILE, 'utf8'); } catch (e) { return e && e.code === 'ENOENT' ? 'gone' : false; }
    try {
        const v = JSON.parse(text.replace(/^\uFEFF/, ''));
        const u = Date.parse(v && v.until);
        if (!v || !Number.isFinite(u)) return false;
        k = v; untilMs = u;
        return true;
    } catch { return false; }
}

const note = body => (k && k.own ? call(k.status, 'POST', '/note', body) : Promise.resolve(null));

/** The done. One that gets no answer (the hub busy for a moment, or restarting) is sent again, up to DONE_RETRIES more times,
 *  DONE_RETRY_MS apart (12-22, as client.js's release): without a done the turn ends only after 90 s of silence. This is
 *  the PowerShell callers' retry: Remove-HubClaim itself tries once and answers within its second. */
async function sendDone() {
    for (let i = 0; ; i++) {
        const r = await call(k && k.hub, 'POST', '/done', { id: me.hubId });
        if (r || i >= DONE_RETRIES || !(k && k.hub)) return r;
        await new Promise(res => setTimeout(res, DONE_RETRY_MS));
    }
}

async function finish(deleteFile) {
    clearInterval(timer);
    if (!me.lost) await sendDone();
    await note({ id: me.hubId, done: true });
    if (deleteFile) { try { fs.unlinkSync(FILE); } catch { } }
    for (const f of [MINE, MINE_TMP]) { try { fs.unlinkSync(f); } catch { } }
    process.exit(0);
}

let busy = false;
async function tick() {
    if (busy) return;
    busy = true;
    try {
        const f = readFile();
        if (f === 'gone') return await finish(false);
        if (Date.now() >= untilMs) return await finish(true);
        if (unwritten) await writeMine();
        if (quiet || !k) return;
        const r = await call(k.hub, 'POST', '/checkin', { id: me.hubId });
        if (r && r.status === 401) {   // 12-23: the app key is missing or wrong - a stop with that reason for Update-HubClaim
            if (!me.stop) { me.stop = true; me.stopWhy = NO_KEY_CHECKIN; await writeMine(); }
            return;
        }
        if (!(r && r.status === 200 && r.body)) return;
        if (r.body.stop) {
            if (!me.stop) {
                me.stop = true;
                if (typeof r.body.why === 'string' && r.body.why.trim()) me.stopWhy = r.body.why.trim().slice(0, 200);   // the hub's words for Update-HubClaim
                await writeMine();
            }
            return;
        }
        if (!r.body.askAgain) return;
        if (me.stop) { quiet = true; return; }   // stopped, then forgotten: never ask again after a stop
        const a = await call(k.hub, 'POST', '/ask', k.ask, ASK_TIMEOUT_MS);
        if (a && a.status === 200 && a.body && a.body.ok === true && typeof a.body.id === 'string') {
            const old = me.hubId;
            me.hubId = a.body.id;
            await writeMine();
            // an own-order turn's helper is told, with the lease end: its until stays the claim's, not a rolling 10 min
            const lease = { until: new Date(untilMs).toISOString(), leaseSec: Number(k.leaseSec) > 0 ? Number(k.leaseSec) : leaseSec };
            if (k.note) await note({ id: me.hubId, ...k.note, replaces: old, ...lease });   // the status helper drops the forgotten grant now
        } else {
            me.lost = true; quiet = true; await writeMine();
        }
    } catch { } finally { busy = false; }
}

if (!ID || !/^[\w-]{1,64}$/.test(ID)) process.exit(2);
readFile();
writeMine();
const timer = setInterval(() => { tick(); }, CHECKIN_MS);
