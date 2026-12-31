'use strict';
// Starts what the tests talk to instead of the hub and an app's own-order helper: the hub's stand-in (fake-hub.js) and the
// helper's beside it (fake-helper.js: what it does by rule, what a test scripts), on random ports, with the made-up apps,
// kinds and systems of made-up.js. Every test starts them here; no test asks the hub or a helper this PC really has.
//
//   const { useStandIns, M1 } = require('./stand-ins.js');
//   test('...', async t => {
//       const { fake, helper } = await useStandIns(t);                        // started, both addresses set, stopped after t
//       const id = (await client.claim({ machine: M1, by: 'suite', what: 'a job', level: 'alpha-night' })).id;
//       assert.equal(helper.bodies('/precheck')[0].level, 'alpha-night');     // what the helper was sent (helper.seen: every request)
//       assert.equal(fake.asks.at(-1).app, 'Alpha');                          // what the hub was sent
//       helper.advise(fake.grants()[0].id, { stop: 'now', why: 'wanted by chat (-)' });       // script the helper's advice
//       helper.precheckNext({ refuse: 'waiting first: chat (-)' });                           // ... or its next answer
//       fake.stopGrant(id); fake.reserveByUser('Bravo', M1, 30); await fake.close();          // the hub's side; close(): hub down
//   });
//
// Its end comes after every t.after of the test's own, so a cleanup there still reaches both; claims still held then are let
// go of (a failed test must not ask at the next one's hub). A made-up app key is set as well: the hub gets it with each
// write, and the test fails when the helper was sent it. A test about a missing key takes it away: withEnv({ CONTROL_HUB_KEY: undefined }).
//
// A test that says a turn was handed back ends with handedBack(s, M1), s being all that useStandIns gave: it looks at both.
//
// Options: useStandIns(t, { hub: {...}, helper: {...} }). hub: fake-hub.js's own, laid over the made-up apps, ranks,
// machines, stopTakes. helper: fake-helper.js's own, laid over the made-up app, machines, levels, quiet. A list given
// replaces the made-up one. One side alone: startHubStandIn(opts), startHelper(fake, opts) - a helper beside no hub: startHelper(null).
//
// A Python or PowerShell suite runs this file as a program. It prints "PORT <helper's port> HUB <hub's port>" and ends when
// its stdin closes. Scripting and reading go over HTTP (/_test/... of fake-hub.js and of fake-helper.js, listed in their heads):
//
//   proc = subprocess.Popen([NODE, 'test/stand-ins.js'], stdin=PIPE, stdout=PIPE, text=True)
//   _, port, _, hub = proc.stdout.readline().split()         # CONTROL_HUB_STATUS_URL is port's address, CONTROL_HUB_URL hub's
//   helper_ctl(url, 'POST', '/_test/precheck', {'answers': [{'refuse': 'waiting first: chat (-)'}]})
//   sent = [r['body'] for r in helper_ctl(url, 'GET', '/_test/seen') if r['path'] == '/note']
//   helper_ctl(url, 'POST', '/_test/reset', {})               # between two tests; the hub's stand-in keeps its turns
//   proc.stdin.close(); proc.wait()
//
//   $proc = Start-NodeHelper 'stand-ins.js'; $parts = $proc.StandardOutput.ReadLine().Split(' ')
//   Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$($parts[1])/_test/advice" -ContentType 'application/json' `
//       -Body (@{ id = $hubId; stop = 'now'; why = 'wanted by chat (-)' } | ConvertTo-Json)
//
// "node test/stand-ins.js --print-lists" prints the made-up lists as JSON and ends.
const assert = require('node:assert/strict');
const net = require('node:net');
const { startFakeHub } = require('./fake-hub.js');
const { startFakeHelper } = require('./fake-helper.js');
const { lists, M1, M2, M3 } = require('./made-up.js');

const freeze = o => { for (const v of Object.values(o)) if (v && typeof v === 'object') freeze(v); return Object.freeze(o); };
/** The made-up lists, to read (nobody can change them); lists() of made-up.js gives a copy to change. */
const LISTS = freeze(lists());

/** The hub's stand-in with the made-up lists under opts. -> what startFakeHub gives */
function startHubStandIn(opts = {}) {
    const { apps, ranks, machines, stopTakes } = lists();
    return startFakeHub({ apps, ranks, machines, stopTakes, ...opts });
}
/** The helper's stand-in beside that hub (null: the hub never answers), with the made-up lists under opts. -> what startFakeHelper gives */
function startHelper(fake, opts = {}) {
    const { app, machines, levels, quiet } = lists();
    return startFakeHelper({ app, machines, levels, quiet, hubState: () => (fake && !fake.closed ? fake.state() : null), hubUrl: fake ? fake.url : null, ...opts });
}
/** Both. -> {fake, helper, url (the helper's), hubUrl, stopHub(), stop()} */
async function startStandIns({ hub = {}, helper: helperOpts = {} } = {}) {
    const fake = await startHubStandIn(hub);
    let helper;
    try { helper = await startHelper(fake, helperOpts); } catch (err) { await fake.close(); throw err; }
    return { fake, helper, url: helper.url, hubUrl: fake.url, stopHub: () => fake.close(), stop: async () => { await helper.close(); await fake.close(); } };
}

/** Sets env vars (undefined takes one away). -> the undo */
function withEnv(vars) {
    const old = {};
    const set = (k, v) => { if (v === undefined) delete process.env[k]; else process.env[k] = v; };
    for (const [k, v] of Object.entries(vars)) { old[k] = process.env[k]; set(k, v); }
    return () => { for (const [k, v] of Object.entries(old)) set(k, v); };
}
/** Both addresses set. An address left out is taken away: the clients then ask a dead one
 *  in a test, but a child process without NODE_TEST_CONTEXT asks the real one. -> the undo */
const withUrls = (hubUrl, helperUrl) => withEnv({ CONTROL_HUB_URL: hubUrl, CONTROL_HUB_STATUS_URL: helperUrl });

const KEY = 'made-up-key';
/** Both stand-ins for one test (once per test): the addresses and an app key set, everything put back after it. The test
 *  fails when a request to the helper carried the key: that one is for the hub only. -> what startStandIns gives */
async function useStandIns(t, opts) {
    const s = await startStandIns(opts);
    const undo = withUrls(s.hubUrl, s.url), undoKey = withEnv({ CONTROL_HUB_KEY: KEY });
    // registered from inside the first cleanup: so it runs after all the others, which may still release what they hold
    t.after(() => t.after(async () => {
        require('../client.js')._dropAll();
        undoKey();
        undo();
        await s.stop();
        const told = s.helper.seen.filter(r => r.key !== null).map(r => `${r.method} ${r.path}`);
        if (told.length) throw new Error(`the app key was sent to the own-order helper: ${told.join(', ')}`);
    }));
    return s;
}

/** Fails unless every turn of this test is over in both places: the helper shows no holder on these systems (one key or a
 *  list), the hub has no grant left, and the helper got one done for each turn noted with its ticket. No one of the three is
 *  enough: the helper hides a turn it was told is done for 2 s though the hub still has it, and it shows none the hub has ended
 *  though nobody told the helper. s: what useStandIns gave; why: the caller's words, put before what is wrong. */
function handedBack(s, systems, why) {
    const say = what => (why ? `${why}: ${what}` : what);
    const { machines } = s.helper.state(), notes = s.helper.bodies('/note');
    const ids = which => notes.filter(which).map(n => n.id).sort();
    for (const m of [].concat(systems)) assert.equal(machines[m].holder, null, say(`${m} has no holder`));
    assert.deepEqual(s.fake.grants(), [], say('the hub has no grant left'));
    assert.deepEqual(ids(n => n.done), ids(n => n.id && n.ticket), say('the helper got one done for each turn'));
}

/** An environment for a child process: this one without the hub's and the helper's address and without the
 *  mark of node's test runner, then extra. The clients in it ask the real addresses unless extra sets them. */
function bareEnv(extra = {}) {
    const gone = ['NODE_TEST_CONTEXT', 'CONTROL_HUB_URL', 'CONTROL_HUB_STATUS_URL'];
    return { ...Object.fromEntries(Object.entries(process.env).filter(([k]) => !gone.includes(k.toUpperCase()))), ...extra };
}

/** An address where nobody ever listens: port 2 is handed to no program that asks for a free one, so nothing started beside
 *  this test can turn up there (and fetch really tries it; port 1 is one it refuses by itself). */
const deadUrl = () => 'http://127.0.0.1:2';
/** An address that is free now, for something this test starts there later. */
function freeUrl() {
    return new Promise((resolve, reject) => {
        const s = net.createServer().once('error', reject).listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => resolve(`http://127.0.0.1:${port}`)); });
    });
}

if (require.main === module) {
    if (process.argv.includes('--print-lists')) process.stdout.write(JSON.stringify(lists()));
    else startStandIns().then(s => {
        const end = () => s.stop().then(() => process.exit(0));
        process.stdin.on('end', end).on('close', end).resume();
        process.stdout.write(`PORT ${s.helper.port} HUB ${s.fake.port}\n`);
    });
}

/** What a program of the helper's own app does: it asks the helper that a holder hands the system over (POST /want). -> {id, ...} */
const wantAt = (helper, body) => fetch(`${helper.url}/want`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) }).then(r => r.json());

module.exports = { LISTS, M1, M2, M3, wantAt, startHubStandIn, startHelper, startStandIns, useStandIns, handedBack, withUrls, withEnv, bareEnv, deadUrl, freeUrl };
