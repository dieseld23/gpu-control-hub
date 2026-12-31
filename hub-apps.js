// The one JS place where a claim's kind meets its app: the hub's registrations (GET /apps), kept in a cache. Apps register
// themselves (client.register -> POST /register); the helpers name no app. client.js fills the cache (once on an unknown
// kind, and before a claim once it is older than 60 s), a helper of an app's own fills it from the hub's /state. hub_client.py and Hub.psm1 do the same in their own language.

const DETAIL_MAX = 80;
let kinds = new Map();   // kind -> {app, background, ownOrder}
let apps = new Map();    // app name (lower case) -> {name, kinds: [kind]}
let filled = false;
let loadedAt = 0;      // Date.now() of the last load
const MAX_AGE_MS = 60_000;

/** Fills the cache from a /apps (or /state) apps list: [{name, kinds: [{kind, background, ownOrder}]}]. */
function load(list) {
    kinds = new Map();
    apps = new Map();
    for (const a of Array.isArray(list) ? list : []) {
        if (!a || typeof a.name !== 'string') continue;
        const ks = (Array.isArray(a.kinds) ? a.kinds : []).filter(k => k && typeof k.kind === 'string');
        apps.set(a.name.toLowerCase(), { name: a.name, kinds: ks.map(k => k.kind) });
        for (const k of ks) kinds.set(k.kind, { app: a.name, background: k.background === true, ownOrder: k.ownOrder === true });
    }
    filled = true;
    loadedAt = Date.now();
}

const _reset = () => { kinds = new Map(); apps = new Map(); filled = false; loadedAt = 0; };
/** Test hook: makes the cache look ms old. */
const _age = ms => { loadedAt = Date.now() - ms; };
/** A filled cache older than 60 s: look at /apps again before a claim (keep this copy if the hub does not answer). */
const stale = () => filled && Date.now() - loadedAt > MAX_AGE_MS;
const loaded = () => filled;
/** A registered kind - never an app's name (a claim's level; one rule with hub_client.py and Hub.psm1). */
const knows = x => typeof x === 'string' && kinds.has(x);

/** kind (or app name) + by -> {app, onlyIfFree, ownOrder, known}: a registered kind gives its app; a registered app name
 *  itself; anything else asks as the by text (cut to 40) - the caller refuses an unknown kind before it gets here. */
function appFor(level, by) {
    if (typeof level === 'string' && kinds.has(level)) {
        const k = kinds.get(level);
        return { app: k.app, onlyIfFree: k.background, ownOrder: k.ownOrder, known: true };
    }
    if (typeof level === 'string' && apps.has(level.toLowerCase())) return { app: apps.get(level.toLowerCase()).name, onlyIfFree: false, ownOrder: false, known: true };
    return { app: typeof by === 'string' ? by.trim().slice(0, 40) : '', onlyIfFree: false, ownOrder: false, known: false };
}

/** the hub's detail: "<kind>: <what || by>" cut to 80 characters (no registered kind: just what || by). */
function detailFor(level, what, by) {
    const text = String((what !== undefined && what !== null && String(what).trim()) ? what : (by ?? '')).trim();
    return (typeof level === 'string' && kinds.has(level) ? `${level}: ${text}` : text).slice(0, DETAIL_MAX);
}

/** The app's registered kinds, in the order it gave them. */
const kindsOf = app => (apps.get(String(app || '').toLowerCase()) || { kinds: [] }).kinds.slice();

/** hub app name -> the old level name callers compare pins and stops against: its first kind (none: its own name in lower case). */
const oldApp = app => kindsOf(app)[0] ?? String(app || '').toLowerCase();

module.exports = { load, loaded, knows, appFor, detailFor, kindsOf, oldApp, DETAIL_MAX, MAX_AGE_MS, stale, _reset, _age };
