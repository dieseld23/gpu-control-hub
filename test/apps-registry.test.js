// 12-13: the helpers name no app. Apps register themselves with the hub (POST /register); a claim's kind is looked up in
// the hub's registrations (GET /apps, cached, asked again once on an unknown kind).
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { startHubStandIn, withUrls, M1 } = require('./stand-ins.js');
const client = require('../client.js');
const hubApps = require('../hub-apps.js');

async function withHub(fn, env = {}) {
    const fake = await startHubStandIn();
    const undo = withUrls(env.hub ?? fake.url, 'http://127.0.0.1:1');   // no own-order helper: nothing here needs one
    try { hubApps._reset(); await fn(fake); } finally {
        undo();
        await fake.close();
    }
}

test('register passes the services it keeps running on (12-14: shown as its programs on the cards)', () => withHub(async fake => {
    await client.register({ app: 'Zulu', about: 'tests', kinds: [], machines: [M1], services: [{ machine: M1, unit: 'zulu-render.service' }] });
    assert.deepEqual(fake.state().apps.find(a => a.name === 'Zulu').services, [{ machine: M1, unit: 'zulu-render.service' }]);
    await client.register({ app: 'Zulu', about: 'tests', kinds: [], machines: [M1] });
    assert.deepEqual(fake.state().apps.find(a => a.name === 'Zulu').services, [], 'none given: none (a registration replaces the last)');
}));

test('register posts and returns rank', () => withHub(async fake => {
    const r = await client.register({ app: 'Zulu', about: 'tests', kinds: [{ kind: 'zulu', background: false }], machines: ['pc'] });
    assert.deepEqual(r, { ok: true, rank: 5 });
    const z = fake.state().apps.find(a => a.name === 'Zulu');
    assert.deepEqual([z.about, z.kinds[0].kind, z.rank], ['tests', 'zulu', 5]);
    const bad = await client.register({ app: '', kinds: [] });
    assert.equal(bad.ok, false);
    assert.ok(bad.reason);
}));

test('unknown kind refused permanently after one refresh', () => withHub(async fake => {
    const r = await client.claim({ machine: 'pc', level: 'no-such-kind', by: 'x', what: 'y' });
    assert.deepEqual(r, { granted: false, reason: 'no app has registered "no-such-kind"', permanent: true });
    assert.equal(fake.appsGets, 1);
    assert.equal(fake.asks.length, 0);
}));

test('an app name is not a kind: refused as in the Python and PowerShell helpers (12-13 review)', () => withHub(async fake => {
    const r = await client.claim({ machine: 'pc', level: 'Bravo', by: 'x', what: 'y' });   // an app the stand-in the hub knows
    assert.deepEqual(r, { granted: false, reason: 'no app has registered "Bravo"', permanent: true });
    assert.equal(fake.asks.length, 0);
}));

test('hub down while cache empty says hub down', () => withHub(async () => {
    const r = await client.claim({ machine: 'pc', level: 'zulu-bg', by: 'x', what: 'y' });
    assert.deepEqual(r, { granted: false, reason: 'hub down' });
}, { hub: 'http://127.0.0.1:1' }));

test('background kind asks onlyIfFree', () => withHub(async fake => {
    await client.register({ app: 'Zulu', about: 'tests', kinds: [{ kind: 'zulu-bg', background: true }], machines: ['pc'] });
    const r = await client.claim({ machine: 'pc', level: 'zulu-bg', by: 'x', what: 'night job' });
    assert.equal(r.granted, true);
    const ask = fake.asks.at(-1);
    assert.deepEqual([ask.app, ask.onlyIfFree, ask.detail], ['Zulu', true, 'zulu-bg: night job']);
    await client.release(r.id);
}));

test('oldApp is the first kind', () => {
    hubApps._reset();
    hubApps.load([{ name: 'Zulu', kinds: [{ kind: 'zulu-x' }, { kind: 'zulu-y', background: true }] }]);
    assert.equal(hubApps.oldApp('Zulu'), 'zulu-x');
    assert.equal(hubApps.oldApp('zulu'), 'zulu-x');
    assert.equal(hubApps.oldApp('Unknown App'), 'unknown app');
    assert.deepEqual(hubApps.kindsOf('ZULU'), ['zulu-x', 'zulu-y']);
    assert.deepEqual(hubApps.appFor('zulu-y', 'by'), { app: 'Zulu', onlyIfFree: true, ownOrder: false, known: true });
    assert.deepEqual(hubApps.appFor(undefined, ' Some App '), { app: 'Some App', onlyIfFree: false, ownOrder: false, known: false });
});

// Final review 12-13 (Important 3): the kind cache is looked at again before a claim once it is older than 60 s.
async function post(fake, p, body) {
    const r = await fetch(fake.url + p, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
    return r.json();
}

test('aged cache: a moved kind asks as its new app', () => withHub(async fake => {
    await client.register({ app: 'Yankee', about: 'tests', kinds: [{ kind: 'mover', background: true }], machines: ['pc'] });
    const r1 = await client.claim({ machine: 'pc', level: 'mover', by: 'x', what: 'one' });
    assert.equal(fake.asks.at(-1).app, 'Yankee');
    await client.release(r1.id);
    // Behind this process's back: Yankee drops the kind, Xray takes it.
    assert.equal((await post(fake, '/register', { app: 'Yankee', about: 'tests', kinds: [{ kind: 'yankee-other' }], machines: [] })).ok, true);
    assert.equal((await post(fake, '/register', { app: 'Xray', about: 'tests', kinds: [{ kind: 'mover' }], machines: [] })).ok, true);
    hubApps._age(61_000);
    const gets = fake.appsGets;
    const r2 = await client.claim({ machine: 'pc', level: 'mover', by: 'x', what: 'two' });
    assert.equal(r2.granted, true);
    assert.deepEqual([fake.asks.at(-1).app, fake.asks.at(-1).onlyIfFree, fake.appsGets], ['Xray', false, gets + 1]);
    await client.release(r2.id);
}));

test('fresh cache: no extra look at /apps', () => withHub(async fake => {
    await client.register({ app: 'Yankee', about: 'tests', kinds: [{ kind: 'mover' }], machines: ['pc'] });
    const gets = fake.appsGets;
    const r = await client.claim({ machine: 'pc', level: 'mover', by: 'x', what: 'one' });
    assert.equal(fake.appsGets, gets);
    await client.release(r.id);
}));

test('aged cache + /apps down: claims with the old cache', () => withHub(async fake => {
    await client.register({ app: 'Yankee', about: 'tests', kinds: [{ kind: 'mover', background: true }], machines: ['pc'] });
    await post(fake, '/_test/apps-down', { down: true });
    hubApps._age(61_000);
    const r = await client.claim({ machine: 'pc', level: 'mover', by: 'x', what: 'one' });
    assert.equal(r.granted, true);
    assert.deepEqual([fake.asks.at(-1).app, fake.asks.at(-1).onlyIfFree], ['Yankee', true]);
    await client.release(r.id);
}));

test('writes send the app key: CONTROL_HUB_KEY, else the file in CONTROL_HUB_KEY_FILE, else none to a hub at another address (12-14)', () => withHub(async fake => {
    const old = { k: process.env.CONTROL_HUB_KEY, f: process.env.CONTROL_HUB_KEY_FILE };
    const file = path.join(require('node:os').tmpdir(), `hub-key-${process.pid}.txt`);
    try {
        process.env.CONTROL_HUB_KEY = 'k-env';
        await client.register({ app: 'Zulu', about: 'tests', kinds: [], machines: [] });
        delete process.env.CONTROL_HUB_KEY;
        fs.writeFileSync(file, 'k-file\r\n');
        process.env.CONTROL_HUB_KEY_FILE = file;
        await client.register({ app: 'Zulu', about: 'tests', kinds: [], machines: [] });
        delete process.env.CONTROL_HUB_KEY_FILE;
        await client.register({ app: 'Zulu', about: 'tests', kinds: [], machines: [] });
        assert.deepEqual(fake.keys.slice(-3), ['k-env', 'k-file', null]);
    } finally {
        for (const [k, v] of [['CONTROL_HUB_KEY', old.k], ['CONTROL_HUB_KEY_FILE', old.f]]) { if (v === undefined) delete process.env[k]; else process.env[k] = v; }
        fs.rmSync(file, { force: true });
    }
}));
