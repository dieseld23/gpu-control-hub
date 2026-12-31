'use strict';
// The hub stand-in itself (test/fake-hub.js), where a client test leans on more than its plain answers.
const test = require('node:test');
const assert = require('node:assert/strict');
const { startFakeHub } = require('./fake-hub.js');
const { lists, M1 } = require('./made-up.js');

const send = (url, method, p, body) => fetch(url + p, { method, headers: { 'content-type': 'application/json' }, body: body ? JSON.stringify(body) : undefined })
    .then(async r => [r.status, await r.json().catch(() => null)]);

test('a reservation on a system whose key has dashes can be ended, as at the real hub', async t => {
    const fake = await startFakeHub({ machines: ['pc', '192-0-2-10'], ranks: ['Alpha', 'Bravo'], apps: [
        { name: 'Alpha', about: 'a', machines: ['pc', '192-0-2-10'], kinds: [{ kind: 'alpha-chat', background: false, ownOrder: false }] }] });
    t.after(() => fake.close());
    const [made] = await send(fake.url, 'POST', '/reserve', { app: 'Alpha', machine: '192-0-2-10', minutes: 5 });
    assert.equal(made, 200);
    assert.equal(fake.state().machines['192-0-2-10'].reservation.app, 'Alpha');
    const [ended, body] = await send(fake.url, 'DELETE', '/reserve/192-0-2-10?app=Alpha');
    assert.deepEqual([ended, body.ok], [200, true]);
    assert.equal(fake.state().machines['192-0-2-10'].reservation, null);
});

test('close() marks the stand-in closed: a helper beside it then knows that the hub does not answer', async t => {
    const fake = await startFakeHub({ machines: ['pc'], ranks: ['Alpha'], apps: [] });
    t.after(() => fake.close());   // closing twice is fine
    assert.equal(fake.closed, false);
    await fake.close();
    assert.equal(fake.closed, true);
});

test('started without lists of its own it knows the made-up ones, a fresh copy each time', async t => {
    const first = await startFakeHub(), second = await startFakeHub();
    t.after(() => Promise.all([first.close(), second.close()]));
    const { apps, ranks, machines } = lists();
    const seen = async f => (await send(f.url, 'GET', '/apps'))[1].apps;
    assert.deepEqual((await seen(first)).map(a => a.name), ranks);
    assert.deepEqual((await seen(first)).filter(a => a.kinds.length).map(a => [a.name, a.kinds]), apps.map(a => [a.name, a.kinds]));
    assert.deepEqual(Object.keys(first.state().machines), machines);
    const [, body] = await send(first.url, 'POST', '/ask', { app: 'Alpha', machine: 'nowhere', detail: 'x' });
    assert.equal(body.why, 'machine must be pc, 192-0-2-10, 192-0-2-20 or 198-51-100-30');
    await send(first.url, 'POST', '/register', { app: 'Delta', about: 'new', kinds: [{ kind: 'delta-x' }], machines: [M1] });
    assert.deepEqual((await seen(second)).find(a => a.name === 'Delta').kinds, [], 'the other one is not touched');
});
