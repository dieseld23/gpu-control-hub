'use strict';
// Where a seat's level numbers and names come from (seat.js): pinApps in the own-order helper's /state answer, read afresh
// from each answer. Made-up states only: no server, no helper, no file of one. test_levels.py asks hub_client.py the same
// questions with the same rows - change both together.
const test = require('node:test');
const assert = require('node:assert/strict');
const client = require('../client.js');
const hubApps = require('../hub-apps.js');
const { Seat, hubStopFor, ASK_NOW_LEVEL, _levelNumber: levelNumber, _kindName: kindName } = require('../seat.js');

const M1 = '192-0-2-10';
const sleep = ms => new Promise(r => setTimeout(r, ms));
/** The table as /state sends it. alpha-chat and alpha-batch are in it without a number that counts. */
const PIN_APPS = [{ app: 'alpha-own', name: 'Alpha', level: 100 }, { app: 'bravo-render', name: 'Bravo', level: 90 },
    { app: 'alpha-check', name: 'Alpha checks', level: 40 }, { app: 'alpha-chat', name: 'Alpha chat', level: null },
    { app: 'alpha-batch', name: 'Alpha batch', level: '40' }, null, { level: 41 }];
const TABLE = { pinApps: PIN_APPS };
const WITH_42 = { pinApps: [...PIN_APPS, { app: '42', name: 'a kind that is all digits', level: 7 }] };
const pinned = kind => `pinned to ${kind} by you`;

/** The registrations a claim would have left in this process's cache; none: a process that never claimed. */
function registered(t, apps) {
    hubApps._reset();
    if (apps) hubApps.load(apps.map(([name, ...kinds]) => ({ name, kinds: kinds.map(kind => ({ kind })) })));
    t.after(() => hubApps._reset());
}
/** Why a seat of this level on M1 must stop when that state says so. */
const why = (state, level) => hubStopFor(state, { id: 'c-levels', machine: M1, level });
const reserved = pin => ({ machines: { [M1]: { pin: { machine: M1, by: 'you', ...pin } } } });

test('a kind\'s number is its finite level in pinApps; no table, another kind, a level that is no number: none', () => {
    assert.equal(levelNumber(TABLE, 'alpha-own'), 100);
    assert.equal(levelNumber(TABLE, 'alpha-check'), 40);
    assert.equal(levelNumber(WITH_42, '42'), 7, 'a kind that is all digits is a kind first');
    for (const l of ['zulu-job', 'alpha-chat', 'alpha-batch', '1e3', '', undefined, null, true]) assert.equal(levelNumber(TABLE, l), NaN, String(l));
    assert.equal(levelNumber({ pinApps: JSON.parse(`[{"app":"alpha-own","level":1${'0'.repeat(400)}}]`) }, 'alpha-own'), NaN, 'too big for a number');
    for (const s of [null, undefined, {}, { pinApps: null }, { pinApps: { app: 'alpha-own', level: 100 } }, { pinApps: [] }]) {
        assert.equal(levelNumber(s, 'alpha-own'), NaN, JSON.stringify(s));
        assert.deepEqual([levelNumber(s, 90), levelNumber(s, '90')], [90, 90], 'a number needs no table');
    }
});

test('a level\'s name: a text that is not all digits is the kind itself; a number has one only through pinApps', () => {
    const none = undefined;
    for (const [state, level, name] of [
        [TABLE, 'alpha-check', 'alpha-check'],
        [TABLE, 'zulu-job', 'zulu-job'],
        [TABLE, 40, 'alpha-check'],
        [TABLE, '40', 'alpha-check'],
        [TABLE, 41, none],
        [TABLE, '41', none],
        [TABLE, 'inf', 'inf'],
        [TABLE, 'nan', 'nan'],
        [TABLE, '1e3', '1e3'],
        [TABLE, '0x1f', '0x1f'],
        [TABLE, '42', none],
        [WITH_42, '42', '42'],
        [WITH_42, 42, none],
        [WITH_42, 7, '42'],
        [{ pinApps: [{ app: '40', name: 'x', level: null }, ...PIN_APPS] }, '40', '40'],   // a kind first, also when it has no number
        [TABLE, '9'.repeat(5000), none],
        [TABLE, true, none],
        [TABLE, null, none],
        [{}, 'alpha-check', 'alpha-check'],
        [{}, 40, none],
        [{}, '40', none],
        [null, 40, none],
    ]) assert.equal(kindName(state, level), name, `${JSON.stringify(level).slice(0, 20)} ${state === WITH_42 ? 'with an entry 42' : ''}`);
});

test('a reservation is the seat\'s own by its kind, by the kinds it lists (nothing claimed yet), or by the app the kind is registered to', t => {
    registered(t, null);
    assert.equal(why(reserved({ app: 'alpha-chat' }), 'alpha-chat'), null, 'one that names only a kind');
    assert.equal(why(reserved({ app: 'alpha-chat' }), 'bravo-render'), pinned('alpha-chat'));
    const alpha = { app: 'alpha-own', hubApp: 'Alpha' };
    assert.equal(why(reserved({ ...alpha, kinds: ['alpha-own', 'alpha-chat'] }), 'alpha-chat'), null, 'its kinds say so, before this process knows any registration');
    assert.equal(why(reserved({ ...alpha, kinds: ['alpha-own', 'alpha-chat'] }), 'bravo-render'), pinned('alpha-own'));
    assert.equal(why(reserved(alpha), 'alpha-chat'), pinned('alpha-own'), 'no kinds and no registration: nothing says it is its own');
    registered(t, [['Alpha', 'alpha-own', 'alpha-chat'], ['Echo', 'delta'], ['Delta']]);
    assert.equal(why(reserved(alpha), 'alpha-chat'), null, 'the registered app');
    assert.equal(why(reserved({ ...alpha, hubApp: 'ALPHA' }), 'alpha-chat'), null, 'whatever its capitals');
    assert.equal(why(reserved({ app: 'delta', hubApp: 'Delta', kinds: [] }), 'delta'), pinned('delta'),
        'Echo\'s kind delta is not the app Delta (an app without kinds is shown under its name in small letters)');
    assert.equal(why(reserved({ app: 'delta', hubApp: 'Echo', kinds: ['delta'] }), 'delta'), null);
});

test('a kind that is not in pinApps knows its own reservation and its own stop, and hears no stop-hold', t => {
    registered(t, null);
    const state = (app, target) => ({ pinApps: PIN_APPS, stops: [{ machine: M1, target, app, by: 'you', until: null, status: 'stopping' }] });
    const stopped = 'stopped from the control hub by you';
    for (const kind of ['zulu-job', 'alpha-chat']) {   // not in the table, and in it without a number
        assert.equal(why({ ...TABLE, ...reserved({ app: kind, hubApp: 'Zulu', kinds: [kind] }) }, kind), null, kind);
        assert.equal(why(state(kind, 'c-levels'), kind), stopped, kind);
        assert.equal(why(state(kind, 'another'), kind), null, kind);
    }
    assert.equal(why(state('alpha-check', 'another'), 'alpha-check'), stopped, 'a kind with a number hears it');
    assert.equal(why(state('alpha-check', 'another'), 40), stopped, 'and so does its number');
    assert.equal(why({ stops: state('alpha-check', 'another').stops }, 'alpha-check'), null, 'an answer without the table');
});

test('a seat whose level is a number has no name without pinApps: every reservation is another app\'s', t => {
    registered(t, [['Alpha', 'alpha-own', 'alpha-check']]);
    for (const pin of [{ app: 'alpha-check' }, { app: 'alpha-own', hubApp: 'Alpha', kinds: ['alpha-own', 'alpha-check'] }]) {
        for (const level of [40, '40']) {
            assert.equal(why(reserved(pin), level), pinned(pin.app), 'no table');
            assert.equal(why({ ...TABLE, ...reserved(pin) }, level), null, 'the table names it');
        }
    }
});

// ---- a held seat and an asker listed in /state ----

/** held(view, level): a held seat on M1 (resumed: nothing is asked of a hub) that sees view.state; -> the list of its early
 *  renewals (the regular one is 10 s away). The client's renew and release are stubs until the test ends. */
function seats(t) {
    const { renew, release } = client, renewals = new Map(), all = [];
    client.renew = async id => { renewals.get(id).push(Date.now()); return { ok: true, stop: null }; };
    client.release = async () => ({ ok: true });
    t.after(async () => { for (const s of all) await s.release(); client.renew = renew; client.release = release; });
    return (view, level) => {
        const id = `c-levels-${all.length + 1}`, mine = [];
        renewals.set(id, mine);
        all.push(Seat.resume({ machine: M1, by: 'seat under test', what: 'a job', level, id, until: Date.now() + 180e3, stateCache: { now: () => view.state } }));
        return mine;
    };
}
const asked = (level, table = TABLE) => ({ ...table, machines: { [M1]: { holder: null, want: null, waiting: [{ by: 'Bravo desk', what: 'a clip', level, ready: true }] } } });

test('a held seat renews early for a ready asker at 90 above its own number: not when its own is 95, not before an answer has pinApps', async t => {
    const held = seats(t), late = { state: asked(90, {}) };
    const got = {
        kind: held({ state: asked(90) }, 'alpha-check'),
        number: held({ state: asked(90) }, 40),
        above: held({ state: asked(90) }, 95),
        outside: held({ state: asked(90) }, 'zulu-job'),
        late: held(late, 'alpha-check'),
    };
    await sleep(1300);
    assert.deepEqual(Object.fromEntries(Object.entries(got).map(([k, v]) => [k, v.length])), { kind: 1, number: 1, above: 0, outside: 0, late: 0 });
    late.state = asked(90);   // the helper answers with its table from now on
    await sleep(900);
    assert.equal(got.late.length, 1, 'the table is read from each answer');
});

test('an asker at 89 brings no renewal forward, one at 90 does', async t => {
    assert.equal(ASK_NOW_LEVEL, 90);
    const held = seats(t);
    const under = held({ state: asked(89) }, 'alpha-check'), at = held({ state: asked(90) }, 'alpha-check');
    await sleep(1300);
    assert.deepEqual([under.length, at.length], [0, 1]);
});
