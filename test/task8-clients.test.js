// Tests can't reach the live hub (12-06).
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { bareEnv } = require('./stand-ins.js');

// ---- item 4: node --test never reaches the live hub ----
test('under node --test without CONTROL_HUB_URL the client address is dead (port 1), with it that address', () => {
    assert.ok(process.env.NODE_TEST_CONTEXT, 'this file runs under node --test');
    const probe = "const c=require(process.argv[1]);const s=require(process.argv[2]);console.log(JSON.stringify(c._base()))";
    const run = env => spawnSync(process.execPath, ['-e', probe, path.join(__dirname, '..', 'client.js'), path.join(__dirname, '..', 'seat.js')],
        { env, encoding: 'utf8' });
    // bareEnv: no address and no mark of the test runner, but for what each line gives it
    assert.equal(JSON.parse(run(bareEnv({ NODE_TEST_CONTEXT: 'child-v8' })).stdout), 'http://127.0.0.1:1');
    assert.equal(JSON.parse(run(bareEnv()).stdout), 'http://127.0.0.1:8070');
    assert.equal(JSON.parse(run(bareEnv({ NODE_TEST_CONTEXT: 'child-v8', CONTROL_HUB_URL: 'http://127.0.0.1:5555/' })).stdout), 'http://127.0.0.1:5555');
});

// Cut-over 12-13: a seat starts only an app's own-order helper (8072), never the hub (8070, it starts at sign-in).
test('Seat auto-start of the own-order helper is off under node --test without CONTROL_HUB_STATUS_URL; the hub\'s address never allows it', () => {
    const probe = "const s=require(process.argv[1]);console.log(JSON.stringify(s._hubStartAllowed()))";
    const run = env => spawnSync(process.execPath, ['-e', probe, path.join(__dirname, '..', 'seat.js')], { env, encoding: 'utf8' });
    assert.equal(JSON.parse(run(bareEnv({ NODE_TEST_CONTEXT: 'child-v8' })).stdout), false);
    assert.equal(JSON.parse(run(bareEnv()).stdout), true);
    assert.equal(JSON.parse(run(bareEnv({ NODE_TEST_CONTEXT: 'child-v8', CONTROL_HUB_STATUS_URL: 'http://127.0.0.1:8072' })).stdout), true);
    assert.equal(JSON.parse(run(bareEnv({ NODE_TEST_CONTEXT: 'child-v8', CONTROL_HUB_URL: 'http://127.0.0.1:8070' })).stdout), false);
    assert.equal(JSON.parse(run(bareEnv({ NODE_TEST_CONTEXT: 'child-v8', CONTROL_HUB_STATUS_URL: 'http://127.0.0.1:8070' })).stdout), false);
});
