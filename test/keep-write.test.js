'use strict';
// keep.js: what it has to tell Update-HubClaim (a stop, another id, a turn that is lost) it writes once, into its own file
// <keep dir>\<id>.hub.json. Windows refuses to replace a file while somebody has it open, and Update-HubClaim opens this one
// at every call: so a write that is refused must be made up for. The reader here is a PowerShell process that opens the
// file as Hub.psm1 does (others may read it, not delete it) and keeps it open until the test lets go of it.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawn } = require('child_process');
const { useStandIns, M2 } = require('./stand-ins.js');

const WINDOWS = { skip: process.platform !== 'win32' && 'Windows only' };
const KEEP = path.join(__dirname, '..', 'keep.js');
const LOOK_MS = 150;   // the keeper's look at the hub (5 s without the setting)
// it closes the file when its stdin ends: at letGo(), and by itself when the test is gone
const READER = "$ErrorActionPreference = 'Stop'; $f = [IO.File]::Open($env:OPEN_FILE, 'Open', 'Read', 'Read'); 'open'; [void][Console]::In.ReadLine(); $f.Close()";
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, ms = 4000) {
    const end = Date.now() + ms;
    for (;;) {
        const v = await fn();
        if (v || Date.now() > end) return v;
        await sleep(20);
    }
}

/** A turn of Bravo's on M2 with its keep file and its keeper, which has written its own file. */
async function setup(t, lookMs = LOOK_MS) {
    const h = await useStandIns(t);
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-keep-'));
    const running = [];
    t.after(async () => { for (const p of running) { p.child.kill(); await p.exited; } fs.rmSync(dir, { recursive: true, force: true }); });
    const start = (cmd, args, opts) => {
        const child = spawn(cmd, args, { windowsHide: true, ...opts });
        const p = { child, exited: new Promise(r => child.once('error', r).once('exit', r)) };
        running.push(p);
        return p;
    };
    const ask = { app: 'Bravo', detail: 'bravo-aid: keep test', machine: M2, onlyIfFree: false };
    const { id } = await (await fetch(`${h.hubUrl}/ask`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(ask) })).json();
    const file = path.join(dir, `${id}.json`), mine = path.join(dir, `${id}.hub.json`);
    fs.writeFileSync(file, JSON.stringify({ until: new Date(Date.now() + 60000).toISOString(), hub: h.hubUrl, status: h.url, own: false, ask }));
    const keeper = start(process.execPath, [KEEP, id, '60', dir], { stdio: 'ignore', env: { ...process.env, CONTROL_HUB_KEEP_CHECKIN_MS: String(lookMs) } });
    assert.ok(await waitFor(() => fs.existsSync(mine)), 'the keeper runs');
    return { ...h, id, dir, file, mine, keeper, start,
        /** What the keeper's own file says; {} in the moment it is replaced. */
        said: () => { try { return JSON.parse(fs.readFileSync(mine, 'utf8')); } catch { return {}; } },
        /** Until the hub got n more check-ins. The second one after some news: the look that heard it has ended. */
        looks: async n => { const all = h.fake.checkins.length + n; assert.ok(await waitFor(() => h.fake.checkins.length >= all), 'the keeper checks in'); } };
}
/** The PowerShell process opens the keeper's own file. -> letGo(), done when the file is closed */
async function openFile(k) {
    const reader = k.start('pwsh', ['-NoProfile', '-Command', READER], { stdio: ['pipe', 'pipe', 'inherit'], env: { ...process.env, OPEN_FILE: k.mine } });
    assert.match(String(await Promise.race([new Promise(r => reader.child.stdout.once('data', r)), reader.exited])), /^open/, 'the reader has the file open');
    return () => { reader.child.stdin.end(); return reader.exited; };
}

test('keep: a stop told while a caller has its own file open is written once that is closed, also when the hub has forgotten the turn by then', WINDOWS, async t => {
    const k = await setup(t);
    const letGo = await openFile(k);
    k.fake.stopGrant(k.id);
    await k.looks(2);
    k.fake.forget(k.id);
    await k.looks(1);
    await sleep(2 * LOOK_MS);   // no more check-ins after a stop and "ask again"
    assert.deepEqual(k.said(), { pid: k.keeper.child.pid, hubId: k.id }, 'nothing can be written while it is open');
    await letGo();
    assert.ok(await waitFor(() => k.said().stop === true), 'stop: true');
    assert.equal(k.said().stopWhy, 'stopped from the window', "the hub's reason");
});

test('keep: the new id after the hub forgot the turn is written once a caller has closed the file', WINDOWS, async t => {
    const k = await setup(t);
    const letGo = await openFile(k);
    k.fake.forget(k.id);
    const now = await waitFor(() => k.fake.grants().map(g => g.id)[0]);
    assert.ok(now && now !== k.id, 'asked again');
    await k.looks(2);
    assert.equal(k.said().hubId, k.id, 'the old id while it is open');
    await letGo();
    assert.ok(await waitFor(() => k.said().hubId === now), 'the new id');
});

test('keep: a turn that is lost while a caller has the file open: that is written too, though the keeper asks the hub nothing more', WINDOWS, async t => {
    const k = await setup(t);
    const letGo = await openFile(k);
    k.fake.reserveByUser('Alpha', M2, 30);   // the hub refuses to give it again
    k.fake.forget(k.id);
    assert.ok(await waitFor(() => k.fake.asks.length === 2), 'asked again');
    await sleep(3 * LOOK_MS);
    assert.equal(k.said().lost, undefined, 'nothing can be written while it is open');
    await letGo();
    assert.ok(await waitFor(() => k.said().lost === true), 'lost: true');
});

test('keep: a caller that reads the file for a moment costs no look: the new id is there at once (Update-HubClaim waits for it one look and 1.5 s)', WINDOWS, async t => {
    const k = await setup(t, 1500);
    const fd = fs.openSync(k.mine, 'r');   // the test itself has it open here: another process lets go too late
    try {
        k.fake.forget(k.id);
        assert.ok(await waitFor(() => fs.existsSync(`${k.mine}.tmp`)), 'the first try');
        await sleep(20);
    } finally { fs.closeSync(fd); }
    const now = k.fake.grants().map(g => g.id)[0];
    assert.ok(await waitFor(() => k.said().hubId === now, 700), 'the new id, long before the next look');
});

test('keep: it ends while a caller still has the file open: no temp file stays behind', WINDOWS, async t => {
    const k = await setup(t);
    const letGo = await openFile(k);
    k.fake.stopGrant(k.id);
    await k.looks(2);
    fs.unlinkSync(k.file);   // Remove-HubClaim
    assert.equal(await Promise.race([k.keeper.exited, sleep(3000).then(() => 'still running')]), 0);
    assert.deepEqual(fs.readdirSync(k.dir), [path.basename(k.mine)], 'only the file that is open');
    await letGo();
});
