'use strict';
// The starter of the stand-ins (stand-ins.js), as a module and as a program, and the made-up lists it gives them.
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { spawn, spawnSync } = require('node:child_process');
const S = require('./stand-ins.js');
const { LISTS, M1, M2, M3 } = S;
const client = require('../client.js');

const FILE = path.join(__dirname, 'stand-ins.js');
const get = (url, p) => fetch(url + p).then(r => r.json());
const post = (url, p, body, headers = {}) => fetch(url + p, { method: 'POST', headers: { 'content-type': 'application/json', ...headers }, body: JSON.stringify(body) }).then(r => r.json());

test('startStandIns: both with the made-up lists, the helper beside that hub; a list given replaces the made-up one', async t => {
    const s = await S.startStandIns();
    t.after(() => s.stop());
    const hub = await get(s.hubUrl, '/state'), own = await get(s.url, '/state');
    assert.deepEqual([hub.ranks, Object.keys(hub.machines), Object.keys(own.machines)], [LISTS.ranks, LISTS.machines, LISTS.machines]);
    assert.deepEqual(hub.apps.slice(0, 3).map(a => [a.name, a.kinds]), LISTS.apps.map(a => [a.name, a.kinds]));
    assert.deepEqual([own.hub2.ok, own.hub2.url], [true, s.hubUrl]);
    assert.equal((await post(s.hubUrl, '/ask', { app: 'Alpha', machine: M1, detail: 'alpha-own: x' })).ok, true);
    assert.equal((await get(s.url, '/state')).machines[M1].holder.by, 'x', 'it shows that hub\'s turns');
    await s.stopHub();
    assert.equal((await get(s.url, '/state')).hub2.ok, false);
    await s.stop();
    await assert.rejects(get(s.url, '/state'));

    const other = await S.startStandIns({ hub: { ranks: ['Zulu'], apps: [], machines: ['pc'] }, helper: { app: null, levels: { 'zulu-job': 7 }, machines: ['pc'] } });
    t.after(() => other.stop());
    const mine = await get(other.url, '/state');
    assert.deepEqual([(await get(other.hubUrl, '/state')).ranks, mine.pinApps, Object.keys(mine.machines)], [['Zulu'], [{ app: 'zulu-job', name: 'zulu-job', level: 7 }], ['pc']]);
    // on a port of the caller's own, and beside no hub at all
    const { port } = new URL(await S.freeUrl());
    const alone = await S.startHelper(null, { port: Number(port) });
    t.after(() => alone.close());
    assert.deepEqual([alone.port, (await get(alone.url, '/state')).hub2], [Number(port), { ok: false, url: null, at: null }]);
    await assert.rejects(S.startStandIns({ helper: { port: Number(port) } }), { code: 'EADDRINUSE' });
});

/** A test of its own: its hooks run when we say so, in the order they were registered, those registered meanwhile last (as node does). */
const inner = () => { const hooks = []; return { after: fn => { hooks.push(fn); }, end: async () => { for (const fn of hooks) await fn(); } }; };

test('useStandIns: both addresses and a made-up app key set for the test, put back after it; it fails when the helper was sent the key', async t => {
    const names = ['CONTROL_HUB_URL', 'CONTROL_HUB_STATUS_URL', 'CONTROL_HUB_KEY'], now = () => names.map(n => process.env[n]);
    t.after(S.withEnv(Object.fromEntries(names.map((n, i) => [n, `http://127.0.0.1:${i + 1}`]))));
    const before = now();
    const t1 = inner(), s = await S.useStandIns(t1);
    assert.deepEqual(now(), [s.hubUrl, s.url, 'made-up-key']);
    const c = await client.claim({ machine: M2, by: 'suite', what: 'a job', level: 'alpha-night' });
    assert.equal(c.granted, true, c.reason);
    assert.equal((await client.helperState()).machines[M2].holder.by, 'suite');
    await client.release(c.id);
    assert.deepEqual([s.helper.bodies('/precheck')[0].level, s.fake.asks[0].app], ['alpha-night', 'Alpha']);
    assert.ok(s.fake.keys.includes('made-up-key'), 'the hub is sent the key');
    assert.deepEqual([s.helper.seen.length > 3, s.helper.seen.filter(r => r.key !== null)], [true, []], 'the helper never');
    await t1.end();
    assert.deepEqual(now(), before);
    await assert.rejects(get(s.url, '/health'), 'stopped');

    const t2 = inner(), leaky = await S.useStandIns(t2);
    await post(leaky.url, '/note', { id: 'x' }, { 'x-hub-key': 'made-up' });
    await assert.rejects(t2.end(), /the app key was sent to the own-order helper: POST \/note/);
    assert.deepEqual(now(), before);
    await assert.rejects(get(leaky.url, '/health'), 'stopped all the same');
});

test('useStandIns: its end comes after the test\'s own cleanup and lets go of every claim still held, so the next test hears of none', async t => {
    const every = client.CHECKIN_MS;
    t.after(() => { client.CHECKIN_MS = every; });
    client.CHECKIN_MS = 40;
    const t1 = inner(), s = await S.useStandIns(t1);
    const held = await client.claim({ machine: M1, by: 'suite', what: 'a job', level: 'bravo-render' });
    const left = await client.claim({ machine: M2, by: 'suite', what: 'a job', level: 'alpha-night' });   // a test that failed never releases it
    assert.deepEqual([held.granted, left.granted], [true, true]);
    let cleanup;
    t1.after(async () => { cleanup = [s.fake.closed, await client.release(held.id)]; });
    await t1.end();
    assert.deepEqual(cleanup, [false, { ok: true }]);

    const t2 = inner(), next = await S.useStandIns(t2);
    await new Promise(r => setTimeout(r, 250));
    assert.deepEqual([next.fake.asks, next.fake.checkins, next.helper.seen], [[], [], []]);
    await t2.end();
});

test('handedBack: fails while a turn is held, when the hub still has the grant and when the helper got no done; passes once both were told', async t => {
    const s = await S.useStandIns(t);
    const take = async () => { const c = await client.claim({ machine: M1, by: 'suite', what: 'a job', level: 'alpha-night' }); assert.equal(c.granted, true, c.reason); return c.id; };
    const fails = (what, why) => assert.throws(() => S.handedBack(s, M1, why), e => { assert.equal(e.message.split('\n')[0], what); return true; });   // node puts the difference below it
    const a = await take();
    fails('192-0-2-10 has no holder');
    await post(s.hubUrl, '/done', { id: a });           // the hub alone: the helper shows no turn the hub has ended
    fails('the helper got one done for each turn');
    await post(s.url, '/note', { id: a, done: true });
    S.handedBack(s, M1);
    const b = await take();
    await post(s.url, '/note', { id: b, done: true });   // the helper alone: it hides that turn, the hub still has it
    fails('after b: the hub has no grant left', 'after b');
    await post(s.hubUrl, '/done', { id: b });
    S.handedBack(s, [M1, M2]);
});

test('withUrls, withEnv, bareEnv: what they take away and what they put back; deadUrl: a connection is refused there, every time', async t => {
    t.after(S.withEnv({ CONTROL_HUB_URL: 'http://127.0.0.1:1', STAND_INS_TEST: undefined }));
    const undo = S.withUrls('http://127.0.0.1:2');
    assert.deepEqual([process.env.CONTROL_HUB_URL, 'CONTROL_HUB_STATUS_URL' in process.env], ['http://127.0.0.1:2', false]);
    undo();
    assert.equal(process.env.CONTROL_HUB_URL, 'http://127.0.0.1:1');
    const back = S.withEnv({ STAND_INS_TEST: 'x' });
    const env = S.bareEnv({ CONTROL_HUB_STATUS_URL: 'given' });
    assert.deepEqual([env.STAND_INS_TEST, env.CONTROL_HUB_STATUS_URL, 'CONTROL_HUB_URL' in env, 'NODE_TEST_CONTEXT' in env], ['x', 'given', false, false]);
    back();
    assert.equal('STAND_INS_TEST' in process.env, false);
    for (let i = 0; i < 2; i++) await assert.rejects(fetch(S.deadUrl()), err => err.cause && err.cause.code === 'ECONNREFUSED');
});

test('as a program: one line with both ports, ends when stdin closes; --print-lists prints the made-up lists', async t => {
    const child = spawn(process.execPath, [FILE], { stdio: ['pipe', 'pipe', 'inherit'] });
    t.after(() => child.kill());
    const gone = new Promise(resolve => child.once('exit', resolve));
    const line = await new Promise(resolve => { let out = ''; child.stdout.on('data', d => { out += d; if (out.includes('\n')) resolve(out); }); });
    const [, port, hub] = /^PORT (\d+) HUB (\d+)\n$/.exec(line) || assert.fail(line);
    const own = await get(`http://127.0.0.1:${port}`, '/state');
    assert.deepEqual([own.hub2.ok, own.hub2.url], [true, `http://127.0.0.1:${hub}`]);
    assert.deepEqual(await get(`http://127.0.0.1:${hub}`, '/_test/asks'), []);
    child.stdin.end();
    assert.equal(await gone, 0);

    const out = spawnSync(process.execPath, [FILE, '--print-lists'], { encoding: 'utf8', timeout: 20000 });
    assert.deepEqual([out.status, JSON.parse(out.stdout)], [0, LISTS]);
});

test('the made-up lists fit the hub\'s rules and each other', () => {
    assert.deepEqual(LISTS.machines, ['pc', M1, M2, M3]);
    for (const m of LISTS.machines) assert.match(m, /^[a-z0-9][a-z0-9-]{0,19}$/);        // the hub: a system's key
    const kinds = LISTS.apps.flatMap(a => a.kinds.map(k => k.kind));
    for (const k of kinds) assert.match(k, /^(?=.{1,20}$)[a-z][a-z-]*$/);                 // the hub: 20 characters at most; a helper reads "<kind>: " with letters and dashes
    assert.equal(new Set(kinds).size, kinds.length, 'a kind belongs to one app');
    for (const a of LISTS.apps) {
        assert.ok(a.name.length <= 40 && a.about.length <= 200 && LISTS.ranks.includes(a.name), a.name);
        for (const m of a.machines) assert.ok(LISTS.machines.includes(m), m);
    }
    for (const k of [...Object.keys(LISTS.levels), ...Object.keys(LISTS.quiet)]) assert.ok(kinds.includes(k), k);
    for (const m of Object.keys(LISTS.stopTakes)) assert.ok(LISTS.machines.includes(m), m);
    assert.throws(() => { LISTS.apps[0].kinds[0].kind = 'x'; }, TypeError);
});
