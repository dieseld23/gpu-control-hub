// The seat's and the client's side of a later round (12-10): a seat that gives up waiting ends its waiter at
// once (final review m5), the client passes on who is first on a "waiting first" refusal (L3 review m3), a held seat looks
// every 500 ms (fw re-review M2), item 8 (the JS client's hub-down file read takes no damaged limit file, AP1 re-review N1) and
// item 11 (a seat starts a helper only on a refused connection, once a minute per process).
// The hub and the own-order helper are stand-ins (stand-ins.js); nothing real is read or started.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const client = require('../client.js');
const { Seat } = require('../seat.js');
const { LISTS, M1, M2, useStandIns, withUrls, withEnv, deadUrl, wantAt } = require('./stand-ins.js');

const sleep = ms => new Promise(r => setTimeout(r, ms));
const REAL_RENEW = client.renew;
const REAL_RELEASE = client.release;

// ---------------------------------------------------------------- item 2 (final review m5): a seat that gives up ends its waiter

test('a seat that gives up waiting (maxWaitMs) ends its waiter at once, not 90 s later', async t => {
    await useStandIns(t);
    const a = new Seat({ machine: M1, by: 'holder', what: 'x', level: 'alpha-night' });
    assert.equal(await a.take({ maxWaitMs: 0 }), true);
    t.after(() => a.release());
    const b = new Seat({ machine: M1, by: 'gives up', what: 'x', level: 'alpha-night' });
    const p = b.take({ maxWaitMs: 500, pollMs: 100 });
    await sleep(200);
    assert.deepEqual((await client.helperState()).machines[M1].waiting.map(w => w.by), ['gives up'], 'it waits while it waits');
    assert.equal(await p, false);
    assert.deepEqual((await client.helperState()).machines[M1].waiting, [], 'gave up: its waiter is gone at once');
});

test('a seat whose wait is aborted (its signal) ends its waiter at once too', async t => {
    await useStandIns(t);
    const a = new Seat({ machine: M1, by: 'holder', what: 'x', level: 'alpha-night' });
    assert.equal(await a.take({ maxWaitMs: 0 }), true);
    t.after(() => a.release());
    const ac = new AbortController();
    const b = new Seat({ machine: M1, by: 'aborted', what: 'x', level: 'alpha-night' });
    const p = b.take({ pollMs: 100, signal: ac.signal });
    await sleep(200);
    assert.deepEqual((await client.helperState()).machines[M1].waiting.map(w => w.by), ['aborted']);
    ac.abort();
    assert.equal(await p, false);
    assert.deepEqual((await client.helperState()).machines[M1].waiting, []);
});

// ---------------------------------------------------------------- item 7 (L3 review m3): who is first, as a field

test('client.claim passes on who is first in line when it is refused with "waiting first", and names no first on "held by"', async t => {
    const { helper } = await useStandIns(t);
    const w = await wantAt(helper, { machine: M2, by: 'Bravo desk', what: 'a render', level: 'bravo-render', ttlSec: 60 });
    assert.ok(w.id);
    helper.precheckNext({ refuse: 'waiting first: Bravo desk (a render)', first: { by: 'Bravo desk', level: 90 } });   // a real helper's answer while that want waits
    const r = await client.claim({ machine: M2, by: 'suite', what: 'x', level: 'alpha-night' });
    assert.equal(r.granted, false);
    assert.match(r.reason, /^waiting first: Bravo desk \(a render\)$/);
    assert.deepEqual(r.first, { by: 'Bravo desk', level: 90 });
    // the one first in line stops asking, a part of Alpha's takes the machine: "held by" names no first
    const waiting = async () => (await client.helperState()).machines[M2].waiting.map(x => x.by);
    assert.deepEqual(await waiting(), ['Bravo desk', 'suite']);
    assert.deepEqual(await client.unwant(w.id), { ok: true });
    assert.deepEqual(await waiting(), ['suite'], 'its want is gone; the refused claim still waits');
    const held = await client.claim({ machine: M2, by: 'holder', what: 'x', level: 'alpha-night' });
    assert.equal(held.granted, true, JSON.stringify(held));
    const after = await client.claim({ machine: M2, by: 'suite', what: 'x', level: 'alpha-night', queue: false });
    assert.equal(after.granted, false);
    assert.equal(after.reason, 'held by holder');
    assert.equal('first' in after, false, 'held by: no first');
    await client.unwant(r.waiterId);
    await client.release(held.id);
});

// ---------------------------------------------------------------- item 5 (fw re-review M2): the seat looks every 500 ms

test('a held seat looks at the state cache every 500 ms (the cache still asks the hub at most every 2 s)', async t => {
    const cache = { reads: 0, now() { this.reads++; return null; } };
    client.renew = async () => ({ ok: true, stop: null });
    client.release = async () => ({ ok: true });
    const s = Seat.resume({ machine: M1, by: 'seat', what: 'x', level: 'alpha-check', id: 'c1', until: Date.now() + 180e3, stateCache: cache });
    t.after(async () => { await s.release(); client.renew = REAL_RENEW; client.release = REAL_RELEASE; });
    await sleep(1250);
    assert.ok(cache.reads >= 2, `looked ${cache.reads} times in 1.25 s`);
});

// ---------------------------------------------------------------- item 8 (AP1 re-review N1): hub-down file reads agree with the hub

/** Damaged forms of the limit file that PowerShell 5.1 used to read as a limit (AP1 re-review N1): no reader may take one. */
const N1_ROWS = [
    ['a wrong-case key', Buffer.from('{"ApiDayMaxUsd": 50}')],
    ['an all-caps key', Buffer.from('{"APIDAYMAXUSD": 50}')],
    ['single quotes', Buffer.from("{'apiDayMaxUsd': 50}")],
    ['an unquoted key', Buffer.from('{apiDayMaxUsd: 50}')],
    ['UTF-16 with a BOM', Buffer.concat([Buffer.from([0xff, 0xfe]), Buffer.from('{"apiDayMaxUsd": 50}', 'utf16le')])],
    ['a leading zero', Buffer.from('{"apiDayMaxUsd": 050}')],   // fix round 1 m1: PowerShell's readers took these two
    ['a trailing dot', Buffer.from('{"apiDayMaxUsd": 5.}')],
];

test('the JS client reads none from a damaged limit file, and cuts 12.345 to 12.34 as the hub keeps a limit', async t => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-l4-n1-'));
    const file = path.join(dir, 'hub-settings.json');
    t.after(withEnv({ CONTROL_HUB_SETTINGS_FILE: file }));
    t.after(withUrls('http://127.0.0.1:1', 'http://127.0.0.1:1'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    for (const [what, bytes] of N1_ROWS) {
        fs.writeFileSync(file, bytes);
        assert.equal(client._readSettingsFile(), null, what);
        assert.deepEqual(await client.getSettings(), { ok: false, apiDayMaxUsd: 0, source: 'none' }, what);
    }
    fs.writeFileSync(file, '{"apiDayMaxUsd": 12.345}');
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 12.34, source: 'file' });
    fs.writeFileSync(file, '{"apiDayMaxUsd": 6.5, "at": "x", "by": "y"}');
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 6.5, source: 'file' }, 'a cent value stays as it is');
});

// (fix round 1 m2)
test('a one-try seat in a process that exits at once still starts a helper that is down (the look at its port finishes first)', async t => {
    const { spawnSync } = require('node:child_process');
    const dead = await deadUrl();
    t.after(withUrls(dead, dead));   // the child has this process's environment
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-l4-m2-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const mark = path.join(dir, 'started');
    // like seat.js runCli with --max-wait-min 0: take once, then process.exit at once
    const code = `require(${JSON.stringify(path.join(__dirname, '..', 'hub-apps.js'))}).load(${JSON.stringify(LISTS.apps)});   // the kind is known: it has its own order
const { Seat } = require(${JSON.stringify(path.join(__dirname, '..', 'seat.js'))});
const s = new Seat({ machine: '${M1}', by: 'one try', what: 'x', level: 'alpha-night',
    startHub: () => require('node:fs').writeFileSync(${JSON.stringify(mark)}, 'started') });
s.take({ maxWaitMs: 0 }).then(got => process.exit(got ? 1 : 0));`;
    const r = spawnSync(process.execPath, ['-e', code], { timeout: 15000, encoding: 'utf8' });
    assert.equal(r.status, 0, r.stderr);
    assert.equal(fs.existsSync(mark), true, 'the helper was started before the process ended');
});

// ---------------------------------------------------------------- item 11: a seat starts a helper only when nothing listens

test('a seat whose helper accepts but doesn\'t answer (slow, busy) starts none', async t => {
    const net = require('node:net');
    const seatMod = require('../seat.js');
    const sockets = [];
    const silent = net.createServer(sock => { sockets.push(sock); });   // accepts, never answers
    await new Promise(r => silent.listen(0, '127.0.0.1', r));
    t.after(() => { for (const s of sockets) s.destroy(); silent.close(); });
    const slow = `http://127.0.0.1:${silent.address().port}`;
    t.after(withUrls(slow, slow));
    seatMod._resetHubStart();
    let calls = 0;
    const s = new Seat({ machine: M1, by: 'slow hub', what: 'x', level: 'alpha-night', startHub: () => { calls++; } });
    assert.equal(await s.take({ pollMs: 50, maxWaitMs: 2500 }), false);
    await seatMod._lastHubStart();
    assert.equal(calls, 0, 'a helper that listens is slow, not down');
});

test('a refused address starts a helper at most once a minute per process, not once per seat', async t => {
    const seatMod = require('../seat.js');
    const dead = await deadUrl();
    t.after(withUrls(dead, dead));
    seatMod._resetHubStart();
    let calls = 0;
    const startHub = () => { calls++; };
    const a = new Seat({ machine: M1, by: 'seat a', what: 'x', level: 'alpha-night', startHub });
    const b = new Seat({ machine: M2, by: 'seat b', what: 'x', level: 'alpha-night', startHub });
    assert.equal(await a.take({ pollMs: 50, maxWaitMs: 1200 }), false);
    await seatMod._lastHubStart();
    assert.equal(calls, 1, 'nothing listens: started');
    assert.equal(await b.take({ pollMs: 50, maxWaitMs: 1200 }), false);
    await seatMod._lastHubStart();
    assert.equal(calls, 1, 'another seat in the same process within the minute starts none');
});
