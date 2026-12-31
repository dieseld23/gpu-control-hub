// A hub Stop must also stop the remote side of `seat.js -- ssh <host> ...`.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { useStandIns, handedBack, withEnv, M1, M2 } = require('./stand-ins.js');   // the seat's process gets both addresses from this one's environment

const NODE = process.execPath;
const SEAT = path.join(__dirname, '..', 'seat.js');
const SHIM = path.join(__dirname, 'fake-ssh.js');
const sleep = ms => new Promise(r => setTimeout(r, ms));

/** h: both stand-ins; calls(): what the fake ssh was called with; stopIt(): the own-order helper tells the one turn there is to stop now. */
async function setup(t, extra = {}) {
    const h = await useStandIns(t);
    const log = path.join(os.tmpdir(), `fake-ssh-${process.pid}-${Math.random().toString(36).slice(2)}.log`);
    t.after(() => { for (const f of [log, log + '.die']) try { fs.rmSync(f, { force: true }); } catch { /* none */ } });
    t.after(withEnv({ SEAT_SSH_SHIM: SHIM, FAKE_SSH_LOG: log, ...extra }));
    return { h, log, calls: () => (fs.existsSync(log) ? fs.readFileSync(log, 'utf8').trim().split('\n').filter(Boolean).map(l => JSON.parse(l)) : []),
        stopIt: () => h.helper.advise(h.fake.grants()[0].id, { stop: 'now', why: 'wanted by chat (a photo)' }) };
}
function run(cmd, more = []) {
    const child = spawn(NODE, [SEAT, '--machine', M1, '--level', 'alpha-idle', '--what', 'ssh test', '--by', 'ssh-test', '--renew-sec', '1', ...more, '--', ...cmd],
        { env: process.env, stdio: ['ignore', 'pipe', 'pipe'] });
    let out = '', err = '';
    child.stdout.on('data', d => { out += d; });
    child.stderr.on('data', d => { err += d; });
    const done = new Promise(r => child.on('close', code => r({ code, out, err })));
    return { child, done, out: () => out };
}
async function waitFor(fn, ms = 8000) {
    const t0 = Date.now();
    for (;;) {
        const v = await fn();
        if (v) return v;
        if (Date.now() - t0 > ms) throw new Error('timed out waiting');
        await sleep(100);
    }
}
const SSH = ['ssh', '-p', '2222', '-o', 'StrictHostKeyChecking=no', M2, 'render-tool', '-game', '"a b"'];

test('a hub stop sends kill -TERM to the recorded pgid with the same options and host, and the seat ends 75', async t => {
    const f = await setup(t, { FAKE_SSH_DIE_ON_TERM: '1' });
    const r = run(SSH);
    await waitFor(() => /READY/.test(r.out()));
    const first = f.calls()[0];
    // 12-22 (review D7): the run gets the keep-alive options after the caller's own, before the host
    assert.deepEqual(first.slice(0, 9), ['-p', '2222', '-o', 'StrictHostKeyChecking=no', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', M2]);
    assert.match(first[first.length - 1], /setsid/);
    assert.match(first[first.length - 1], /SEAT_PGID=\$\$/);
    assert.match(first[first.length - 1], /render-tool/);
    f.stopIt();
    const done = await r.done;
    assert.equal(done.code, 75, done.err);
    assert.match(done.err, /stop now: wanted by chat \(a photo\)/);
    const kills = f.calls().filter(c => /^kill /.test(c[c.length - 1]));
    assert.equal(kills.length, 1, JSON.stringify(f.calls()));
    assert.equal(kills[0][kills[0].length - 1], 'kill -TERM -4242');
    assert.deepEqual(kills[0].slice(0, 4), ['-p', '2222', '-o', 'StrictHostKeyChecking=no']);
    assert.equal(kills[0][kills[0].length - 2], M2);
    handedBack(f.h, M1);
});

test('a remote command that survives -TERM gets kill -KILL after the grace time', async t => {
    const f = await setup(t, { SEAT_SSH_KILL_GRACE_MS: '600' });
    const r = run(SSH);
    await waitFor(() => /READY/.test(r.out()));
    f.stopIt();
    const done = await r.done;
    assert.equal(done.code, 75);
    const kills = f.calls().filter(c => /^kill /.test(c[c.length - 1])).map(c => c[c.length - 1]);
    assert.deepEqual(kills, ['kill -TERM -4242', 'kill -KILL -4242']);
});

test('the SEAT_PGID marker is not passed on; the other stderr lines and stdout are', async t => {
    const f = await setup(t, { FAKE_SSH_DIE_ON_TERM: '1' });
    const r = run(SSH);
    await waitFor(() => /READY/.test(r.out()));
    f.stopIt();
    const done = await r.done;
    assert.doesNotMatch(done.err, /SEAT_PGID/);
    assert.match(done.err, /Warning: hello/);
    assert.match(done.err, /real stderr/);
    assert.match(done.out, /READY/);
    assert.ok(f.calls().length >= 2);
});

test('a command that is not ssh is unchanged: no wrapping, stderr passes through, exit code passes through', async t => {
    const f = await setup(t);
    const r = await run([NODE, '-e', 'process.stderr.write("SEAT_PGID=1\\nplain\\n");console.log("hi");process.exit(6)']).done;
    assert.equal(r.code, 6);
    assert.match(r.out, /hi/);
    assert.match(r.err, /SEAT_PGID=1/);   // not ssh: nothing is stripped
    assert.match(r.err, /plain/);
    assert.deepEqual(f.calls(), []);
});

test('an unreachable host: the remote kill gives up after its timeout and the seat still ends and releases', async t => {
    const f = await setup(t, { FAKE_SSH_KILL_HANG: '1', SEAT_SSH_KILL_TIMEOUT_MS: '800', SEAT_SSH_KILL_GRACE_MS: '300' });
    const r = run(SSH);
    await waitFor(() => /READY/.test(r.out()));
    const t0 = Date.now();
    f.stopIt();
    const done = await r.done;
    assert.equal(done.code, 75);
    assert.ok(Date.now() - t0 < 6000, `took ${Date.now() - t0} ms`);
    assert.ok(f.calls().filter(c => /^kill /.test(c[c.length - 1])).length >= 1);
    handedBack(f.h, M1);
});

// ---- fix round 1
const { parseSsh, wrapSsh } = require('../seat.js');

test('seat-ssh: remote pgid sent at check-in', async t => {
    const f = await setup(t, { FAKE_SSH_DIE_ON_TERM: '1' });
    const r = run(SSH);
    await waitFor(() => /READY/.test(r.out()));
    const sent = await waitFor(() => f.h.fake.checkins.find(c => c.stop), 3000);
    assert.deepEqual(sent.stop, { pids: [4242], units: [] });
    f.stopIt();
    assert.equal((await r.done).code, 75);
});

test('parseSsh: options with values, -J, -p22, --, ssh.exe with a path', () => {
    const p = parseSsh(['C:\\Windows\\System32\\OpenSSH\\ssh.exe', '-o', 'A=b', '-i', 'k', '-p22', '-l', 'u', '-J', 'jump', M2, 'ls', '-la']);
    assert.deepEqual(p, { opts: ['-o', 'A=b', '-i', 'k', '-p22', '-l', 'u', '-J', 'jump'], host: M2, remote: ['ls', '-la'] });
    assert.equal(parseSsh(['ssh', '--', M2, 'ls']).host, M2);
    assert.equal(parseSsh([NODE, 'x']), null);
    assert.equal(parseSsh(['ssh', M2]), null, 'no remote command');
});
test('parseSsh: options after the host and combined flags ending in a value option are not guessed', () => {
    assert.equal(parseSsh(['ssh', M2, '-t', 'cmd']), null);
    assert.equal(parseSsh(['ssh', M2, '-p', '22', 'cmd']), null);
    assert.equal(parseSsh(['ssh', '-Np', '22', M2, 'cmd']), null);
    assert.ok(parseSsh(['ssh', '-vv', M2, 'cmd']));
});
test('wrapSsh: the login shell runs the command; quoting survives; $SHELL is not expanded locally', () => {
    const cmd = `echo "it's $HOME"; a && b; [[ -n $x ]] && echo \${x,,}`;
    const w = wrapSsh(parseSsh(['ssh', '-p', '22', M2, cmd]));
    assert.deepEqual(w.slice(0, -1), ['-p', '22', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', M2]);
    const s = w[w.length - 1];
    assert.ok(s.includes('"$SHELL" -c '));
    assert.ok(s.includes('SHELL=${SHELL:-sh}'));
    assert.ok(s.includes('SEAT_PGID=$$'));
    assert.ok(s.includes(`[[ -n $x ]] && echo \${x,,}`), 'bash-only text is passed through unchanged');
    assert.ok(s.includes(`it'\\''s $HOME`), "' is closed, escaped and reopened");
    const out = require('node:child_process').spawnSync('sh', ['-c', s.replace('setsid -w ', '').replace('SEAT_PGID=$$ >&2; ', '')], { encoding: 'utf8', env: { ...process.env, SHELL: '' } });
    assert.notEqual(out.status, null);
});

test('a marker that arrives in two pieces is still stripped and the pgid used', async t => {
    const f = await setup(t, { FAKE_SSH_SPLIT: '1', FAKE_SSH_DIE_ON_TERM: '1' });
    const r = run(SSH);
    await waitFor(() => /READY/.test(r.out()));
    f.stopIt();
    const done = await r.done;
    assert.doesNotMatch(done.err, /SEAT_PG|ID=4242/);
    assert.match(done.err, /real stderr/);
    assert.ok(f.calls().some(c => c[c.length - 1] === 'kill -TERM -4242'));
});

test('a command that ends by itself (ok or not) sends no remote kill', async t => {
    const f = await setup(t, { FAKE_SSH_EXIT: '1' });
    const r = await run(SSH).done;
    assert.equal(r.code, 0);
    await sleep(300);
    assert.equal(f.calls().filter(c => /^kill /.test(c[c.length - 1])).length, 0);
});

test('options after the host: the command runs unwrapped, as before', async t => {
    const f = await setup(t, { FAKE_SSH_EXIT: '1' });
    await run(['ssh', M2, '-t', 'cmd']).done;
    const first = f.calls()[0];
    assert.deepEqual(first, [M2, '-t', 'cmd']);
});

// ---- 12-22 review D3: the console closing (SIGHUP) must reach the remote side too ----

test('the console closing (SIGHUP) sends the remote kill and the done, like Ctrl+C', async t => {
    const f = await setup(t, { FAKE_SSH_DIE_ON_TERM: '1' });
    const { runCli } = require('../seat.js');
    // The seat's own stderr lines and the command's READY line are not wanted in the test output. Only that one line is
    // dropped from stdout: the test runner reports this file's results through stdout too, so nothing else may be held back.
    const out = process.stdout.write, err = process.stderr.write;
    let ready = false;
    process.stdout.write = function (d, ...rest) { if (String(d) === 'READY\n') { ready = true; return true; } return out.call(this, d, ...rest); };
    process.stderr.write = () => true;
    t.after(() => { process.stdout.write = out; process.stderr.write = err; });
    const ac = new AbortController();
    const p = runCli(['--machine', M1, '--level', 'alpha-idle', '--what', 'ssh test', '--by', 'ssh-hup', '--renew-sec', '1', '--', ...SSH], { interrupt: ac.signal });
    t.after(async () => { ac.abort(); await p.catch(() => {}); });
    await waitFor(() => ready);
    await waitFor(() => f.h.fake.checkins.find(c => c.stop), 3000);   // the remote pgid is known
    process.emit('SIGHUP');
    const code = await Promise.race([p, sleep(6000).then(() => 'still running')]);
    process.stdout.write = out; process.stderr.write = err;
    assert.equal(code, 130);
    assert.deepEqual(f.calls().filter(c => /^kill /.test(c[c.length - 1])).map(c => c[c.length - 1]), ['kill -TERM -4242']);
    handedBack(f.h, M1, 'the done was sent');
});

// ---- 12-22 review D7: a hung ssh held the claim with no limit ----

test('wrapSsh: adds the keep-alive options (a dead connection ends after about 45 s) unless the caller set them', () => {
    const opts = cmd => wrapSsh(parseSsh(cmd)).slice(0, -1);
    assert.deepEqual(opts(['ssh', M2, 'cmd']), ['-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', M2]);
    assert.deepEqual(opts(['ssh', '-p', '22', '-o', 'BatchMode=yes', M2, 'cmd']),
        ['-p', '22', '-o', 'BatchMode=yes', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', M2]);
    // the caller's own values stay, however they are spelled; only a missing one is added
    assert.deepEqual(opts(['ssh', '-o', 'ServerAliveInterval=60', '-o', 'serveralivecountmax 5', M2, 'cmd']),
        ['-o', 'ServerAliveInterval=60', '-o', 'serveralivecountmax 5', M2]);
    assert.deepEqual(opts(['ssh', '-oServerAliveInterval=0', M2, 'cmd']), ['-oServerAliveInterval=0', '-o', 'ServerAliveCountMax=3', M2]);
    assert.deepEqual(opts(['ssh', '-o', 'ServerAliveCountMax = 10', M2, 'cmd']), ['-o', 'ServerAliveCountMax = 10', '-o', 'ServerAliveInterval=15', M2]);
    // another option that only starts alike is not the caller's choice
    assert.deepEqual(opts(['ssh', '-o', 'ServerAliveIntervalX=1', M2, 'cmd']),
        ['-o', 'ServerAliveIntervalX=1', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', M2]);
});

// ---- 12-22 review D5: --unit declared a service the seat itself never stopped (and its done cancelled the hub's stop) ----

const killsOf = f => f.calls().filter(c => /^kill /.test(c[c.length - 1])).map(c => c[c.length - 1]);

test('--unit: a hub stop also stops the declared units, in the same ssh as the remote kill; its answer stays the kill\'s', async t => {
    const f = await setup(t, { FAKE_SSH_DIE_ON_TERM: '1' });
    const r = run(SSH, ['--unit', 'bravo-server', '--unit', 'other@1.service']);
    await waitFor(() => /READY/.test(r.out()));
    await waitFor(() => f.h.fake.checkins.find(c => c.stop && c.stop.pids.length && c.stop.units.length), 3000);   // the hub knows pid and units
    f.stopIt();
    const done = await r.done;
    assert.equal(done.code, 75, done.err);
    assert.deepEqual(killsOf(f), ['kill -TERM -4242; r=$?; systemctl --user stop -- bravo-server other@1.service; exit $r']);
    handedBack(f.h, M1);
});

test('--unit: the units are stopped once - a KILL after the grace time names only the process group', async t => {
    const f = await setup(t, { SEAT_SSH_KILL_GRACE_MS: '600' });
    const r = run(SSH, ['--unit', 'bravo-server']);
    await waitFor(() => /READY/.test(r.out()));
    f.stopIt();
    assert.equal((await r.done).code, 75);
    assert.deepEqual(killsOf(f), ['kill -TERM -4242; r=$?; systemctl --user stop -- bravo-server; exit $r', 'kill -KILL -4242']);
});

test('--unit: a name that is not a plain unit name never reaches the remote shell', async t => {
    const f = await setup(t, { FAKE_SSH_DIE_ON_TERM: '1' });
    const r = run(SSH, ['--unit', 'x; touch /tmp/owned', '--unit', '-rf', '--unit', 'fine.service']);
    await waitFor(() => /READY/.test(r.out()));
    f.stopIt();
    assert.equal((await r.done).code, 75);
    assert.deepEqual(killsOf(f), ['kill -TERM -4242; r=$?; systemctl --user stop -- fine.service; exit $r']);
});
