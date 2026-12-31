'use strict';
// The helper's stand-in (fake-helper.js): the contract list a real helper also passes, then its scripts and their twins over HTTP.
const test = require('node:test');
const assert = require('node:assert/strict');
const { contract } = require('./helper-contract.js');
const { startFakeHelper } = require('./fake-helper.js');
const { startFakeHub } = require('./fake-hub.js');
const { lists, M1 } = require('./made-up.js');

/** Both stand-ins with the made-up lists, put together by hand: stand-ins.js has tests of its own. */
async function start(opts = {}) {
    const { app, apps, ranks, machines, stopTakes, levels, quiet } = lists();
    const fake = await startFakeHub({ apps, ranks, machines, stopTakes });
    const helper = await startFakeHelper({ app, machines, levels, quiet, hubState: () => (fake.closed ? null : fake.state()), hubUrl: fake.url, ...opts });
    return { url: helper.url, helper, fake, settle: async () => {}, stop: async () => { await helper.close(); await fake.close(); } };
}

let ahead = 0;   // the stand-in's clock runs this far ahead; each case starts at the real time
for (const c of contract({ start: () => { ahead = 0; return start({ now: () => Date.now() + ahead }); }, lists: lists(), later: async ms => { ahead += ms; } })) test(`contract ${c.name}`, c.run);

/** The stand-in with steps of its own: ask() is a POST /precheck. */
async function withHelper(t) {
    const s = await start();
    t.after(() => s.stop());
    const send = async (method, path, body, headers = { 'content-type': 'application/json' }) => {
        const r = await fetch(s.url + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
        const text = await r.text();
        return { status: r.status, body: text ? JSON.parse(text) : undefined };
    };
    return { ...s, send, ask: async (by, more = {}) => (await send('POST', '/precheck', { machine: M1, by, what: 'a job', level: 'alpha-night', ...more })).body };
}

test('scripts: refusals, raw answers, advice, laid-over state, routes, what was recorded, reset', async t => {
    const { helper, fake, send, ask } = await withHelper(t);
    // in order, then the rules again; completed like a real refusal
    helper.precheckNext([{ refuse: 'waiting first: chat (-)', first: { by: 'chat', level: 100 } }, null, { status: 500, body: { error: 'broken' } }]);
    await send('POST', '/precheck', { machine: 'nowhere' });                    // an ask that is no good takes no script
    const { waiterId, ...rest } = await ask('suite');
    assert.deepEqual(rest, { ok: false, reason: 'waiting first: chat (-)', holder: null, first: { by: 'chat', level: 100 } });
    assert.deepEqual(helper.state().machines[M1].waiting.map(w => [w.by, w.ready]), [['suite', true]]);
    assert.equal((await send('DELETE', `/want/${waiterId}`)).status, 204);
    assert.equal((await ask('suite')).ok, true, 'null: by the rules');
    assert.deepEqual(await send('POST', '/precheck', { machine: M1, by: 'suite', level: 'alpha-own' }), { status: 500, body: { error: 'broken' } });
    assert.equal((await ask('suite')).ok, true);
    // for one by, kept; before anyone's; an ask that does not wait leaves no waiter
    helper.precheckNext({ refuse: 'held by chat', holder: { by: 'chat' } }, { by: 'desk', repeat: true });
    helper.precheckNext({ refuse: 'for anyone' });
    for (let i = 0; i < 2; i++) assert.deepEqual(await ask('desk', { queue: false }), { ok: false, reason: 'held by chat', holder: { by: 'chat' } });
    assert.equal((await ask('suite')).reason, 'for anyone');
    helper.precheckNext([{ refuse: 'one' }, { refuse: 'two' }], { by: 'desk', repeat: true });
    for (const reason of ['one', 'two', 'two']) assert.equal((await ask('desk', { queue: false })).reason, reason);
    helper.precheckNext([], { by: 'desk' });
    assert.equal((await ask('desk')).reason, 'held by suite', 'an empty list ends it');
    for (const wrong of ['held by x', {}, { reason: 'x' }]) assert.throws(() => helper.precheckNext(wrong), TypeError);

    helper.advise('g1', { stop: 'now', why: 'wanted by chat (-)' });
    helper.advise('g2', { stop: 'at-next-save' });
    assert.deepEqual((await send('GET', '/state')).body.advice, { g1: { stop: 'now', why: 'wanted by chat (-)' }, g2: { stop: 'at-next-save', why: null } });
    helper.advise('g1', null);
    for (const [id, a] of [['g1', 'now'], ['g1', { stop: 'soon' }], ['g1', { why: 'x' }], ['g1', {}], [undefined, { stop: 'now' }]]) assert.throws(() => helper.advise(id, a), TypeError, JSON.stringify([id, a]));
    assert.deepEqual(Object.keys(helper.state().advice), ['g2']);

    helper.patchState({ pinApps: [], machines: { [M1]: { waiting: [] } } });
    let s = helper.state();
    assert.deepEqual([s.pinApps, s.machines[M1].waiting, s.machines[M1].holder, Object.keys(s.advice)], [[], [], null, ['g2']]);
    helper.patchState({ machines: { pc: { holder: { by: 'x' } } } });
    s = helper.state();
    assert.deepEqual([s.pinApps.length, s.machines[M1].waiting.length, s.machines.pc.holder], [8, 2, { by: 'x' }], 'the next patch takes its place');
    helper.patchState(null);
    assert.equal(helper.state().machines.pc.holder, null);


    // recorded: every request as it came, refused ones too
    const n = helper.seen.length;
    await send('POST', '/note', { id: 'g3', progress: 'x' }, { 'content-type': 'application/json', 'x-hub-key': 'made-up' });
    await fetch(`${helper.url}/note`, { method: 'POST', body: '{no' });
    await send('GET', '/health');
    assert.deepEqual(helper.seen.slice(n), [{ method: 'POST', path: '/note', body: { id: 'g3', progress: 'x' }, key: 'made-up' },
        { method: 'POST', path: '/note', body: '{no', key: null }, { method: 'GET', path: '/health', body: null, key: null }]);
    assert.deepEqual(helper.bodies('/note'), [{ id: 'g3', progress: 'x' }, '{no']);

    // reset: notes, tickets, waiting and scripts are gone; the hub's turns are the hub's
    const turn = await fetch(`${fake.url}/ask`, { method: 'POST', body: JSON.stringify({ app: 'Alpha', machine: 'pc', detail: 'alpha-own: x' }) }).then(r => r.json());
    await send('POST', '/note', { id: turn.id, by: 'suite', done: false });
    helper.precheckNext({ refuse: 'no' }, { repeat: true });
    helper.reset();
    s = helper.state();
    assert.deepEqual([helper.seen, s.advice, s.machines[M1].waiting, s.machines.pc.holder.by], [[], {}, [], 'x']);
    assert.equal((await ask('chat', { machine: 'pc' })).ok, true, 'the turn is not noted any more');
    assert.equal((await ask('chat')).ok, true, 'no ticket, no script');
    helper.advise('g1', { stop: 'now' });
    await fake.close();
    assert.deepEqual(helper.state().advice, {}, 'no advice while the hub does not answer');
    await helper.close();
    await helper.close();
});

test('the same over HTTP, neither recorded nor refused', async t => {
    const { helper, send, ask } = await withHelper(t);
    const ok = async (path, body) => assert.deepEqual(await send('POST', path, body, {}), { status: 200, body: { ok: true } }, path);   // no content type needed
    await ok('/_test/precheck', { answers: [{ refuse: 'for desk' }], by: 'desk', repeat: true });
    await ok('/_test/precheck', { answers: { refuse: 'for anyone' } });
    assert.deepEqual([(await ask('desk')).reason, (await ask('desk')).reason, (await ask('suite')).reason], ['for desk', 'for desk', 'for anyone']);
    await ok('/_test/advice', { id: 'g1', stop: 'now', why: 'because' });
    await ok('/_test/state', { patch: { pinApps: [] } });
    let s = (await send('GET', '/state')).body;
    assert.deepEqual([s.advice, s.pinApps], [{ g1: { stop: 'now', why: 'because' } }, []]);
    await ok('/_test/advice', { id: 'g1' });
    await ok('/_test/state', { patch: null });
    s = (await send('GET', '/state')).body;
    assert.deepEqual([s.advice, s.pinApps.length], [{}, 8]);
    const wrong = await send('POST', '/_test/precheck', { answers: [{ reason: 'x' }] });
    assert.deepEqual([wrong.status, /precheckNext takes/.test(wrong.body.error)], [500, true], 'a script that says nothing is an error, not a pass');

    const seen = (await send('GET', '/_test/seen')).body;
    assert.deepEqual(seen, helper.seen);
    assert.deepEqual(seen.map(r => r.path), ['/precheck', '/precheck', '/precheck', '/state', '/state']);
    await ok('/_test/reset');
    assert.deepEqual((await send('GET', '/_test/seen')).body, []);
    assert.equal((await ask('desk')).ok, true);
});
