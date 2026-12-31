// A third app, ranked between two others: its kind (charlie-clip) is plain - no order of its own to pass - and has the number
// 80 in the own-order helper's table. A Seat and the seat.js command line of that kind.
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { useStandIns, M1 } = require('./stand-ins.js');
const client = require('../client.js');
const seatMod = require('../seat.js');

test('a Seat of a third app\'s kind asks as that app and holds at 80; a reservation for the kind is its own, one for another app\'s kind is not', async t => {
    const h = await useStandIns(t);
    const s = new seatMod.Seat({ machine: M1, by: 'Charlie tool (Delta 1844)', what: 'stills', level: 'charlie-clip', renewMs: 100 });
    assert.equal(await s.take(), true);
    assert.equal(h.fake.asks.at(-1).app, 'Charlie');
    assert.equal(h.fake.asks.at(-1).detail, 'charlie-clip: stills', 'the hub is told the kind');
    const { level, levelName } = (await client.helperState()).machines[M1].holder;   // 80 is also what the helper says of this app when no kind is told
    assert.deepEqual([level, levelName], [80, 'charlie-clip']);
    // a pin on its system to another app stops it; a pin to its own kind does not
    assert.equal(seatMod.hubStopFor({ machines: { [M1]: { pin: { app: 'charlie-clip', by: 'x' } } }, pins: [] }, { id: s.id, machine: M1, level: 'charlie-clip' }), null);
    assert.match(seatMod.hubStopFor({ machines: { [M1]: { pin: { app: 'alpha-check', by: 'x' } } }, pins: [] }, { id: s.id, machine: M1, level: 'charlie-clip' }) || '', /pinned to alpha-check by x/);
    await s.release();
});

test('seat.js as a command: --level with a third app\'s kind is accepted and holds at 80', async t => {
    const h = await useStandIns(t);
    const child = spawn(process.execPath, [path.join(__dirname, '..', 'seat.js'), '--machine', M1, '--level', 'charlie-clip', '--what', 'cli', '--by', 'cli-third', '--renew-sec', '1',
        '--', process.execPath, '-e', 'setTimeout(()=>{}, 3000)'], { env: process.env, stdio: ['ignore', 'pipe', 'pipe'] });
    t.after(() => child.kill());
    let err = '';
    child.stderr.on('data', d => { err += d; });
    let level = null;
    for (let i = 0; i < 60 && level === null; i++) {
        await new Promise(r => setTimeout(r, 100));
        const hd = (await client.helperState()).machines[M1].holder;
        if (hd && hd.app === 'Charlie') level = hd.level;
    }
    assert.equal(level, 80, err);
    assert.equal(h.fake.asks.at(-1).detail, 'charlie-clip: cli', 'the hub is told the kind');
});
