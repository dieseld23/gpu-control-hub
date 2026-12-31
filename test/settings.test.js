// The paid API day limit (12-10). The hub keeps the limit, its file and the day's spend; tested here: the JS client's
// getSettings / setSettings with its read of that file while the hub is down, and the settings the clients take from the environment. The hub is its stand-in, the files are in temp folders.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const client = require('../client.js');
const { _hubStartAllowed } = require('../seat.js');
const { env, place } = require('../hub-env.js');
const { startHubStandIn, withUrls, withEnv, deadUrl } = require('./stand-ins.js');

/** A temp folder of its own for this test. */
function tempDir(t) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-settings-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    return dir;
}
// ---------------------------------------------------------------- the JS client

test('real client: getSettings from the hub, setSettings, then the file when the hub is down, then none', async t => {
    const fake = await startHubStandIn();
    t.after(() => fake.close());
    const dir = tempDir(t), file = path.join(dir, 'hub-settings.json');
    const missing = path.join(dir, 'nope', 'hub-settings.json');
    t.after(withUrls(fake.url, await deadUrl()));
    t.after(withEnv({ CONTROL_HUB_SETTINGS_FILE: missing }));
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 8, source: 'hub' });
    const set = await client.setSettings({ apiDayMaxUsd: 6.5, by: ' js test ' });
    assert.equal(set.ok, true);
    assert.equal(set.apiDayMaxUsd, 6.5);
    assert.equal(set.by, 'js test');
    assert.ok(Date.parse(set.at) > 0);
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 6.5, source: 'hub' });
    // a money cap goes down to whole cents, in the answer and at the hub
    assert.equal((await client.setSettings({ apiDayMaxUsd: 12.345, by: 'js test' })).apiDayMaxUsd, 12.34);
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 12.34, source: 'hub' });
    const bad = await client.setSettings({ apiDayMaxUsd: 101, by: 'js test' });
    assert.equal(bad.ok, false);
    assert.match(bad.reason, /0 to 100/);
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 12.34, source: 'hub' }, 'a refused limit changes nothing');
    await fake.close();
    // hub down: the hub's own file, read only
    const text = JSON.stringify({ apiDayMaxUsd: 12.34, at: '2026-12-10T08:00:00.000Z', by: 'js test' });
    fs.writeFileSync(file, text);
    process.env.CONTROL_HUB_SETTINGS_FILE = file;
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 12.34, source: 'file' });
    assert.equal(fs.readFileSync(file, 'utf8'), text);
    // hub down, no file: none, 0 (no paid call without a known limit)
    process.env.CONTROL_HUB_SETTINGS_FILE = missing;
    assert.deepEqual(await client.getSettings(), { ok: false, apiDayMaxUsd: 0, source: 'none' });
    assert.deepEqual(await client.setSettings({ apiDayMaxUsd: 5, by: 'x' }), { ok: false, reason: 'hub down' });
    assert.equal(fs.readFileSync(file, 'utf8'), text, 'the client never writes the file');
});

test('JS client under node --test without CONTROL_HUB_SETTINGS_FILE never reads the real settings file (review M7c)', async t => {
    t.after(withEnv({ CONTROL_HUB_SETTINGS_FILE: undefined }));
    assert.ok(process.env.NODE_TEST_CONTEXT, 'run under node --test');
    const real = place('settingsFile', 'data', 'api-limit.json');   // the real file (places.json)
    assert.notEqual(path.resolve(client._settingsFile()), path.resolve(real));
    assert.equal(fs.existsSync(client._settingsFile()), false);
    assert.equal(client._readSettingsFile(), null);
    process.env.CONTROL_HUB_SETTINGS_FILE = path.join(os.tmpdir(), 'somewhere', 'hub-settings.json');
    assert.equal(client._settingsFile(), path.join(os.tmpdir(), 'somewhere', 'hub-settings.json'));
});

test('the JS clients read their settings from the environment, CONTROL_HUB_<NAME>', () => {
    // the others: keep.js has its check-in time tested in keep.test.js and gets its folder from Hub.psm1, which alone reads NODE_EXE
    const readers = { URL: client._base, STATUS_URL: client._statusBase, SETTINGS_FILE: client._settingsFile };
    for (const [name, read] of Object.entries(readers)) {
        const undo = withEnv({ ['CONTROL_HUB_' + name]: undefined });
        try {
            assert.equal(env(name), '', `${name}: unset`);
            process.env['CONTROL_HUB_' + name] = 'http://set.test';
            assert.deepEqual([env(name), read()], ['http://set.test', 'http://set.test'], `${name}: set`);
        } finally { undo(); }
    }
    // the seat's own look at the helper's address: may it start the helper?
    const undo = withEnv({ CONTROL_HUB_STATUS_URL: 'http://127.0.0.1:8072' });
    try {
        assert.equal(_hubStartAllowed(), true, 'set to the real address');
        process.env.CONTROL_HUB_STATUS_URL = 'http://other.test';
        assert.equal(_hubStartAllowed(), false, 'set to another');
    } finally { undo(); }
});

test('JS client: a damaged file or one out of range is none; a hub without the limit route counts as not answering', async t => {
    const dead = await deadUrl(), file = path.join(tempDir(t), 'hub-settings.json');
    t.after(withUrls(dead, dead));
    t.after(withEnv({ CONTROL_HUB_SETTINGS_FILE: file }));
    for (const text of ['{"apiDayMaxUsd": ', '{"apiDayMaxUsd": 120}', '{"apiDayMaxUsd": "8"}', '{}', 'null']) {
        fs.writeFileSync(file, text);
        assert.deepEqual(await client.getSettings(), { ok: false, apiDayMaxUsd: 0, source: 'none' }, text);
    }
    fs.writeFileSync(file, '\uFEFF{"apiDayMaxUsd": 3.25, "at": "x", "by": "y"}');
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 3.25, source: 'file' });
    // a hub that answers 404 for the limit (GET /api): use the file
    const asked = [];
    const old = http.createServer((req, res) => { asked.push(req.url); res.writeHead(404, { 'content-type': 'application/json' }); res.end('{"error":"not found"}'); });
    await new Promise(r => old.listen(0, '127.0.0.1', r));
    t.after(() => old.close());
    t.after(withUrls(`http://127.0.0.1:${old.address().port}`, dead));
    assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 3.25, source: 'file' });
    assert.deepEqual(asked, ['/api']);
});
