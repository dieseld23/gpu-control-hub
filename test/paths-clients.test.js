'use strict';
// 12-23: the shared clients name no app: they take their four places from places.json (hub-env.js place), one data file for
// the JS, Python and PowerShell clients. Which places it names is this PC's own business: these tests also pass
// when it names none, and never look whether a place is there.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const execFile = require('util').promisify(require('child_process').execFile);
const { bareEnv } = require('./stand-ins.js');
const hubEnv = require('../hub-env.js');
const client = require('../client.js');
const HERE = path.join(__dirname, '..');
const FILE = path.join(HERE, 'places.json');   // this PC's own settings file: it may be missing
const PLACES = fs.existsSync(FILE) ? JSON.parse(fs.readFileSync(FILE, 'utf8')) : {};
const EXAMPLE = JSON.parse(fs.readFileSync(path.join(HERE, 'places.example.json'), 'utf8'));
/** What the clients must use on this PC: the place places.json names, else the hub folder's own (none: ''). */
const expected = (key, ...own) => String(PLACES[key] || '').trim() || (own.length ? path.join(HERE, ...own) : '');
const src = f => fs.readFileSync(path.join(HERE, f), 'utf8');

test('placeFrom: the place places.json names; a key that is missing or empty: the hub folder\'s own', () => {
    const dir = path.join('R', 'hub');
    assert.equal(hubEnv.placeFrom({ keepDir: ' X:\\k ' }, 'keepDir', dir, ['data', 'keep']), 'X:\\k');
    for (const places of [{}, null, { keepDir: '' }, { keepDir: 7 }, { other: 'x' }]) {
        assert.equal(hubEnv.placeFrom(places, 'keepDir', dir, ['data', 'keep']), path.join('R', 'hub', 'data', 'keep'));
        assert.equal(hubEnv.placeFrom(places, 'keepDir', dir, []), '', 'no place of its own given: nothing, not a guess');
    }
});

test('places.json names only the places the clients ask for, each a text: a full path, or empty; the example names them all', () => {
    const asked = new Set(['client.js', 'seat.js', 'keep.js'].flatMap(f => [...src(f).matchAll(/\bplace\('(\w+)'|\bsurePlace\('[^']+', '(\w+)'/g)].map(m => m[1] || m[2])));
    if (/Get-HubPlace 'node' ''/.test(src('Hub.psm1'))) asked.add('node');   // asked by the PowerShell client only
    assert.deepEqual([...asked].sort(), ['keepDir', 'node', 'settingsFile', 'spendRecord']);
    assert.deepEqual(Object.keys(EXAMPLE).sort(), [...asked].sort(), 'places.example.json shows every key');
    assert.deepEqual(Object.keys(PLACES).filter(key => !asked.has(key)), [], 'a key no client asks for');
    for (const [key, p] of [...Object.entries(PLACES), ...Object.entries(EXAMPLE)]) {
        assert.equal(typeof p, 'string', key);
        assert.ok(p.trim() === '' || path.isAbsolute(p.trim()), `${key} is a full path`);
    }
});

test('the JS clients use the named place, else the hub folder\'s own: the hub-down settings read, the keep folder', () => {
    assert.equal(hubEnv.place('settingsFile', 'data', 'api-limit.json'), expected('settingsFile', 'data', 'api-limit.json'));
    assert.equal(hubEnv.place('keepDir', 'data', 'keep'), expected('keepDir', 'data', 'keep'));
    assert.match(src('client.js'), /: place\('settingsFile', 'data', 'api-limit\.json'\)\);/);
    assert.match(src('keep.js'), /\|\| place\('keepDir', 'data', 'keep'\);/);
    // under node --test the settings read stays the file that does not exist (never the real limit)
    assert.notEqual(path.resolve(client._settingsFile()), path.resolve(expected('settingsFile', 'data', 'api-limit.json')));
});

test('the clients name no log in the shared logs folder: the hub\'s own logs are in its own folder', () => {
    const dir = path.join(__dirname, '..');
    for (const f of ['Hub.psm1', 'hub_client.py', 'client.js', 'seat.js']) {
        assert.doesNotMatch(fs.readFileSync(path.join(dir, f), 'utf8'), /AI\\+logs\\+hub/i, f);
    }
});

test('without places.json the three clients take the hub folder\'s own places, and none says a word about it', async t => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-no-places-'));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    for (const f of CLIENTS) fs.copyFileSync(path.join(HERE, f), path.join(dir, f));
    const env = bareEnv();
    for (const k of Object.keys(env)) if (k.startsWith('CONTROL_HUB_')) delete env[k];
    const own = { settings: path.join(dir, 'data', 'api-limit.json'), keep: path.join(dir, 'data', 'keep') };
    const asks = {
        JavaScript: [process.execPath, ['-e', "const e = require(process.argv[1] + '/hub-env.js'); console.log([e.place('settingsFile', 'data', 'api-limit.json'), e.place('keepDir', 'data', 'keep'), e.place('node')].join('|'))", dir], `${own.settings}|${own.keep}|`],
        Python: ['python', ['-B', '-c', "import sys; sys.path.insert(0, sys.argv[1]); import hub_client as h; print(h._settings_file())", dir], own.settings],
        PowerShell: ['pwsh', ['-NoProfile', '-NonInteractive', '-Command', `Import-Module '${dir}\\Hub.psm1'; & (Get-Module Hub) { (Get-HubSettingsPath), (Get-KeepDir), (Get-HubNode) -join '|' }`], `${own.settings}|${own.keep}|node.exe`],
    };
    for (const [language, [cmd, args, want]] of Object.entries(asks)) {
        const { stdout, stderr } = await execFile(cmd, args, { env, windowsHide: true });
        assert.deepEqual([stdout.trim(), stderr.trim()], [want, ''], language);
    }
});

test('a program that runs follows a places.json that changed, in all three languages', async t => {
    const env = bareEnv();
    for (const k of Object.keys(env)) if (k.startsWith('CONTROL_HUB_')) delete env[k];
    const first = 'X:\\one.json', then = 'X:\\two.json';
    // each: writes places.json, asks where the hub's settings file is, writes another, asks again
    const asks = {
        JavaScript: dir => [process.execPath, ['-e', "const fs = require('fs'), [, d, a, b] = process.argv, e = require(d + '/hub-env.js'); console.log([a, b].map(p => { fs.writeFileSync(d + '/places.json', JSON.stringify({ settingsFile: p })); return e.place('settingsFile', 'x'); }).join('|'))", dir, first, then]],
        Python: dir => ['python', ['-B', '-c', "import sys, json; d, a, b = sys.argv[1:]; sys.path.insert(0, d); import hub_client as h\nout = []\nfor p in (a, b):\n    json.dump({'settingsFile': p}, open(d + '/places.json', 'w'))\n    out.append(h._settings_file())\nprint('|'.join(out))", dir, first, then]],
        PowerShell: dir => ['pwsh', ['-NoProfile', '-NonInteractive', '-Command', `Import-Module '${dir}\\Hub.psm1'; (@('${first}', '${then}') | ForEach-Object { [IO.File]::WriteAllText('${dir}\\places.json', (@{ settingsFile = $_ } | ConvertTo-Json)); & (Get-Module Hub) { Get-HubSettingsPath } }) -join '|'`]],
    };
    for (const [language, ask] of Object.entries(asks)) {
        const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-places-change-'));
        t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
        for (const f of CLIENTS) fs.copyFileSync(path.join(HERE, f), path.join(dir, f));
        const { stdout, stderr } = await execFile(...ask(dir), { env, windowsHide: true });
        assert.deepEqual([stdout.trim(), stderr.trim()], [`${first}|${then}`, ''], language);
    }
});

const CLIENTS = ['client.js', 'seat.js', 'keep.js', 'state-cache.js', 'hub-apps.js', 'hub-env.js', 'hub_client.py', 'Hub.psm1'];
test('the clients find the hub program\'s data in their own folder', () => {
    assert.match(src('client.js'), /path\.join\(__dirname, 'data'\)/);
    assert.match(src('hub_client.py'), /os\.path\.join\(os\.path\.dirname\(os\.path\.abspath\(__file__\)\), 'data'\)/);
    assert.match(src('Hub.psm1'), /Join-Path \$PSScriptRoot 'data'/);
});

test('no client names a folder outside this one: what lies elsewhere is in places.json', () => {
    // the folders it used before places.json, and any full path of a PC (a comment may show one)
    const bad = /['"\\](?:nightly|work)['"\\]|(?<![\w%])[A-Z]:[\\/]+\w/;
    for (const f of CLIENTS) {
        const hits = src(f).split('\n').map((l, i) => [i + 1, l]).filter(([, l]) => !/^\s*(\/\/|\*|\/\*|#|<#)/.test(l) && bad.test(l.replace(/\s(\/\/|#) .*$/, ''))).map(([n, l]) => `${f}:${n} ${l.trim().slice(0, 90)}`);
        assert.deepEqual(hits, []);
    }
});
