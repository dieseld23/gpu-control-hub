'use strict';
// 12-31: where the spending record is (client.js spendFile): one answer for every app that writes in the record itself. A wrong
// place would look like "nothing spent yet", so it is asked at every use and never guessed when places.json can't be read.
// Each test uses a copy of the clients in a folder of its own, in a program without node --test's mark.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { bareEnv } = require('./stand-ins.js');
const client = require('../client.js');
const HERE = path.join(__dirname, '..');

/** Runs code in a copy of the clients: c is its client.js, dir its folder, write(text) its places.json, ask() -> the place or the error. */
function inCopy(t, code, extra = {}) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-spend-file-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    for (const f of ['client.js', 'hub-apps.js', 'hub-env.js']) fs.copyFileSync(path.join(HERE, f), path.join(dir, f));
    const env = bareEnv(extra);
    for (const k of Object.keys(env)) if (k.startsWith('CONTROL_HUB_') && !(k in extra)) delete env[k];
    const head = `const fs = require('fs'), path = require('path'), dir = process.argv[1], c = require(path.join(dir, 'client.js')), out = [];
const write = text => fs.writeFileSync(path.join(dir, 'places.json'), text);
const ask = () => { try { out.push(c.spendFile()); } catch (e) { out.push('error: ' + e.message); } };\n`;
    const r = spawnSync(process.execPath, ['-e', `${head}${code}\nconsole.log(JSON.stringify(out));`, dir], { env, encoding: 'utf8', windowsHide: true, timeout: 20000 });
    assert.equal(r.status, 0, r.stderr);
    return { dir, out: JSON.parse(r.stdout) };
}

test('spendFile: the place places.json names, else data\\api-spend.json of the hub folder; a changed places.json counts at once', t => {
    const { dir, out } = inCopy(t, `ask(); write('{"spendRecord": " X:\\\\\\\\money\\\\\\\\record.json "}'); ask(); write('{}'); ask(); fs.rmSync(path.join(dir, 'places.json')); ask();`);
    const own = path.join(dir, 'data', 'api-spend.json');
    assert.deepEqual(out, [own, 'X:\\money\\record.json', own, own]);
});

test('spendFile: a places.json that is there but can\'t be read is an error, never a guess; readable again, it answers again', t => {
    const { dir, out } = inCopy(t, `write('{"spendRecord": '); ask(); write('[1]'); ask(); write('\\uFEFF{"spendRecord": "X:\\\\\\\\r.json"}'); ask();`);
    assert.match(out[0], /^error: places\.json can't be read .*so the spending record's place isn't known/);
    assert.match(out[1], /^error: places\.json can't be read/);
    assert.equal(out[2], 'X:\\r.json');
    assert.equal(fs.existsSync(path.join(dir, 'data')), false, 'nothing is made');
});

test('spendFile: CONTROL_HUB_SPEND_FILE comes first; under node --test with none set it is a file no program can make', t => {
    assert.deepEqual(inCopy(t, `write('{'); ask();`, { CONTROL_HUB_SPEND_FILE: 'Y:\\test\\record.json' }).out, ['Y:\\test\\record.json']);
    const mine = client.spendFile();
    assert.equal(fs.existsSync(path.dirname(mine)), false);
    assert.throws(() => fs.writeFileSync(mine, '{}'), { code: 'ENOENT' });
});

test('the hub-down read of the day limit follows a changed places.json too', t => {
    const { out } = inCopy(t, `for (const usd of [3, 4]) { const f = path.join(dir, usd + '.json'); fs.writeFileSync(f, JSON.stringify({ apiDayMaxUsd: usd })); write(JSON.stringify({ settingsFile: f })); out.push(c._readSettingsFile()); }`);
    assert.deepEqual(out, [3, 4]);
});
