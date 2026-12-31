'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { start } = require('../test/fake-hub.js');
const { ControlHub } = require('./control-hub.js');

test('register, then a turn: ask, check in until the hub says stop, done - every write with the key', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        assert.equal((await hub.register({ about: 'tests', machines: ['pc'] })).ok, true);
        fake.next.checkin.push({ ok: true, stop: true, askAgain: false, why: 'Bravo took over' });
        const why = await hub.withTurn('pc', 'picture 1', { pids: [42] }, signal =>
            new Promise(resolve => signal.addEventListener('abort', () => resolve(signal.reason.message))));
        assert.equal(why, 'Bravo took over');
        assert.deepEqual(fake.log.map(l => l.path), ['/register', '/ask', '/checkin', '/done']);
        assert.deepEqual(fake.log[1].body, { app: 'Echo', machine: 'pc', detail: 'picture 1', stop: { pids: [42], units: [] }, onlyIfFree: false });
        assert.deepEqual(fake.log[3].body, { id: 'g-1' });
        assert.ok(fake.log.every(l => l.key === 'test-key'));
    } finally { await fake.close(); }
});

test('busy: says why at once, or asks again until waitBusySec is over', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: false, busy: 'Bravo', why: 'busy - Bravo has it' });
        await assert.rejects(hub.withTurn('pc', 'x', {}, async () => 1), /busy - Bravo has it/);
        fake.next.ask.push({ ok: false, busy: 'Bravo', why: 'busy - Bravo has it' });
        assert.equal(await hub.withTurn('pc', 'x', { waitBusySec: 10, retrySec: 0.05 }, async () => 'worked'), 'worked');
        assert.equal(fake.log.filter(l => l.path === '/ask').length, 3);
    } finally { await fake.close(); }
});

test('the work throws: the turn is still given back', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        await assert.rejects(hub.withTurn('pc', 'x', {}, async () => { throw new Error('boom'); }), /boom/);
        assert.equal(fake.log.at(-1).path, '/done');
    } finally { await fake.close(); }
});

test('no key: a clear error', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: '' });
        await assert.rejects(hub.register({}), /app key/);
    } finally { await fake.close(); }
});

test('a refusal that is not busy (Game mode, unknown machine): throws at once, even with waitBusySec', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: false, why: 'PC Game mode is on' });
        await assert.rejects(hub.withTurn('pc', 'x', { waitBusySec: 10, retrySec: 0.05 }, async () => 1), /Game mode/);
        assert.equal(fake.log.filter(l => l.path === '/ask').length, 1);
    } finally { await fake.close(); }
});

test('addressOf: the address the hub says to use; a refusal throws its why', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        assert.equal(await hub.addressOf('atlas'), '192.0.2.26');
        assert.equal(fake.log.at(-1).query, 'target=atlas&from=pc');
        await hub.addressOf('bolt', 'atlas');
        assert.equal(fake.log.at(-1).query, 'target=bolt&from=atlas');
        fake.next.address.push({ _status: 400, ok: false, why: 'no such system: nope' });
        await assert.rejects(hub.addressOf('nope'), /no such system: nope/);
    } finally { await fake.close(); }
});

test('several machines at once: the ask sends machines and each one\'s stop', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        await hub.ask(['atlas', 'bolt'], 'split', { stops: { atlas: { units: ['split.service'] } } });
        assert.deepEqual(fake.log.at(-1).body, { app: 'Echo', machines: ['atlas', 'bolt'], detail: 'split', stops: { atlas: { units: ['split.service'] } }, onlyIfFree: false });
    } finally { await fake.close(); }
});

test('reports: ask and check-in send progress, etaSec and next only when given; report() in withTurn goes with the next check-in', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        await hub.ask('pc', 'scene', { report: { progress: 'frame 1/120', etaSec: 1800, next: [{ detail: 'render', sec: 1200 }] } });
        assert.deepEqual(fake.log[0].body, { app: 'Echo', machine: 'pc', detail: 'scene', stop: { pids: [], units: [] }, onlyIfFree: false,
            progress: 'frame 1/120', etaSec: 1800, next: [{ detail: 'render', sec: 1200 }] });
        await hub.checkin('g-1', { progress: 'frame 2/120' });
        assert.deepEqual(fake.log[1].body, { id: 'g-1', progress: 'frame 2/120' });
        fake.next.checkin.push({ ok: true, stop: false }, { ok: true, stop: true, why: 'enough' });
        await hub.withTurn('pc', 'scene', {}, (signal, report) => {
            report({ progress: 'frame 40/120' });
            report({ etaSec: 600 });
            return new Promise(resolve => signal.addEventListener('abort', resolve));
        });
        const checkins = fake.log.filter(l => l.path === '/checkin').slice(1).map(l => l.body);
        assert.deepEqual(checkins, [{ id: 'g-1', progress: 'frame 40/120', etaSec: 600 }, { id: 'g-1' }]);
    } finally { await fake.close(); }
});

test('ask: uses, vramGb and ramGb go with the ask only when given', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        await hub.ask('lab1', 'build', { uses: 'cpu', ramGb: 20 });
        const b = fake.log[0].body;
        assert.deepEqual([b.uses, b.ramGb, 'vramGb' in b], ['cpu', 20, false]);
        await hub.ask('lab1', 'x');
        assert.equal('uses' in fake.log[1].body, false);
    } finally { await fake.close(); }
});

test('ask: by (who runs it) goes with the ask only when given', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        await hub.ask('lab1', 'smoke test', { by: 'lab session' });
        assert.equal(fake.log[0].body.by, 'lab session');
        await hub.ask('lab1', 'x');
        assert.equal('by' in fake.log[1].body, false);
    } finally { await fake.close(); }
});

test('waiting line: waitBusySec joins the line (wait: true), /wait until the turn starts, same id, done at the end', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: false, waiting: true, id: 'g-1', place: 1, busy: 'Bravo', why: 'waiting - Bravo has it; first in line' });
        fake.next.wait.push({ ok: true, waiting: true, place: 1, why: 'waiting - Bravo has it; first in line' });
        assert.equal(await hub.withTurn('pc', 'x', { waitBusySec: 10, retrySec: 0.05 }, async () => 'worked'), 'worked');
        assert.equal(fake.log.find(l => l.path === '/ask').body.wait, true);
        assert.deepEqual(fake.log.filter(l => l.path === '/wait').map(l => l.body.id), ['g-1', 'g-1']);
        assert.deepEqual(fake.log.filter(l => l.path === '/done').map(l => l.body.id), ['g-1']);
    } finally { await fake.close(); }
});

test('waiting line: giving up leaves the line with done and throws the why', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: false, waiting: true, id: 'g-1', place: 1, busy: 'Bravo', why: 'waiting - Bravo has it; first in line' });
        for (let i = 0; i < 2000; i++) fake.next.wait.push({ ok: true, waiting: true, place: 1, why: 'waiting - Bravo has it; first in line' });
        await assert.rejects(hub.withTurn('pc', 'x', { waitBusySec: 0.2, retrySec: 0.05 }, async () => 1), /waiting - Bravo has it/);
        assert.deepEqual(fake.log.filter(l => l.path === '/done').map(l => l.body.id), ['g-1']);
    } finally { await fake.close(); }
});

test('waiting line: a /wait that fails is tried again', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: false, waiting: true, id: 'g-1', place: 1, busy: 'Bravo', why: 'waiting - Bravo has it; first in line' });
        fake.next.wait.push({ _status: 500, ok: false, why: 'the hub failed' });
        assert.equal(await hub.withTurn('pc', 'x', { waitBusySec: 10, retrySec: 0.05 }, async () => 'worked'), 'worked');
        assert.equal(fake.log.filter(l => l.path === '/wait').length, 2);
    } finally { await fake.close(); }
});

test('waiting line: anyOf asks for whichever machine is free first', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        await hub.withTurn(null, 'x', { anyOf: ['atlas', 'bolt'], waitBusySec: 10 }, async () => 1);
        const b = fake.log.find(l => l.path === '/ask').body;
        assert.deepEqual(b.anyOf, ['atlas', 'bolt']);
        assert.equal(b.machine, undefined);
        assert.equal(b.wait, true);
    } finally { await fake.close(); }
});

test('take-over, live wait: /wait until the hub says the work may start - not a sleep of waitSec', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: true, id: 'g-1', waitSec: 23, checkInSec: 30, liveWait: true });
        fake.next.wait.push({ ok: true, waiting: false, machine: 'pc', waitSec: 20, checkInSec: 30 });   // the old holder is still wrapping up
        const t0 = Date.now();                                                                           // then the default answer: waitSec 0
        assert.equal(await hub.withTurn('pc', 'x', {}, async () => 'worked'), 'worked');
        assert.ok(Date.now() - t0 < 5000, `started after ${Date.now() - t0} ms`);
        assert.deepEqual(fake.log.map(l => l.path), ['/ask', '/wait', '/wait', '/done']);
        assert.deepEqual(fake.log[1].body, { id: 'g-1' });
    } finally { await fake.close(); }
});

test('take-over on an older hub (no liveWait): waits waitSec as before', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: true, id: 'g-1', waitSec: 1, checkInSec: 30 });
        const t0 = Date.now();
        assert.equal(await hub.withTurn('pc', 'x', {}, async () => 'worked'), 'worked');
        assert.ok(Date.now() - t0 >= 950);
        assert.deepEqual(fake.log.map(l => l.path), ['/ask', '/done']);
    } finally { await fake.close(); }
});

test('check-ins run while waiting to start; a stop in that time means the work never starts', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: true, id: 'g-1', waitSec: 23, checkInSec: 1, liveWait: true });
        fake.next.wait.push({ ok: true, waiting: false, machine: 'pc', waitSec: 20, checkInSec: 1, _repeat: true });
        fake.next.checkin.push({ ok: false, stop: true, askAgain: false, why: 'Alpha took over' });
        let ran = false;
        await assert.rejects(hub.withTurn('pc', 'x', {}, async () => { ran = true; }), /Alpha took over/);
        assert.equal(ran, false);
        assert.equal(fake.log.at(-1).path, '/done');
        assert.ok(fake.log.filter(l => l.path === '/wait').length <= 4, 'a quick "not yet" is not asked again in a tight loop');
    } finally { await fake.close(); }
});

test('a hub with a line (liveWait): a refusal that does not wait is final - not asked again every few seconds', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        // the real shape of a Game mode refusal: reservedBy is set
        fake.next.ask.push({ ok: false, reservedBy: 'Game mode', why: 'PC Game mode is on - no AI on This PC', liveWait: true, _repeat: true });
        await assert.rejects(hub.withTurn('pc', 'x', { waitBusySec: 10, retrySec: 0.05 }, async () => 1), /Game mode/);
        assert.equal(fake.log.filter(l => l.path === '/ask').length, 1);
    } finally { await fake.close(); }
});

test('Ctrl+C during the work: the signal aborts, done is sent, then the signal is raised again', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        const raised = [];
        hub.reraise = sig => raised.push(sig);
        const before = process.listenerCount('SIGINT');
        const why = await hub.withTurn('pc', 'x', {}, signal => new Promise(resolve => {
            signal.addEventListener('abort', () => resolve(signal.reason.message));
            setTimeout(() => process.emit('SIGINT'), 50);
        }));
        assert.match(why, /SIGINT/);
        await new Promise(r => setTimeout(r, 200));
        assert.deepEqual(raised, ['SIGINT']);
        assert.ok(fake.log.some(l => l.path === '/done'));
        assert.equal(process.listenerCount('SIGINT'), before);
    } finally { await fake.close(); }
});

test('a program with its own Ctrl+C handler keeps it: the client adds none', async () => {
    const fake = await start();
    const own = () => {};
    process.on('SIGINT', own);
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        let during = -1;
        await hub.withTurn('pc', 'x', {}, async () => { during = process.listenerCount('SIGINT'); });
        assert.equal(during, 1);
    } finally { process.removeListener('SIGINT', own); await fake.close(); }
});

test('a turn that is itself stopped while it waits to start: /wait says stop, the work never starts', async () => {
    const fake = await start();
    try {
        const hub = new ControlHub({ app: 'Echo', url: fake.url, key: 'test-key' });
        fake.next.ask.push({ ok: true, id: 'g-1', waitSec: 23, checkInSec: 30, liveWait: true });
        fake.next.wait.push({ ok: true, waiting: false, machine: 'pc', waitSec: 0, stop: true, why: 'Alpha took over' });
        let ran = false;
        await assert.rejects(hub.withTurn('pc', 'x', {}, async () => { ran = true; }), /Alpha took over/);
        assert.equal(ran, false);
        assert.deepEqual(fake.log.map(l => l.path), ['/ask', '/wait', '/done']);
    } finally { await fake.close(); }
});

test('the re-raise ends the program when Windows cannot send that signal to itself (SIGHUP, SIGBREAK)', () => {
    const hub = new ControlHub({ app: 'Echo', url: 'http://127.0.0.1:9', key: 'k' });
    const kill = process.kill, exit = process.exit;
    let code = null;
    process.kill = () => { throw Object.assign(new Error('kill ENOSYS'), { code: 'ENOSYS' }); };
    process.exit = c => { code = c; };
    try { hub.reraise('SIGHUP'); } finally { process.kill = kill; process.exit = exit; }
    assert.equal(code, 1);
});
