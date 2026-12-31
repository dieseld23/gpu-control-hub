// The own-order helper's /state for every JS app, in one place: the last answer is kept and renewed in the background. An app asks
// `shared.now()` (synchronous, never waits) or `await shared.get()` (waits at most 300 ms) instead of calling client.helperState()
// on every tick of a loop. Both give the hub's /state body, or null when the hub is down, slow or not asked yet; a top-level
// caller then does what it did before the hub, a lower level treats null as "not now" for anything new.
//
//   const { shared } = require('<hub folder>/state-cache.js');
//   const s = shared.now();   // null, or the last answer if it is under 15 s old; it starts a refresh when it is over 2 s old
const client = require('./client.js');

/**
 * createStateCache({waitMs = 300, freshMs = 15000, refreshMs = 2000, state = client.helperState, now = Date.now})
 *  -> {now(), get(), _set(fn)}. One request at a time. A late answer is kept (it counts for the next call). `_set` replaces
 *  the state function and forgets the snapshot (tests). Never throws.
 */
function createStateCache({ waitMs = 300, freshMs = 15000, refreshMs = 2000, state = null, now = Date.now } = {}) {
    let ask = state;
    let snap = null;      // {at, body}: the last answer, null = none yet (or the hub didn't answer)
    let pending = null;   // the request in flight

    const currentAsk = () => ask || client.helperState;   // client.js read at call time: its CONTROL_HUB_URL is read per call too

    /** Starts a request unless one runs; the promise ends when the answer is in (or failed). */
    function refresh() {
        if (pending) return pending;
        pending = new Promise(resolve => {
            try { resolve(currentAsk()()); } catch { resolve(null); }
        }).catch(() => null).then(body => {
            // A hub that answers nothing is "down": the old snapshot is forgotten once it is too old by itself (freshMs).
            if (body && typeof body === 'object' && body.machines && typeof body.machines === 'object') snap = { at: now(), body };
            pending = null;
        });
        return pending;
    }

    const ageOf = () => (snap ? now() - snap.at : Infinity);
    const fresh = () => (snap && ageOf() < freshMs ? snap.body : null);

    return {
        /** The last answer if younger than freshMs, else null; starts a refresh when it is older than refreshMs. */
        now() {
            if (!pending && !(ageOf() < refreshMs)) refresh();
            return fresh();
        },
        /** An answer younger than refreshMs at once, else asks and waits at most waitMs. When the hub is late or down it gives
         *  the last answer if that is younger than freshMs, then null; a late answer is still kept for the next call. */
        async get() {
            if (ageOf() < refreshMs) return snap.body;
            let timer;
            const late = new Promise(resolve => { timer = setTimeout(resolve, waitMs); timer.unref?.(); });
            try { await Promise.race([refresh(), late]); } finally { clearTimeout(timer); }
            return fresh();
        },
        _set(fn) { ask = fn; snap = null; pending = null; },
    };
}

/** One cache per process. */
const shared = createStateCache();

module.exports = { shared, createStateCache };
