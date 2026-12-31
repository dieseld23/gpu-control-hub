// client.js after the cut-over (12-13): claims and money go to the hub (CONTROL_HUB_URL), everything else to an app's own-order
// helper (CONTROL_HUB_STATUS_URL). Every test talks to the stand-ins of stand-ins.js, never to what this PC really has.
const test = require('node:test');
const assert = require('node:assert/strict');
const net = require('node:net');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { LISTS, M1, M2, startHubStandIn, useStandIns, withUrls, withEnv, deadUrl } = require('./stand-ins.js');
const client = require('../client.js');
const DONE_RETRY_DEFAULT_MS = client.DONE_RETRY_MS;
client.DONE_RETRY_MS = 20;   // 12-22: a release against a hub that is down sends its done again; tests don't wait the real second between tries

/** Both stand-ins for this test; opts: the hub's own options. -> {fake (the hub), helper} */
const hubs = (t, opts = {}) => useStandIns(t, { hub: opts });
/** The same, and the client has no app key (useStandIns sets one). */
async function hubsNoKey(t, opts) {
    const h = await hubs(t, opts);
    t.after(withEnv({ CONTROL_HUB_KEY: undefined, CONTROL_HUB_KEY_FILE: undefined }));
    return h;
}
const holderOn = async m => (await client.helperState()).machines[m].holder;
const sleep = ms => new Promise(r => setTimeout(r, ms));
/** Waits until ok() holds, 1 s at most; what it waited for is asserted after it. */
async function until(ok) { for (let i = 0; i < 40 && !(await ok()); i++) await sleep(25); }
const post = (url, body) => fetch(url, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) }).then(r => r.json());

// 12-23: a caller of the hub stand-in names its own systems, apps and ranks (the defaults go app-neutral next)
test('fake hub: the systems, apps, ranks and stop times a caller passes are the ones it knows', async t => {
    const fake = await startHubStandIn({ machines: ['pc', M1], stopTakes: { pc: 1, [M1]: 2 }, ranks: ['Alpha', 'Bravo'],
        apps: [{ name: 'Alpha', about: 'a', machines: ['pc', M1], kinds: [{ kind: 'alpha-chat', background: false, ownOrder: false }] }] });
    t.after(() => fake.close());
    const post = (p, b) => fetch(fake.url + p, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(b) }).then(async r => [r.status, await r.json()]);
    const state = await (await fetch(fake.url + '/state')).json();
    assert.deepEqual(Object.keys(state.machines), ['pc', M1]);
    assert.deepEqual(state.apps.map(x => x.name), ['Alpha', 'Bravo']);
    const [ok, g] = await post('/ask', { app: 'Alpha', detail: 'alpha-chat: x', machine: M1 });
    assert.deepEqual([ok, g.ok], [200, true]);
    const [bad, why] = await post('/ask', { app: 'Alpha', detail: 'alpha-chat: x', machine: 'no-such-system' });
    assert.equal(bad, 400);
    assert.match(why.why, /machine must be pc or 192-0-2-10/);
});

test('client: no env under node --test uses the dead address for both', t => {
    t.after(withUrls(undefined, undefined));
    assert.equal(client._base(), 'http://127.0.0.1:1');
    assert.equal(client._statusBase(), 'http://127.0.0.1:1');
});

test('_appFor reads the registrations', () => {
    // 12-13: kinds come from the apps' registrations (the made-up ones here), no table in the helpers
    require('../hub-apps.js').load(LISTS.apps);
    assert.deepEqual(client._appFor('alpha-own'), { app: 'Alpha', onlyIfFree: false, ownOrder: true, known: true });
    for (const l of ['alpha-night', 'alpha-check', 'alpha-idle', 'alpha-train']) assert.deepEqual(client._appFor(l, 'x'), { app: 'Alpha', onlyIfFree: true, ownOrder: true, known: true }, l);
    assert.deepEqual(client._appFor('bravo-render'), { app: 'Bravo', onlyIfFree: false, ownOrder: false, known: true });
    assert.deepEqual(client._appFor('bravo-aid'), { app: 'Bravo', onlyIfFree: false, ownOrder: false, known: true });
    assert.deepEqual(client._appFor('charlie-clip'), { app: 'Charlie', onlyIfFree: false, ownOrder: false, known: true });
    assert.deepEqual(client._appFor(undefined, 'x'), { app: 'x', onlyIfFree: false, ownOrder: false, known: false });
    assert.equal(client.CHECKIN_MS, 5000);
});

test('hub down answers', async t => {
    const dead = await deadUrl();
    t.after(withUrls(dead, dead));
    const ask = { machine: M1, by: 'suite', what: 'x', level: 'alpha-night', leaseSec: 60 };
    assert.deepEqual(await client.claim(ask), { granted: false, reason: 'hub down' });
    assert.deepEqual(await client.claim({ ...ask, level: 'bravo-render' }), { granted: false, reason: 'hub down' });
    assert.deepEqual(await client.renew('abc'), { ok: false, stop: null });
    assert.deepEqual(await client.release('abc'), { ok: false, reason: 'hub down' });
    assert.equal(await client.helperState(), null);
});

test('an own-order helper that never answers counts as down after 1 s', async t => {
    const s = net.createServer(() => {}).listen(0, '127.0.0.1');   // accepts, never replies
    await new Promise(r => s.once('listening', r));
    t.after(() => s.close());
    const fake = await startHubStandIn();
    t.after(() => fake.close());
    t.after(withUrls(fake.url, `http://127.0.0.1:${s.address().port}`));
    const t0 = Date.now();
    assert.deepEqual(await client.claim({ machine: M1, by: 'suite', level: 'alpha-night' }), { granted: false, reason: 'hub down' });
    const ms = Date.now() - t0;
    assert.ok(ms >= 900 && ms < 2000, `took ${ms} ms`);
});

test('claim: own-order helper down -> hub down, no ask sent', async t => {
    const fake = await startHubStandIn();
    t.after(() => fake.close());
    t.after(withUrls(fake.url, await deadUrl()));
    assert.deepEqual(await client.claim({ machine: 'pc', by: 'photo', level: 'alpha-own' }), { granted: false, reason: 'hub down' });
    assert.deepEqual(await client.claim({ machine: 'pc', by: 'bench', level: 'alpha-check', quietOk: true }), { granted: false, reason: 'hub down' });
    assert.equal(fake.asks.length, 0);
});

test('claim, renew, release round trip', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: M1, by: 'suite', what: 'round trip', level: 'alpha-night', leaseSec: 60 });
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(c.id);
    assert.ok(Date.parse(c.until) > Date.now() + 50e3);
    const r = await client.renew(c.id, 'step 1');
    assert.equal(r.ok, true);
    assert.equal(r.stop, null);
    assert.equal((await client.helperState()).machines[M1].holder.progress, 'step 1');
    const second = await client.claim({ machine: M1, by: 'other', level: 'alpha-night' });
    assert.equal(second.granted, false);
    assert.match(second.reason, /held by suite/);   // the real by again (the precheck ticket names it)
    assert.deepEqual(await client.release(c.id), { ok: true });
    assert.equal(fake.grants().length, 0);
    assert.equal((await client.helperState()).machines[M1].holder, null);
    assert.deepEqual(await client.renew(c.id), { ok: false, stop: null, lost: true });
});

test('claim: detail carries the level', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'bench', level: 'alpha-check', quietOk: true });
    assert.equal(c.granted, true, JSON.stringify(c));
    const a = fake.asks.at(-1);
    assert.equal(a.detail, 'alpha-check: bench');
    assert.equal(a.app, 'Alpha');
    assert.equal(a.onlyIfFree, true);
    assert.equal(a.machine, 'pc');
    assert.equal('stop' in a, false, 'no stop recipe unless the caller gives one');
    await client.release(c.id);
});

test('claim: two parts of one app asking at once never share a system', async t => {
    const { fake } = await hubs(t);
    const [x, y] = await Promise.all([client.claim({ machine: M1, by: 'runner', level: 'alpha-night' }), client.claim({ machine: M1, by: 'idle job', level: 'alpha-night' })]);
    assert.equal([x, y].filter(r => r.granted).length, 1, JSON.stringify([x, y]));
    assert.equal(fake.grants().length, 1);
    const loser = x.granted ? y : x;
    assert.match(loser.reason, /^held by /);
    await client.release((x.granted ? x : y).id);
    const again = await client.claim({ machine: M1, by: loser === x ? 'runner' : 'idle job', level: 'alpha-night' });
    assert.equal(again.granted, true, 'released: the ticket is gone too');
    await client.release(again.id);
});

test('claim: background level asks only if free', async t => {
    const { fake } = await hubs(t);
    const cc = await post(`${fake.url}/ask`, { app: 'Bravo', machine: M1, detail: 'bravo-render: chat' });
    assert.equal(cc.ok, true);
    const r = await client.claim({ machine: M1, level: 'alpha-train', by: 'v6', quietOk: true });
    assert.equal(r.granted, false);
    assert.equal(r.holder, 'Bravo');
    assert.match(r.reason, /Bravo/);
    assert.equal(fake.grants().find(g => g.id === cc.id).stopping, false);
});

test('claim: waits waitSec before granted', async t => {
    const { fake } = await hubs(t);
    fake.nextWaitSec = 1;
    const t0 = Date.now();
    const c = await client.claim({ machine: M2, by: 'photo', level: 'alpha-own' });
    assert.equal(c.granted, true);
    assert.ok(Date.now() - t0 >= 1000, `${Date.now() - t0} ms`);
    await client.release(c.id);
});

test('quietOk passes through (R6); the helper\'s advice at-next-save passes through', async t => {
    const { helper } = await hubs(t);
    // The stand-in's user is never away, so a quiet kind needs quietOk to get past the quiet gap.
    const refused = await client.claim({ machine: M2, by: 'trainer', level: 'alpha-train' });
    assert.equal(refused.granted, false);
    assert.match(refused.reason, /^user active/);
    const c = await client.claim({ machine: M2, by: 'trainer', what: 'v7', level: 'alpha-train', quietOk: true });
    assert.equal(c.granted, true, JSON.stringify(c));
    helper.advise(c.id, { stop: 'at-next-save', why: 'wanted by batch (job)' });
    const r = await client.renew(c.id);
    assert.equal(r.ok, true);
    assert.equal(r.stop, 'at-next-save');
    assert.match(r.why, /wanted by batch/);
    await client.release(c.id);
});

test('keeper: checks in every 5 s', async t => {
    const { fake } = await hubs(t);
    const old = client.CHECKIN_MS;
    client.CHECKIN_MS = 100;
    t.after(() => { client.CHECKIN_MS = old; });
    const c = await client.claim({ machine: 'pc', by: 'photo', level: 'alpha-own' });
    await sleep(380);
    assert.ok(fake.checkins.filter(x => x.id === c.id).length >= 2, JSON.stringify(fake.checkins));
    await client.release(c.id);
    const n = fake.checkins.length;
    await sleep(250);
    assert.equal(fake.checkins.length, n, 'no check-ins after release');
});

test('keeper: a check-in answered after release never asks again (no ghost grant)', async t => {
    const { fake } = await hubs(t);
    const old = client.CHECKIN_MS;
    client.CHECKIN_MS = 100;
    t.after(() => { client.CHECKIN_MS = old; fake.checkinDelayMs = 0; });
    fake.checkinDelayMs = 400;   // the keeper's check-in is in flight while the caller releases
    const c = await client.claim({ machine: M2, by: 'trainer', what: 'v7', level: 'alpha-train', quietOk: true });
    await sleep(150);
    assert.deepEqual(await client.release(c.id), { ok: true });
    await sleep(700);
    assert.deepEqual(fake.grants(), [], 'nothing left holding the system');
    assert.equal(fake.asks.length, 1, 'never asked again');
});

test('keeper: lease end sends done, to the hub and to the own-order helper', async t => {
    const { fake, helper } = await hubs(t);
    const old = client.CHECKIN_MS;
    client.CHECKIN_MS = 100;
    t.after(() => { client.CHECKIN_MS = old; });
    const c = await client.claim({ machine: 'pc', by: 'photo', level: 'alpha-own', leaseSec: 0.3 });
    assert.equal(fake.grants().length, 1);
    await sleep(650);
    assert.equal(fake.grants().length, 0, 'the forgotten claim ended at its lease end');
    assert.deepEqual(helper.bodies('/note').at(-1), { id: c.id, done: true });
    assert.deepEqual(await client.renew(c.id), { ok: false, stop: null, lost: true });
});

test('claim and renew send the lease end of a kind with its own order: the holder\'s until is the claim\'s (12-13)', async t => {
    await hubs(t);
    for (const [machine, level] of [[M1, 'alpha-night'], [M2, 'alpha-own']]) {
        const c = await client.claim({ machine, by: 'suite', what: 'lease', level, leaseSec: 2400 });
        assert.equal(c.granted, true, JSON.stringify(c));
        assert.equal((await holderOn(machine)).until, c.until, level);
        assert.equal((await holderOn(machine)).leaseSec, 2400, level);
        await sleep(20);
        const r = await client.renew(c.id);
        assert.notEqual(r.until, c.until);
        assert.equal((await holderOn(machine)).until, r.until, `${level}: a renew moves it`);
        await client.release(c.id);
    }
});

test('keeper: a re-ask after the hub forgot the grant keeps the lease end on the new grant', async t => {
    const { fake } = await hubs(t);
    const old = client.CHECKIN_MS;
    client.CHECKIN_MS = 50;
    t.after(() => { client.CHECKIN_MS = old; });
    const c = await client.claim({ machine: M2, by: 'suite', what: 'lease', level: 'alpha-own', leaseSec: 2400 });
    fake.forget(c.id);   // the hub restarted
    await until(async () => ((await holderOn(M2)) || {}).until === c.until);
    const h = await holderOn(M2);
    assert.notEqual(h.id, c.id);
    assert.equal(h.until, c.until);
    await client.release(c.id);
});

// 12-23: a check-in the hub refuses for the app key (401) is not a hub that did not answer: nobody is checking this turn in
// any more, so the hub will take it away - the app has to stop, and is told why.
test('renew: a check-in refused for the app key (401) -> stop now with the plain reason, and it stays so', async t => {
    const { fake } = await hubsNoKey(t);
    const c = await client.claim({ machine: M1, by: 'v6', level: 'alpha-train', quietOk: true });
    fake.requireKey = 'the-real-key';   // from now on every write needs it; this client has none
    const r = await client.renew(c.id, 'step 2');
    assert.deepEqual([r.ok, r.stop, r.permanent], [false, 'now', true], JSON.stringify(r));
    assert.match(r.why, /^the app key is missing or wrong/);
    const again = await client.renew(c.id);
    assert.equal(again.stop, 'now');
    assert.match(again.why, /^the app key is missing or wrong/, 'a seen refusal keeps its why');
    assert.equal(fake.asks.length, 1, 'never asked again');
});

test('keeper: its own check-in refused for the app key (401) is remembered - the next renew says stop now without another call', async t => {
    const { fake } = await hubsNoKey(t);
    const old = client.CHECKIN_MS;
    client.CHECKIN_MS = 100;
    t.after(() => { client.CHECKIN_MS = old; });
    const c = await client.claim({ machine: M2, by: 'v7', level: 'alpha-train', quietOk: true });
    fake.requireKey = 'the-real-key';
    await sleep(350);   // a few keeper looks, all refused
    fake.requireKey = null;   // were the app's own renew to check in now, it would pass: the stop below is the keeper's
    const r = await client.renew(c.id);
    assert.deepEqual([r.ok, r.stop], [true, 'now'], JSON.stringify(r));
    assert.match(r.why, /^the app key is missing or wrong/);
});

test('renew: stop from the hub -> now', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: M1, by: 'v6', level: 'alpha-train', quietOk: true });
    fake.stopGrant(c.id);
    const r = await client.renew(c.id);
    assert.equal(r.ok, true);
    assert.equal(r.stop, 'now');
    assert.equal(r.why, 'stopped from the window', "the hub's own why (12-13)");
    fake.forget(c.id);   // the stop finished: the hub no longer knows it - the client never asks again
    const again = await client.renew(c.id);
    assert.equal(again.stop, 'now');
    assert.equal(again.why, 'stopped from the window', 'a seen stop keeps its why');
    assert.equal(fake.asks.length, 1);
    await client.release(c.id);
});

test('renew: askAgain re-asks and keeps the caller\'s id', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: M1, by: 'suite', what: 'job', level: 'alpha-night' });
    fake.forget(c.id);   // the hub restarted
    const r = await client.renew(c.id, 'step 2');
    assert.equal(r.ok, true, JSON.stringify(r));
    assert.equal(r.stop, null);
    const g = fake.grants();
    assert.equal(g.length, 1);
    assert.notEqual(g[0].id, c.id);
    assert.equal(fake.asks.at(-1).detail, 'alpha-night: job');
    assert.deepEqual(await client.release(c.id), { ok: true });
    assert.equal(fake.grants().length, 0, 'release reaches the new grant');
});

test('renew: a re-ask tells the own-order helper which grant it replaces (the old one is not the holder again)', async t => {
    const { fake, helper } = await hubs(t);
    const c = await client.claim({ machine: M1, by: 'suite', what: 'job', level: 'alpha-night' });
    const holderId = async () => ((await holderOn(M1)) || {}).id;
    assert.equal(await holderId(), c.id, 'shown before');
    fake.forget(c.id);   // the hub restarted
    assert.equal((await client.renew(c.id)).ok, true);
    assert.notEqual(await holderId(), c.id, 'the forgotten grant is gone at once');
    assert.equal(await holderId(), fake.grants()[0].id, 'the new one holds');
    assert.deepEqual(helper.bodies('/note').filter(b => 'replaces' in b).map(b => [b.id, b.replaces]), [[fake.grants()[0].id, c.id]]);
    await client.release(c.id);
});

test('renew: a new stop recipe reaches the hub and a re-ask keeps it', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true });
    assert.equal((await client.renew(c.id, undefined, { pids: [4242] })).ok, true);
    assert.deepEqual(fake.checkins.at(-1).stop, { pids: [4242], units: [] });
    assert.deepEqual(fake.grants()[0].stop, { pids: [4242], units: [] });
    fake.forget(c.id);
    assert.equal((await client.renew(c.id)).ok, true);
    assert.deepEqual(fake.asks.at(-1).stop, { pids: [4242], units: [] }, 'the re-ask carries the recipe');
    await client.release(c.id);
});

test('renew: a refused stop recipe is no hub down: checked in without it, the refusal said', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true });
    const r = await client.renew(c.id, undefined, { pids: [1] });
    assert.equal(r.ok, true, JSON.stringify(r));
    assert.equal(r.stop, null);
    assert.equal(r.recipeRefused, 'pid 0 and 1 are protected');
    assert.equal('stop' in fake.checkins.at(-1), false, 'the second check-in has no recipe');
    await client.release(c.id);
});

test('renew: unknown id -> lost', async t => {
    await hubs(t);
    assert.deepEqual(await client.renew('nope'), { ok: false, stop: null, lost: true });
});

test('a bad request is a refusal, not a throw', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'moon', by: 'suite', level: 'alpha-night' });
    assert.equal(c.granted, false);
    assert.match(c.reason, /unknown machine/);
    assert.equal(c.permanent, true);
    const d = await client.claim({ machine: 'moon', by: 'cli', level: 'bravo-render' });
    assert.equal(d.granted, false);
    assert.match(d.reason, /machine must be/);
    assert.equal(d.permanent, true);
    const l = await client.claim({ machine: M1, by: 'seat', level: 'nope' });
    assert.deepEqual(l, { granted: false, reason: 'no app has registered "nope"', permanent: true }, 'a misspelled level never asks as an app of its own');
    assert.equal(fake.asks.length, 0);
});

test('final review: odd arguments never throw', async t => {
    const dead = await deadUrl();
    t.after(withUrls(dead, dead));
    assert.equal((await client.claim(null)).granted, false);
    assert.equal((await client.renew('\uD800')).ok, false);
    assert.equal((await client.release('\uD800')).ok, false);
});

test('unwant ends the waiter a refused claim named, never throws', async t => {
    const { helper } = await hubs(t);
    const held = await client.claim({ machine: M2, by: 'holder', what: 'x', level: 'alpha-night' });
    const { waiterId } = await client.claim({ machine: M2, by: 'waits', what: 'y', level: 'alpha-night' });
    assert.ok(waiterId);
    const waiting = async () => (await client.helperState()).machines[M2].waiting.map(x => [x.kind, x.by]);
    assert.deepEqual(await waiting(), [['waiter', 'waits']]);
    assert.deepEqual(await client.unwant(waiterId), { ok: true });
    assert.deepEqual(await waiting(), []);
    await client.release(held.id);
    await helper.close();
    assert.deepEqual(await client.unwant(waiterId), { ok: false, reason: 'hub down' });
});

test('a reservation refuses with pin: a kind with its own order at the precheck, another at the hub', async t => {
    const { fake } = await hubs(t);
    fake.reserveByUser('Bravo', M1, 30);
    const r = await client.claim({ machine: M1, by: 'suite', what: 'x', level: 'alpha-check', leaseSec: 60, quietOk: true });
    assert.equal(r.granted, false);
    assert.equal(r.pin.app, 'bravo-render');
    assert.equal(r.pin.hubApp, 'Bravo');
    assert.match(r.pin.text, /^reserved for Bravo until /);
    assert.equal(fake.asks.length, 0, 'the precheck refused: no ask');
    fake.reserveByUser('Charlie', M2, 30);
    const v = await client.claim({ machine: M2, by: 'cli', level: 'bravo-render' });
    assert.equal(v.granted, false);
    assert.equal(v.pin.app, 'charlie-clip');
    assert.equal(v.pin.hubApp, 'Charlie');
    assert.equal(v.pin.machine, M2);
    assert.equal(typeof v.pin.text, 'string');
});

test('a refused precheck keeps the old refusal fields', async t => {
    const { helper } = await hubs(t);
    helper.precheckNext({ status: 200, body: { ok: false, reason: 'held by x', holder: { by: 'x' }, waiterId: 'w1', first: { by: 'y', level: 60 } } });
    assert.deepEqual(await client.claim({ machine: M1, by: 'a', level: 'alpha-check' }),
        { granted: false, reason: 'held by x', holder: { by: 'x' }, waiterId: 'w1', first: { by: 'y', level: 60 } });
    assert.equal(helper.seen[0].path, '/precheck');
});

test('holdSpend: refusal shape', async t => {
    const { fake } = await hubs(t, { limitUsd: 2, spentUsd: 1 });
    const no = await client.holdSpend({ usd: 1.5, by: 'job y', ttlSec: 600 });
    assert.deepEqual(no, { ok: false, reason: 'only $1.00 left today', spentUsd: 1, heldUsd: 0, apiDayMaxUsd: 2 });
    const a = await client.holdSpend({ usd: 0.5, by: 'job x', what: 'w', ttlSec: 600 });
    assert.equal(a.ok, true, JSON.stringify(a));
    assert.equal(a.usd, 0.5);
    assert.ok(a.id && a.until);
    const sp = await client.spend();
    assert.equal(sp.heldUsd, 0.5);
    assert.equal(sp.apiDayMaxUsd, 2);
    assert.equal(sp.spentUsd, 1);
    assert.deepEqual(await client.unholdSpend(a.id), { ok: true });
    assert.equal((await client.spend()).heldUsd, 0);
    await fake.close();
    assert.deepEqual(await client.holdSpend({ usd: 1, by: 'x', ttlSec: 60 }), { ok: false, noHub: true, reason: 'hub down' });
    assert.deepEqual(await client.unholdSpend('abc'), { ok: false, noHub: true, reason: 'hub down' });
    assert.equal(await client.spend(), null);
});

test('getSettings: from the hub, then file, then none; setSettings writes the hub', async t => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'client-settings-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const file = path.join(dir, 'hub-settings.json');
    t.after(withEnv({ CONTROL_HUB_SETTINGS_FILE: file }));
    const { fake } = await hubs(t, { limitUsd: 7 });
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 7, source: 'hub' });
    const set = await client.setSettings({ apiDayMaxUsd: 6.5, by: 'js test' });
    assert.equal(set.ok, true);
    assert.equal(set.apiDayMaxUsd, 6.5);
    assert.equal(set.by, 'js test');
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 6.5, source: 'hub' });
    await fake.close();
    assert.deepEqual(await client.getSettings(), { ok: false, apiDayMaxUsd: 0, source: 'none' });
    fs.writeFileSync(file, JSON.stringify({ apiDayMaxUsd: 3.25 }));
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 3.25, source: 'file' });
    assert.deepEqual(await client.setSettings({ apiDayMaxUsd: 5, by: 'x' }), { ok: false, reason: 'hub down' });
});

test('client: addressOf asks the hub which address to use (target, from); null when it says no or is down (links 12-15)', async t => {
    const { fake, helper } = await hubs(t);
    await post(fake.url + '/_test/address', { atlas: { address: '198.51.100.2', via: 'Cable' } });
    assert.deepEqual(await client.addressOf('atlas'), { address: '198.51.100.2', via: 'Cable' });
    assert.equal(fake.addressQueries.at(-1), 'target=atlas&from=pc');
    await client.addressOf('atlas', 'bolt');
    assert.equal(fake.addressQueries.at(-1), 'target=atlas&from=bolt');
    assert.equal(await client.addressOf('nope'), null);
    t.after(withUrls(await deadUrl(), helper.url));
    assert.equal(await client.addressOf('atlas'), null);
});

test('renew: a report (etaSec, next) goes with the hub check-in', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true });
    assert.equal((await client.renew(c.id, undefined, undefined, { etaSec: 600, next: [{ detail: 'shot 5', sec: 120 }] })).ok, true);
    const last = fake.checkins.at(-1);
    assert.deepEqual([last.etaSec, last.next], [600, [{ detail: 'shot 5', sec: 120 }]]);
    assert.equal((await client.renew(c.id)).ok, true);
    assert.deepEqual(['etaSec' in fake.checkins.at(-1), 'next' in fake.checkins.at(-1)], [false, false], 'no report: none sent');
    await client.release(c.id);
});

test('renew: a report the hub refuses is no hub down: checked in without it (the recipe kept), the refusal said', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true });
    const r = await client.renew(c.id, undefined, { pids: [4242] }, { etaSec: -3 });
    assert.equal(r.ok, true, JSON.stringify(r));
    assert.equal(r.reportRefused, 'etaSec must be 0 to 604800');
    assert.equal('etaSec' in fake.checkins.at(-1), false, 'the second check-in has no report');
    assert.deepEqual(fake.checkins.at(-1).stop, { pids: [4242], units: [] }, 'the stop recipe still went');
    await client.release(c.id);
});

test('renew: progress also goes with the hub check-in, cut to the 80 characters the hub takes', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true });
    assert.equal((await client.renew(c.id, 'shot 4 - 12 left in the pool')).ok, true);
    assert.equal(fake.checkins.at(-1).progress, 'shot 4 - 12 left in the pool');
    assert.equal((await client.renew(c.id, 'x'.repeat(120))).ok, true);
    assert.equal(fake.checkins.at(-1).progress, 'x'.repeat(80));
    assert.equal((await client.renew(c.id)).ok, true);
    assert.equal('progress' in fake.checkins.at(-1), false, 'no progress given: none sent');
    await client.release(c.id);
});

test('claim: uses, vramGb and ramGb go with the hub ask (only when given)', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true, uses: 'cpu', ramGb: 20 });
    assert.equal(c.granted, true, JSON.stringify(c));
    const a = fake.asks.at(-1);
    assert.deepEqual([a.uses, a.ramGb, 'vramGb' in a], ['cpu', 20, false]);
    await client.release(c.id);
    const d = await client.claim({ machine: 'pc', by: 'seat', level: 'alpha-check', quietOk: true });
    assert.deepEqual(['uses' in fake.asks.at(-1), 'ramGb' in fake.asks.at(-1)], [false, false]);
    await client.release(d.id);
});

// ---- 12-22 review D3: a done that gets no answer is sent again (else the turn ends only by 90 s of silence) ----

test('release: a done with no answer is sent again, up to 3 more times; an answer ends it', async t => {
    const { fake } = await hubs(t);
    const a = await client.claim({ machine: M1, by: 'suite', what: 'done twice', level: 'bravo-aid', leaseSec: 60 });
    assert.equal(a.granted, true, JSON.stringify(a));
    fake.doneDrops = 2;   // the hub busy for a moment: two dones get no answer
    assert.deepEqual(await client.release(a.id), { ok: true });
    assert.equal(fake.doneTries, 3);
    assert.equal(fake.grants().length, 0, 'the turn ended at the hub with a done');
    // no answer at all: 1 + 3 tries, then 'hub down' as before
    const b = await client.claim({ machine: M1, by: 'suite', what: 'done never', level: 'bravo-aid', leaseSec: 60 });
    assert.equal(b.granted, true, JSON.stringify(b));
    fake.doneDrops = 99; fake.doneTries = 0;
    assert.deepEqual(await client.release(b.id), { ok: false, reason: 'hub down' });
    assert.equal(fake.doneTries, 4);
    // an answer that says no (the hub does not know the id) is an answer: not sent again
    fake.doneDrops = 0; fake.doneTries = 0;
    assert.deepEqual(await client.release('nobody-has-this-id'), { ok: false, reason: 'the hub does not know this claim' });
    assert.equal(fake.doneTries, 1);
    assert.equal(DONE_RETRY_DEFAULT_MS, 1000, 'outside tests the tries are 1 s apart');
});

// ---- 12-22 review D6: the hub may ssh to the system to check a recipe's pids inside the check-in that carries it ----

test('renew: a check-in that carries a stop recipe may take up to 5 s; one without still gives up after 1 s', async t => {
    const { fake } = await hubs(t);
    const c = await client.claim({ machine: M1, by: 'suite', what: 'slow recipe', level: 'bravo-aid', leaseSec: 60 });
    assert.equal(c.granted, true, JSON.stringify(c));
    fake.checkinDelayMs = 1500;
    const t0 = Date.now();
    const r = await client.renew(c.id, undefined, { pids: [4242] });
    assert.equal(r.ok, true, JSON.stringify(r));
    assert.ok(Date.now() - t0 >= 1400, `answered after ${Date.now() - t0} ms`);
    assert.deepEqual(fake.grants()[0].stop, { pids: [4242], units: [] }, 'the hub has the recipe');
    const t1 = Date.now();
    assert.deepEqual(await client.renew(c.id), { ok: false, stop: null }, 'no recipe: the 1 s limit as before');
    assert.ok(Date.now() - t1 < 1400, `gave up after ${Date.now() - t1} ms`);
    fake.checkinDelayMs = 0;
    await client.release(c.id);
});

// ---- 12-22 review D8: the stop advice in the own-order helper's /state exists only for kinds with their own order ----

test('renew: only a kind with its own order deals with the helper (lease note, then stop advice)', async t => {
    const { fake, helper } = await hubs(t);
    let from = 0;   // the requests before the renew in question don't count
    const calls = () => helper.seen.slice(from).map(x => `${x.method} ${x.path}`);

    // a kind without its own order: nothing reaches the helper
    const a = await client.claim({ machine: M2, by: 'suite', what: 'no advice', level: 'bravo-aid', leaseSec: 60 });
    assert.equal(a.granted, true, JSON.stringify(a));
    helper.advise(a.id, { stop: 'now', why: 'never read' });
    from = helper.seen.length;
    const ra = await client.renew(a.id);
    assert.deepEqual([ra.ok, ra.stop, Object.keys(ra).sort().join()], [true, null, 'ok,stop,until']);
    await sleep(100);
    assert.deepEqual(calls(), []);

    // a kind with its own order: the lease note, then the advice, both done when renew answers
    const b = await client.claim({ machine: M1, by: 'suite', what: 'advice', level: 'alpha-night', leaseSec: 60 });
    assert.equal(b.granted, true, JSON.stringify(b));
    helper.advise(b.id, { stop: 'at-next-save', why: 'wanted by batch (x)' });
    from = helper.seen.length;
    const rb = await client.renew(b.id);
    assert.deepEqual(calls(), ['POST /note', 'GET /state']);
    assert.deepEqual([rb.ok, rb.stop, rb.why], [true, 'at-next-save', 'wanted by batch (x)']);

    // an id this process keeps no claim for (a seat resumed elsewhere): its kind is not known here, so the advice is read
    const g = await post(`${fake.url}/ask`, { app: 'Alpha', machine: 'pc', detail: 'alpha-check: resumed' });
    helper.advise(g.id, { stop: 'now', why: 'wanted by chat (-)' });
    from = helper.seen.length;
    const rg = await client.renew(g.id);
    assert.deepEqual(calls(), ['GET /state']);
    assert.deepEqual([rg.ok, rg.stop, rg.why], [true, 'now', 'wanted by chat (-)']);
    await client.release(a.id); await client.release(b.id);
});

// ---- what a claim tells the own-order helper: the only place where whole notes are compared ----

test('notes: a kind with its own order tells its helper the grant with its ticket, each lease end, the progress, what a re-ask replaces, and the end', async t => {
    const { fake, helper } = await hubs(t);
    // own: fields for the helper, passed as they are; one that is also the claim's (by) stays the claim's
    for (const [machine, level, flags] of [[M1, 'alpha-check', { quietOk: true, own: { lamp: 'on', by: 'somebody else', id: 'x', ticket: 'x', until: 'x' } }], [M2, 'alpha-night', {}]]) {
        const { quietOk = false } = flags, own = flags.own ? { lamp: 'on' } : {}, leaseSec = 90, from = helper.bodies('/note').length;
        const c = await client.claim({ machine, by: 'suite', what: 'a job', level, leaseSec, ...flags });
        assert.equal(c.granted, true, JSON.stringify(c));
        const r1 = await client.renew(c.id, 'step 1');
        fake.forget(c.id);   // the hub restarted
        const r2 = await client.renew(c.id, 'step 2');
        assert.deepEqual([r1.ok, r2.ok], [true, true]);
        const id = fake.grants()[0].id;
        assert.notEqual(id, c.id);
        assert.deepEqual(await client.release(c.id), { ok: true });

        assert.deepEqual(helper.bodies('/precheck').at(-1), { machine, by: 'suite', what: 'a job', level, leaseSec, quietOk, ...own });
        const notes = helper.bodies('/note').slice(from);
        assert.match(notes[0].ticket, /^tk[0-9a-f]+$/);
        assert.deepEqual(notes, [
            { id: c.id, ticket: notes[0].ticket, quietOk },
            { id: c.id, until: c.until, leaseSec },
            { id: c.id, progress: 'step 1' },
            { id: c.id, until: r1.until, leaseSec },
            { id: c.id, progress: 'step 2' },
            { id, by: 'suite', what: 'a job', level, quietOk, ...own, replaces: c.id, until: r1.until, leaseSec },
            { id, progress: 'step 2' },
            { id, until: r2.until, leaseSec },
            { id, done: true },
        ], level);
    }
});

test('a plain kind never reaches the own-order helper: claim, renew with progress, a hub restart, release (12-31)', async t => {
    const { fake, helper } = await hubs(t);
    const c = await client.claim({ machine: M1, by: 'suite', what: 'a job', level: 'bravo-render', leaseSec: 90, quietOk: true, own: { lamp: 'on' } });
    assert.equal(c.granted, true, JSON.stringify(c));
    const r1 = await client.renew(c.id, 'step 1');
    fake.forget(c.id);   // the hub restarted
    const r2 = await client.renew(c.id, 'step 2');
    assert.deepEqual([r1.ok, r2.ok], [true, true]);
    assert.notEqual(fake.grants()[0].id, c.id);
    assert.deepEqual(await client.release(c.id), { ok: true });
    await sleep(100);
    assert.deepEqual(helper.seen.map(x => `${x.method} ${x.path}`), []);
});

// ---- 12-22 review D10: who asks (hub rule 13: "say who you are"), and an app key the hub refuses ----

test('claim: by goes with the hub ask, cut to the 40 characters the hub takes; a re-ask keeps it; never one that only repeats the app', async t => {
    const { fake } = await hubs(t);
    const a = await client.claim({ machine: M2, by: 'lab session', what: 'x', level: 'bravo-aid' });
    assert.equal(a.granted, true, JSON.stringify(a));
    assert.equal(fake.asks.at(-1).by, 'lab session');
    fake.forget(a.id);   // the hub restarted: the renewal asks again with the stored request
    assert.equal((await client.renew(a.id)).ok, true);
    assert.deepEqual([fake.asks.length, fake.asks.at(-1).by], [2, 'lab session']);
    await client.release(a.id);
    const long = '  a tool whose name goes on and on, well past the forty characters the hub takes  ';
    const b = await client.claim({ machine: M2, by: long, what: 'x', level: 'bravo-aid' });
    assert.equal(b.granted, true, JSON.stringify(b));   // above 40 the hub answers 400
    const sent = fake.asks.at(-1).by;
    assert.ok(sent.length <= 40 && sent.length >= 39 && long.trim().startsWith(sent), JSON.stringify(sent));
    await client.release(b.id);
    const c = await client.claim({ machine: 'pc', by: 'photo', what: 'a photo', level: 'alpha-own' });   // a kind with its own order too
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.equal(fake.asks.at(-1).by, 'photo');
    await client.release(c.id);
    // no kind: the asker is an app of its own, named by its by - not said twice
    const d = await client.claim({ machine: M2, by: 'Solo Tool', what: 'x' });
    assert.equal(d.granted, true, JSON.stringify(d));
    assert.deepEqual([fake.asks.at(-1).app, 'by' in fake.asks.at(-1)], ['Solo Tool', false]);
    await client.release(d.id);
    for (const by of ['   ', undefined, 7]) {   // nothing to say: no by
        const e = await client.claim({ machine: M2, by, what: 'x', level: 'bravo-aid' });
        assert.equal(e.granted, true, JSON.stringify(e));
        assert.equal('by' in fake.asks.at(-1), false, String(by));
        await client.release(e.id);
    }
});

test('claim: an app key the hub refuses (401) is a refusal for good that says so; the precheck ticket is dropped; a seat gives up at once', async t => {
    const { fake, helper } = await hubsNoKey(t, { requireKey: 'the-real-key' });   // no key: a hub at another address never gets the real key file
    const r = await client.claim({ machine: M2, by: 'suite', what: 'x', level: 'bravo-aid' });
    assert.deepEqual([r.granted, r.permanent], [false, true], JSON.stringify(r));
    assert.match(r.reason, /the app key is missing or wrong/);
    assert.notEqual(r.reason, 'hub down');
    // a kind with its own order: its precheck passed first - the ticket must not keep holding the machine
    const c = await client.claim({ machine: M1, by: 'runner', what: 'night jobs', level: 'alpha-night' });
    assert.deepEqual([c.granted, c.permanent], [false, true], JSON.stringify(c));
    assert.match(c.reason, /the app key is missing or wrong/);
    const p = await post(`${helper.url}/precheck`, { machine: M1, level: 'alpha-night', by: 'another part' });
    assert.equal(p.ok, true, 'the system is free for the app\'s other parts: ' + p.reason);
    // a seat does not wait for a key that will not come by itself
    const { Seat } = require('../seat.js');
    const seat = new Seat({ machine: M2, by: 'seat', what: 'x', level: 'bravo-aid' });
    const t0 = Date.now();
    assert.equal(await seat.take({ maxWaitMs: 20000 }), false);
    assert.ok(Date.now() - t0 < 3000, `gave up after ${Date.now() - t0} ms`);
    assert.match(seat.refusal, /the app key is missing or wrong/);
    // a wrong key is refused the same way; the right one is granted
    process.env.CONTROL_HUB_KEY = 'a-wrong-key';
    assert.equal((await client.claim({ machine: M2, by: 'suite', what: 'x', level: 'bravo-aid' })).permanent, true);
    process.env.CONTROL_HUB_KEY = 'the-real-key';
    const ok = await client.claim({ machine: M2, by: 'suite', what: 'x', level: 'alpha-own' });
    assert.equal(ok.granted, true, JSON.stringify(ok));
    await client.release(ok.id);
    assert.equal(fake.grants().length, 0);
    // the hub was sent the keys, the own-order helper none: it got its notes while the right one was set
    assert.ok(fake.keys.includes('the-real-key'));
    assert.equal(helper.seen.at(-1).path, '/note');
    assert.deepEqual(helper.seen.filter(r => r.key !== null), []);
});

// ---- 12-22: the hub's live take-over wait. /ask still says waitSec (its estimate) and now liveWait: /wait with the granted
// id answers the moment the old holder is really gone ----

/** The hub answering liveWait; the turn asked next is a take-over with this estimate. */
async function liveHubs(t, waitSec, answers = [], notYetSec = 0) {
    const h = await hubs(t, { liveWait: true });
    h.fake.nextWaitSec = waitSec;
    h.fake.waitAnswers.push(...answers);
    h.fake.notYetSec = notYetSec;
    return h;
}
const gaps = waits => waits.slice(1).map((w, i) => w.at - waits[i].at);
const helperAsk = { machine: M2, by: 'suite', what: 'take-over', level: 'bravo-aid', leaseSec: 60 };

test('claim, liveWait: the work starts when /wait says so, well before the estimate; "not yet" is asked again, never in a tight loop', async t => {
    const { fake } = await liveHubs(t, 8, [{ waitSec: 6 }, { waitSec: 4, delayMs: 1200 }, { waitSec: 0, delayMs: 300 }]);
    const t0 = Date.now();
    const c = await client.claim(helperAsk);
    const ms = Date.now() - t0;
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(ms < 6000, `started after ${ms} ms: sooner than the 8 s estimate`);
    assert.equal(fake.waits.length, 3, 'asked /wait until it said 0');
    assert.ok(fake.waits.every(w => w.id === c.id));
    const [g1, g2] = gaps(fake.waits);
    assert.ok(g1 >= 950, `a "not yet" answered at once is asked again after 1 s (${g1} ms)`);
    assert.ok(g2 >= 1150 && g2 < 1900, `one held open over 1 s is asked again at once (${g2} ms)`);
    assert.ok(Date.parse(c.until) - Date.now() > 58e3, 'the lease counts from the start of the work');
    await client.release(c.id);
});

test('claim, no liveWait in the answer (the hub of today): sleeps waitSec as before and never calls /wait', async t => {
    const { fake } = await hubs(t);
    fake.nextWaitSec = 2;
    fake.waitAnswers.push({ waitSec: 0 });   // it would say "start now"
    const t0 = Date.now();
    const c = await client.claim(helperAsk);
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(Date.now() - t0 >= 2000, `${Date.now() - t0} ms`);
    assert.equal(fake.waits.length, 0);
    await client.release(c.id);
});

test('claim, liveWait: a /wait that gets no answer is tried again after 1 s; a why with waitSec 0 (the old stop failed) still starts', async t => {
    const { fake } = await liveHubs(t, 8, [{ drop: true }, { waitSec: 0, why: "Bravo's programs didn't stop" }]);
    const t0 = Date.now();
    const c = await client.claim(helperAsk);
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(Date.now() - t0 < 5000, `${Date.now() - t0} ms`);
    assert.equal(fake.waits.length, 2);
    assert.ok(gaps(fake.waits)[0] >= 950, `${gaps(fake.waits)[0]} ms`);
    await client.release(c.id);
});

test('claim, liveWait: the hub forgot the turn (askAgain) ends the wait; the keeper asks again as for any forgotten turn', async t => {
    const { fake } = await liveHubs(t, 8, [{ askAgain: true }]);
    const t0 = Date.now();
    const c = await client.claim(helperAsk);
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(Date.now() - t0 < 3000, `${Date.now() - t0} ms`);
    assert.equal(fake.waits.length, 1);
    await client.release(c.id);
});

test('claim, liveWait: a hub that keeps saying "not yet" is given the estimate plus the extra time, then the work starts as with an older hub; the keeper checks in all along', async t => {
    const old = { extra: client.LIVE_WAIT_EXTRA_MS, checkin: client.CHECKIN_MS };
    client.LIVE_WAIT_EXTRA_MS = 1500; client.CHECKIN_MS = 100;
    t.after(() => { client.LIVE_WAIT_EXTRA_MS = old.extra; client.CHECKIN_MS = old.checkin; });
    const { fake } = await liveHubs(t, 1, [], 20);   // estimate 1 s; /wait always says 20 s more
    const t0 = Date.now();
    const c = await client.claim(helperAsk);
    const ms = Date.now() - t0;
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(ms >= 2400 && ms < 5000, `gave up after ${ms} ms (1 s + 1.5 s, in steps of 1 s)`);
    assert.ok(fake.waits.length >= 2 && fake.waits.length <= 4, `${fake.waits.length} /wait calls`);
    assert.ok(fake.checkins.filter(x => x.id === c.id).length >= 8, 'checked in during the wait');
    await client.release(c.id);
    assert.equal(old.extra, 60000, 'outside tests the extra time is 60 s');
});

test('claim, liveWait: a stop the keeper hears during the wait ends it; the claim is handed back as today and its renew says stop', async t => {
    const old = client.CHECKIN_MS;
    client.CHECKIN_MS = 100;
    t.after(() => { client.CHECKIN_MS = old; });
    const { fake } = await liveHubs(t, 8, [], 20);
    const t0 = Date.now();
    const p = client.claim(helperAsk);
    await until(() => fake.grants().length);
    await sleep(300);
    fake.stopGrant(fake.grants()[0].id);   // a higher app took the machine meanwhile
    const c = await p;
    assert.ok(Date.now() - t0 < 4000, `${Date.now() - t0} ms`);
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.deepEqual([(await client.renew(c.id)).stop], ['now']);
    await client.release(c.id);
});

test('claim, liveWait: while it waits for the start the keeper never ends the turn, however short the lease', async t => {
    const old = { extra: client.LIVE_WAIT_EXTRA_MS, checkin: client.CHECKIN_MS, max: client.MAX_WAIT_SEC };
    client.LIVE_WAIT_EXTRA_MS = 3000; client.CHECKIN_MS = 100; client.MAX_WAIT_SEC = 1;   // the keeper's own margin: 1 s here, 60 s live
    t.after(() => { client.LIVE_WAIT_EXTRA_MS = old.extra; client.CHECKIN_MS = old.checkin; client.MAX_WAIT_SEC = old.max; });
    const { fake } = await liveHubs(t, 1, [], 20);
    const c = await client.claim({ ...helperAsk, leaseSec: 1 });   // lease 1 s + margin 1 s, the wait lasts about 4 s
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(fake.grants().some(g => g.id === c.id), 'the hub still has the turn: the keeper did not say done during the wait');
    assert.deepEqual((await client.renew(c.id)).ok, true);
    await client.release(c.id);
    assert.equal(old.max, 60, 'outside tests the margin is 60 s');
});

test('waitTurn, liveWait: a turn that starts from the line with a wait is waited for the same way', async t => {
    const { fake } = await hubs(t, { liveWait: true });
    const holder = await post(`${fake.url}/ask`, { app: 'Alpha', machine: M2, detail: 'alpha-own: holds it' });   // the fake's top app: nobody takes over from it
    const w = await client.claim({ ...helperAsk, wait: true });
    assert.equal(w.waiting, true, JSON.stringify(w));
    await post(`${fake.url}/done`, { id: holder.id });
    fake.waitAnswers.push({ waitSec: 5 }, { waitSec: 0 });   // once the turn is granted: still stopping, then start
    const real = globalThis.fetch;
    globalThis.fetch = async (url, init) => {   // the line's own /wait answer: the turn started, the old holder still being stopped
        const r = await real(url, init);
        if (!String(url).endsWith('/wait') || fake.waits.length !== 1) return r;
        const b = await r.json();
        return new Response(JSON.stringify({ ...b, waitSec: 8 }), { status: 200, headers: { 'content-type': 'application/json' } });
    };
    t.after(() => { globalThis.fetch = real; });
    const t0 = Date.now();
    const c = await client.waitTurn(w.hubWaitId);
    assert.equal(c.granted, true, JSON.stringify(c));
    assert.ok(Date.now() - t0 < 5000, `${Date.now() - t0} ms, not the 8 s estimate`);
    assert.equal(fake.waits.length, 3, 'the line\'s /wait, then two for the start');
    await client.release(c.id);
});

// ---- 12-22: the hub shows "App (by)" - a by that starts with the app's own name read "Charlie (Charlie job 7 ...)" ----

test('claim: a leading app name is dropped from by (whole word, any case, before a space, ":" or "-"), before the 40-character cut', async t => {
    const { fake } = await hubs(t);
    const sent = async by => {
        const c = await client.claim({ machine: M2, by, what: 'Render job 7', level: 'charlie-clip' });
        assert.equal(c.granted, true, JSON.stringify(c));
        await client.release(c.id);
        return fake.asks.at(-1).by;
    };
    assert.equal(await sent('Charlie job 7 on 192-0-2-10 (Delta)'), 'job 7 on 192-0-2-10 (Delta)');
    assert.equal(await sent('charlie: night batch'), 'night batch');
    assert.equal(await sent('CHARLIE - clip 3'), 'clip 3');
    assert.equal(await sent('Charlie-clip'), 'clip');
    assert.equal(await sent('Charlieson test'), 'Charlieson test', 'not the whole word: kept');
    assert.equal(await sent('Alpha photo test'), 'Alpha photo test', "another app's name: kept");
    assert.equal(await sent('job 7 for Charlie'), 'job 7 for Charlie', 'not at the start: kept');
    for (const by of ['Charlie', ' charlie ', 'Charlie :', 'Charlie - ']) assert.equal(await sent(by), undefined, `"${by}": nothing left, no by`);
    const long = 'Charlie ' + 'a session name that is forty-five letters long';   // 8 + 46 characters
    assert.equal(await sent(long), 'a session name that is forty-five letter', 'cut after the name is dropped');
});
