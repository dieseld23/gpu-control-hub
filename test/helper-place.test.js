'use strict';
// A PC without an own-order helper: everything that needs none works through the hub alone, and a kind with its own order never
// gets a turn there. The clients name no helper's place and start none (12-31): that is its app's business. A copy of the
// clients in a temp folder shows it; nothing here reaches 8070/8072.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFile } = require('node:child_process');
const { startHubStandIn, bareEnv } = require('./stand-ins.js');

const HERE = path.join(__dirname, '..');
const CLIENT_FILES = ['client.js', 'seat.js', 'keep.js', 'state-cache.js', 'hub-apps.js', 'hub-env.js'];
const tmp = (t, name) => { const d = fs.mkdtempSync(path.join(os.tmpdir(), name)); t.after(() => fs.rmSync(d, { recursive: true, force: true })); return d; };

/** A copy of the JS clients in a temp folder with this places.json (none: no file at all). -> the folder. */
function copyOfClients(t, places) {
    const dir = tmp(t, 'hub-clients-');
    for (const f of CLIENT_FILES) fs.copyFileSync(path.join(HERE, f), path.join(dir, f));
    if (places !== undefined) fs.writeFileSync(path.join(dir, 'places.json'), JSON.stringify(places));
    return dir;
}
/** Runs code in a new node process (argv[1]: the clients' folder); its last output line is JSON. env is the whole
 *  environment the child gets (bareEnv: no hub address, no mark of the test runner). Not a spawnSync: a stand-in hub in this
 *  process must be able to answer the child. */
function probe(dir, code, env) {
    return new Promise((resolve, reject) => execFile(process.execPath, ['-e', code, dir], { env, encoding: 'utf8', timeout: 30000, windowsHide: true },
        (err, stdout, stderr) => { try { assert.equal(err, null, stderr || stdout); resolve(JSON.parse(stdout.trim().split('\n').pop())); } catch (e) { reject(e); } }));
}
test('no helper: a kind without its own order still claims, checks in and hands back through the hub alone', async t => {
    const fake = await startHubStandIn();
    t.after(() => fake.close());
    const code = `
const dir = process.argv[1], path = require('node:path');
const client = require(path.join(dir, 'client.js')), { Seat } = require(path.join(dir, 'seat.js'));
(async () => {
    const reg = await client.register({ app: 'Zulu', about: 'tests', kinds: [{ kind: 'zulu-job', background: false }, { kind: 'zulu-own', background: false, ownOrder: true }], machines: ['pc'] });
    const logs = [];
    const s = new Seat({ machine: 'pc', by: 'no helper', what: 'a job', level: 'zulu-job', log: l => logs.push(l) });
    const took = await s.take({ maxWaitMs: 0 });
    const may = await s.mayStartJob();
    const held = s.held;
    await s.release();
    const own = await client.claim({ machine: 'pc', by: 'x', what: 'y', level: 'zulu-own', queue: false });   // a kind with its own order: needs the helper
    console.log(JSON.stringify({ reg, took, may, held, logs, own }));
    process.exit(0);
})();`;
    const got = await probe(copyOfClients(t, { keepDir: 'X:\\k' }), code,
        bareEnv({ NODE_TEST_CONTEXT: 'child-v8', CONTROL_HUB_URL: fake.url, CONTROL_HUB_STATUS_URL: 'http://127.0.0.1:1' }));
    assert.equal(got.reg.ok, true);
    assert.deepEqual([got.took, got.may, got.held], [true, '', true]);
    assert.deepEqual(got.logs, ['holding pc']);
    assert.deepEqual([fake.asks.at(-1).app, fake.asks.at(-1).detail], ['Zulu', 'zulu-job: a job']);
    assert.deepEqual(fake.state().machines.pc.grants, [], 'handed back');
    assert.deepEqual(got.own, { granted: false, reason: 'hub down' }, 'its own order is asked at the helper: without one it never gets a turn');
});

test('no client names the place of an app\'s helper or a way to start it', () => {
    for (const f of [...CLIENT_FILES, 'hub_client.py', 'Hub.psm1', 'places.example.json']) assert.doesNotMatch(fs.readFileSync(path.join(HERE, f), 'utf8'), /statusHelper|Start-Hub\.vbs|wscript\.exe/i, f);
});
