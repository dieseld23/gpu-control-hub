// Task 1a (phase 3): state-cache.js, the one place every JS app reads the hub's /state. Fake state functions and a fake clock.
const test = require('node:test');
const assert = require('node:assert/strict');
const { createStateCache, shared } = require('../state-cache.js');

const body = n => ({ machines: {}, n });
const sleep = ms => new Promise(r => setTimeout(r, ms));
function clockAt() { const c = { t: 1e6, now() { return c.t; } }; return c; }

test('now() is null before the first answer, then the body; it starts the first request itself', async () => {
    let calls = 0;
    const c = createStateCache({ state: async () => { calls++; return body(calls); } });
    assert.equal(c.now(), null);
    assert.equal(calls, 1);
    await sleep(10);
    assert.equal(c.now().n, 1);
});

test('now() asks again only when the answer is older than refreshMs, and one request at a time', async () => {
    const clock = clockAt();
    let calls = 0, release;
    const c = createStateCache({ now: clock.now, state: () => { calls++; return new Promise(r => { release = () => r(body(calls)); }); } });
    c.now(); c.now(); c.now();
    assert.equal(calls, 1, 'one request at a time');
    release(); await sleep(5);
    clock.t += 1000;
    assert.equal(c.now().n, 1); assert.equal(calls, 1, 'under 2 s old: no new request');
    clock.t += 1500;
    assert.equal(c.now().n, 1); assert.equal(calls, 2, 'over 2 s old: the old answer is still given, a refresh starts');
    release(); await sleep(5);
    assert.equal(c.now().n, 2);
});

test('now() gives null once the answer is older than freshMs', async () => {
    const clock = clockAt();
    let ok = true;
    const c = createStateCache({ now: clock.now, state: async () => (ok ? body(1) : null) });
    await c.get();
    assert.ok(c.now());
    ok = false;
    clock.t += 16e3;
    assert.equal(c.now(), null);
});

test('get(): an answer under refreshMs old comes at once; else it asks', async () => {
    const clock = clockAt();
    let calls = 0;
    const c = createStateCache({ now: clock.now, state: async () => body(++calls) });
    assert.equal((await c.get()).n, 1);
    assert.equal((await c.get()).n, 1); assert.equal(calls, 1);
    clock.t += 3000;
    assert.equal((await c.get()).n, 2);
});

test('get() resolves null after waitMs for a state function that hangs, and keeps the late answer', async () => {
    let release;
    const c = createStateCache({ waitMs: 40, state: () => new Promise(r => { release = () => r(body(7)); }) });
    const t0 = Date.now();
    assert.equal(await c.get(), null);
    assert.ok(Date.now() - t0 < 200);
    release(); await sleep(5);
    assert.equal(c.now().n, 7, 'the late answer is kept');
    assert.equal((await c.get()).n, 7);
});

test('get() from many callers shares one request', async () => {
    let calls = 0;
    const c = createStateCache({ state: async () => { calls++; await sleep(20); return body(calls); } });
    const all = await Promise.all([c.get(), c.get(), c.get()]);
    assert.equal(calls, 1);
    assert.ok(all.every(a => a.n === 1));
});

test('never throws: a state function that throws or rejects, an answer that is not a state', async () => {
    let c = createStateCache({ state: () => { throw new Error('x'); } });
    assert.equal(c.now(), null); assert.equal(await c.get(), null);
    c = createStateCache({ state: async () => { throw new Error('x'); } });
    assert.equal(await c.get(), null);
    c = createStateCache({ state: async () => 'nope' });
    assert.equal(await c.get(), null);
});

test('_set replaces the state function and forgets the snapshot', async () => {
    const c = createStateCache({ state: async () => body(1) });
    await c.get();
    c._set(async () => body(2));
    assert.equal(c.now(), null);
    await sleep(5);
    assert.equal(c.now().n, 2);
});

test('shared is one cache with the same shape', () => {
    assert.equal(typeof shared.now, 'function'); assert.equal(typeof shared.get, 'function'); assert.equal(typeof shared._set, 'function');
});
