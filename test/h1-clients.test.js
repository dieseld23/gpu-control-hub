// Follow-ups for the paid API day limit (12-10). (1) client.js exports the file reader as _readSettingsFile (the name the
// apps' own readers look for): the limit cut to cents, or null. (2) The limit's `problem` in getSettings(): the client asks
// the hub itself. Both addresses are a dead port unless a test sets them.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const client = require('../client.js');
const { useStandIns, withUrls, withEnv, deadUrl } = require('./stand-ins.js');

withUrls('http://127.0.0.1:1', 'http://127.0.0.1:1');
const made = [];
const tmp = p => { const d = fs.mkdtempSync(path.join(os.tmpdir(), p)); made.push(d); return d; };
test.after(() => { for (const d of made) fs.rmSync(d, { recursive: true, force: true }); });

// ---------------------------------------------------------------- 1. _readSettingsFile

// A settings file's text -> the limit read from it (null: no limit can be read from it). One rule for every reader of the
// file: a JSON object whose apiDayMaxUsd is a number from 0 to 100, cut down to whole cents.
const ROWS = [['{"apiDayMaxUsd": 12.5}', 12.5], ['{"apiDayMaxUsd": 12.345}', 12.34], ['{"apiDayMaxUsd": 0}', 0], ['{"apiDayMaxUsd": 100}', 100],
    ['{"apiDayMaxUsd": 100.01}', null], ['{"apiDayMaxUsd": -1}', null], ['{"apiDayMaxUsd": "12"}', null], ['{"apiDayMaxUsd": null}', null],
    ['{"apiDayMaxUsd": 19.99}', 19.99], ['\uFEFF{"apiDayMaxUsd": 3}', 3], ['{"ApiDayMaxUsd": 3}', null], ['{"by": "x"}', null], ['[8]', null], ['', null],
    ['{"apiDayMaxUsd": 12', null], ['{"apiDayMaxUsd": 7, "apiDayMaxUsd": 4}', 4], ['{"apiDayMaxUsd": 1e1}', 10]];

test('client._readSettingsFile is exported: a number cut to cents or null, never throws', () => {
    assert.equal(typeof client._readSettingsFile, 'function');
    const dir = tmp('hub-h1-f-'), f = path.join(dir, 'hub-settings.json');
    const undo = withEnv({ CONTROL_HUB_SETTINGS_FILE: f });
    try {
        assert.equal(client._readSettingsFile(), null, 'no file');
        fs.writeFileSync(f, '{"apiDayMaxUsd": 12.345}');
        assert.equal(client._readSettingsFile(), 12.34);
    } finally { undo(); }
});

test('client._readSettingsFile on every settings-file row: the limit cut to cents, null for a file with no limit from 0 to 100 in it', () => {
    const dir = tmp('hub-h1-r-'), f = path.join(dir, 'hub-settings.json');
    const undo = withEnv({ CONTROL_HUB_SETTINGS_FILE: f });
    try {
        for (const [text, expected] of ROWS) {
            fs.writeFileSync(f, text);
            assert.equal(client._readSettingsFile(), expected, JSON.stringify(text));
        }
    } finally { undo(); }
});

// ---------------------------------------------------------------- 2. problem

test('getSettings carries the problem the Control hub has with its limit', async t => {
    const words = "the limit file can't be read";
    await useStandIns(t, { hub: { limitUsd: 0, problem: words } });
    const undo = withEnv({ CONTROL_HUB_SETTINGS_FILE: path.join(tmp('hub-h1-p-'), 'nope.json') });
    try { assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 0, source: 'hub', problem: words }); } finally { undo(); }
});

test('getSettings: a problem that is not text is ignored; long text is cut to 200', async () => {
    const http = require('node:http');
    const answers = [{ limitUsd: 0, problem: 5 }, { limitUsd: 0, problem: 'x'.repeat(500) }];   // the hub's GET /api (cut-over 12-13)
    const srv = http.createServer((q, r) => { r.setHeader('content-type', 'application/json'); r.end(JSON.stringify(answers.shift())); });
    await new Promise(r => srv.listen(0, '127.0.0.1', r));
    const undo = withUrls(`http://127.0.0.1:${srv.address().port}`, await deadUrl());
    try {
        assert.deepEqual(await client.getSettings(), { ok: true, apiDayMaxUsd: 0, source: 'hub' });
        assert.equal((await client.getSettings()).problem.length, 200);
    } finally { undo(); srv.close(); }
});
