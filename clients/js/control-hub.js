'use strict';
// GPU control hub client for Node 18+ (no packages). See docs/API.md.
//
//   const { ControlHub } = require('./control-hub.js');
//   const hub = new ControlHub({ app: 'Echo' });
//   await hub.register({ about: 'makes pictures', machines: ['pc'] });
//   await hub.withTurn('pc', 'picture 3', { pids: [process.pid] }, async signal => {
//       // work; stop soon after signal.aborted (the hub wants the machine back)
//   });
//
// The address: option url, else CONTROL_HUB_URL, else http://127.0.0.1:8070. The app key: option key, else
// CONTROL_HUB_KEY, else the file CONTROL_HUB_KEY_FILE, else app-key.txt in CONTROL_HUB_DATA or %LOCALAPPDATA%\ControlHub.
const fs = require('node:fs');
const path = require('node:path');

const sleep = ms => new Promise(r => setTimeout(r, ms));

function findKey() {
    if (process.env.CONTROL_HUB_KEY) return process.env.CONTROL_HUB_KEY.trim();
    const files = [process.env.CONTROL_HUB_KEY_FILE,
        process.env.CONTROL_HUB_DATA && path.join(process.env.CONTROL_HUB_DATA, 'app-key.txt'),
        process.env.LOCALAPPDATA && path.join(process.env.LOCALAPPDATA, 'ControlHub', 'app-key.txt')].filter(Boolean);
    for (const f of files) { try { const k = fs.readFileSync(f, 'utf8').trim(); if (k) return k; } catch { /* next */ } }
    return null;
}

class ControlHub {
    constructor({ app, url, key } = {}) {
        this.app = app;
        this.url = (url || process.env.CONTROL_HUB_URL || 'http://127.0.0.1:8070').replace(/\/+$/, '');
        this.key = key === undefined ? findKey() : key;
        /** After Ctrl+C or a closed console during withTurn (and the done that follows): the signal is raised again, so the
         *  program ends as it would have without the client. */
        this.reraise = sig => {
            // Windows can't send SIGHUP or SIGBREAK to a process (ENOSYS): end the program then, as the signal would have
            try { process.kill(process.pid, sig); } catch { process.exit(1); }
        };
    }

    async call(method, p, body, timeoutMs = 10000) {
        const headers = {};
        if (body !== undefined) headers['content-type'] = 'application/json';
        if (this.key) headers['x-hub-key'] = this.key;
        const r = await fetch(this.url + p, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(timeoutMs) });
        if (r.status === 401) throw new Error('the hub wants the app key (X-Hub-Key): set CONTROL_HUB_KEY or CONTROL_HUB_KEY_FILE');
        const text = await r.text();
        try { return text ? JSON.parse(text) : {}; } catch { return {}; }
    }

    register({ about = '', machines = [], services = [], kinds = [] } = {}) {
        return this.call('POST', '/register', { app: this.app, about, kinds, machines, services });
    }
    /** machine: a key, or an array of keys for several at once (all granted under one id, or none); stops: each
     *  machine's stop recipe by key ({ '192-0-2-10': { pids, units } }) for an array. report: what you can say about the job -
     *  { progress, etaSec, next: [{ detail, sec }] }, each optional (see reportFields). */
    ask(machine, detail, { pids = [], units = [], onlyIfFree = false, stops, report, uses, vramGb, ramGb, by, wait, anyOf } = {}) {
        const who = { ...(by ? { by } : {}), ...(wait ? { wait: true } : {}) };   // by: who of the app runs it; wait: join the line when busy
        // anyOf: whichever of these machines is free first (wait: the first that frees); stops: each one's stop recipe by key
        if (Array.isArray(anyOf) && anyOf.length) return this.call('POST', '/ask', { app: this.app, anyOf, detail, stop: { pids, units }, ...(stops ? { stops } : {}), onlyIfFree,
            ...reportFields(report), ...Object.fromEntries(Object.entries({ uses, vramGb, ramGb }).filter(([, v]) => v !== undefined && v !== null)), ...who });
        if (Array.isArray(machine)) return this.call('POST', '/ask', { app: this.app, machines: machine, detail, ...(stops ? { stops } : {}), onlyIfFree, ...reportFields(report), ...who });
        // uses 'gpu' | 'cpu' with vramGb / ramGb: share the machine with a job on the other part (docs/API.md)
        const need = Object.fromEntries(Object.entries({ uses, vramGb, ramGb }).filter(([, v]) => v !== undefined && v !== null));
        return this.call('POST', '/ask', { app: this.app, machine, detail, stop: { pids, units }, onlyIfFree, ...reportFields(report), ...need, ...who });
    }
    /** The address to reach target at: from This PC (default) or from another system (a cable between two systems).
     *  Ask again before each connection - it changes when a cable goes down or comes back. */
    async addressOf(target, from = 'pc') {
        const a = await this.call('GET', `/address?target=${encodeURIComponent(target)}&from=${encodeURIComponent(from)}`);
        if (!a.ok || !a.address) throw new Error(a.why || `the hub has no address for ${target}`);
        return a.address;
    }
    /** report: as for ask - progress text ("" clears), etaSec (seconds until done; 0 clears), next jobs ([] clears). */
    checkin(id, report) { return this.call('POST', '/checkin', { id, ...reportFields(report) }); }
    done(id) { return this.call('POST', '/done', { id }); }
    /** Holds up to 25 s while id waits in the line, and while its turn has started but the app it took over from is still
     *  being stopped: { waiting: false, machine, waitSec, checkInSec } - waitSec 0 means start now. */
    wait(id) { return this.call('POST', '/wait', { id }, 35000); }
    state() { return this.call('GET', '/state'); }

    /** In the hub's line with answer a: /wait until the turn starts (-> the grant), or the deadline (-> leaves the line with
     *  done, throws the why). A failed /wait is tried again; a hub that forgot the id is asked again (ask()). */
    async #inLine(a, deadline, retrySec, ask) {
        const pause = () => sleep(Math.min(1000, retrySec * 1000));
        while (a.waiting && a.id) {
            if (Date.now() >= deadline) {
                await this.done(a.id).catch(() => {});
                throw new Error(a.why || 'still waiting for the machine');
            }
            let w;
            try { w = await this.wait(a.id); } catch { await pause(); continue; }
            if (w.ok && w.waiting === false) return { ...a, ok: true, waiting: false, machine: w.machine, waitSec: w.waitSec || 0, checkInSec: w.checkInSec || a.checkInSec };
            if (w.askAgain) {
                const again = await ask();
                if (again.ok && again.id) return again;
                if (!(again.waiting && again.id)) throw new Error(again.why || 'the hub said no');
                a = again;
                continue;
            }
            if (w.ok && w.waiting) { a = { ...a, place: w.place, why: w.why || a.why }; continue; }
            await pause();   // a failed answer (the hub restarting): try again
        }
        return a;
    }

    /** Granted with a wait (a lower-ranked app is being stopped): returns when the work may start. A hub that answers
     *  liveWait holds /wait until the old holder is really gone - sooner than waitSec when it wraps up fast, later when its
     *  stop is slow; an older hub: waitSec is all there is. Ends early when signal aborts (the hub took the turn back). */
    async #untilStart(a, signal, stopped) {
        if (!(a.waitSec > 0)) return;
        if (!a.liveWait) { await sleep(a.waitSec * 1000); return; }
        const giveUp = Date.now() + (a.waitSec + 60) * 1000;   // a hub that keeps saying "not yet": start as an older client would
        while (Date.now() < giveUp && !signal.aborted) {
            const asked = Date.now();
            let w;
            try { w = await this.wait(a.id); } catch { await sleep(1000); continue; }
            if (w.stop) { stopped(w.why); return; }             // itself stopped meanwhile (taken over, the user's Stop): said at once
            if (w.askAgain || w.ok === false) return;           // the hub forgot the turn: the next check-in says so
            if (!w.waiting && !(w.waitSec > 0)) return;         // start now (w.why: a stop that failed - the old programs may still be there)
            if (Date.now() - asked < 1000) await sleep(1000);   // answered "not yet" at once (not held): no tight loop
        }
    }

    /** Ask for machine, wait while a lower-ranked app is stopped, run work(signal) while checking in, then give the turn
     *  back. signal aborts when the hub wants the machine back; report({ progress, etaSec, next }) - the second argument
     *  to work - goes with the next check-in. Busy or reserved: throws, or with waitBusySec waits in the hub's line until
     *  its turn (an older hub: asks again every retrySec) - over: leaves the line and throws; any other refusal throws at
     *  once. anyOf (in the options, machine null): whichever of these machines is free first. The check-ins start with
     *  the turn, also while it waits for the old holder to stop. signals: false leaves Ctrl+C and kills to the program. */
    async withTurn(machine, detail, { waitBusySec = 0, retrySec = 5, signals = true, ...stop } = {}, work) {
        const deadline = Date.now() + waitBusySec * 1000;
        const opts = waitBusySec > 0 ? { ...stop, wait: true } : stop;   // willing to wait: join the hub's line
        let a;
        for (;;) {
            a = await this.ask(machine, detail, opts);
            if (a.ok && a.id) break;
            if (a.waiting && a.id) { a = await this.#inLine(a, deadline, retrySec, () => this.ask(machine, detail, opts)); break; }
            // A hub with a line (liveWait) that answers neither granted nor waiting has said no for good (Game mode, too many
            // waiting). An older hub: only busy or reserved is worth asking again; anything else won't change.
            if (a.liveWait || !(a.busy || a.reservedBy) || Date.now() >= deadline) throw new Error(a.why || 'the hub said no');
            await sleep(Math.min(retrySec * 1000, Math.max(0, deadline - Date.now())));
        }
        const ctl = new AbortController();
        let pending = null;
        const report = r => { pending = { ...(pending || {}), ...reportFields(r) }; };
        const timer = setInterval(async () => {
            const send = pending;
            pending = null;
            try {
                const c = await this.checkin(a.id, send);
                if (c.stop || c.askAgain || c.ok === false) ctl.abort(new Error(c.why || 'the hub wants the machine back'));
            } catch { pending = { ...(send || {}), ...(pending || {}) }; /* the next check-in tries again, report and all */ }
        }, Math.max(1, a.checkInSec || 30) * 1000);
        // Ctrl+C, a closed console, a kill: the default would end the program before the finally below ran, and the hub would
        // hold the machine until 90 s of silence. So: abort the work, say done, then raise the signal again. Only where the
        // program has no handler of its own for that signal (signals: false: never).
        const hooks = [];
        const unhook = () => { for (const [s, f] of hooks.splice(0)) process.removeListener(s, f); };
        if (signals !== false) for (const s of ['SIGINT', 'SIGTERM', 'SIGHUP', 'SIGBREAK']) {
            if (process.listenerCount(s) > 0) continue;
            const f = () => {
                unhook();
                clearInterval(timer);
                ctl.abort(new Error(`stopped by ${s}`));
                this.call('POST', '/done', { id: a.id }, 2000).catch(() => {}).finally(() => this.reraise(s));
            };
            hooks.push([s, f]);
            process.once(s, f);
        }
        try {
            // checking in meanwhile: a stop in this time is heard (from /wait at once, else from the next check-in)
            await this.#untilStart(a, ctl.signal, why => ctl.abort(new Error(why || 'the hub wants the machine back')));
            if (ctl.signal.aborted) throw ctl.signal.reason;
            return await work(ctl.signal, report);
        } finally {
            unhook();
            clearInterval(timer);
            await this.done(a.id).catch(() => {});
        }
    }
}

/** The report fields that were given ("", 0 and [] are kept: they clear a value at the hub). */
function reportFields(r) {
    const out = {};
    for (const k of ['progress', 'etaSec', 'next']) if (r && r[k] !== undefined && r[k] !== null) out[k] = r[k];
    return out;
}

module.exports = { ControlHub };
