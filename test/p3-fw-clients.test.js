// Two findings of a review (12-10; I1 and I3 below), the seat's and the client's side: a seat hands back within seconds
// when an asker at 90 or more appears (I1), and the client passes on the waiter a queued refusal names, so the asker can end it
// (I3). Both the hub and the own-order helper are stand-ins (stand-ins.js); I1 mostly looks at states made up here.
const test = require('node:test');
const assert = require('node:assert/strict');
const { LISTS, M1, M2, useStandIns, wantAt } = require('./stand-ins.js');
const client = require('../client.js');
const { Seat, _levelNumber: levelNumber } = require('../seat.js');
const { createStateCache, shared } = require('../state-cache.js');

const sleep = ms => new Promise(r => setTimeout(r, ms));
const REAL_RENEW = client.renew;
const REAL_RELEASE = client.release;

const NIGHT = Object.freeze({ machine: M1, by: 'batch', what: 'a long run', level: 'alpha-night' });
const PHOTOS = Object.freeze({ machine: M1, by: 'chat', what: 'a photo', level: 'alpha-own' });

// ---------------------------------------------------------------- I3: a queued refusal names its waiter

test('a queued claim that is refused names its waiter (waiterId); client.unwant(waiterId) ends it; a one-try claim names none', async t => {
    await useStandIns(t);
    const n = await client.claim(NIGHT);
    assert.equal(n.granted, true, JSON.stringify(n));
    const r = await client.claim(PHOTOS);
    assert.equal(r.granted, false);
    assert.equal(r.reason, 'held by batch');
    assert.equal(typeof r.waiterId, 'string');
    assert.deepEqual((await client.helperState()).machines[M1].waiting.map(w => w.by), ['chat']);
    assert.deepEqual(await client.unwant(r.waiterId), { ok: true });
    assert.deepEqual((await client.helperState()).machines[M1].waiting, []);
    const once = await client.claim({ ...PHOTOS, queue: false });
    assert.equal(once.granted, false);
    assert.equal('waiterId' in once, false, 'a one-try refusal names no waiter');
    assert.deepEqual(await client.release(n.id), { ok: true });
});

// ---------------------------------------------------------------- I1: early renewal for a ready asker at 90 or more

/** A stub cache: now() gives `view.state` and counts the reads. */
function stubCache(view) { return { reads: 0, now() { this.reads++; return view.state; } }; }
// the level table as the helper's /state sends it: without it no seat has a number to compare an asker's with
const pinApps = Object.entries(LISTS.levels).map(([app, level]) => ({ app, name: app, level }));
const oneSystem = ({ want = null, waiting = [] } = {}) => ({ pinApps, machines: { [M1]: { holder: null, want, implicit: [], waiting } } });
const waiter = (by, level, ready = true) => ({ by, what: 'x', level, ready, since: new Date().toISOString() });

/** A seat that holds M1 (resumed: no hub needed) with client.renew and client.release stubbed: each seat's renewals are
 *  counted (by its claim id) and answer `answer`. */
const seatsById = new Map();
let seq = 0;
function heldSeat(t, view, { level = 'alpha-check', by = 'seat under test', answer = { ok: true, stop: null } } = {}) {
    const id = `c${++seq}`;
    const renewals = [];
    seatsById.set(id, { renewals, answer });
    client.renew = async rid => { const x = seatsById.get(rid); if (!x) return { ok: false, stop: null }; x.renewals.push(Date.now()); return x.answer; };
    client.release = async () => ({ ok: true });
    const cache = stubCache(view);
    const s = Seat.resume({ machine: M1, by, what: 'a test', level, id, until: Date.now() + 180e3, stateCache: cache });
    t.after(async () => { await s.release(); seatsById.delete(id); if (!seatsById.size) { client.renew = REAL_RENEW; client.release = REAL_RELEASE; } });   // after the last seat: the others still need the stub
    const stops = [];
    s.onStop((stop, why) => stops.push({ stop, why, at: Date.now() }));
    return { s, renewals, stops, cache };
}

test('a held seat renews within about 1.5 s when a ready waiter at 90 (another by) appears, and stops on the answer\'s "now"', async t => {
    const view = { state: oneSystem() };
    const { s, renewals, stops } = heldSeat(t, view, { answer: { ok: true, stop: 'now', why: 'wanted by Bravo desk (x)' } });
    await sleep(1300);
    assert.equal(renewals.length, 0, 'nobody asks: no early renewal (the regular one is 60 s away)');
    const t0 = Date.now();
    view.state = oneSystem({ waiting: [waiter('Bravo desk', 90)] });
    while (!stops.length && Date.now() - t0 < 3000) await sleep(50);
    assert.equal(renewals.length, 1);
    t.diagnostic(`renewed ${renewals[0] - t0} ms after the waiter appeared`);
    assert.ok(renewals[0] - t0 <= 1500, `renewed ${renewals[0] - t0} ms after the waiter appeared`);
    assert.deepEqual(stops.map(x => x.stop), ['now']);
    assert.equal(s.stopWhy, 'wanted by Bravo desk (x)');
});

test('a hand-over note (machines.<key>.want) at 100 counts as an asker too', async t => {
    const view = { state: oneSystem({ want: { by: 'chat', what: 'a photo', level: 100 } }) };
    const { renewals } = heldSeat(t, view, { level: 'alpha-night' });
    await sleep(1500);
    assert.equal(renewals.length, 1);
});

test('no early renewal for an asker that is not ready, the seat itself, not above its level, under 90 or on another system, nor without an answer; change that one thing and there is one', async t => {
    const at90 = { waiting: [waiter('Bravo desk', 90)] };
    const both = (a, b) => ({ pinApps, machines: { [M1]: oneSystem(a).machines[M1], [M2]: oneSystem(b).machines[M1] } });
    // [what keeps the seat from renewing early, the state it sees, its kind, the same state with exactly that changed]
    const cases = [
        ['not ready', oneSystem({ waiting: [waiter('Bravo desk', 90, false)] }), 'alpha-check', oneSystem(at90)],
        ['its own by', oneSystem({ waiting: [waiter('seat under test', 100)] }), 'alpha-check', oneSystem({ waiting: [waiter('another seat', 100)] })],
        ['the same level (an alpha-own seat, a waiter at 100)', oneSystem({ waiting: [waiter('Bravo desk', 100)] }), 'alpha-own', oneSystem({ waiting: [waiter('Bravo desk', 101)] })],
        ['under 90 (bravo-aid at 70), waiting and in the hand-over note', oneSystem({ waiting: [waiter('aid', 70)], want: { by: 'aid', level: 70 } }), 'alpha-check',
            oneSystem({ waiting: [waiter('aid', 90)], want: { by: 'aid', level: 70 } })],
        ['under 90, in the hand-over note alone', oneSystem({ want: { by: 'aid', level: 70 } }), 'alpha-check', oneSystem({ want: { by: 'aid', level: 90 } })],
        ['a hand-over note with no level', oneSystem({ want: { by: 'an old app' } }), 'alpha-check', oneSystem({ want: { by: 'an old app', level: 90 } })],
        ['another system', both({}, { waiting: [waiter('chat', 100)] }), 'alpha-check', both({ waiting: [waiter('chat', 100)] }, {})],
        ['the helper does not answer (null)', null, 'alpha-check', oneSystem(at90)],
    ];
    for (const [name, state, level, twin] of cases) for (const x of [state, twin]) {
        if (x) assert.ok(Number.isFinite(levelNumber(x, level)), `${name}: the seat has a number to compare with`);
    }
    const seats = cases.map(([name, state, level, twin]) => ({ name, row: heldSeat(t, { state }, { level }), twin: heldSeat(t, { state: twin }, { level }) }));
    await sleep(2300);
    for (const x of seats) {
        assert.equal(x.row.renewals.length, 0, x.name);
        assert.equal(x.twin.renewals.length, 1, `not: ${x.name}`);
    }
    assert.ok(seats.every(x => x.row.cache.reads >= 2 && x.twin.cache.reads >= 2), 'each seat looked once a second');
});

test('at most one early renewal per 5 s while that waiter stays; release() ends the look', async t => {
    const view = { state: oneSystem({ waiting: [waiter('Bravo desk', 90)] }) };
    const { s, renewals, cache } = heldSeat(t, view);   // the hub never says stop
    await sleep(4300);
    assert.equal(renewals.length, 1, 'one early renewal in the first 5 s');
    await sleep(2200);
    assert.equal(renewals.length, 2, 'the next one 5 s after the first');
    assert.ok(renewals[1] - renewals[0] >= 5000, `${renewals[1] - renewals[0]} ms apart`);
    await s.release();
    const reads = cache.reads;
    await sleep(1300);
    assert.equal(cache.reads, reads, 'released: no more looks');
    assert.equal(renewals.length, 2);
});

test('the timer of a held seat\'s looks does not keep the process alive', async t => {
    const { s } = heldSeat(t, { state: null });
    assert.ok(s._peekTimer, 'a held seat looks');
    assert.equal(s._peekTimer.hasRef(), false);
});

// ---------------------------------------------------------------- I1 with both stand-ins: hub, helper, client, state cache, seat
// Cut-over 12-13: the alpha-night seat holds "only if free"; Bravo's ask takes the system from it, as the hub does it, and the
// seat hears "now" at its next check-in, which what the helper shows of it brings forward.

async function realSeat(t, opts = {}) {
    const h = await useStandIns(t);
    const logs = [];
    const s = new Seat({ machine: M1, by: 'batch (seat)', what: 'a long run', level: 'alpha-night', log: m => logs.push(m), ...opts });
    assert.equal(await s.take({ maxWaitMs: 0 }), true);
    t.after(() => s.release());
    const stops = [];
    s.onStop(stop => stops.push({ stop, at: Date.now() }));
    return { h, s, stops, logs };
}
async function until(fn, ms) { const t0 = Date.now(); while (!fn() && Date.now() - t0 < ms) await sleep(25); return Date.now() - t0; }

test('Bravo\'s ask takes the system from an only-if-free seat of Alpha: the seat hears "now" within about 1 s, Bravo gets it', async t => {
    const { h, s, stops } = await realSeat(t, { stateCache: createStateCache({ refreshMs: 250 }) });
    await sleep(600);   // the seat has looked a few times: nobody asks
    assert.equal(s.stop, null);
    const t0 = Date.now();
    h.fake.nextWaitSec = 1;   // the hub would say grace + stop time; the test does not wait 30 s
    const p = client.claim({ machine: M1, by: 'Bravo (desk)', what: 'a render', level: 'bravo-render' });
    await until(() => stops.length, 4000);
    assert.equal(s.stop, 'now');
    const ms = stops[0].at - t0;
    t.diagnostic(`stop ${ms} ms after the ask`);
    assert.ok(ms <= 1600, `stop came ${ms} ms after the ask`);
    const r = await p;
    assert.equal(r.granted, true, JSON.stringify(r));
    assert.equal(h.fake.asks.at(-1).app, 'Bravo');
    await s.release();
    await client.release(r.id);
});

test('a want at 90 (POST /want): the seat asks at once, and hears the helper\'s "now" within about 1 s', async t => {
    const { h, s, stops, logs } = await realSeat(t, { stateCache: createStateCache({ refreshMs: 250 }) });
    await sleep(600);
    const t0 = Date.now();
    const w = await wantAt(h.helper, { machine: M1, by: 'Bravo desk', what: 'a render', level: 'bravo-render', ttlSec: 60 });
    h.helper.advise(s.id, { stop: 'now', why: 'wanted by Bravo desk (a render)' });   // a real helper's advice for that want
    assert.ok(w.id);
    await until(() => stops.length, 4000);
    assert.equal(s.stop, 'now');
    const ms = stops[0].at - t0;
    t.diagnostic(`stop ${ms} ms after the ask`);
    assert.ok(ms <= 1600, `stop came ${ms} ms after the want`);
    assert.equal(logs.filter(m => m.startsWith(`Bravo desk asks for ${M1}: `)).length, 1, `the want itself brought the renewal forward: ${logs.join('|')}`);
    await client.unwant(w.id);
});

test('Bravo\'s ask with the default shared cache (refreshed every 2 s): "now" within about 3 s, not at the 10 s renewal', async t => {
    shared._set(null);   // this test file's process: start from no answer
    const { h, s, stops } = await realSeat(t);
    assert.equal(s.renewMs, 10000);
    await sleep(2500);
    const t0 = Date.now();
    h.fake.nextWaitSec = 1;
    const p = client.claim({ machine: M1, by: 'Bravo desk', what: 'a render', level: 'bravo-render' });
    await until(() => stops.length, 6000);
    assert.equal(s.stop, 'now');
    const ms = stops[0].at - t0;
    t.diagnostic(`stop ${ms} ms after the ask`);
    assert.ok(ms <= 3600, `stop came ${ms} ms after the ask`);
    const r = await p;
    assert.equal(r.granted, true);
    await client.release(r.id);
});
