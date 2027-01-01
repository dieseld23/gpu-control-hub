const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { useStandIns, handedBack, M1, M2 } = require('./stand-ins.js');   // a seat run as its own process gets both addresses from this one's environment
const client = require('../client.js');
client.DONE_RETRY_MS = 20;   // 12-22: the in-process seats here don't wait the real second between done tries when the hub is down

const NODE = process.execPath;
const SEAT = path.join(__dirname, '..', 'seat.js');
const sleep = ms => new Promise(r => setTimeout(r, ms));

/** Runs `node seat.js <args> -- node -e <script>`; -> {child, done: Promise<{code, out, err}>}. */
function run(args, script) {
    const child = spawn(NODE, [SEAT, ...args, '--', NODE, '-e', script], { env: process.env, stdio: ['ignore', 'pipe', 'pipe'] });
    let out = '', err = '';
    child.stdout.on('data', d => { out += d; });
    child.stderr.on('data', d => { err += d; });
    const done = new Promise(r => child.on('close', code => r({ code, get out() { return out; }, get err() { return err; } })));
    return { child, done, out: () => out };
}

/** The holder of M1 as the clients see it (null: none); by: only once it is this asker's (the grant shows a moment before who asked does). */
const holderNow = async by => { const h = (await client.helperState()).machines[M1].holder; return h && (by === undefined || h.by === by) ? h : null; };
/** The own-order helper tells the one turn there is to stop: 'at-next-save' or 'now'. */
const adviseStop = (h, stop, why) => h.helper.advise(h.fake.grants()[0].id, { stop, why });

const base = ['--machine', M1, '--level', 'alpha-idle', '--what', 'cli test', '--by', 'cli-test', '--renew-sec', '1'];

async function waitFor(fn, ms = 8000) {
    const t0 = Date.now();
    for (;;) {
        const v = await fn();
        if (v) return v;
        if (Date.now() - t0 > ms) throw new Error('timed out waiting');
        await sleep(100);
    }
}

test('the exit code of the command passes through; the claim is released afterwards', async t => {
    const h = await useStandIns(t);
    const r = await run(base, 'console.log("hello"); process.exit(7)').done;
    assert.equal(r.code, 7);
    assert.match(r.out, /hello/);
    handedBack(h, M1);
    const ok = await run(base, 'console.log("fine")').done;
    assert.equal(ok.code, 0);
});

test('the child gets HUB_CLAIM_ID that matches the claim; by defaults to the command name and this run\'s pid', async t => {
    await useStandIns(t);
    const r = run(['--machine', M1, '--level', 'alpha-idle', '--what', 'cli test'],
        'const f=require("fs");console.log("ID "+process.env.HUB_CLAIM_ID);setTimeout(()=>{},1500)');
    const holder = await waitFor(() => holderNow(`node (seat.js pid ${r.child.pid})`));
    assert.equal(holder.by, `node (seat.js pid ${r.child.pid})`);
    const done = await r.done;
    const id = /ID (\S+)/.exec(done.out)[1];
    assert.ok(id.length > 4);
    assert.equal(holder.id, id);
});

test('a HUB-PROGRESS line becomes the progress of the claim (and is still echoed)', async t => {
    await useStandIns(t);
    const r = run(base, 'console.log("HUB-PROGRESS: step 4 of 20");setTimeout(()=>{},3000)');
    const holder = await waitFor(async () => {
        const h = await holderNow();
        return h && h.progress === 'step 4 of 20' ? h : null;
    });
    assert.equal(holder.progress, 'step 4 of 20');
    assert.match(r.out(), /HUB-PROGRESS: step 4 of 20/);
    r.child.kill();
    await r.done;
});

test('a HUB-UNITS line adds those systemd units to the stop recipe, next to the pids', async t => {
    const h = await useStandIns(t);
    const r = run(base, 'console.log("HUB-UNITS: model-a.service, model-b");setTimeout(()=>{},3000)');
    const c = await waitFor(() => h.fake.checkins.find(x => x.stop && x.stop.units && x.stop.units.length) || null);
    assert.deepEqual(c.stop.units, ['model-a.service', 'model-b']);
    assert.match(r.out(), /HUB-UNITS: model-a.service, model-b/);
    r.child.kill();
    await r.done;
});

test('setStopRecipe keeps units a later pids-only recipe leaves out', () => {
    const { Seat } = require('../seat.js');
    const s = new Seat({ machine: M1, level: 'alpha-idle', what: 'x', by: 'x', log: () => {} });
    s.setStopRecipe({ units: ['model-a.service'] });
    s.setStopRecipe({ pids: [4242] });
    assert.deepEqual(s._recipe, { pids: [4242], units: ['model-a.service'] });
});

test('--uses, --ram-gb and --vram-gb go with the ask', async t => {
    const h = await useStandIns(t);
    const r = run([...base, '--uses', 'gpu', '--vram-gb', '13', '--ram-gb', '6'], 'setTimeout(()=>{},2500)');
    const a = await waitFor(async () => (await fetch(h.hubUrl + '/_test/asks').then(x => x.json())).find(x => x.uses) || null);
    assert.deepEqual([a.uses, a.vramGb, a.ramGb], ['gpu', 13, 6]);
    r.child.kill();
    await r.done;
});

test('HUB-ETA and HUB-NEXT lines go with the next check-in (the ETA counted down from when it was printed)', async t => {
    const h = await useStandIns(t);
    const r = run(base, 'console.log("HUB-ETA: 600");console.log(\'HUB-NEXT: [{"detail":"shot 5","sec":120}]\');console.log("HUB-NEXT: not json");setTimeout(()=>{},4000)');
    const got = await waitFor(async () => {
        const all = await fetch(h.hubUrl + '/_test/checkins').then(x => x.json());
        return all.find(x => x.etaSec !== undefined) || null;
    });
    assert.ok(got.etaSec <= 600 && got.etaSec >= 590, String(got.etaSec));
    assert.deepEqual(got.next, [{ detail: 'shot 5', sec: 120 }]);
    assert.match(r.out(), /HUB-ETA: 600/);
    r.child.kill();
    const done = await r.done;
    assert.match(done.err, /HUB-NEXT needs a JSON array/);
});

test('at-next-save writes HUB_STOP_FILE with the why, the child ends by itself', async t => {
    const h = await useStandIns(t);
    const script = 'const f=require("fs");const p=process.env.HUB_STOP_FILE;console.log("READY");' +
        'const i=setInterval(()=>{if(f.existsSync(p)){console.log("STOP "+f.readFileSync(p,"utf8"));clearInterval(i);process.exit(5)}},100)';
    const r = run(base, script);
    await waitFor(() => /READY/.test(r.out()));
    adviseStop(h, 'at-next-save', 'wanted by batch (the batch run)');
    const done = await r.done;
    assert.equal(done.code, 5);
    assert.match(done.out, /STOP wanted by batch \(the batch run\)/);
    handedBack(h, M1);
});

test('now kills a long-running child and exits 75; the claim is released', async t => {
    const h = await useStandIns(t);
    const r = run(base, 'console.log("READY");setInterval(()=>{},1000)');
    await waitFor(() => /READY/.test(r.out()));
    adviseStop(h, 'now', 'wanted by chat (a photo)');
    const done = await r.done;
    assert.equal(done.code, 75);
    assert.match(done.err, /stop now: wanted by chat \(a photo\)/);
    handedBack(h, M1);
});

test('gave up waiting exits 3', async t => {
    await useStandIns(t);
    const a = run(base, 'setTimeout(()=>{},4000)');
    await waitFor(() => holderNow('cli-test'));
    const b = await run(['--machine', M1, '--level', 'alpha-idle', '--by', 'second', '--max-wait-min', '0.01'], 'console.log("never")').done;
    assert.equal(b.code, 3);
    assert.doesNotMatch(b.out, /never/);
    a.child.kill();
    await a.done;
});

test('B: two runs of the same command without --by never share one claim: the second waits and gives up (3), its command never runs', async t => {
    await useStandIns(t);
    const args = ['--machine', M1, '--level', 'alpha-check', '--quiet-ok', '--what', 'bench'];
    const a = run(args, 'console.log("A RAN");setTimeout(()=>{},4000)');
    await waitFor(() => /A RAN/.test(a.out()));
    const b = await run([...args, '--max-wait-min', '0.03'], 'console.log("B RAN")').done;
    assert.equal(b.code, 3, b.err);
    assert.doesNotMatch(b.out, /B RAN/);
    assert.match(b.err, /waiting for 192-0-2-10: held by node \(seat\.js pid \d+\)/);
    assert.equal((await client.helperState()).machines[M1].holder.by, `node (seat.js pid ${a.child.pid})`, 'the first run still holds it');
    const done = await a.done;
    assert.equal(done.code, 0, 'the first run was not cut short by the second');
});

test('seat-cli: pc child pid is the stop recipe', async t => {
    const h = await useStandIns(t);
    const r = run(['--machine', 'pc', '--level', 'alpha-check', '--quiet-ok', '--what', 'pc bench', '--renew-sec', '5'],
        'console.log("PID "+process.pid);setTimeout(()=>{},2500)');
    const pid = Number((await waitFor(() => /PID (\d+)/.exec(r.out())))[1]);
    const sent = await waitFor(() => h.fake.checkins.find(c => c.stop && Array.isArray(c.stop.pids) && c.stop.pids.length), 3000);
    assert.deepEqual(sent.stop, { pids: [pid], units: [] });
    assert.equal(h.fake.checkins.filter(c => c.stop).length, 1, 'sent once, at once (not after a 5 s renewal)');
    assert.equal((await r.done).code, 0);
});

test('a run on the other system sends no local pid (the hub would stop it there)', async t => {
    const h = await useStandIns(t);
    const r = run(base, 'console.log("PID "+process.pid);setTimeout(()=>{},1500)');
    await waitFor(() => /PID/.test(r.out()));
    assert.equal((await r.done).code, 0);
    assert.equal(h.fake.checkins.filter(c => c.stop).length, 0);
});

test('a bad command line exits 2', async t => {
    const r = await new Promise(res => {
        const c = spawn(NODE, [SEAT, '--machine', M1], { stdio: 'ignore' });
        c.on('close', res);
    });
    assert.equal(r, 2);
});

// ---- every exit path (in-process runCli: opts.interrupt acts like Ctrl+C, which Windows cannot send to a child)
const { runCli } = require('../seat.js');
const os = require('node:os');
const quiet = async fn => {   // the helper's own stderr lines are not wanted in the test output
    const w = process.stderr.write; process.stderr.write = () => true;
    try { return await fn(); } finally { process.stderr.write = w; }
};
const markers = [];
const marker = () => { const m = path.join(os.tmpdir(), `seat-marker-${process.pid}-${Math.random().toString(36).slice(2)}`); markers.push(m); return m; };
test.after(() => { for (const m of markers) fs.rmSync(m, { force: true }); });
const touch = m => `require("fs").writeFileSync(${JSON.stringify(m)},"ran")`;
const cli = (extra, cmd) => ['--machine', M1, '--level', 'alpha-idle', '--by', 'cli-x', '--renew-sec', '0.3', ...extra, '--', NODE, '-e', cmd];

test('Ctrl+C that already came when the claim is granted: the command never starts, claim handed back, 130', async t => {
    const h = await useStandIns(t);
    const m = marker();
    const ac = new AbortController(); ac.abort();
    const code = await quiet(() => runCli(cli([], touch(m)), { interrupt: ac.signal }));
    assert.equal(code, 130);
    assert.equal(fs.existsSync(m), false);
    handedBack(h, M1);
});

test('Ctrl+C while waiting for the machine: 130, nothing started', async t => {
    await useStandIns(t);
    const a = run(base, 'setTimeout(()=>{},6000)');
    await waitFor(() => holderNow('cli-test'));
    const m = marker();
    const ac = new AbortController();
    setTimeout(() => ac.abort(), 300);
    assert.equal(await quiet(() => runCli(['--machine', M1, '--level', 'alpha-idle', '--by', 'second', '--', NODE, '-e', touch(m)], { interrupt: ac.signal })), 130);
    assert.equal(fs.existsSync(m), false);
    a.child.kill(); await a.done;
});

test('Ctrl+C while the command runs: it is killed, the claim handed back, 130', async t => {
    const h = await useStandIns(t);
    const m = marker();
    const ac = new AbortController();
    setTimeout(() => ac.abort(), 1200);
    const t0 = Date.now();
    const code = await quiet(() => runCli(cli([], `require("fs").writeFileSync(${JSON.stringify(m)},"started");setInterval(()=>{},1000)`), { interrupt: ac.signal }));
    assert.equal(code, 130);
    assert.ok(Date.now() - t0 < 6000);
    assert.equal(fs.existsSync(m), true);
    handedBack(h, M1);
});

test('hub stops while the command runs: killed when the claim runs out, exit 75', async t => {
    const h = await useStandIns(t);
    const ac = new AbortController();
    const p = quiet(() => runCli(cli(['--lease', '10'], 'setInterval(()=>{},1000)'), { interrupt: ac.signal }));
    await waitFor(() => holderNow('cli-x'));
    await h.stopHub();   // the Control hub is gone: renewals get no answer
    const code = await p;
    assert.equal(code, 75);
});

test('a lost claim while the command runs: killed, exit 75', async t => {
    await useStandIns(t);
    const p = quiet(() => runCli(cli([], 'setInterval(()=>{},1000)')));
    const holder = await waitFor(() => holderNow('cli-x'));   // noted: the seat has its answer, so this release ends that very turn
    await client.release(holder.id);
    assert.equal(await p, 75);
});

test('a command that cannot be started exits 127 and hands the claim back', async t => {
    const h = await useStandIns(t);
    const code = await quiet(() => runCli(['--machine', M1, '--level', 'alpha-idle', '--by', 'cli-x', '--', 'no-such-program-xyz']));
    assert.equal(code, 127);
    handedBack(h, M1);
});

// 12-23: Node refuses a .cmd, .bat or .ps1 without a shell by throwing from spawn (EINVAL, EFTYPE); the seat let that
// escape as exit 1 with a bare "seat: spawn EINVAL". It is a command that cannot be started like any other: 127.
test('a .cmd or .ps1 handed over as the command itself exits 127 with a plain line and hands the claim back', { skip: process.platform !== 'win32' && 'Windows only' }, async t => {
    const h = await useStandIns(t);
    for (const ext of ['.cmd', '.ps1']) {
        const file = marker() + ext;
        fs.writeFileSync(file, ext === '.cmd' ? '@echo off\r\n' : 'exit 0\r\n');
        t.after(() => fs.rmSync(file, { force: true }));
        const errs = [];
        const write = process.stderr.write;
        process.stderr.write = (chunk, ...rest) => { errs.push(String(chunk)); return true; };
        let code;
        try { code = await runCli(['--machine', M1, '--level', 'alpha-idle', '--by', 'cli' + ext, '--', file]); } finally { process.stderr.write = write; }
        assert.equal(code, 127, ext);
        assert.match(errs.join(''), /seat: cannot run .*\. Wrap a script: -- cmd \/c <file\.cmd>, or -- pwsh -NoProfile -File <file\.ps1>/, ext);
        handedBack(h, M1, ext);
    }
});

test('a command that ignores the stop file is killed after the grace time (75)', async t => {
    const h = await useStandIns(t);
    const p = quiet(() => runCli(cli(['--stop-grace-sec', '1'], 'setInterval(()=>{},1000)')));
    await waitFor(() => holderNow('cli-x'));
    adviseStop(h, 'at-next-save', 'wanted by batch (x)');
    const t0 = Date.now();
    assert.equal(await p, 75);
    assert.ok(Date.now() - t0 >= 1000, 'not before the grace time is over');
    assert.ok(Date.now() - t0 < 8000);
    handedBack(h, M1);
});

test('a permanent refusal (unknown level) exits 2 at once', async t => {
    await useStandIns(t);
    const t0 = Date.now();
    const code = await quiet(() => runCli(['--machine', M1, '--level', 'nope', '--', NODE, '-e', '0']));
    assert.equal(code, 2);
    assert.ok(Date.now() - t0 < 3000);
});

test('--max-wait-min 0 is one try: refused exits 3 and leaves no waiter', async t => {
    const h = await useStandIns(t);
    const a = run(base, 'setTimeout(()=>{},4000)');
    await waitFor(() => holderNow('cli-test'));
    const b = await run(['--machine', M1, '--level', 'alpha-idle', '--by', 'once', '--max-wait-min', '0'], 'console.log("never")').done;
    assert.equal(b.code, 3);
    assert.deepEqual((await client.helperState()).machines[M1].waiting, []);
    assert.deepEqual(h.helper.bodies('/precheck').filter(x => x.by === 'once').map(x => x.queue), [false], 'one ask, and it asked for no waiter: none had to be ended');
    a.child.kill(); await a.done;
});

// ---- the hub's waiting line (12-20) ----
const post2 = (url, p, body) => fetch(url + p, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }).then(r => r.json());
const waiters2 = url => fetch(url + '/_test/waiters').then(r => r.json());

test('waiting line: a busy machine - the seat waits in the hub\'s line and runs the command when its turn comes', async t => {
    const h = await useStandIns(t);
    const g = await post2(h.hubUrl, '/ask', { app: 'Bravo', machine: M2, detail: 'holder' });
    assert.equal(g.ok, true);
    const b = run(['--machine', M2, '--level', 'charlie-clip', '--what', 'queued render', '--by', 'liner'], 'console.log("RAN ON " + process.env.HUB_MACHINE)');
    await waitFor(async () => (await waiters2(h.hubUrl)).length === 1);
    assert.equal((await waiters2(h.hubUrl))[0].b.wait, true);
    await post2(h.hubUrl, '/done', { id: g.id });
    const r = await b.done;
    assert.equal(r.code, 0, r.err);
    assert.match(r.out, /RAN ON 192-0-2-20/);
    assert.match(r.err, /in line for 192-0-2-20: 1st - waiting - Bravo has it/);
});

test('waiting line: giving up leaves the hub\'s line at once (exit 3)', async t => {
    const h = await useStandIns(t);
    const g = await post2(h.hubUrl, '/ask', { app: 'Bravo', machine: M2, detail: 'holder' });
    const r = await run(['--machine', M2, '--level', 'charlie-clip', '--by', 'quitter', '--max-wait-min', '0.03'], 'console.log("never")').done;
    assert.equal(r.code, 3);
    assert.doesNotMatch(r.out, /never/);
    assert.deepEqual(await waiters2(h.hubUrl), []);
    await post2(h.hubUrl, '/done', { id: g.id });
});

test('waiting line: --machine with two systems asks for whichever is free (anyOf); the command sees HUB_MACHINE', async t => {
    const h = await useStandIns(t);
    const g = await post2(h.hubUrl, '/ask', { app: 'Bravo', machine: 'pc', detail: 'holder' });
    const r = await run(['--machine', `pc,${M2}`, '--level', 'charlie-clip', '--by', 'either'], 'console.log("RAN ON " + process.env.HUB_MACHINE)').done;
    assert.equal(r.code, 0, r.err);
    assert.match(r.out, /RAN ON 192-0-2-20/);
    const asks = await fetch(h.hubUrl + '/_test/asks').then(x => x.json());
    assert.ok(asks.some(a => Array.isArray(a.anyOf) && a.anyOf.join(',') === `pc,${M2}`));
    await post2(h.hubUrl, '/done', { id: g.id });
});

test('waiting line: --machine with two systems granted pc - the child pid is the stop recipe', async t => {
    const h = await useStandIns(t);
    const r = run(['--machine', `pc,${M2}`, '--level', 'charlie-clip', '--by', 'either-pc', '--renew-sec', '5'],
        'console.log("PID "+process.pid);setTimeout(()=>{},2500)');
    const pid = Number((await waitFor(() => /PID (\d+)/.exec(r.out())))[1]);
    const sent = await waitFor(() => h.fake.checkins.find(c => c.stop && Array.isArray(c.stop.pids) && c.stop.pids.length), 3000);
    assert.deepEqual(sent.stop, { pids: [pid], units: [] });
    assert.equal((await r.done).code, 0);
});

test('--unit names a service the command starts on the other system: it goes in the stop recipe (the hub counts it as ours, may stop it)', async t => {
    const h = await useStandIns(t);
    const r = run([...base, '--unit', 'model-x', '--unit', 'helper.service'], 'console.log("UP");setTimeout(()=>{},1500)');
    const sent = await waitFor(() => h.fake.checkins.find(c => c.stop && Array.isArray(c.stop.units) && c.stop.units.length), 4000);
    assert.deepEqual(sent.stop.units, ['model-x', 'helper.service']);
    assert.equal((await r.done).code, 0);
});

// ---- 12-22 review D3: closing the console window (Windows sends SIGHUP, then ends node about 10 s later) ----

test('the console closing (SIGHUP) while the command runs: it is killed, the claim handed back, 130', async t => {
    const h = await useStandIns(t);
    const m = marker();
    const ac = new AbortController();
    const before = process.listenerCount('SIGHUP');
    const p = quiet(() => runCli(cli([], `require("fs").writeFileSync(${JSON.stringify(m)},"started");setInterval(()=>{},1000)`), { interrupt: ac.signal }));
    t.after(async () => { ac.abort(); await p.catch(() => {}); });   // a seat that didn't hear SIGHUP still ends with the test
    await waitFor(() => fs.existsSync(m));
    assert.equal(process.listenerCount('SIGHUP'), before + 1, 'the seat listens for the console closing');
    process.emit('SIGHUP');
    assert.equal(await Promise.race([p, sleep(5000).then(() => 'still running')]), 130);
    handedBack(h, M1, 'the done was sent');
    assert.equal(process.listenerCount('SIGHUP'), before, 'and it stops listening when it ends');
});
