// "Seat": the one helper every tool and test script uses to wait for, hold and hand back a machine on the control hub.
//   const { Seat } = require('<hub folder>/seat.js');
//   const seat = new Seat({ machine: '192-0-2-10', by: 'my script', what: 'batch 12', level: 'alpha-batch' });
//   if (await seat.take({ maxWaitMs: 3600e3 })) { try { ...work, check seat.stop between jobs... } finally { await seat.release(); } }
// Or from a command line, any script under a claim:
//   node <hub folder>\seat.js --machine 192-0-2-10 --level alpha-batch --what "batch 12" -- <command> [args...]
// Never throws on a dead hub: it keeps what it holds until the claim's own end and takes nothing new.
// While it holds, it looks twice a second whether the hub said stop at the claim's own check-ins (every 5 s), and renews at once.
// A kind registered with ownOrder also looks at its own-order helper's /state (the shared state cache: never waits, and asks at most
// every 2 s); no other kind ever asks that helper (12-31). When someone else asks for its machine at 90 or more (an app ranked high enough) and above its own level, it renews
// at once instead of at its next renewal (up to 60 s away), so it hears "stop now" within seconds (final review I1). The
// hub's answer still decides. A take that gives up (its max wait, its signal) ends the waiter the hub keeps for it.
// An app may give its seats a way to start that helper (startHub). It is called only when nothing listens at its address (the connection is refused), at most once a
// minute per process: a slow or busy helper never gets a second copy (L4 item 11).
const os = require('node:os');
const fs = require('node:fs');
const net = require('node:net');
const path = require('node:path');
const { spawn } = require('node:child_process');
const client = require('./client.js');
const { appFor } = require('./hub-apps.js');
const { env } = require('./hub-env.js');
const { shared: sharedState } = require('./state-cache.js');

const START_HUB_EVERY_MS = 60000;   // per process: every seat in it together
const HUB_LOOK_MS = 2000;           // the look at the hub's port; no answer in this time = not known down
const MAX_POLL_MS = 30000;   // the hub keeps a waiter 90 s after its last try
const RANK = { null: 0, 'at-next-save': 1, now: 2 };
const ASK_NOW_LEVEL = 90;    // an asker at this level or more, and above the seat's own, makes the seat ask the hub at once
// A held seat looks at /state this often. The cache asks the hub at most every 2 s whatever this is, so 500 ms costs the hub
// nothing more and takes the worst case from about 4 s to about 3 s (fw re-review M2).
const PEEK_MS = 500;
const EARLY_RENEW_GAP_MS = 5000;   // at most one early renewal per 5 s while the same asker stays

// The level table: a kind's number is its entry in pinApps ([{app: <kind>, name, level}]) of the helper's /state answer. It is
// read from the very answer a seat is looking at and never kept, so a helper that changes its table is followed at once, and
// before the first answer nothing needs a number. hub_client.py has the same rules (test/levels.test.js, test/test_levels.py).
const tableOf = s => (s && Array.isArray(s.pinApps) ? s.pinApps : []).filter(e => e && typeof e.app === 'string');
/** The table's entry for this kind, if it has a number there. */
const numbered = (s, kind) => tableOf(s).find(e => e.app === kind && Number.isFinite(e.level));
const digits = l => typeof l === 'string' && /^[0-9]+$/.test(l);

/** A level's number: a kind's from the table, a number (or a text of digits only) itself; NaN when unknown. */
function levelNumber(state, l) {
    const e = numbered(state, l);
    return e ? e.level : typeof l === 'number' || digits(l) ? Number(l) : NaN;
}

/** A level's kind: a text is the kind itself, in the table or not; a number (or a text of digits only that is no kind in the
 *  table) is the kind that has this number there. undefined: it has no name. */
function kindName(state, l) {
    if (typeof l === 'string' && (!digits(l) || tableOf(state).some(e => e.app === l))) return l;
    const n = levelNumber(state, l), e = tableOf(state).find(x => Number.isFinite(x.level) && x.level === n);
    return e ? e.app : undefined;
}

/** Is this reservation for the app of this kind? One that names the hub's app (hubApp): when it lists the kind (kinds), or
 *  the kind is registered to that app - never by its `app`, which is only the app's first kind or its name in small letters.
 *  An older one without hubApp names the kind itself. */
function ownPin(pin, name) {
    if (!(typeof pin.hubApp === 'string' && pin.hubApp)) return pin.app === name;
    if (name === undefined) return false;
    if (Array.isArray(pin.kinds) && pin.kinds.includes(name)) return true;
    return appFor(name).app.toLowerCase() === pin.hubApp.toLowerCase();
}

/** The asker in state.machines[machine] (its hand-over note `want`, or a ready waiter / want in `waiting`) that the hub would tell this
 *  seat to stop for NOW: not this seat's own `by`, level 90 or more and above the seat's level. null when there is none, and
 *  when the seat's kind has no number in this answer. */
function nowAsker(state, machine, by, level) {
    const m = state.machines[machine], own = levelNumber(state, level);
    if (!m || typeof m !== 'object') return null;
    const askers = (m.want ? [m.want] : []).concat(Array.isArray(m.waiting) ? m.waiting.filter(w => w && w.ready === true) : []);
    return askers.find(a => a && a.by !== by && levelNumber(state, a.level) >= ASK_NOW_LEVEL && levelNumber(state, a.level) > own) || null;
}

/** Hub app: why the hub's /state says this seat must stop now, or null. state is the hub's /state body; seat {id, machine, level}
 *  (level a kind or a number: compared as the kind, kindName). It is a hit when
 *  - a stop (state.stops) has the seat's grant as its target (the id the hub has now for seat.id) and isn't 'stopped' yet, or
 *  - a stop-hold for the seat's app on the seat's machine is still running (stop.app is the kind; only a kind with a number
 *    in the answer's table hears one), or
 *  - the seat's machine is pinned (machines[m].pin, else state.pins) to another app (ownPin).
 *  The words are the hub's own renew ones: 'stopped from the control hub by <by>' / 'pinned to <app> by <by>'. A /state without
 *  pins or stops (an older hub) is never a hit. */
function hubStopFor(state, seat, nowMs = Date.now()) {
    if (!state || typeof state !== 'object' || !seat) return null;
    const name = kindName(state, seat.level);   // undefined for a number without a name: then no pin is "its own"
    const m = state.machines && typeof state.machines === 'object' ? state.machines[seat.machine] : null;
    let pin = m && m.pin && typeof m.pin === 'object' ? m.pin : null;
    if (!pin && Array.isArray(state.pins)) pin = state.pins.find(p => p && p.machine === seat.machine) || null;
    if (pin && !ownPin(pin, name)) return `pinned to ${pin.app} by ${pin.by}`;
    const hubId = client._hubIdOf(seat.id);   // the id the hub has now: another one after it restarted and the keeper asked again
    for (const s of Array.isArray(state.stops) ? state.stops : []) {
        if (!s) continue;
        const own = s.target === hubId && s.status !== 'stopped';
        const until = Date.parse(s.until);
        const hold = s.machine === seat.machine && !!numbered(state, name) && s.app === name && !(Number.isFinite(until) && until <= nowMs);
        if (own || hold) return `stopped from the control hub by ${s.by}`;
    }
    return null;
}

/** The holder a refusal named: the status helper's {by, ...} (its by), or the hub's app name; null when it named none. */
const holderOf = r => (r && r.holder && typeof r.holder === 'object' ? String(r.holder.by ?? '') : r && typeof r.holder === 'string' && r.holder ? r.holder : null);

/** Does /state.machines[x] show the machine without a holder, and without `by` among the holders that did not ask through
 *  the hub? Never while the hub says it can't tell (the hub not answering: an entry with unknown). */
function seemsFree(m, by) {
    if (!m || typeof m !== 'object' || m.holder) return false;
    return !(Array.isArray(m.implicit) ? m.implicit : []).some(h => h && (h.unknown === true || h.by === by));
}

/** p, or ABORTED as soon as the signal fires (p keeps running). */
const ABORTED = Symbol('aborted');
const untilAborted = (p, signal) => !signal ? p : signal.aborted ? Promise.resolve(ABORTED) : new Promise((resolve, reject) => {
    const on = () => resolve(ABORTED);
    signal.addEventListener('abort', on, { once: true });
    p.then(v => { signal.removeEventListener('abort', on); resolve(v); }, e => { signal.removeEventListener('abort', on); reject(e); });
});

const sleepMs = (ms, signal) => new Promise(resolve => {
    if (signal && signal.aborted) return resolve();
    let timer;
    const done = () => { clearTimeout(timer); if (signal) signal.removeEventListener('abort', done); resolve(); };
    timer = setTimeout(done, ms);
    if (signal) signal.addEventListener('abort', done, { once: true });
});

/** May an app start its real own-order helper now? Only when that helper's real address is the one asked: tests point
 *  CONTROL_HUB_STATUS_URL elsewhere and must never start it. For the app's own start function (startHub). A seat never starts
 *  the Control hub (it starts at sign-in). */
function hubStartAllowed() {
    const url = (env('STATUS_URL')).replace(/\/+$/, '');
    if (!url) return !process.env.NODE_TEST_CONTEXT;   // under node --test with no address: client.js's address is dead, start nothing
    return url === 'http://127.0.0.1:8072';
}
/** true only when nothing listens at the status helper's address (connection refused). A connection, a timeout or any other
 *  error = not known down. Never rejects. */
function hubRefused() {
    let u;
    try { u = new URL(client._statusBase()); } catch { return Promise.resolve(false); }
    return new Promise(resolve => {
        const sock = net.connect({ host: u.hostname.replace(/^\[|\]$/g, ''), port: Number(u.port) || 80 });   // [::1] -> ::1
        const done = down => { clearTimeout(timer); sock.destroy(); resolve(down); };
        const timer = setTimeout(() => done(false), HUB_LOOK_MS);
        sock.once('connect', () => done(false));
        sock.once('error', e => done(!!e && e.code === 'ECONNREFUSED'));
    });
}
let lastHubStartAt = -Infinity;   // this process's last start (all seats)
let hubLook = null;               // the look in progress (one at a time)

class Seat {
    constructor(opts = {}) {
        this.uses = opts.uses; this.vramGb = opts.vramGb; this.ramGb = opts.ramGb;   // only the GPU or the CPU (12-17)
        // machine "192-0-2-10,192-0-2-20" (or anyOf): whichever is free first (12-20); this.machine becomes the one granted
        const many = Array.isArray(opts.anyOf) ? opts.anyOf : String(opts.machine || '').split(',').map(x => x.trim()).filter(Boolean);
        this.anyOf = many.length > 1 ? many : null;
        this.machine = this.anyOf ? this.anyOf[0] : opts.machine;
        this.by = opts.by;
        this.what = opts.what;
        this.level = opts.level;
        this.leaseSec = opts.leaseSec || 180;
        this.quietOk = opts.quietOk === true;
        this.own = opts.own;   // fields for the app's own-order helper, as they are
        this.log = opts.log || (() => {});
        this.startHub = opts.startHub || null;   // how this seat's app starts its own-order helper; none: the seat waits until it answers
        // Cut-over 12-13: at most every 10 s (the hub counts a grant gone after missed check-ins; the app's own-order advice comes with renewals)
        this.renewMs = opts.renewMs || Math.max(5000, Math.min(this.leaseSec * 1000 / 3, 10000));   // renewMs: for tests
        this._recipe = null;      // {pids, units}: how the hub may force-stop this work (setStopRecipe), sent with the next renewal
        this._recipeSent = false;
        this.held = false;
        this.id = null;
        this.stop = null;
        this.stopWhy = null;
        this._until = 0;
        this._progress = undefined;
        this._timer = null;
        this._renewing = null;
        this._released = false;
        this._onStop = [];
        this.refusal = null;   // the hub's reason when it refused for good (unknown machine or level)
        this._cache = opts.stateCache || sharedState;   // stateCache: for tests ({now()} like state-cache.js)
        this._peekTimer = null;
        this._earlyAt = -Infinity;
    }

    static resume(opts = {}) {
        const s = new Seat(opts);
        s.id = opts.id;
        const until = typeof opts.until === 'number' ? opts.until : Date.parse(opts.until);
        s._until = until > 0 ? until : Date.now() + s.leaseSec * 1000;   // unreadable: one hub blip must not stop work
        s.held = !!s.id;
        if (s.held) { s._schedule(); s._watch(); }
        return s;
    }

    /** -> true (held) | false (gave up or aborted). The first try always happens. */
    async take({ maxWaitMs = Infinity, pollMs = MAX_POLL_MS, signal } = {}) {
        if (this.held) return true;
        const poll = Math.max(10, Math.min(pollMs, MAX_POLL_MS));
        const t0 = Date.now();
        let lastReason = null;
        let waiterId = null;   // the waiter the hub keeps for this take (a queued refusal names it; an older hub names none)
        let downTries = 0;     // "hub down" answers in a row (12-22): the next pause is 1, 2, 4 ... s, never more than the normal one
        this._released = false;
        this.refusal = null;
        for (;;) {
            const r = await client.claim({ machine: this.machine, anyOf: this.anyOf || undefined, by: this.by, what: this.what, level: this.level,
                uses: this.uses, vramGb: this.vramGb, ramGb: this.ramGb,
                leaseSec: this.leaseSec, quietOk: this.quietOk, own: this.own,
                wait: maxWaitMs === 0 ? undefined : true,   // willing to wait: the hub's waiting line (12-20)
                queue: maxWaitMs === 0 ? false : undefined });   // one try: a refusal must not leave a waiter behind
            if (r.waiterId) waiterId = r.waiterId;
            if (r.granted) return this._hold(r);
            if (r.waiting && r.hubWaitId) {
                const got = await this._inLine(r, t0, maxWaitMs, signal);
                if (got !== null) return got;
                continue;   // the hub forgot the waiter (restart): ask again
            }
            if (r.permanent) { this.refusal = r.reason; this.log(`refused for good: ${r.reason}`); return false; }
            if (r.reason !== lastReason) { lastReason = r.reason; this.log(`waiting for ${this.machine}: ${r.reason}`); }
            if (r.reason === 'hub down' && this.startHub && this._ownOrder() === true) this._maybeStartHub();
            // A hub restart takes about 10 s: after "hub down" the next tries come after 1, 2, 4 ... s instead of the whole
            // pause at once; any other answer and it is the normal pause again.
            downTries = r.reason === 'hub down' ? downTries + 1 : 0;
            const pause = downTries ? Math.min(poll, 1000 * 2 ** (downTries - 1)) : poll;
            const left = maxWaitMs - (Date.now() - t0);
            if (left <= 0 || (signal && signal.aborted)) return this._stopWaiting(waiterId);
            await this._pause(Math.min(pause, left), signal, holderOf(r));
            if (signal && signal.aborted) return this._stopWaiting(waiterId);
        }
    }

    /** The pause before a waiting seat asks again (12-22: a kind with its own order never joins the hub's line, so it waits by
     *  asking again, and a machine freed early in the pause stood unused for up to 30 s). When the refusal named a holder
     *  (by; null: none named, a plain pause), the pause ends as soon as the state cache (it asks the hub at most every 2 s)
     *  shows one of the seat's machines without it - after it showed them held in this same pause (seen). So there is one
     *  early try per sighting: when that try is refused too, the next pause starts over and must first see the machine
     *  held again, and the seat can never ask fast. A cache that shows it free from the start (the grant is seconds old
     *  and not in /state yet, or the answer is older than the refusal) starts no early try. */
    _pause(ms, signal, by) {
        if (by === null || this._ownOrder() === false) return sleepMs(ms, signal);
        const machines = this.anyOf || [this.machine];
        return new Promise(resolve => {
            if (signal && signal.aborted) return resolve();
            let timer = null, peek = null, seen = false;
            const done = () => { clearTimeout(timer); clearInterval(peek); if (signal) signal.removeEventListener('abort', done); resolve(); };
            timer = setTimeout(done, ms);
            peek = setInterval(() => {
                let s = null;
                try { s = this._cache.now(); } catch { s = null; }
                if (!s || !s.machines) return;
                if (!machines.some(m => seemsFree(s.machines[m], by))) { seen = true; return; }
                if (!seen) return;
                try { this.log(`${machines.join(' or ')} looks free: asking again now`); } catch { /* a caller's log must not end the wait */ }
                done();
            }, PEEK_MS);
            if (signal) signal.addEventListener('abort', done, { once: true });
        });
    }

    /** The claim is ours (r: a granted claim). -> true. */
    _hold(r) {
        this.id = r.id;
        if (r.machine) this.machine = r.machine;
        this._until = Date.parse(r.until) || (Date.now() + this.leaseSec * 1000);
        this.held = true;
        this.stop = null;
        this.stopWhy = null;
        this.log(`holding ${this.machine}`);
        this._schedule();
        this._watch();
        return true;
    }

    /** In the hub's waiting line (r: a waiting claim): /wait until the turn starts (-> true), the max wait or the signal
     *  (-> leaves the line, false), or the hub forgetting it (-> null: claim again). Says its place when it changes. */
    async _inLine(r, t0, maxWaitMs, signal) {
        const id = r.hubWaitId;
        let place = r.place, reason = r.reason, said = null;
        const nth = n => n + (n % 100 >= 11 && n % 100 <= 13 ? 'th' : ({ 1: 'st', 2: 'nd', 3: 'rd' }[n % 10] || 'th'));
        for (;;) {
            const line = `in line for ${this.anyOf ? this.anyOf.join(' or ') : this.machine}: ${place ? nth(place) : '?'} - ${reason}`;
            if (line !== said) { said = line; this.log(line); }
            if (maxWaitMs - (Date.now() - t0) <= 0 || (signal && signal.aborted)) {
                try { await client.leaveLine(id); } catch { /* the hub drops a silent waiter after 90 s */ }
                return this._stopWaiting(null);
            }
            const asked = Date.now();
            const pending = client.waitTurn(id);
            const w = await untilAborted(pending, signal);
            if (w === ABORTED) {
                // Ctrl+C mid-/wait: leave now; a turn that this very /wait still hands over is released when it lands
                pending.then(v => { if (v && v.granted) client.release(v.id).catch(() => {}); }, () => {});
                try { await client.leaveLine(id); } catch { /* the hub drops a silent waiter after 90 s */ }
                return this._stopWaiting(null);
            }
            if (w.granted) return this._hold(w);
            if (w.askAgain) return null;
            if (w.waiting) { place = w.place; reason = w.reason; }
            // a hub that answers at once (or not at all): don't spin
            if (Date.now() - asked < 1000) await sleepMs(Math.min(1000, Math.max(10, maxWaitMs - (Date.now() - t0))), signal);
        }
    }

    /** A take that gives up (its max wait, its signal) ends the waiter the hub keeps for it at once, so lower apps are not
     *  held back by "waiting first" for up to 90 s (final review m5). A hub that doesn't answer: it ends by itself 90 s after
     *  the last try. It also lets a look at the hub's port in flight finish (L4 fix round 1, review m2): a one-try seat
     *  whose process ends at once (runCli's process.exit) still starts a down hub. Node gets a refused connect in about a
     *  millisecond; the look gives up after HUB_LOOK_MS at most. -> false. */
    async _stopWaiting(waiterId) {
        if (waiterId) { try { await client.unwant(waiterId); } catch { /* it ends by itself */ } }
        if (hubLook) { try { await hubLook; } catch { /* never rejects */ } }
        return false;
    }

    /** The hub didn't answer: start it only when nothing listens at its address, at most once a minute per process. The
     *  take doesn't wait for this. -> a promise of true (started now) or false. Never rejects. */
    _maybeStartHub() {
        if (hubLook) return hubLook;
        if (Date.now() - lastHubStartAt < START_HUB_EVERY_MS) return Promise.resolve(false);
        const look = (async () => {
            try {
                if (!(await hubRefused())) return false;   // something listens: slow or busy, not down
                lastHubStartAt = Date.now();
                this.log("hub down (nothing listens at its address): starting it");
                try { await this.startHub(); } catch { /* the next try, a minute on, starts it again */ }
                return true;
            } catch { return false; }
        })();
        hubLook = look;
        look.then(() => { if (hubLook === look) hubLook = null; });
        return look;
    }

    progress(text) { this._progress = text; }
    /** The job's expected finish, seconds from now (12-17): sent with the next renewal, counted down to it; 0 clears it. */
    eta(sec) { this._eta = { sec, at: Date.now() }; }
    /** The jobs this work runs next on the machine ([{detail, sec?}]): sent with the next renewal; [] clears it. */
    next(list) { this._next = list; }

    /** How the hub may force-stop this work, e.g. {pids: [child pid]} once the command runs (cut-over 12-13); sent with a renewal
     *  right away. A part left out keeps what was set before (the child's pids and a HUB-UNITS line's units). Never throws. */
    setStopRecipe(recipe) {
        if (!recipe || typeof recipe !== 'object') return;
        const old = this._recipe || { pids: [], units: [] };
        this._recipe = { pids: Array.isArray(recipe.pids) ? recipe.pids : old.pids, units: Array.isArray(recipe.units) ? recipe.units : old.units };
        this._recipeSent = false;
        if (this.held) this._renewNow().catch(() => {});
    }

    onStop(fn) {
        this._onStop.push(fn);
        if (this.stop === 'now') { try { fn(this.stop, this.stopWhy); } catch { /* a callback never breaks the seat */ } }   // already stopped: at once
    }

    _setStop(stop, why) {
        if ((RANK[stop] || 0) <= (RANK[this.stop] || 0)) return;
        const first = stop === 'now';
        this.stop = stop;
        this.stopWhy = why || (stop === 'now' ? 'asked to stop now' : 'asked to stop at the next save');
        this.log(`stop ${stop}: ${this.stopWhy}`);
        if (first) for (const fn of this._onStop) { try { fn(this.stop, this.stopWhy); } catch { /* a callback never breaks the seat */ } }
    }

    _schedule() {
        clearTimeout(this._timer);
        if (!this.held || this._released) return;
        this._timer = setTimeout(() => { this._renewNow().catch(() => {}).then(() => this._schedule()); }, this.renewMs);
        if (this._timer.unref) this._timer.unref();
    }

    /** true: a kind with its own order (it deals with the own-order helper); false: the hub alone; undefined: not known here. */
    _ownOrder() { return client._ownOrderOf(this.id, this.level); }

    /** While held: two looks a second (_peek; never waits). */
    _watch() {
        if (this._peekTimer || !this.held || this._released) return;
        this._peekTimer = setInterval(() => this._peek(), PEEK_MS);
        if (this._peekTimer.unref) this._peekTimer.unref();
    }

    _unwatch() {
        clearInterval(this._peekTimer);
        this._peekTimer = null;
    }

    /** Someone at 90 or more above us asks for our machine: renew now (at most once per 5 s), so the hub's "stop now"
     *  comes within seconds instead of at the next renewal. Only brings the renewal forward: the hub's answer decides. */
    _peek() {
        if (!this.held || this._released) { this._unwatch(); return; }
        if (this.stop === 'now') return;
        if (this._ownOrder() === false) {   // the hub alone: a stop its keeper heard at a check-in
            if (client._stopHeard(this.id)) this._renewNow().catch(() => {});
            return;
        }
        let s = null;
        try { s = this._cache.now(); } catch { s = null; }
        const a = s && s.machines ? nowAsker(s, this.machine, this.by, this.level) : null;
        const hubStop = a ? null : hubStopFor(s, this);   // hub app: a stop or a pin in /state
        // cut-over 12-13: the status helper's stop advice for this seat's grant (a want, a ready waiter, its quiet time is over)
        const adv = a || hubStop || !s || !s.advice || typeof s.advice !== 'object' ? null : s.advice[client._hubIdOf(this.id)];
        if (!a && !hubStop && !(adv && adv.stop)) return;
        const t = Date.now();
        if (t - this._earlyAt < EARLY_RENEW_GAP_MS) return;
        this._earlyAt = t;
        try { this.log(a ? `${a.by} asks for ${this.machine}: asking the hub now instead of at the next renewal` : `${hubStop || adv.why || adv.stop} (hub /state): asking the hub now instead of at the next renewal`); } catch { /* a caller's log must not end a held claim */ }
        this._renewNow().catch(() => {});
    }

    _renewNow() {
        if (!this.held) return Promise.resolve();
        if (!this._renewing) {
            this._renewing = (async () => {
                const recipe = this._recipe && !this._recipeSent ? this._recipe : undefined;
                const eta = this._eta, next = this._next;
                const report = {
                    ...(eta ? { etaSec: eta.sec === 0 ? 0 : Math.max(1, Math.round(eta.sec - (Date.now() - eta.at) / 1000)) } : {}),
                    ...(next !== undefined ? { next } : {}),
                };
                const r = await client.renew(this.id, this._progress, recipe, Object.keys(report).length ? report : undefined);
                if (r.ok) {   // sent (the hub keeps it until a new one): only a newer line goes again
                    if (this._eta === eta) this._eta = null;
                    if (this._next === next) this._next = undefined;
                    if (r.reportRefused) this.log(`the hub did not take the report: ${r.reportRefused}`);
                }
                if (!this.held) return;
                if (r.ok && recipe) {
                    if (this._recipe === recipe) this._recipeSent = true;   // one set meanwhile (setStopRecipe) goes with the next renewal
                    if (r.recipeRefused) this.log(`the hub can't force-stop this work: ${r.recipeRefused}`);
                }
                if (r.ok) {
                    if (r.until) this._until = Date.parse(r.until) || this._until;
                    if (r.stop) this._setStop(r.stop, r.why);
                } else if (r.lost) {
                    this.held = false;
                    this._setStop('now', 'claim lost');
                } else if (Date.now() >= this._until) {
                    this.held = false;
                    this._setStop('now', "hub down past the claim's until");
                }
            })().finally(() => { this._renewing = null; });
        }
        return this._renewing;
    }

    /** Renews right now. -> '' when held and nobody asked us to stop, else the reason in plain words. */
    async mayStartJob() {
        if (this.held) { try { await this._renewNow(); } catch { /* counts as a hub that did not answer */ } }
        if (this.stop) return this.stopWhy;
        return this.held ? '' : 'not holding a machine';
    }

    /** Hands the machine back. Never throws; safe to call twice. */
    async release() {
        clearTimeout(this._timer);
        this._timer = null;
        this._unwatch();
        const id = this.id;
        const wasReleased = this._released;
        this._released = true;
        this.held = false;
        if (!id || wasReleased) return;
        try {
            const r = await client.release(id);
            if (!r.ok && r.reason === 'hub down') this.log('hub down: the claim ends by itself with its lease');
        } catch { /* the claim ends with its lease */ }
    }
}

// ---------------------------------------------------------------- command line

function parseArgs(argv) {
    const o = { lease: 180, quietOk: false, maxWaitMin: 600, stopGraceSec: 300, by: null, renewSec: null, units: [], cmd: [] };
    const i = argv.indexOf('--');
    const head = i < 0 ? argv : argv.slice(0, i);
    o.cmd = i < 0 ? [] : argv.slice(i + 1);
    for (let k = 0; k < head.length; k++) {
        const a = head[k];
        const v = () => head[++k];
        if (a === '--machine') o.machine = v();
        else if (a === '--level') o.level = v();
        else if (a === '--what') o.what = v();
        else if (a === '--by') o.by = v();
        else if (a === '--lease') o.lease = Number(v());
        else if (a === '--max-wait-min') o.maxWaitMin = Number(v());
        else if (a === '--renew-sec') o.renewSec = Number(v());
        else if (a === '--stop-grace-sec') o.stopGraceSec = Number(v());
        else if (a === '--quiet-ok') o.quietOk = true;
        else if (a === '--unit') o.units.push(v());            // a systemd user service the command starts on the other system (12-20)
        else if (a === '--uses') o.uses = v();               // gpu | cpu | all (12-17): only that part of the machine
        else if (a === '--vram-gb') o.vramGb = Number(v());   // with --uses gpu: the VRAM it needs at most
        else if (a === '--ram-gb') o.ramGb = Number(v());     // with --uses gpu or cpu: the RAM it needs at most
        else throw new Error(`unknown option ${a}`);
    }
    if (!o.machine || !o.level || !o.cmd.length) throw new Error('need --machine, --level and a command after --');
    return o;
}

function killTree(child) {
    if (!child || child.exitCode !== null || child.pid === undefined) return;
    if (process.platform === 'win32') {
        try { spawn('taskkill', ['/pid', String(child.pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true }).on('error', () => {}); } catch { /* gone */ }
    } else {
        try { process.kill(-child.pid, 'SIGKILL'); } catch { try { child.kill('SIGKILL'); } catch { /* gone */ } }
    }
}

// ---- ssh: a stop must reach the remote side too (task K)
// ssh options that take a value (the next word); everything else starting with - is a flag.
const SSH_VALUE_OPTS = new Set(['-B', '-b', '-c', '-D', '-E', '-e', '-F', '-I', '-i', '-J', '-L', '-l', '-m', '-O', '-o', '-p', '-Q', '-R', '-S', '-W', '-w']);
// Options a remote kill must not repeat (tty, no-command, forwarding, background, multiplexing control).
const SSH_NO_KILL_OPTS = new Set(['-t', '-T', '-N', '-f', '-n', '-L', '-R', '-D', '-W', '-w', '-O', '-M', '-S', '-s', '-x', '-X', '-Y', '-y']);
const envMs = (name, dflt) => { const n = Number(process.env[name]); return Number.isFinite(n) && n >= 0 && process.env[name] !== undefined && process.env[name] !== '' ? n : dflt; };

/** ssh <options> <host> <remote command...> -> { opts (before the host), host, remote (array of words) }; null when the
 *  command is not ssh or has no remote command (an interactive login can't be wrapped). cmd[0]: ssh or ssh.exe, any path. */
function parseSsh(cmd) {
    if (!cmd || !cmd.length || !/^ssh(\.exe)?$/i.test(path.basename(cmd[0]))) return null;
    const opts = [];
    let k = 1;
    for (; k < cmd.length; k++) {
        const a = cmd[k];
        if (a === '--') { k++; break; }
        if (!a.startsWith('-') || a === '-') break;
        opts.push(a);
        if (SSH_VALUE_OPTS.has(a) && k + 1 < cmd.length) opts.push(cmd[++k]);
        else if (a.length > 2 && a[1] !== '-') {   // combined short flags: "-Np 22" ends in a value option, don't guess
            const j = [...a].findIndex((c, i) => i > 1 && SSH_VALUE_OPTS.has('-' + c));
            if (j === a.length - 1) return null;
        }   // "-p 22"; "-p22" is one word and needs nothing
    }
    const host = cmd[k];
    const remote = cmd.slice(k + 1);
    if (!host || !remote.length) return null;
    if (remote[0].startsWith('-')) return null;   // ssh takes options after the host too ("ssh host -t cmd"): not wrapped, as before
    return { opts, host, remote };
}

const shQuote = s => "'" + String(s).replace(/'/g, "'\\''") + "'";

// 12-22: a connection that went dead (the other system asleep, the cable out) ends ssh after about 45 s instead of holding the
// claim with no limit. Each is added only when the caller's own options don't set it.
const SSH_KEEP_ALIVE = Object.freeze([['ServerAliveInterval', '15'], ['ServerAliveCountMax', '3']]);
/** Do these ssh options set `name` already ("-o Name=v", "-o 'Name v'", "-oName=v"; ssh reads the name in any case)? */
function sshOptSet(opts, name) {
    const re = new RegExp('^\\s*' + name + '\\s*[=\\s]', 'i');
    return opts.some((o, i) => (o === '-o' ? re.test(String(opts[i + 1] ?? '')) : /^-o./.test(o) && re.test(o.slice(2))));
}

/** The ssh command line that runs the remote command in its own session and process group and says its pgid on stderr. */
function wrapSsh(p) {
    const inner = 'echo SEAT_PGID=$$ >&2; ' + p.remote.join(' ');
    const alive = SSH_KEEP_ALIVE.filter(([name]) => !sshOptSet(p.opts, name)).flatMap(([name, v]) => ['-o', `${name}=${v}`]);
    // The outer string is read by the remote login shell, which expands $SHELL (empty: sh) and runs the command in it.
    return [...p.opts, ...alive, p.host, 'SHELL=${SHELL:-sh}; setsid -w "$SHELL" -c ' + shQuote(inner)];
}

/** The program to run for ssh: tests set SEAT_SSH_SHIM to a script run by node in its place. */
function sshProgram(cmd0, args) {
    const shim = process.env.SEAT_SSH_SHIM;
    return shim ? [process.execPath, [shim, ...args]] : [cmd0, args];
}

// A unit name that may go into the remote stop's shell line: a plain systemd unit name, no leading dash (as the hub takes them).
const SAFE_UNIT = /^[A-Za-z0-9][\w@.:-]{0,79}$/;

/** One remote kill: ssh <same options> <host> kill -<sig> -<pgid>, at most timeoutMs. -> true when ssh ended 0 in time. Never rejects.
 *  units (12-22, --unit): systemd user units to stop in the same round trip, after the kill; the answer stays the kill's own. */
function remoteKill(cmd0, p, sig, pgid, timeoutMs, units = []) {
    const stopUnits = units.length ? `; r=$?; systemctl --user stop -- ${units.join(' ')}; exit $r` : '';
    return new Promise(resolve => {
        let c, timer;
        const done = ok => { clearTimeout(timer); resolve(ok); };
        try {
            const keep = [];
            for (let i = 0; i < p.opts.length; i++) {
                const o = p.opts[i];
                if (SSH_NO_KILL_OPTS.has(o)) { if (SSH_VALUE_OPTS.has(o)) i++; continue; }
                keep.push(o);
                if (SSH_VALUE_OPTS.has(o)) keep.push(p.opts[++i]);
            }
            const [prog, args] = sshProgram(cmd0, [...keep, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', p.host, `kill -${sig} -${pgid}${stopUnits}`]);
            c = spawn(prog, args, { stdio: 'ignore', windowsHide: true });
        } catch { return resolve(false); }
        timer = setTimeout(() => { try { c.kill(); } catch { /* gone */ } done(false); }, timeoutMs);
        c.on('error', () => done(false));
        c.on('close', code => done(code === 0));
    });
}

/** Runs the command under a claim. -> exit code (the child's; 3 gave up waiting; 75 stopped by the hub; 130 Ctrl+C; 2 bad
 *  command line or a refusal for good; 127 cannot run it). opts.interrupt: an AbortSignal that acts like Ctrl+C (tests). */
async function runCli(argv, opts = {}) {
    let o;
    try { o = parseArgs(argv); } catch (e) { process.stderr.write(`seat: ${e.message}\n`); return 2; }
    const name = path.basename(o.cmd[0]).replace(/\.(exe|cmd|bat)$/i, '');
    // The hub treats the same `by` as the same holder, so two runs of one command must never share it: this run's pid.
    const seat = new Seat({ machine: o.machine, by: o.by || `${name} (seat.js pid ${process.pid})`, what: o.what || `${name} (seat.js)`,
        level: o.level, leaseSec: o.lease, quietOk: o.quietOk, uses: o.uses, vramGb: o.vramGb, ramGb: o.ramGb,
        renewMs: o.renewSec ? o.renewSec * 1000 : undefined, log: m => process.stderr.write(`[seat] ${m}\n`) });
    const ac = new AbortController();
    let interrupted = false, child = null;
    let stopChildNow = () => killTree(child);
    const onSignal = () => { interrupted = true; ac.abort(); stopChildNow(); };
    // SIGHUP (12-22): the console window closing - Windows ends node about 10 s later, time for the remote kill and the done
    const signals = ['SIGINT', 'SIGTERM', 'SIGBREAK', 'SIGHUP'];
    for (const sig of signals) process.on(sig, onSignal);
    if (opts.interrupt) { if (opts.interrupt.aborted) onSignal(); else opts.interrupt.addEventListener('abort', onSignal, { once: true }); }
    const cleanup = () => { for (const sig of signals) process.removeListener(sig, onSignal); };

    try {
        const got = await seat.take({ maxWaitMs: o.maxWaitMin * 60000, signal: ac.signal });
        if (!got || interrupted) {   // Ctrl+C that came while the claim was in flight must not start the command
            await seat.release();
            if (interrupted) return 130;
            if (seat.refusal) { process.stderr.write(`seat: the hub refused: ${seat.refusal}\n`); return 2; }
            return 3;
        }

        const stopFile = path.join(os.tmpdir(), `hub-stop-${seat.id}.txt`);
        let byHub = false, exitCode = 1;
        try {
            try { fs.rmSync(stopFile, { force: true }); } catch { /* none */ }
            const ssh = parseSsh(o.cmd);
            let pgid = null, closed = false;
            const sshNamed = /^ssh(\.exe)?$/i.test(path.basename(o.cmd[0]));
            const [prog, args] = sshNamed ? sshProgram(o.cmd[0], ssh ? wrapSsh(ssh) : o.cmd.slice(1)) : [o.cmd[0], o.cmd.slice(1)];
            // A command that cannot be started is 127, however it fails: not found (an 'error' event, below) or refused
            // outright - Node throws from spawn for a .cmd, .bat or .ps1 without a shell (EINVAL, EFTYPE; 12-23: that
            // escaped as exit 1 with a bare "spawn EINVAL"). The claim is handed back in the finally either way.
            const cannotRun = e => process.stderr.write(`seat: cannot run ${o.cmd[0]}: ${e.message}` +
                (/\.(cmd|bat|ps1)$/i.test(o.cmd[0]) ? '. Wrap a script: -- cmd /c <file.cmd>, or -- pwsh -NoProfile -File <file.ps1>' : '') + '\n');
            try {
                child = spawn(prog, args, { stdio: ['inherit', 'pipe', ssh ? 'pipe' : 'inherit'], windowsHide: true,
                    detached: process.platform !== 'win32',
                    env: { ...process.env, HUB_CLAIM_ID: seat.id, HUB_MACHINE: seat.machine, HUB_STOP_FILE: stopFile } });
            } catch (e) { cannotRun(e); return 127; }
            if (ssh && child.stderr) {   // the marker line carries the remote pgid and is not passed on; everything else is
                let ebuf = '', seen = false;
                child.stderr.setEncoding('utf8');
                child.stderr.on('data', d => {
                    if (seen) { process.stderr.write(d); return; }
                    ebuf += d;
                    let i;
                    while (!seen && (i = ebuf.indexOf('\n')) >= 0) {
                        const l = ebuf.slice(0, i + 1); ebuf = ebuf.slice(i + 1);
                        const m = /^SEAT_PGID=(\d+)\r?\n$/.exec(l);
                        if (m) {
                            pgid = Number(m[1]); seen = true;
                            if (seat.machine !== 'pc') seat.setStopRecipe({ pids: [pgid] });   // the machine granted (--machine a,b)   // the hub stops the remote shell and its children
                        } else process.stderr.write(l);
                    }
                    if (seen && ebuf) { process.stderr.write(ebuf); ebuf = ''; }
                });
                child.stderr.on('end', () => { if (ebuf) process.stderr.write(ebuf); });
            }
            child.on('close', () => { closed = true; });
            // --unit: services the command starts on the other system (a model server, say) are part of this turn - the hub shows
            // them as ours and stops them with the rest (systemctl --user stop); not on the PC (the hub refuses units there)
            if (seat.machine !== 'pc' && o.units.length) seat.setStopRecipe({ units: o.units });
            // Cut-over 12-13: on the PC the hub may force-stop this child's tree (taskkill /T) once a stop goes unheeded.
            if (seat.machine === 'pc' && child.pid) seat.setStopRecipe({ pids: [child.pid] });
            // Ends the command: for ssh first the remote process group (TERM, then KILL after a grace), then the local tree.
            let stopping = false;
            const stopChild = () => {
                if (!ssh || pgid === null) { killTree(child); return; }
                if (stopping || closed) return;   // already ended: its group may be gone (and its pid reused)
                stopping = true;
                (async () => {
                    const limit = envMs('SEAT_SSH_KILL_TIMEOUT_MS', 15000), grace = envMs('SEAT_SSH_KILL_GRACE_MS', 10000);
                    // 12-22 (review D5): the units this turn declared (--unit, a HUB-UNITS line) are stopped here too, with
                    // the first kill. The seat's own done comes before the hub's stop would run, so nobody else stops them.
                    const units = seat.machine !== 'pc' && seat._recipe ? seat._recipe.units.filter(u => SAFE_UNIT.test(u)) : [];
                    try {
                        const termOk = await remoteKill(o.cmd[0], ssh, 'TERM', pgid, limit, units);
                        if (termOk) {
                            const t0 = Date.now();
                            while (!closed && Date.now() - t0 < grace) await sleepMs(50);
                            if (!closed) await remoteKill(o.cmd[0], ssh, 'KILL', pgid, limit);
                        }
                    } catch { /* the local kill below still happens */ }
                    killTree(child);
                })();
            };
            stopChildNow = stopChild;
            seat.onStop(() => { byHub = true; stopChild(); });
            if (interrupted) stopChild();
            let askedAt = 0;
            const watch = setInterval(() => {
                if (seat.stop !== 'at-next-save') return;
                if (!askedAt) askedAt = Date.now();
                if (!fs.existsSync(stopFile)) { try { fs.writeFileSync(stopFile, seat.stopWhy || 'asked to stop'); } catch { /* next tick */ } }
                if (Date.now() - askedAt >= o.stopGraceSec * 1000 && !byHub) {   // it ignored the stop file: the grace time is over
                    process.stderr.write(`[seat] the command did not stop within ${o.stopGraceSec} s of the request: ending it\n`);
                    byHub = true; stopChild();
                }
            }, 200);
            let buf = '';
            const line = l => {
                process.stdout.write(l + '\n');
                const m = /^HUB-PROGRESS:\s?(.*?)\r?$/.exec(l);
                if (m) seat.progress(m[1]);
                // systemd units the command starts outside its own process tree (12-20): the hub counts their programs
                // as this claim's and may stop them
                const u = /^HUB-UNITS:\s*(.*?)\s*$/.exec(l);
                if (u) seat.setStopRecipe({ units: u[1].split(/[\s,]+/).filter(x => /^[\w@.:-]+$/.test(x)) });
                const e = /^HUB-ETA:\s*(\d+)\s*$/.exec(l);   // seconds until the job is done (12-17)
                if (e) seat.eta(Number(e[1]));
                const n = /^HUB-NEXT:\s?(.*?)$/.exec(l);   // a JSON array of {detail, sec?}: what runs next on this machine
                if (n) {
                    let v;
                    try { v = JSON.parse(n[1]); } catch { v = undefined; }
                    if (Array.isArray(v)) seat.next(v);
                    else process.stderr.write(`[seat] HUB-NEXT needs a JSON array of {detail, sec}: ${n[1].slice(0, 80)}\n`);
                }
            };
            child.stdout.setEncoding('utf8');
            child.stdout.on('data', d => {
                buf += d;
                let i;
                while ((i = buf.indexOf('\n')) >= 0) { line(buf.slice(0, i).replace(/\r$/, '')); buf = buf.slice(i + 1); }
            });
            exitCode = await new Promise(resolve => {
                child.on('error', e => { cannotRun(e); resolve(127); });
                child.on('close', code => resolve(code === null ? 1 : code));
            });
            clearInterval(watch);
            if (buf) line(buf);
        } finally {
            await seat.release();
            try { fs.rmSync(stopFile, { force: true }); } catch { /* none */ }
        }
        if (interrupted) return 130;
        return byHub ? 75 : exitCode;
    } finally {
        cleanup();
    }
}

if (require.main === module) {
    runCli(process.argv.slice(2)).then(code => process.exit(code), e => { process.stderr.write(`seat: ${e && e.message}\n`); process.exit(1); });
}

/** Tests only: this process's minute starts over. */
function _resetHubStart() { lastHubStartAt = -Infinity; }
/** Tests only: the look in progress (a settled false when none), so a test can wait for it. */
const _lastHubStart = () => hubLook || Promise.resolve(false);

module.exports = { Seat, runCli, parseSsh, wrapSsh, hubStopFor, parseArgs, _hubStartAllowed: hubStartAllowed, _resetHubStart, _lastHubStart,
    ASK_NOW_LEVEL, _levelNumber: levelNumber, _kindName: kindName, };
