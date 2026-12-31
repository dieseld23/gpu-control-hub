// seat.js: a seat takes, waits for, holds and hands back a system. For an own-order kind its client asks the app's own-order
// helper first, then the hub. Both are stand-ins here (stand-ins.js); what the helper does by rule and what a test scripts is
// written at the head of fake-helper.js.
const test = require('node:test');
const assert = require('node:assert/strict');
const { LISTS, M1, M2, startHelper, useStandIns, handedBack, withUrls, deadUrl, freeUrl } = require('./stand-ins.js');
// Before seat.js takes it: what a seat starts by itself is written down here and never run. It must stay empty: only the app
// itself starts its helper (startHub).
const started = [];
require('node:child_process').spawn = (file, args) => { started.push([file, ...args]); return { on() {}, unref() {} }; };
const client = require('../client.js');
const { Seat, _hubStartAllowed, _resetHubStart, _lastHubStart } = require('../seat.js');
// the level table as the helper's /state sends it
const PIN_APPS = Object.entries(LISTS.levels).map(([app, level]) => ({ app, name: app, level }));
client.DONE_RETRY_MS = 20;   // 12-22: a release against a hub that is down sends its done again; tests don't wait the real second between tries

const sleep = ms => new Promise(r => setTimeout(r, ms));
/** The holder of M1 as the helper's /state shows it. */
const holder = async () => (await client.helperState()).machines[M1].holder;

const mk = (o = {}) => new Seat({ machine: M1, by: 'seat-test', what: 'a test', level: 'alpha-night', renewMs: 100, ...o });

test('take on a free machine: the helper shows the seat as holder with its what and by, and no holder after release', async t => {
    const h = await useStandIns(t);
    const s = mk();
    assert.equal(await s.take(), true);
    assert.equal(s.held, true);
    assert.ok(s.id);
    const shown = await holder();
    assert.equal(shown.by, 'seat-test');
    assert.equal(shown.what, 'a test');
    await s.release();
    assert.equal(s.held, false);
    handedBack(h, M1);
});

test('take waits while another holds the machine and succeeds after release', async t => {
    await useStandIns(t);
    const a = mk({ by: 'a' });
    const b = mk({ by: 'b' });
    assert.equal(await a.take(), true);
    const logs = [];
    b.log = m => logs.push(m);
    const p = b.take({ pollMs: 80 });
    await sleep(300);
    assert.equal(b.held, false);
    assert.ok(logs.some(m => /held by a/.test(m)), logs.join('|'));
    assert.equal(logs.filter(m => /held by a/.test(m)).length, 1, 'the same reason is logged once');
    await a.release();
    assert.equal(await p, true);
    assert.equal(b.held, true);
    await b.release();
});

test('maxWaitMs and signal end the wait with false; maxWaitMs 0 is one try', async t => {
    await useStandIns(t);
    const a = mk({ by: 'a' });
    await a.take();
    const b = mk({ by: 'b' });
    let t0 = Date.now();
    assert.equal(await b.take({ maxWaitMs: 250, pollMs: 100 }), false);
    assert.ok(Date.now() - t0 >= 230);
    t0 = Date.now();
    assert.equal(await b.take({ maxWaitMs: 0 }), false);
    assert.ok(Date.now() - t0 < 500);
    const ac = new AbortController();
    setTimeout(() => ac.abort(), 150);
    t0 = Date.now();
    assert.equal(await b.take({ pollMs: 100, signal: ac.signal }), false);
    assert.ok(Date.now() - t0 < 1000);
    // the first try always happens, even with an already aborted signal
    const free = mk({ machine: M2, by: 'c' });
    const ac2 = new AbortController(); ac2.abort();
    assert.equal(await free.take({ signal: ac2.signal }), true);
    await free.release();
    await a.release();
});

test('pollMs is held to 30 s at most', async t => {
    await useStandIns(t);
    const a = mk({ by: 'a' });
    await a.take();
    const b = mk({ by: 'b' });
    const orig = global.setTimeout;
    const seen = [];
    global.setTimeout = (fn, ms, ...r) => { seen.push(ms); return orig(fn, Math.min(ms, 20), ...r); };
    try { await b.take({ maxWaitMs: 100, pollMs: 120000 }); } finally { global.setTimeout = orig; }
    assert.ok(seen.every(ms => ms <= 30000), seen.join(','));
    await a.release();
});

test('seat: renew at most every 10 s', () => {
    assert.equal(new Seat({ machine: M1, by: 'x', level: 'alpha-night' }).renewMs, 10000, 'leaseSec 180');
    assert.equal(new Seat({ machine: M1, by: 'x', level: 'alpha-night', leaseSec: 15 }).renewMs, 5000);
    assert.equal(new Seat({ machine: M1, by: 'x', level: 'alpha-night', leaseSec: 18 }).renewMs, 6000);
    assert.equal(new Seat({ machine: M1, by: 'x', level: 'alpha-night', leaseSec: 3600 }).renewMs, 10000);
    assert.equal(new Seat({ machine: M1, by: 'x', level: 'alpha-night', renewMs: 100 }).renewMs, 100, 'tests set their own');
});

test('a renewal carries the progress to the helper; own reaches it with the claim', async t => {
    const h = await useStandIns(t);
    const s = mk({ own: { lamp: 'on' } });
    await s.take();
    assert.equal(h.helper.bodies('/precheck').at(-1).lamp, 'on');
    s.progress('step 3 of 9');
    assert.equal(await s.mayStartJob(), '');
    const shown = await holder();
    assert.equal(shown.progress, 'step 3 of 9');
    s.progress('step 4 of 9');
    await sleep(350);   // the timer renews by itself
    assert.equal((await holder()).progress, 'step 4 of 9');
    await s.release();
});

test('the helper advises at-next-save, then now: the seat has each with its why, and only now calls onStop, once', async t => {
    const { helper } = await useStandIns(t);
    const s = mk({ level: 'alpha-idle' });
    await s.take();
    const calls = [];
    s.onStop((stop, why) => calls.push([stop, why]));
    assert.equal(await s.mayStartJob(), '');
    assert.equal(s.stop, null);
    helper.advise(s.id, { stop: 'at-next-save', why: 'wanted by batch (a long run)' });
    const why = await s.mayStartJob();
    assert.equal(s.stop, 'at-next-save');
    assert.match(why, /wanted by batch/);
    assert.equal(s.stopWhy, why);
    assert.equal(calls.length, 0);
    helper.advise(s.id, { stop: 'now', why: 'wanted by chat (a photo)' });
    await s.mayStartJob();
    await s.mayStartJob();
    assert.equal(s.stop, 'now');
    assert.match(s.stopWhy, /wanted by chat/);
    assert.equal(calls.length, 1);
    assert.equal(calls[0][0], 'now');
    await s.release();
});

test('a lost claim means stop now (claim lost)', async t => {
    await useStandIns(t);
    const s = mk();
    await s.take();
    const calls = [];
    s.onStop((stop, why) => calls.push([stop, why]));
    await client.release(s.id);   // someone ends it behind the seat's back
    const why = await s.mayStartJob();
    assert.equal(why, 'claim lost');
    assert.equal(s.stop, 'now');
    assert.equal(s.stopWhy, 'claim lost');
    assert.equal(s.held, false);
    assert.deepEqual(calls, [['now', 'claim lost']]);
    await s.release();
});

test('hub down while held: keeps going until the claim ran out, then now', async t => {
    const h = await useStandIns(t);
    const a = mk();
    await a.take();
    const until = Date.parse((await holder()).until);
    assert.ok(until > Date.now());
    const b = Seat.resume({ id: a.id, until: Date.now() + 700, machine: M1, by: 'seat-test', what: 'a test', level: 'alpha-night', renewMs: 100 });
    const calls = [];
    b.onStop((stop, why) => calls.push([stop, why]));
    await h.stopHub();
    assert.equal(await b.mayStartJob(), '');
    assert.equal(b.stop, null);
    await sleep(900);
    assert.equal(b.stop, 'now');
    assert.equal(b.stopWhy, "hub down past the claim's until");
    assert.equal(calls.length, 1);
    assert.match(await b.mayStartJob(), /hub down/);
    await b.release();   // never throws
    await a.release();
});

test('the helper down at take: startHub starts it, then the take succeeds once it is up', async t => {
    _resetHubStart();   // the minute is per process (L4 item 11)
    const { fake, hubUrl } = await useStandIns(t);   // the hub stays; the seat asks for the helper where nothing listens yet
    const late = await freeUrl();
    t.after(withUrls(hubUrl, late));
    let helper = null, calls = 0;
    t.after(() => helper && helper.close());
    const s = mk({
        startHub: async () => {
            calls++;
            helper = await startHelper(fake, { port: Number(new URL(late).port) });
        },
    });
    assert.equal(await s.take({ pollMs: 100, maxWaitMs: 15000 }), true);
    assert.equal(calls, 1);
    await s.release();
});

test('seat: the hub down starts nothing; the helper down starts the helper, once per 60 s', async t => {
    const h = await useStandIns(t);
    await h.stopHub();
    let calls = 0;
    _resetHubStart();
    const a = mk({ startHub: () => { calls++; } });
    assert.equal(await a.take({ pollMs: 50, maxWaitMs: 600 }), false, 'the hub down: hub down');
    await _lastHubStart();
    assert.equal(calls, 0, 'the helper answers: nothing is started (the hub is never started by a seat)');
    t.after(withUrls(h.hubUrl, await deadUrl()));
    _resetHubStart();
    const b = mk({ startHub: () => { calls++; } });
    assert.equal(await b.take({ pollMs: 50, maxWaitMs: 2500 }), false);
    await _lastHubStart();
    assert.equal(calls, 1);
});

test('a seat whose app gave no startHub starts nothing and looks at no port: the helper is its app\'s business (12-31)', async t => {
    const dead = await deadUrl();
    t.after(withUrls(dead, dead));
    _resetHubStart();   // an earlier test's start in this minute would keep the seat from even trying
    const logs = [];
    const s = new Seat({ machine: M1, by: 'x', what: 'y', level: 'alpha-night', log: m => logs.push(m) });
    assert.equal(await s.take({ maxWaitMs: 0 }), false);
    assert.equal(await _lastHubStart(), false);
    assert.deepEqual([logs.filter(m => /starting it/.test(m)), started], [[], []]);
    // for the app's own start function: only its helper's real address allows a start, never a test's
    assert.equal(_hubStartAllowed(), false);
});

test('mayStartJob: empty while fine, the reason after a stop; release twice is fine', async t => {
    const h = await useStandIns(t);
    const s = mk({ level: 'alpha-idle' });
    assert.match(await s.mayStartJob(), /./, 'not held yet -> a reason');
    await s.take();
    assert.equal(await s.mayStartJob(), '');
    h.helper.advise(s.id, { stop: 'at-next-save', why: 'wanted by batch (x)' });
    assert.match(await s.mayStartJob(), /wanted by batch/);
    await s.release();
    await s.release();
    assert.equal(s.held, false);
    handedBack(h, M1);
});

test('release leaves no request behind (the seat never wants)', async t => {
    const { helper } = await useStandIns(t);
    const a = mk({ by: 'a' }); await a.take();
    const b = mk({ by: 'b' });
    await b.take({ maxWaitMs: 0 });
    const st = await client.helperState();
    assert.equal(st.machines[M1].want, null);
    await a.release();
    assert.deepEqual(helper.seen.filter(r => r.path.startsWith('/want')), [], 'no request was made, and none had to be taken back');
});

test('Seat.resume renews a claim another seat object took', async t => {
    const h = await useStandIns(t);
    const a = mk();
    await a.take();
    const until = Date.parse((await holder()).until);
    const b = Seat.resume({ id: a.id, until, machine: M1, by: 'seat-test', what: 'a test', level: 'alpha-night', renewMs: 100 });
    assert.equal(b.held, true);
    assert.equal(b.id, a.id);
    b.progress('from the second process');
    assert.equal(await b.mayStartJob(), '');
    assert.equal((await holder()).progress, 'from the second process');
    await b.release();
    handedBack(h, M1);
});

test('a permanent refusal (unknown machine or level) ends the take at once with the reason', async t => {
    await useStandIns(t);
    const s = mk({ machine: 'moon' });
    const t0 = Date.now();
    assert.equal(await s.take({ pollMs: 100 }), false);
    assert.ok(Date.now() - t0 < 1500);
    assert.match(s.refusal, /unknown machine/);
    const l = mk({ level: 'nope' });
    assert.equal(await l.take({ pollMs: 100 }), false);
    assert.match(l.refusal, /no app has registered/);
    const busy = mk({ by: 'a' }); await busy.take();
    const w = mk({ by: 'b' });
    await w.take({ maxWaitMs: 0 });
    assert.equal(w.refusal, null, 'a busy machine is not a permanent refusal');
    await busy.release();
});

test('Seat.resume with an unreadable until counts from now + leaseSec, so one hub blip does not stop work', async t => {
    const dead = await deadUrl();
    t.after(withUrls(dead, dead));
    const s = Seat.resume({ id: 'x', until: 'garbage', machine: M1, by: 'a', what: 'b', level: 'alpha-night', leaseSec: 60, renewMs: 50 });
    assert.equal(await s.mayStartJob(), '');
    assert.equal(s.stop, null);
    assert.equal(s.held, true);
    await s.release();
});

test('onStop registered after the stop came is called at once', async t => {
    await useStandIns(t);
    const s = mk();
    await s.take();
    await client.release(s.id);
    await s.mayStartJob();
    const calls = [];
    s.onStop((stop, why) => calls.push([stop, why]));
    assert.deepEqual(calls, [['now', 'claim lost']]);
});

test('take({maxWaitMs: 0}) is a one-try claim: refused leaves no waiter; a waiting take does queue (and ends it on giving up)', async t => {
    const { helper } = await useStandIns(t);
    const a = mk({ by: 'a' }); await a.take();
    const once = mk({ by: 'once' });
    assert.equal(await once.take({ maxWaitMs: 0 }), false);
    assert.deepEqual((await client.helperState()).machines[M1].waiting, []);
    assert.deepEqual(helper.bodies('/precheck').filter(b => b.by === 'once').map(b => b.queue), [false], 'it asked for no waiter');
    assert.deepEqual(helper.seen.filter(r => r.method === 'DELETE'), [], 'so none had to be ended');
    const waits = mk({ by: 'waits' });
    const p = waits.take({ maxWaitMs: 400, pollMs: 50 });
    await sleep(150);
    assert.deepEqual((await client.helperState()).machines[M1].waiting.map(w => w.by), ['waits'], 'queued while it waits');
    assert.equal(await p, false);
    assert.deepEqual((await client.helperState()).machines[M1].waiting, [], 'gave up: its waiter ended at once (L4, final review m5)');
    await a.release();
});

test('client.claim sends queue only when it is false', async t => {
    await useStandIns(t);
    const a = mk({ by: 'a' }); await a.take();
    const ask = { machine: M1, by: 'b', what: 'x', level: 'alpha-night' };
    await client.claim({ ...ask, queue: false });
    assert.deepEqual((await client.helperState()).machines[M1].waiting, []);
    await client.claim(ask);
    assert.equal((await client.helperState()).machines[M1].waiting.length, 1);
    await a.release();
});

// ---- seats react to stops, reservations and advice in the helper's /state ----

const { createStateCache } = require('../state-cache.js');
const seatMod = require('../seat.js');

const ask2 = (url, body) => fetch(url + '/ask', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }).then(r => r.json());

/** A seat whose renewals are 60 s apart, so only the early peek can bring a stop; it looks at /state through its own fast cache. */
const mkPeek = (o = {}) => mk({ level: 'alpha-check', quietOk: true, renewMs: 60000, stateCache: createStateCache({ refreshMs: 50 }), ...o });

async function waitFor(fn, ms) {
    const t0 = Date.now();
    while (Date.now() - t0 < ms) { if (fn()) return true; await sleep(25); }
    return fn();
}

test("a stop of the seat's grant (Control hub) renews at the seat's second look (after about 1 s) and calls onStop('now', <the hub's why>)", async t => {
    const h = await useStandIns(t);
    const cache = createStateCache({ refreshMs: 50 });
    let looks = 0;
    const s = mkPeek({ stateCache: { now() { looks++; return cache.now(); } } });
    assert.equal(await s.take(), true);
    const calls = [];
    let at = Infinity, lookedAt = Infinity;   // when onStop came, not when this test sees it
    s.onStop((stop, why) => { at = Date.now(); lookedAt = looks; calls.push([stop, why]); });
    h.fake.stopGrant(s.id);
    const t0 = Date.now(), from = looks;
    assert.equal(await waitFor(() => calls.length > 0, 1500), true, 'onStop came');
    t.diagnostic(`onStop ${at - t0} ms after the stop, at look ${lookedAt - from}`);
    // looks, not milliseconds: the two take a second by themselves (500 ms apart: l4-clients.test.js), a busy PC adds to it
    assert.ok(lookedAt - from <= 2, `at the seat's look ${lookedAt - from}: the first asks for the answer, the second sees it`);
    assert.deepEqual(calls, [['now', 'stopped from the window']]);   // the hub's own why (12-13)
    await s.release();
});

test('a reservation for another app renews early but stops the seat only when that app takes the machine; one for its own app does nothing', async t => {
    const h = await useStandIns(t);
    const cache = createStateCache({ refreshMs: 50 }), saw = [];   // for which app each answer the seat looked at has M1 reserved
    const s = mkPeek({ stateCache: { now() { const st = cache.now(); saw.push(st && st.machines[M1].pin ? st.machines[M1].pin.hubApp : null); return st; } } });
    assert.equal(await s.take(), true);
    const calls = [];
    s.onStop((stop, why) => calls.push([stop, why]));
    let renews = 0;
    const answers = [];
    const orig = client.renew;
    client.renew = async (...a) => { renews++; const r = await orig(...a); answers.push(r); return r; };
    t.after(() => { client.renew = orig; });
    h.fake.reserveByUser('Alpha', M1, 30);   // its own app
    assert.equal((await client.helperState()).machines[M1].pin.hubApp, 'Alpha', 'the helper shows it');
    assert.equal(await waitFor(() => saw.filter(app => app === 'Alpha').length >= 2, 3000), true, 'the seat looked at it, twice');
    assert.equal(renews, 0);
    h.fake.reserveByUser('Bravo', M1, 30);
    assert.equal(await waitFor(() => renews > 0, 1500), true, 'renewed early');
    assert.equal(await waitFor(() => answers.length > 0, 1500), true, 'and had its answer');
    assert.deepEqual([answers[0].ok, answers[0].stop], [true, null]);
    assert.equal(s.stop, null, 'a reservation alone stops nobody');
    assert.equal((await ask2(h.hubUrl, { app: 'Bravo', machine: M1, detail: 'bravo-render: a clip' })).ok, true);
    assert.equal(await waitFor(() => calls.length > 0, 6000), true, 'stopped once Bravo took it');
    assert.deepEqual(calls, [['now', 'Bravo took over (reserved)']]);   // the hub's own why (12-13)
    await s.release();
});

test('seat: advice for my id renews early', async t => {
    await useStandIns(t);
    const view = { machines: { [M1]: { holder: null, want: null, waiting: [] } }, advice: {} };
    const s = mk({ level: 'alpha-check', quietOk: true, renewMs: 60000, stateCache: { now: () => view } });
    assert.equal(await s.take(), true);
    let renews = 0;
    const orig = client.renew;
    client.renew = (...a) => { renews++; return orig(...a); };
    t.after(() => { client.renew = orig; });
    await sleep(700);
    assert.equal(renews, 0);
    view.advice[s.id] = { stop: 'at-next-save', why: 'wanted by batch (x)' };
    await sleep(700);
    assert.equal(renews, 1);
    await s.release();
});

test('hubStopFor: stop id, stop-hold for the app, pin (machines[m].pin or pins), level as a name or a number; own pin and stopped stop are not hits', () => {
    require('../hub-apps.js').load(LISTS.apps);   // the registrations a claim leaves in the cache: this test makes none
    const hubStopFor = (state, seat) => seatMod.hubStopFor(state && { pinApps: PIN_APPS, ...state }, seat);
    const seat = { id: 'abc', machine: M1, level: 'alpha-check' };
    const future = new Date(Date.now() + 600000).toISOString();
    const stop = (o = {}) => ({ id: 's1', machine: M1, target: 'abc', app: 'alpha-check', by: 'hub app', until: future, status: 'asked', ...o });
    assert.equal(hubStopFor({ stops: [stop()] }, seat), 'stopped from the control hub by hub app');
    assert.equal(hubStopFor({ stops: [stop({ status: 'late' })] }, seat), 'stopped from the control hub by hub app');
    assert.equal(hubStopFor({ stops: [stop({ status: 'stopped', app: 'alpha-own' })] }, seat), null, 'already stopped, another app');
    assert.equal(hubStopFor({ stops: [stop({ target: 'other' })] }, seat), 'stopped from the control hub by hub app', 'a stop-hold for its app here');
    assert.equal(hubStopFor({ stops: [stop({ target: 'other', app: 'alpha-own' })] }, seat), null);
    assert.equal(hubStopFor({ stops: [stop({ target: 'other', machine: M2 })] }, seat), null);
    assert.equal(hubStopFor({ stops: [stop({ target: 'other', until: new Date(Date.now() - 1000).toISOString() })] }, seat), null, 'hold over');
    assert.equal(seatMod.hubStopFor({ stops: [stop({ target: 'other' })] }, seat), null, 'an answer without pinApps: no stop-hold is heard');
    const pin = app => ({ machine: M1, app, by: 'hub app', at: future, text: 't' });
    assert.equal(hubStopFor({ machines: { [M1]: { pin: pin('bravo-render') } } }, seat), 'pinned to bravo-render by hub app');
    assert.equal(hubStopFor({ pins: [pin('bravo-render')] }, seat), 'pinned to bravo-render by hub app');
    assert.equal(hubStopFor({ pins: [pin('alpha-check')] }, seat), null);
    assert.equal(hubStopFor({ pins: [pin('alpha-check')] }, { ...seat, level: 40 }), null, 'a level number counts as its name');
    assert.equal(hubStopFor({ pins: [pin('bravo-render')] }, { ...seat, level: 40 }), 'pinned to bravo-render by hub app');
    assert.equal(hubStopFor({ pins: [{ ...pin('bravo-render'), machine: M2 }] }, seat), null);
    assert.equal(hubStopFor(null, seat), null);
    // cut-over 12-13: a reservation of the hub (pin with hubApp) is its own when it is for the kind's app - any kind of Alpha's is Alpha
    const res = hubApp => ({ machine: M1, app: { Alpha: 'alpha-own', Bravo: 'bravo-render', Charlie: 'charlie-clip' }[hubApp], hubApp, by: 'you', text: 't' });
    for (const level of ['alpha-check', 'alpha-night', 'alpha-idle', 'alpha-train', 'alpha-own', 'alpha-chat', 'alpha-batch']) assert.equal(hubStopFor({ pins: [res('Alpha')] }, { ...seat, level }), null, level);
    assert.equal(hubStopFor({ machines: { [M1]: { pin: res('Alpha') } } }, seat), null);
    assert.equal(hubStopFor({ pins: [res('Bravo')] }, seat), 'pinned to bravo-render by you');
    assert.equal(hubStopFor({ pins: [res('Bravo')] }, { ...seat, level: 'bravo-aid' }), null, 'bravo-aid asks as Bravo');
    assert.equal(hubStopFor({ pins: [res('Charlie')] }, { ...seat, level: 'charlie-clip' }), null);
    assert.equal(hubStopFor({ pins: [res('Alpha')] }, { ...seat, level: 'charlie-clip' }), 'pinned to alpha-own by you');
});

test('old-shape /state (no pins, stops, pinApps, machineNames): a held seat does nothing extra, not even for an asker at 90, and nothing fails; once an answer has pinApps it renews early', async t => {
    await useStandIns(t);
    const old = { machines: { [M1]: { holder: { by: 'x' }, want: null, waiting: [] } }, apps: {} };
    const cache = { now: () => old };
    const s = mk({ level: 'alpha-check', quietOk: true, renewMs: 60000, stateCache: cache });
    assert.equal(await s.take(), true);
    let renews = 0;
    const orig = client.renew;
    client.renew = (...a) => { renews++; return orig(...a); };
    t.after(() => { client.renew = orig; });
    await sleep(1300);
    assert.equal(renews, 0);
    assert.equal(s.stop, null);
    old.machines[M1].want = { by: 'desk', level: 90 };
    await sleep(1300);
    assert.equal(renews, 0, 'no pinApps: this kind has no number, so nobody is known to be above it');
    assert.equal(s.stop, null);
    assert.equal(s.held, true);
    old.pinApps = PIN_APPS;
    await sleep(700);
    assert.equal(renews, 1);
    await s.release();
});

// ---- the hub's waiting line: review fixes (12-20) ----
test('in line: Ctrl+C (the signal) leaves the line at once, not after a 25 s /wait', async t => {
    const orig = { waitTurn: client.waitTurn, leaveLine: client.leaveLine };
    t.after(() => Object.assign(client, orig));
    let left = null;
    client.waitTurn = () => new Promise(res => setTimeout(() => res({ granted: false, waiting: true, place: 1, reason: 'waiting' }), 3000));
    client.leaveLine = async id => { left = id; return true; };
    const seat = new Seat({ machine: M2, by: 'line test', what: 'x', level: 'charlie-clip' });
    const ac = new AbortController();
    setTimeout(() => ac.abort(), 100);
    const t0 = Date.now();
    const got = await seat._inLine({ hubWaitId: 'w-1', place: 1, reason: 'waiting' }, t0, 60000, ac.signal);
    assert.equal(got, false);
    assert.ok(Date.now() - t0 < 1500, `took ${Date.now() - t0} ms`);
    assert.equal(left, 'w-1');
});

test('in line: "hub down" while waiting - no helper is started: only plain kinds stand in the hub\'s line, and they deal with the hub alone', async t => {
    const orig = { waitTurn: client.waitTurn, leaveLine: client.leaveLine };
    t.after(() => Object.assign(client, orig));
    client.waitTurn = async () => ({ granted: false, reason: 'hub down' });
    client.leaveLine = async () => false;
    const seat = new Seat({ machine: M2, by: 'line test', what: 'x', level: 'charlie-clip' });
    let starts = 0;
    seat._maybeStartHub = () => { starts++; return Promise.resolve(false); };
    const t0 = Date.now();
    assert.equal(await seat._inLine({ hubWaitId: 'w-2', place: 1, reason: 'waiting' }, t0, 300, undefined), false);
    assert.equal(starts, 0);
});

test('a plain kind deals with the hub alone: its seat hears a stop from its own check-ins, and never asks or starts the helper (12-31)', async t => {
    const h = await useStandIns(t);
    const every = client.CHECKIN_MS;
    client.CHECKIN_MS = 100;
    t.after(() => { client.CHECKIN_MS = every; });
    let reads = 0;
    const s = mk({ machine: M2, level: 'charlie-clip', renewMs: 60000, stateCache: { now() { reads++; return null; } } });
    assert.equal(await s.take(), true);
    const calls = [];
    s.onStop((stop, why) => calls.push([stop, why]));
    s.progress('step 1');
    assert.equal(await s.mayStartJob(), '');
    h.fake.stopGrant(s.id);
    assert.equal(await waitFor(() => calls.length > 0, 2000), true, 'the stop came long before the next renewal (60 s)');
    assert.deepEqual(calls, [['now', 'stopped from the window']]);
    await s.release();
    assert.deepEqual([reads, h.helper.seen.length], [0, 0], 'no look at the helper, no call to it');
    // the hub down: a plain kind starts nothing
    const down = await deadUrl();
    t.after(withUrls(down, down));
    let starts = 0;
    const s2 = mk({ machine: M2, level: 'charlie-clip', startHub: () => { starts++; } });
    s2._maybeStartHub = () => { starts++; return Promise.resolve(true); };
    assert.equal(await s2.take({ maxWaitMs: 0 }), false);
    assert.equal(starts, 0);
});

// ---- 12-22 review: two small seat.js defects ----

test('a stop recipe set while a renewal is in flight is sent with the next one, not counted as sent', async t => {
    const h = await useStandIns(t);
    const s = mk({ level: 'bravo-aid', renewMs: 150 });
    assert.equal(await s.take(), true);
    h.fake.checkinDelayMs = 400;
    s.setStopRecipe({ units: ['one.service'] });   // its renewal is in flight for 0.4 s (the hub checking the recipe)
    await sleep(100);
    h.fake.checkinDelayMs = 0;
    s.setStopRecipe({ pids: [4242] });             // the command's pid arrives meanwhile: a new recipe
    const both = c => c.stop && c.stop.pids.includes(4242) && c.stop.units.includes('one.service');
    assert.equal(await waitFor(() => h.fake.checkins.some(both), 3000), true, JSON.stringify(h.fake.checkins.filter(c => c.stop)));
    await s.release();
});

test("a stop of the seat's grant after the hub forgot it and the seat asked again (a new hub id) is still heard within about 1 s", async t => {
    const h = await useStandIns(t);
    const s = mkPeek();
    assert.equal(await s.take(), true);
    h.fake.forget(s.id);                       // the hub restarted
    assert.equal(await s.mayStartJob(), '');   // this renewal asks again: the seat keeps its id, the hub knows a new one
    const hubId = client._hubIdOf(s.id);
    assert.notEqual(hubId, s.id);
    const calls = [];
    s.onStop((stop, why) => calls.push([stop, why]));
    h.fake.stopGrant(hubId);
    assert.equal(await waitFor(() => calls.length > 0, 1500), true, 'onStop came (not only at the renewal, 60 s away)');
    assert.deepEqual(calls, [['now', 'stopped from the window']]);
    await s.release();
});

// ---- 12-22 review D1: a seat that waits by asking again (kinds with their own order never join the hub's line) ----

/** Counts client.claim calls (and when) for the test. */
const REAL_CLAIM = client.claim;
function countClaims(t, answer) {
    const at = [];
    client.claim = (...x) => { at.push(Date.now()); return answer ? answer(at.length) : REAL_CLAIM(...x); };
    t.after(() => { client.claim = REAL_CLAIM; });
    return at;
}

test('take: after "held by", the pause ends as soon as the state cache shows the machine without a holder (not after the 30 s)', async t => {
    await useStandIns(t);
    const a = mk({ by: 'a' });
    assert.equal(await a.take(), true);
    const b = mk({ by: 'b', stateCache: createStateCache({ refreshMs: 50 }) });
    const ac = new AbortController();
    t.after(() => ac.abort());
    const at = countClaims(t);
    const p = b.take({ signal: ac.signal });   // the normal pause between tries: 30 s
    await sleep(1500);
    assert.deepEqual([b.held, at.length], [false, 1], 'held by a: one ask, then it waits');
    const t0 = Date.now();
    await a.release();
    assert.equal(await Promise.race([p, sleep(4000).then(() => 'still waiting')]), true);
    assert.ok(Date.now() - t0 < 2500, `asked again ${Date.now() - t0} ms after a let go`);
    assert.equal(at.length, 2);
    await b.release();
});

test('take: one early try per free sighting - a cache that keeps saying free cannot make the seat ask fast', async t => {
    await useStandIns(t);
    const a = mk({ by: 'a' });
    assert.equal(await a.take(), true);   // really held all along: every ask is refused "held by a"
    let free = true;
    const b = mk({ by: 'b', stateCache: { now: () => ({ machines: { [M1]: { holder: free ? null : { by: 'a' }, implicit: [] } } }) } });
    const ac = new AbortController();
    t.after(() => ac.abort());   // a failed check must not leave the seat waiting
    const at = countClaims(t);
    const p = b.take({ signal: ac.signal });
    await sleep(2000);
    assert.equal(at.length, 1, 'free from the start (never seen held in this pause): no early try');
    free = false; await sleep(800);    // the cache shows the holder ...
    free = true; await sleep(1200);    // ... and then none: a sighting, one early try (refused: a still holds)
    assert.equal(at.length, 2);
    await sleep(2000);
    assert.equal(at.length, 2, 'that try was refused: the normal pause, however long the cache says free');
    free = false; await sleep(800);
    free = true; await sleep(1200);    // seen held again, then free: the next sighting
    assert.equal(at.length, 3);
    ac.abort();
    assert.equal(await p, false);
    await a.release();
});

test('take: no early try when the refusal named no holder, or the one it named still shows in the cache (not asked through the hub, the hub not answering)', async t => {
    await useStandIns(t);
    const cache = m => ({ now: () => ({ machines: m() }) });
    // "user active" on a free system: no holder is named, so there is nobody to see leave - also when the cache shows one leave
    let elsewhere = { holder: { by: 'z' }, implicit: [] };
    const logs = [];
    const quiet = mk({ machine: M2, by: 'q', level: 'alpha-check', log: m => logs.push(m), stateCache: cache(() => ({ [M2]: elsewhere })) });
    // held by a; the cache shows a as the holder (only a system seen held can look free), then as one that did not ask through
    // the hub, then the hub as not answering
    const a = mk({ by: 'a' });
    assert.equal(await a.take(), true);
    let m = { holder: { by: 'a' }, implicit: [] };
    const b = mk({ by: 'b', stateCache: cache(() => ({ [M1]: m })) });
    const ac = new AbortController();
    t.after(() => ac.abort());
    const at = countClaims(t);
    const pq = quiet.take({ signal: ac.signal }), pb = b.take({ signal: ac.signal });
    await sleep(1300);
    m = { holder: null, implicit: [{ machine: M1, by: 'a', level: 60 }] };
    elsewhere = { holder: null, implicit: [] };
    await sleep(1300);
    m = { holder: null, implicit: [{ machine: M1, by: 'Control hub not answering', level: 100, unknown: true }] };
    await sleep(1300);
    assert.equal(at.length, 2, 'one ask each');
    m = { holder: null, implicit: [] };   // neither of the two any more: now it looks free
    assert.equal(await waitFor(() => at.length > 2, 1500), true, 'and b tries early');
    assert.deepEqual(logs, [`waiting for ${M2}: user active (0 of 5 min quiet)`], 'its refusal named no holder');
    ac.abort();
    assert.deepEqual([await pq, await pb], [false, false]);
    await a.release();
});

test('take: after "hub down" the seat asks again after 1, 2, 4 ... s, never more than the normal pause, and at the normal pause again once the hub answers', async t => {
    t.after(() => _resetHubStart());
    const down = { granted: false, reason: 'hub down' };
    const at = countClaims(t, n => Promise.resolve([down, down, { granted: false, reason: 'user active (0 of 5 min quiet)' }, down, down][n - 1] || down));
    const s = mk({ startHub: () => {} });
    assert.equal(await s.take({ maxWaitMs: 7300, pollMs: 2500 }), false);   // the normal pause here: 2.5 s
    const gaps = at.slice(1).map((x, i) => x - at[i]);
    assert.ok(gaps.length >= 4, JSON.stringify(gaps));   // (one more ask when the 7.3 s are over)
    const near = (got, want) => got >= want - 100 && got < want + 500;
    assert.ok(near(gaps[0], 1000) && near(gaps[1], 2000), `down twice: 1 s, then 2 s (${gaps})`);
    assert.ok(near(gaps[2], 2500), `the hub answered: the normal pause (${gaps})`);
    assert.ok(near(gaps[3], 1000), `down again: from 1 s (${gaps})`);
    const flat = countClaims(t, () => Promise.resolve(down));
    assert.equal(await mk({ startHub: () => {} }).take({ maxWaitMs: 700, pollMs: 200 }), false);
    assert.ok(flat.length >= 3, `a short normal pause is never made longer (${flat.length} asks in 0.7 s)`);
});
