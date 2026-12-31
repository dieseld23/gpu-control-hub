'use strict';
// keep.js: the check-in keeper Hub.psm1 starts for each claim (cut-over 12-13). A PowerShell caller doesn't stay
// running, so this small process checks in with the hub every few seconds until the lease end in <keep dir>\<id>.json, then
// sends /done; deleting that file (Remove-HubClaim) ends it at once.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawn } = require('child_process');
const { useStandIns, M2 } = require('./stand-ins.js');
const client = require('../client.js');

const KEEP = path.join(__dirname, '..', 'keep.js');
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, ms = 4000) {
    const end = Date.now() + ms;
    for (;;) {
        const v = await fn();
        if (v) return v;
        if (Date.now() > end) return v;
        await sleep(40);
    }
}
const post = async (url, p, body, key) => (await fetch(url + p, { method: 'POST', headers: { 'content-type': 'application/json', ...(key ? { 'x-hub-key': key } : {}) }, body: JSON.stringify(body) })).json();
const get = async (url, p) => (await fetch(url + p)).json();

/** A turn on M2 with its keep file and its keeper: bravo-aid, or with own the own-order kind alpha-night, then noted at the
 *  helper as Hub.psm1 does (by and what are not the detail's words: only the note can have told them).
 *  key: the stand-in hub refuses writes without it (401); the keeper gets it as CONTROL_HUB_KEY (12-22 D4). noKey: the keeper
 *  has none at all. Neither: it has the made-up key of useStandIns, and the hub asks for none.
 *  The keeper is told to check in every 150 ms (told nothing it is 5 s). */
async function setup(t, { own = false, untilMs = 60000, key, noKey = false, doneRetryMs } = {}) {
    const h = await useStandIns(t, key ? { hub: { requireKey: key } } : {});
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-keep-'));
    const level = own ? 'alpha-night' : 'bravo-aid';
    const ask = { app: own ? 'Alpha' : 'Bravo', detail: `${level}: keep test`, machine: M2, onlyIfFree: false };
    const g = await post(h.hubUrl, '/ask', ask, key);
    assert.equal(g.ok, true);
    const file = path.join(dir, `${g.id}.json`);
    const keep = { until: new Date(Date.now() + untilMs).toISOString(), hub: h.hubUrl, status: h.url, own, ask,
        note: { by: 'suite', what: 'x', level, quietOk: true } };
    fs.writeFileSync(file, JSON.stringify(keep));
    if (own) await post(h.url, '/note', { id: g.id, ...keep.note });
    // the environment has CONTROL_HUB_URL (useStandIns), as the PowerShell caller's own has it in a test: a hub at another address never gets the real key file
    const child = spawn(process.execPath, [KEEP, g.id, '60', dir], { env: { ...process.env, CONTROL_HUB_KEEP_CHECKIN_MS: '150',
        ...(key ? { CONTROL_HUB_KEY: key } : {}), ...(noKey ? { CONTROL_HUB_KEY: undefined, CONTROL_HUB_KEY_FILE: undefined } : {}), ...(doneRetryMs ? { CONTROL_HUB_KEEP_DONE_RETRY_MS: String(doneRetryMs) } : {}) }, stdio: 'ignore' });
    let exitCode = null;
    const exited = new Promise(r => child.on('exit', c => { exitCode = c; r(c); }));
    t.after(async () => { if (exitCode === null) { child.kill(); await exited; } fs.rmSync(dir, { recursive: true, force: true }); });
    return { h, dir, file, id: g.id, child, exited, ask, keep, mine: path.join(dir, `${g.id}.hub.json`), code: () => exitCode };
}
const grantIds = async h => (await get(h.hubUrl, '/_test/grants')).map(g => g.id);
const checkinsFor = async (h, id) => (await get(h.hubUrl, '/_test/checkins')).filter(c => c.id === id).length;
/** The notes the keeper sent the helper (own-order turns): all but setup's own first one. */
const keeperNotes = h => h.helper.bodies('/note').slice(1);
/** Who holds M2, as the own-order helper says it. */
const holder = async () => (await client.helperState()).machines[M2].holder;

test('keep: checks in, done at lease end', async t => {
    const k = await setup(t, { untilMs: 1200 });
    assert.ok(await waitFor(async () => (await checkinsFor(k.h, k.id)) >= 2), 'checks in while the lease runs');
    assert.ok((await grantIds(k.h)).includes(k.id), 'still held before the lease end');
    assert.equal(await Promise.race([k.exited, sleep(4000).then(() => 'still running')]), 0, 'exits at the lease end');
    assert.ok(!(await grantIds(k.h)).includes(k.id), '/done sent');
    assert.ok(!fs.existsSync(k.file) && !fs.existsSync(k.mine), 'its files are gone');
    assert.deepEqual(k.h.helper.seen, [], 'a kind without its own order: nothing for the own-order helper');
});

test('keep: file deleted -> done and exit', async t => {
    const k = await setup(t);
    assert.ok(await waitFor(async () => fs.existsSync(k.mine)), 'writes its own file');
    assert.equal(JSON.parse(fs.readFileSync(k.mine, 'utf8')).pid, k.child.pid, 'its own file names its pid');
    fs.unlinkSync(k.file);
    assert.equal(await Promise.race([k.exited, sleep(3000).then(() => 'still running')]), 0);
    assert.ok(!(await grantIds(k.h)).includes(k.id), '/done sent');
    assert.ok(!fs.existsSync(k.mine), 'its own file is gone');
});

test('keep: a later lease end in the file keeps it going', async t => {
    const k = await setup(t, { untilMs: 1500 });
    assert.ok(await waitFor(async () => fs.existsSync(k.mine)), 'the keeper has read the first lease end');   // it writes its own file after that
    const f = JSON.parse(fs.readFileSync(k.file, 'utf8'));
    fs.writeFileSync(k.file, JSON.stringify({ ...f, until: new Date(Date.now() + 60000).toISOString() }));   // Update-HubClaim
    await sleep(Date.parse(f.until) + 500 - Date.now());
    assert.equal(k.code(), null, 'still running past the first lease end');
    assert.ok((await grantIds(k.h)).includes(k.id));
});

test('keep: a stop is written to its own file for Update-HubClaim', async t => {
    const k = await setup(t);
    await post(k.h.hubUrl, '/_test/stop', { id: k.id });
    assert.ok(await waitFor(async () => fs.existsSync(k.mine) && JSON.parse(fs.readFileSync(k.mine, 'utf8')).stop === true), 'stop: true');
    assert.equal(JSON.parse(fs.readFileSync(k.mine, 'utf8')).stopWhy, 'stopped from the window', "the hub's why (12-13)");
});

// 12-23: the keeper's check-in refused for the app key (401) - the PowerShell caller learns it as a stop with the reason
test('keep: a check-in refused for the app key is written as a stop with the plain reason for Update-HubClaim', async t => {
    const k = await setup(t, { noKey: true });
    await post(k.h.hubUrl, '/_test/require-key', { key: 'the-real-key' });   // the keeper has no key
    assert.ok(await waitFor(async () => fs.existsSync(k.mine) && JSON.parse(fs.readFileSync(k.mine, 'utf8')).stop === true), 'stop: true');
    assert.match(JSON.parse(fs.readFileSync(k.mine, 'utf8')).stopWhy, /^the app key is missing or wrong/);
});

test('keep: the hub forgot the grant -> asks again with the stored request, new id in its own file, an own-order turn noted again', async t => {
    const k = await setup(t, { own: true });
    await post(k.h.hubUrl, '/_test/forget', { id: k.id });
    const mine = await waitFor(async () => {
        if (!fs.existsSync(k.mine)) return null;
        const m = JSON.parse(fs.readFileSync(k.mine, 'utf8'));
        return m.hubId && m.hubId !== k.id ? m : null;
    });
    assert.ok(mine, 'a new hub id');
    assert.ok((await grantIds(k.h)).includes(mine.hubId));
    const asks = await get(k.h.hubUrl, '/_test/asks');
    assert.deepEqual(asks[asks.length - 1], k.ask, 'the same request');
    assert.ok(await waitFor(() => keeperNotes(k.h).length > 0), 'a note for the new grant');
    assert.deepEqual(keeperNotes(k.h), [{ id: mine.hubId, by: 'suite', what: 'x', level: 'alpha-night', quietOk: true, replaces: k.id,
        until: k.keep.until, leaseSec: 60 }], 'one note, whole: who and what, the grant it replaces, the claim\'s own lease end');
    const held = await holder();
    assert.deepEqual([held && held.id, held && held.by], [mine.hubId, 'suite'], 'the own-order helper knows the new grant as that turn');
});

test('keep: a re-ask tells the own-order helper which grant it replaces (the old one is not the holder again)', async t => {
    const k = await setup(t, { own: true });
    const holderId = async () => ((await holder()) || {}).id;
    assert.equal(await holderId(), k.id, 'shown before');
    await post(k.h.hubUrl, '/_test/forget', { id: k.id });
    assert.ok(await waitFor(async () => fs.existsSync(k.mine) && JSON.parse(fs.readFileSync(k.mine, 'utf8')).hubId !== k.id), 'asked again');
    assert.ok(await waitFor(() => keeperNotes(k.h).length > 0), 'a note for the new grant');
    assert.equal(keeperNotes(k.h)[0].replaces, k.id, 'it names the forgotten grant');
    const now = JSON.parse(fs.readFileSync(k.mine, 'utf8')).hubId;
    assert.ok(now !== k.id && await waitFor(async () => (await holderId()) === now), 'the new grant is the holder, the forgotten one is gone');
});

test('keep: an own-order turn at the lease end is noted done at the own-order helper', async t => {
    const k = await setup(t, { own: true, untilMs: 900 });
    assert.ok(await waitFor(async () => ((await holder()) || {}).by === 'suite'), 'the noted turn shows as the holder');
    assert.equal(await Promise.race([k.exited, sleep(4000).then(() => 'still running')]), 0);
    assert.deepEqual(keeperNotes(k.h), [{ id: k.id, done: true }], 'the done note, whole, and no other');
    assert.deepEqual(await grantIds(k.h), [], '/done sent to the hub as well: the note alone hides the turn too');
    assert.equal(await holder(), null, 'freed at once');
});

// ---- 12-22 review D4: the keeper sends the app key (it worked only while the hub's requireAppKey was false) ----

test('keep: a hub that refuses writes without the app key still gets the check-ins and the done', async t => {
    const k = await setup(t, { untilMs: 1200, key: 'keep-test-key' });
    assert.ok(await waitFor(async () => (await checkinsFor(k.h, k.id)) >= 2), 'its check-ins are let in (no 401)');
    assert.equal(await Promise.race([k.exited, sleep(4000).then(() => 'still running')]), 0, 'exits at the lease end');
    assert.ok(!(await grantIds(k.h)).includes(k.id), '/done was let in');
    const keys = await get(k.h.hubUrl, '/_test/keys');
    assert.ok(keys.length >= 4 && keys.every(x => x === 'keep-test-key'), 'every write carried the key');
});

test('keep: a re-ask after the hub forgot the grant carries the app key too', async t => {
    const k = await setup(t, { key: 'keep-test-key' });
    await post(k.h.hubUrl, '/_test/forget', { id: k.id });
    const mine = await waitFor(async () => {
        if (!fs.existsSync(k.mine)) return null;
        const m = JSON.parse(fs.readFileSync(k.mine, 'utf8'));
        return m.hubId && m.hubId !== k.id ? m : null;
    });
    assert.ok(mine, 'asked again and got a new hub id');
    assert.ok((await grantIds(k.h)).includes(mine.hubId));
});

test('keep: the app key goes to the hub only, never to the own-order helper', async t => {
    const k = await setup(t, { own: true, untilMs: 700, key: 'keep-test-key' });
    assert.equal(await Promise.race([k.exited, sleep(4000).then(() => 'still running')]), 0);
    assert.ok(k.h.helper.seen.some(s => s.path === '/note' && s.body.done === true), 'the done note reached the own-order helper');
    assert.deepEqual(k.h.helper.seen.filter(s => s.key !== null), [], 'no key in any of its requests');
    assert.ok(k.h.fake.keys.length > 1 && k.h.fake.keys.every(x => x === 'keep-test-key'), 'the keeper had one: the hub got it with every write');
});

// ---- 12-22 review D3 for PowerShell callers: their done comes from this keeper too (Remove-HubClaim deletes the keep file) ----

test('keep: a done that gets no answer is sent again, up to 3 more times; an answer ends it', async t => {
    const k = await setup(t, { untilMs: 900, doneRetryMs: 100 });
    k.h.fake.doneDrops = 2;   // the hub busy for a moment at the lease end: two dones get no answer
    assert.equal(await Promise.race([k.exited, sleep(6000).then(() => 'still running')]), 0);
    assert.equal(k.h.fake.doneTries, 3);
    assert.ok(!(await grantIds(k.h)).includes(k.id), 'the turn ended at the hub with a done');
});

test('keep: after its keep file is deleted (Remove-HubClaim) and the hub never answers the done: 1 + 3 tries, then it still ends and removes its file', async t => {
    const k = await setup(t, { doneRetryMs: 100 });
    assert.ok(await waitFor(async () => fs.existsSync(k.mine)), 'the keeper runs');
    k.h.fake.doneDrops = 99;
    fs.unlinkSync(k.file);
    assert.equal(await Promise.race([k.exited, sleep(8000).then(() => 'still running')]), 0);
    assert.equal(k.h.fake.doneTries, 4);
    assert.ok(!fs.existsSync(k.mine), 'its own file is gone');
});
