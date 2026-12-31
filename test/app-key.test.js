'use strict';
// Where the app key comes from, the same in all three clients: CONTROL_HUB_KEY, else the file CONTROL_HUB_KEY_FILE names,
// else - only for the hub at its usual address - app-key.txt in CONTROL_HUB_DATA, %LOCALAPPDATA%\ControlHub or data\
// beside the clients. Copies of the clients in a temp folder are asked, each in a program of its own, with made-up places:
// this PC's own key is never read, and nothing is sent anywhere.
const { test, before, after } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { promisify } = require('node:util');
const execFile = promisify(require('node:child_process').execFile);
const { bareEnv } = require('./stand-ins.js');

const NAMES = ['CONTROL_HUB_KEY', 'CONTROL_HUB_KEY_FILE', 'CONTROL_HUB_URL', 'CONTROL_HUB_DATA', 'LOCALAPPDATA'];
let dir, clients, own, places;

/** A folder with this key in the file name; '' makes the folder without the file. */
function place(name, key, file = 'app-key.txt') {
    const d = path.join(dir, name);
    fs.mkdirSync(d, { recursive: true });
    if (key) fs.writeFileSync(path.join(d, file), key + '\r\n');   // as an editor leaves it: a line end after it
    return d;
}

before(() => {
    dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-app-key-'));
    const root = path.join(__dirname, '..');
    clients = place('clients', '');
    for (const f of fs.readdirSync(root)) if (/\.(js|py|psm1)$/.test(f)) fs.copyFileSync(path.join(root, f), path.join(clients, f));
    fs.writeFileSync(path.join(clients, 'places.json'), '{}');
    place('clients/data', 'key-beside');
    place('local/ControlHub', 'key-local');
    own = path.join(place('own', 'key-own', 'mine.txt'), 'mine.txt');
    places = { CONTROL_HUB_DATA: place('data', 'key-data'), LOCALAPPDATA: path.join(dir, 'local') };
});
after(() => fs.rmSync(dir, { recursive: true, force: true }));

/** The key each case's environment gives, one after the other in one program. '' = no key. */
const ASK = {
    JavaScript: cases => [process.execPath, ['-e', `const c = require(process.argv[1]);
        console.log(JSON.stringify(JSON.parse(process.argv[2]).map(e => { for (const [k, v] of Object.entries(e)) if (v === null) delete process.env[k]; else process.env[k] = v; return c._hubKey() || ''; })))`,
    path.join(clients, 'client.js'), cases]],
    Python: cases => ['python', ['-c', `import json, os, sys
sys.path.insert(0, sys.argv[1]); sys.dont_write_bytecode = True
import hub_client
out = []
for e in json.loads(sys.argv[2]):
    for k, v in e.items():
        os.environ.pop(k, None) if v is None else os.environ.__setitem__(k, v)
    out.append(hub_client._hub_key() or '')
print(json.dumps(out))`, clients, cases]],
    PowerShell: cases => ['pwsh', ['-NoProfile', '-NonInteractive', '-Command', `Import-Module $env:KEY_TEST_MODULE
        $out = foreach ($e in (ConvertFrom-Json $env:KEY_TEST_CASES)) { foreach ($p in $e.PSObject.Properties) { [Environment]::SetEnvironmentVariable($p.Name, $p.Value) }; [string](& (Get-Module Hub) { Get-HubKey }) }
        ConvertTo-Json -Compress @($out)`], { KEY_TEST_MODULE: path.join(clients, 'Hub.psm1'), KEY_TEST_CASES: cases }],
};

for (const language of Object.keys(ASK)) {
    test(`the app key's places and their order: ${language}`, async () => {
        const none = path.join(dir, 'nothing-here');
        const cases = [
            ['CONTROL_HUB_DATA first', { ...places }, 'key-data'],
            ['then %LOCALAPPDATA%\\ControlHub', { ...places, CONTROL_HUB_DATA: place('data-empty', '') }, 'key-local'],
            ['then data\\ beside the clients', { LOCALAPPDATA: none }, 'key-beside'],
            ['another address: none of the three', { ...places, CONTROL_HUB_URL: 'http://192.0.2.10:8070' }, ''],
            ['a file named: that one', { ...places, CONTROL_HUB_KEY_FILE: own }, 'key-own'],
            ['a file named that is not there: none', { ...places, CONTROL_HUB_KEY_FILE: path.join(none, 'x.txt') }, ''],
            ['a file named, another address: that one', { ...places, CONTROL_HUB_KEY_FILE: own, CONTROL_HUB_URL: 'http://192.0.2.10:8070' }, 'key-own'],
            ['the key itself before all of them', { ...places, CONTROL_HUB_KEY: ' key-direct ', CONTROL_HUB_KEY_FILE: own }, 'key-direct'],
        ];
        const envs = cases.map(([, e]) => Object.fromEntries(NAMES.map(n => [n, e[n] ?? null])));
        const [cmd, args, more] = ASK[language](JSON.stringify(envs));
        const env = { ...bareEnv(), ...more };
        for (const n of NAMES) if (n !== 'LOCALAPPDATA') delete env[n];
        const { stdout } = await execFile(cmd, args, { env, windowsHide: true });
        const got = JSON.parse(stdout.trim().split(/\r?\n/).at(-1));
        assert.deepEqual(cases.map(([name], i) => `${name}: ${got[i]}`), cases.map(([name, , key]) => `${name}: ${key}`));
    });
}

test('under node --test with no address set the default places are not looked at', async () => {
    const env = { ...bareEnv(), ...places, NODE_TEST_CONTEXT: 'child' };
    for (const n of ['CONTROL_HUB_KEY', 'CONTROL_HUB_KEY_FILE']) delete env[n];
    const { stdout } = await execFile(process.execPath, ['-p', `String(require(${JSON.stringify(path.join(clients, 'client.js'))})._hubKey())`], { env, windowsHide: true });
    assert.equal(stdout.trim(), 'null');
});
