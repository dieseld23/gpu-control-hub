'use strict';
// What an app's own-order helper answers, as one list of cases: the same list holds this folder's stand-in
// (fake-helper.js, run by fake-helper.test.js) and a real helper to the same answers. A helper's own tests can run it:
//
//   const { contract } = require('<this folder>/helper-contract.js');
//   for (const c of contract({ start, lists, later })) test(c.name, c.run);
//
// start() -> a helper beside a hub stand-in (fake-hub.js), both fresh for each case:
//   { url (the helper's), fake (the hub stand-in), settle() (the helper has looked at the hub since), stop() }
//   After fake.close(), settle() returns once the helper counts the hub as not answering.
// lists: { app, apps, ranks, machines, levels, quiet } as made-up.js has them: whose helper it is, the hub's
//   registrations and ranks, the helper's systems, its kinds' numbers, its quiet kinds' minutes.
//   Needed: 2 kinds of the app's own order that are not quiet, 1 that is; another app with 2 kinds that have numbers; a
//   rank without kinds; 3 systems. No kind is named here: the cases take them by these parts.
// later(ms): the helper's clock is ms further on afterwards (a real helper: wait that long).
//
// Compared exactly: status codes, the fields of each answer, the words of the reasons. Left out: ids and times, words for
// people (pinApps' names, a system's name in a stop's text), and what an app's helper may add beside this: more fields at
// the top of /state, its hand-over note (machines.<key>.want), advice, who goes first among those waiting,
// programs that asked nobody, what it does with an app's own fields (`own` of a claim), other routes. Nor does the list ask between two notes: a helper that looks at the hub now and then
// may show a turn's old words or number until its by, progress or lease end is noted (clients send the lease next).
const assert = require('node:assert/strict');
const http = require('node:http');

/** One request as it stands (fetch would set Host itself). -> {status, text, body} */
function send(url, method, path, body, headers = {}) {
    const u = new URL(url), text = body === undefined ? '' : typeof body === 'string' ? body : JSON.stringify(body);
    return new Promise((resolve, reject) => {
        const req = http.request({ host: u.hostname, port: u.port, method, path, agent: false,
            headers: { ...(text ? { 'content-length': Buffer.byteLength(text) } : {}), ...headers } }, res => {
            const parts = [];
            res.on('data', c => parts.push(c));
            res.on('end', () => {
                const out = Buffer.concat(parts).toString('utf8');
                resolve({ status: res.statusCode, text: out, body: out ? JSON.parse(out) : undefined });
            });
        });
        req.on('error', reject);
        req.end(text);
    });
}
const JSON_TYPE = { 'content-type': 'application/json' };
const isTime = (v, what) => assert.ok(typeof v === 'string' && new Date(Date.parse(v)).toISOString() === v, `${what} is a time: ${v}`);
const isId = (v, what) => assert.match(String(v), /^[\w-]{1,40}$/, `${what} is an id`);
/** got equals want; its fields named in ids and times are there and look like one, and are then left out. */
function same(got, want, { ids = [], times = [] } = {}, what) {
    const rest = { ...got };
    for (const k of ids) { isId(rest[k], k); delete rest[k]; }
    for (const k of times) { isTime(rest[k], k); delete rest[k]; }
    assert.deepEqual(rest, want, what);
}
const fields = (o, names, what) => assert.deepEqual(Object.keys(o).sort(), [...names].sort(), `the fields of ${what}`);

function contract({ start, lists, later }) {
    const [A, B, C] = lists.machines;
    const mine = lists.apps.find(a => a.name === lists.app);
    const ownOrder = mine.kinds.filter(k => k.ownOrder).map(k => k.kind);
    const [own, own2] = ownOrder.filter(k => !lists.quiet[k]);
    const quiet = ownOrder.find(k => lists.quiet[k]);
    const other = lists.apps.find(a => a !== mine && a.kinds.filter(k => k.kind in lists.levels).length > 1);
    const [theirs, theirs2] = other.kinds.map(k => k.kind).filter(k => k in lists.levels);
    const bare = lists.ranks.find(r => !lists.apps.some(a => a.name === r));   // a rank without kinds
    const top = Math.max(...mine.kinds.map(k => lists.levels[k.kind]).filter(Number.isFinite));   // the app's highest number
    const nameOf = level => Object.keys(lists.levels).find(k => lists.levels[k] === level);

    const cases = [];
    /** One case: h has the steps the cases are written in. */
    const rule = (name, fn) => cases.push({ name, run: async () => {
        const s = await start();
        const h = { ...s,
            send: (method, path, body, headers = JSON_TYPE) => send(s.url, method, path, body, headers),
            state: async () => (await h.send('GET', '/state')).body,
            on: async m => (await h.state()).machines[m],
            /** POST /precheck, one try unless more says queue: true; -> the 200 answer's body */
            async ask(machine, by, level, more = {}) {
                const r = await h.send('POST', '/precheck', { machine, by, what: `${by}'s job`, level, queue: false, ...more });
                assert.equal(r.status, 200, r.text);
                return r.body;
            },
            async passes(...args) {
                const b = await h.ask(...args);
                same(b, { ok: true }, { ids: ['ticket'] });
                return b.ticket;
            },
            async refused(reason, ...args) {
                const b = await h.ask(...args);
                assert.equal(b.ok, false, `${args[1]} got a pass`);
                assert.equal(b.reason, reason);
                return b;
            },
            async note(body) {
                const r = await h.send('POST', '/note', body);
                assert.deepEqual([r.status, r.body], [200, { ok: true }]);
            },
            free: async ticket => h.note({ ticket, drop: true }),
            /** A turn at the hub itself, looked at by the helper. -> its id */
            async turn(app, machine, detail) {
                const r = await send(s.fake.url, 'POST', '/ask', { app, machine, detail }, JSON_TYPE);
                assert.equal(r.body.ok, true, r.text);
                await s.settle();
                return r.body.id;
            },
            /** The same, noted at the helper as a client notes it. */
            async held(machine, by, level, more = {}) {
                const id = await h.turn(lists.app, machine, `${level}: ${by}`);
                await h.note({ id, by, what: `${by}'s job`, level, ...more });
                return id;
            },
            /** The turn is over at the hub; the helper is told unless quietly. */
            async over(id, quietly = false) {
                await send(s.fake.url, 'POST', '/done', { id }, JSON_TYPE);
                if (!quietly) await h.note({ id, done: true });
                await s.settle();
            },
        };
        try { await s.settle(); await fn(h); } finally { await s.stop(); }
    } });
    const is400 = async (h, path, body, error) => {
        const r = await h.send('POST', path, body);
        assert.deepEqual([r.status, r.body], [400, { error }], `${path} ${JSON.stringify(body)}`);
    };

    rule('1. the gate: 403 for a page of the browser or another type, 400 for a body that is no JSON object, 404, /health', async h => {
        assert.deepEqual((({ status, body }) => [status, body])(await h.send('GET', '/health')), [200, { ok: true }]);
        const notPosted = 'POST needs Content-Type application/json, Host 127.0.0.1 or localhost, and no other page as its Origin';
        const notAnswered = 'the hub answers only Host 127.0.0.1 or localhost, and a DELETE only with no other page as its Origin';
        const port = new URL(h.url).port, page = { origin: 'http://page.example' };
        for (const [method, path, headers, error] of [
            ['POST', '/precheck', {}, notPosted], ['POST', '/precheck', { 'content-type': 'text/plain' }, notPosted], ['POST', '/nowhere', {}, notPosted],
            ['POST', '/note', { ...JSON_TYPE, host: 'page.example' }, notPosted], ['POST', '/want', { ...JSON_TYPE, ...page }, notPosted],
            ['GET', '/state', { host: 'page.example' }, notAnswered], ['GET', '/health', { host: '127.0.0.1:1' }, notAnswered],
            ['DELETE', '/want/x', { host: 'page.example' }, notAnswered], ['DELETE', '/want/x', page, notAnswered],
        ]) {
            const r = await h.send(method, path, method === 'POST' ? {} : undefined, headers);
            assert.deepEqual([r.status, r.body], [403, { error }], `${method} ${path} ${JSON.stringify(headers)}`);
        }
        // let in: parameters of the type, localhost, the helper's own page, a GET from any page
        for (const headers of [{ 'content-type': 'Application/JSON; charset=utf-8' }, { ...JSON_TYPE, host: `localhost:${port}` }, { ...JSON_TYPE, origin: `http://127.0.0.1:${port}` }]) {
            assert.equal((await h.send('POST', '/note', { drop: true }, headers)).status, 200, JSON.stringify(headers));
        }
        assert.equal((await h.send('GET', '/health', undefined, page)).status, 200);
        assert.equal((await h.send('DELETE', '/want/x', undefined, { origin: `http://localhost:${port}` })).status, 204);

        await is400(h, '/precheck', '{"machine":', 'body is not JSON');
        await is400(h, '/nowhere', 'words', 'body is not JSON');
        for (const path of ['/precheck', '/note', '/want']) {
            for (const body of ['', 'null', '5']) await is400(h, path, body, 'body must be a JSON object');
        }
        for (const [method, path] of [['GET', '/nowhere'], ['GET', '/precheck'], ['POST', '/nowhere'], ['POST', '/state'], ['DELETE', '/nowhere'], ['DELETE', '/want/no.id']]) {
            const r = await h.send(method, path, method === 'POST' ? {} : undefined);
            assert.deepEqual([r.status, r.body], [404, { error: 'not found' }], `${method} ${path}`);
        }
    });

    rule('2. /precheck: what is wrong with an ask is said in this order: machine, by, level, leaseSec', async h => {
        const bad = { machine: 'nowhere', by: ' ', level: 'no-kind', leaseSec: 0 };
        await is400(h, '/precheck', {}, 'unknown machine: undefined');
        await is400(h, '/precheck', [], 'unknown machine: undefined');
        await is400(h, '/precheck', bad, 'unknown machine: nowhere');
        await is400(h, '/precheck', { ...bad, machine: A }, 'by is required');
        await is400(h, '/precheck', { ...bad, machine: A, by: 7 }, 'by is required');
        await is400(h, '/precheck', { ...bad, machine: A, by: 'desk' }, 'unknown level: no-kind');
        await is400(h, '/precheck', { ...bad, machine: A, by: 'desk', level: lists.levels[own] }, `unknown level: ${lists.levels[own]}`);
        for (const leaseSec of [0, -5, '60', null]) await is400(h, '/precheck', { machine: A, by: 'desk', level: own, leaseSec }, 'leaseSec must be > 0');
        await h.passes(A, 'desk', own, { leaseSec: 0.5 });
    });

    /** A reservation as the answers show it. */
    const pinIs = (pin, want) => {
        const { text, ...rest } = pin;
        assert.match(text, new RegExp(`^reserved for ${want.hubApp} until \\d\\d:\\d\\d$`));
        same(rest, { ...want, stopping: [] }, { times: ['at', 'until'] }, 'the reservation');
    };

    rule('3. a reservation for another app refuses first, for all kinds but that app\'s own', async h => {
        const id = await h.held(B, 'desk', own);
        h.fake.reserveByUser(other.name, A, 30);
        h.fake.reserveByUser(bare, B, 30);
        assert.equal((await send(h.fake.url, 'POST', '/reserve', { app: other.name, machine: C, minutes: 30 }, JSON_TYPE)).body.ok, true);
        await h.settle();
        const theirPin = { app: theirs, kinds: other.kinds.map(k => k.kind), hubApp: other.name };

        const first = await h.ask(A, 'suite', own2, { queue: true });
        const { pin, ...rest } = first;
        same(rest, { ok: false, reason: `pinned to ${theirs} by you`, holder: null }, { ids: ['waiterId'] });
        pinIs(pin, { machine: A, ...theirPin, by: 'you' });
        assert.equal(pin.until, h.fake.state().machines[A].reservation.until, 'the end the hub says');
        assert.deepEqual(Object.keys(await h.ask(A, 'suite', quiet)).sort(), ['holder', 'ok', 'pin', 'reason'], 'asked once: no waiter; and no word of the quiet time');

        const app = await h.refused(`pinned to ${theirs} by ${other.name}`, C, 'suite', own);
        pinIs(app.pin, { machine: C, ...theirPin, by: other.name });

        // an app without kinds is named by its name in small letters; who holds the system is said too, and his own asks are refused as well
        const held = await h.refused(`pinned to ${bare.toLowerCase()} by you`, B, 'desk', own);
        pinIs(held.pin, { machine: B, app: bare.toLowerCase(), kinds: [], hubApp: bare, by: 'you' });
        assert.equal(held.holder.id, id);

        await h.free(await h.passes(A, 'their desk', theirs));
        await h.free(await h.passes(A, 'their desk', theirs2));
    });

    rule('4. who holds: the hub\'s first turn, when it is the app\'s own and noted, and the tickets', async h => {
        const at = lists.levels[own];
        // a turn nobody noted, and another app's, are the hub's business
        const plain = await h.turn(lists.app, A, `${own}: a window`);
        await h.passes(A, 'suite', own2).then(h.free);
        const theirTurn = await h.turn(other.name, B, `${theirs}: a render`);
        await h.note({ id: theirTurn, by: 'their desk', what: 'a render', level: theirs });
        await h.passes(B, 'suite', own2).then(h.free);

        // any note will do: also one that names nobody
        await h.note({ id: plain, progress: 'half' });
        const b = await h.ask(A, 'suite', own2);
        assert.deepEqual([b.ok, b.reason, b.holder.id, Object.keys(b).sort()], [false, 'held by a window', plain, ['holder', 'ok', 'reason']]);
        await h.refused('held by a window', A, 'suite', own);          // no kind passes a holder, not one above him
        await h.passes(A, 'a window', own2).then(h.free);              // he himself does
        // only the first turn counts: a second, noted one of the app behind one that is not noted refuses nobody
        await h.over(plain);
        const first = await h.turn(lists.app, A, `${own}: a window`), second = await h.held(A, 'desk', own);
        await h.passes(A, 'suite', own2).then(h.free);
        await h.over(first);
        await h.refused('held by desk', A, 'suite', own2);

        // the end its asker noted is past: no holder, neither here nor in /state
        await h.note({ id: second, until: new Date(Date.now() - 1000).toISOString(), leaseSec: 60 });
        await h.settle();
        await h.passes(A, 'suite', own2).then(h.free);
        assert.equal((await h.on(A)).holder, null);
        // a turn that is being stopped is none either
        await h.note({ id: second, until: new Date(Date.now() + 60e3).toISOString(), leaseSec: 60 });
        await h.settle();
        await h.refused('held by desk', A, 'suite', own2);
        h.fake.stopGrant(second);
        await h.settle();
        await h.passes(A, 'suite', own2).then(h.free);

        // a turn and a ticket: the higher number is judged first, the turn when both are the same; one of the same by is passed over
        await h.passes(C, 'suite', own);
        await h.held(C, 'desk', own);
        await h.refused('held by desk', C, 'third', own2);
        await h.refused('held by desk', C, 'suite', own);
        const t = await h.refused('held by suite', C, 'desk', own);
        assert.deepEqual([t.holder.ticket, t.holder.level], [true, at]);
        await h.over(theirTurn);
        await h.passes(B, 'suite', own);
        await h.held(B, 'desk', own2);
        await h.refused('held by suite', B, 'third', own2);
    });

    rule('5. a quiet kind waits until the user has been away, unless quietOk is true', async h => {
        const reason = `user active (0 of ${lists.quiet[quiet]} min quiet)`;
        same(await h.ask(A, 'suite', quiet, { queue: true }), { ok: false, reason, holder: null }, { ids: ['waiterId'] });
        for (const quietOk of [false, 'true', 1, null]) await h.refused(reason, A, 'suite', quiet, { quietOk });
        await h.passes(A, 'suite', quiet, { quietOk: true }).then(h.free);
        await h.passes(A, 'suite', own2).then(h.free);
        // a holder is said first, and the holder himself is not asked to be quiet
        await h.held(B, 'desk', quiet, { quietOk: true });
        await h.refused('held by desk', B, 'suite', quiet);
        await h.passes(B, 'desk', quiet);
        await h.passes(C, 'suite', quiet, { quietOk: true });        // a ticket of his own is no holder
        await h.refused(reason, C, 'suite', quiet);
        await h.turn(lists.app, A, `${own}: a window`);              // nor is a turn nobody noted
        await h.refused(reason, A, 'suite', quiet);
    });

    rule('6. a pass is a ticket: it keeps the others off for 15 s, or until it is dropped', async h => {
        const ticket = await h.passes(A, 'suite', own2, { what: 'round trip' });
        const b = await h.refused('held by suite', A, 'desk', own);
        same(b.holder, { machine: A, by: 'suite', what: 'round trip', level: lists.levels[own2], ticket: true }, { ids: ['id'], times: ['until'] });
        assert.equal(b.holder.id, ticket);
        assert.equal((await h.on(A)).holder, null, '/state shows no ticket');
        await h.passes(B, 'desk', own);                              // the other systems are free
        const again = await h.passes(A, 'suite', own2);              // the same by: one more ticket
        assert.notEqual(again, ticket);
        await h.free(ticket);
        await h.refused('held by suite', A, 'desk', own);
        await h.free(again);
        await h.passes(A, 'desk', own).then(h.free);
        await h.free('tk-nobody-has');                               // an unknown one: ok all the same
        assert.equal((await h.send('POST', '/note', { drop: true })).status, 200);

        await h.passes(A, 'suite', own2);
        await later(13e3);
        await h.settle();
        await h.refused('held by suite', A, 'desk', own);
        await later(2200);
        await h.settle();
        await h.passes(A, 'desk', own);
    });

    rule('7. the ticket\'s record goes to the turn it is noted with; its own hold and that asker\'s waiting end', async h => {
        // suite waits for A, wants A and B, and gets A
        const before = await h.passes(A, 'desk', own2);
        await h.refused('held by desk', A, 'suite', own, { queue: true });
        for (const machine of [A, B]) assert.equal((await h.send('POST', '/want', { machine, by: 'suite', what: 'soon', level: own })).status, 200);
        await h.free(before);
        const ticket = await h.passes(A, 'suite', own, { what: 'round trip', lamp: 'on' });   // lamp: a field of the app's own, no error
        await h.passes(C, 'suite', own);
        const id = await h.turn(lists.app, A, `${own2}: something else`);
        await h.note({ id, ticket });
        await h.settle();
        const s = await h.state(), { holder } = s.machines[A];
        assert.deepEqual([holder.id, holder.by, holder.what, holder.level, holder.levelName], [id, 'suite', 'round trip', lists.levels[own], own]);
        assert.deepEqual(s.machines[A].waiting, []);
        assert.deepEqual(s.machines[B].waiting.map(w => w.by), ['suite'], 'what he wants elsewhere stays');
        await h.refused('held by suite', A, 'desk', own);
        const elsewhere = await h.refused('held by suite', C, 'desk', own);   // his ticket elsewhere still holds
        assert.equal(elsewhere.holder.ticket, true);
        await h.free(elsewhere.holder.id);
        await h.over(id);
        await h.passes(A, 'desk', own);                              // at once: the ticket went with its turn
        // the note may say otherwise in the same breath
        const t2 = await h.passes(C, 'suite', own, { what: 'round trip' });
        const id2 = await h.turn(lists.app, C, `${own}: x`);
        await h.note({ id: id2, ticket: t2, what: 'second trip', level: own2 });
        await h.settle();
        const h2 = (await h.on(C)).holder;
        assert.deepEqual([h2.by, h2.what, h2.level], ['suite', 'second trip', lists.levels[own2]]);
    });

    rule('8. /note: what is kept, done and replaces', async h => {
        for (const id of [undefined, '', 'two words', 'x'.repeat(41), 7]) await is400(h, '/note', { id, progress: 'x' }, 'id is required');
        await is400(h, '/note', [], 'id is required');
        await h.note({ id: 'x'.repeat(40), done: true });            // a turn nobody knows: ok

        const id = await h.turn(lists.app, A, `${own}: x`);
        const until = new Date(Date.now() + 300e3).toISOString();
        await h.note({ id, by: ` ${'d'.repeat(90)}`, what: 'w'.repeat(250), level: own2, progress: 'p'.repeat(250), until, leaseSec: 300, lamp: 'on' });
        let g = (await h.on(A)).holder;
        assert.deepEqual([g.by, g.what, g.level, g.levelName, g.progress, g.until, g.leaseSec],
            ['d'.repeat(80), 'w'.repeat(200), lists.levels[own2], own2, 'p'.repeat(200), until, 300]);
        // what does not fit is left out, the rest of the note stays
        await h.note({ id, by: ' ', what: 5, level: 'no-kind', progress: 7, until: 'soon', leaseSec: 60 });
        await h.note({ id, until: new Date(Date.now() + 900e3).toISOString() });
        for (const leaseSec of [0, '60', true]) await h.note({ id, until: new Date(Date.now() + 900e3).toISOString(), leaseSec });
        await h.note({ id, replaces: id });
        assert.deepEqual((await h.on(A)).holder, g);
        await h.note({ id, progress: 'step 2' });
        g = (await h.on(A)).holder;
        assert.deepEqual([g.progress, g.what], ['step 2', 'w'.repeat(200)]);

        await h.note({ id, done: true });                            // gone at once, though the hub still lists the turn
        assert.equal((await h.on(A)).holder, null);
        await h.passes(A, 'suite', own2).then(h.free);
        await later(2100);                                           // the hub was never told: at the next look the turn is back, without its notes
        await h.settle();
        g = (await h.on(A)).holder;
        assert.deepEqual([g.id, g.by, g.what, g.progress], [id, 'x', 'x', null]);
        await h.passes(A, 'suite', own2).then(h.free);

        const old = await h.held(B, 'desk', own), next = await h.turn(lists.app, B, `${own}: again`);
        assert.equal((await h.on(B)).holder.id, old);
        await h.note({ id: next, by: 'desk', level: own, replaces: old });
        g = (await h.on(B)).holder;
        assert.deepEqual([g.id, g.by, g.what], [next, 'desk', 'again']);
    });

    rule('9. a refused ask waits, once per system and by, until it is taken back', async h => {
        const id = await h.held(A, 'desk', own);
        await h.held(B, 'desk', own);
        const { waiterId } = await h.refused('held by desk', A, 'suite', own2, { queue: true });
        isId(waiterId, 'waiterId');
        const [w] = (await h.on(A)).waiting;
        same(w, { by: 'suite', what: 'suite\'s job', level: lists.levels[own2], ready: true, kind: 'waiter' }, { times: ['since', 'lastAt'] });
        const again = await h.refused('held by desk', A, 'suite', quiet, { queue: true, what: 'second try' });
        assert.equal(again.waiterId, waiterId, 'the same id at each try');
        let list = (await h.on(A)).waiting;
        assert.deepEqual(list.map(x => [x.by, x.what, x.level, x.ready, x.since]), [['suite', 'second try', lists.levels[quiet], false, w.since]], 'one entry; quiet time not met: not ready');
        await h.refused('held by desk', A, 'suite', quiet, { queue: true, quietOk: true });
        assert.equal((await h.on(A)).waiting[0].ready, true);
        const elsewhere = await h.refused('held by desk', B, 'suite', own2, { queue: true });
        assert.notEqual(elsewhere.waiterId, waiterId);
        const once = await h.ask(A, 'third', own2);
        fields(once, ['ok', 'reason', 'holder'], 'a refusal of an ask that does not wait');
        assert.deepEqual((await h.on(A)).waiting.map(x => x.by), ['suite']);

        for (const gone of [waiterId, waiterId, 'nobody']) {
            const r = await h.send('DELETE', `/want/${gone}`);
            assert.deepEqual([r.status, r.text], [204, '']);
        }
        list = await h.state();
        assert.deepEqual([list.machines[A].waiting.length, list.machines[B].waiting.length], [0, 1]);

        // not ready: under a reservation, and while the user is there
        h.fake.reserveByUser(other.name, C, 30);
        await h.over(id);
        await h.refused(`pinned to ${theirs} by you`, C, 'suite', own2, { queue: true });
        await h.ask(A, 'suite', quiet, { queue: true });
        const s = await h.state();
        assert.deepEqual([s.machines[C].waiting[0].ready, s.machines[A].waiting[0].ready], [false, false]);
    });

    rule('10. /want: its 400s, 409 under a reservation, one id per system and by', async h => {
        const bad = { machine: 'nowhere', by: '', level: 'no-kind', ttlSec: 'long' };
        await is400(h, '/want', bad, 'unknown machine: nowhere');
        await is400(h, '/want', { ...bad, machine: A }, 'by is required');
        await is400(h, '/want', { ...bad, machine: A, by: 'suite' }, 'unknown level: no-kind');
        await is400(h, '/want', { ...bad, machine: A, by: 'suite', level: own }, 'ttlSec must be a number of seconds');
        const want = async more => {
            const r = await h.send('POST', '/want', { machine: A, by: 'suite', what: 'soon', level: own2, ...more });
            assert.equal(r.status, 200, r.text);
            same(r.body, { asked: null }, { ids: ['id'] });
            return r.body.id;
        };
        const id = await want({ ttlSec: 90 });
        const [w] = (await h.on(A)).waiting;
        same(w, { by: 'suite', what: 'soon', level: lists.levels[own2], ready: true, kind: 'want' }, { times: ['since', 'lastAt'] });
        await later(20);
        assert.equal(await want({ ttlSec: null, level: own, what: 'now' }), id);
        const [w2] = (await h.on(A)).waiting;
        assert.deepEqual([w2.what, w2.level, w2.since], ['now', lists.levels[own], w2.lastAt], 'a want is as old as its last ask');
        assert.ok(w2.since > w.since);
        assert.notEqual(await want({ machine: B }), id);
        assert.notEqual(await want({ by: 'desk' }), id);
        assert.equal((await h.send('DELETE', `/want/${id}`)).status, 204);
        assert.deepEqual((await h.on(A)).waiting.map(x => x.by), ['desk']);

        h.fake.reserveByUser(other.name, C, 30);
        await h.settle();
        const no = await h.send('POST', '/want', { machine: C, by: 'suite', level: own });
        assert.equal(no.status, 409);
        const { pin, ...rest } = no.body;
        assert.deepEqual(rest, { granted: false, reason: `pinned to ${theirs} by you` });
        pinIs(pin, { machine: C, app: theirs, kinds: other.kinds.map(k => k.kind), hubApp: other.name, by: 'you' });
        assert.deepEqual((await h.on(C)).waiting, []);
        assert.equal((await h.send('POST', '/want', { machine: C, by: 'their desk', level: theirs2 })).status, 200);
    });

    rule('11. /state\'s holder: the hub\'s first turn of any app, with what was noted for it on top', async h => {
        const holder = async (m, want) => same((await h.on(m)).holder, { progress: null, leaseSec: 600, host: 'hub', ...want }, { times: ['until', 'grantedAt'] });
        const id = await h.turn(other.name, A, `${theirs2}: clip 3`);
        await holder(A, { id, app: other.name, by: 'clip 3', what: 'clip 3', level: lists.levels[theirs2], levelName: theirs2 });
        const ahead = Date.parse((await h.on(A)).holder.until) - Date.now();
        assert.ok(ahead > 590e3 && ahead < 610e3, `no lease noted: about 600 s ahead, not ${ahead / 1000}`);
        // a note without a by changes the lease and the progress only
        const until = new Date(Date.now() + 77e3).toISOString();
        await h.note({ id, what: 'other words', level: theirs, progress: 'step 1', until, leaseSec: 77 });
        await holder(A, { id, app: other.name, by: 'clip 3', what: 'clip 3', level: lists.levels[theirs2], levelName: theirs2, progress: 'step 1', leaseSec: 77 });
        assert.equal((await h.on(A)).holder.until, until);
        await h.note({ id, by: 'their desk' });
        await holder(A, { id, app: other.name, by: 'their desk', what: 'other words', level: lists.levels[theirs], levelName: theirs, progress: 'step 1', leaseSec: 77 });

        // no kind in the detail: the app's highest number, 50 for an app without any
        const mineToo = await h.turn(lists.app, B, 'no kind here');
        await holder(B, { id: mineToo, app: lists.app, by: 'no kind here', what: 'no kind here', level: top, levelName: null });
        await h.note({ id: mineToo, by: 'desk' });
        await holder(B, { id: mineToo, app: lists.app, by: 'desk', what: 'no kind here', level: top, levelName: nameOf(top) });
        await send(h.fake.url, 'POST', '/register', { app: 'Zulu', about: 'x', kinds: [{ kind: 'zulu-bulk' }], machines: [C] }, JSON_TYPE);
        const none = await h.turn('Zulu', C, 'zulu-bulk: x');
        await holder(C, { id: none, app: 'Zulu', by: 'zulu-bulk: x', what: 'zulu-bulk: x', level: 50, levelName: null });
        await h.over(none);
        const empty = await h.turn('Zulu', C, '');
        await holder(C, { id: empty, app: 'Zulu', by: 'Zulu', what: '', level: 50, levelName: null });
    });

    rule('12. waiting: wants and waiters, highest number first, one per by', async h => {
        await h.held(A, 'desk', own);
        const want = (by, level, what) => h.send('POST', '/want', { machine: A, by, what, level });
        await h.refused('held by desk', A, 'suite', quiet, { queue: true });
        await want('batch', own2, 'wanted before he waits');
        await later(20);
        await want('idle job', own2, 'a want');
        await h.refused('held by desk', A, 'batch', own, { queue: true });
        await want('suite', own2, 'both');                           // he waits and wants: the higher number's words, ready if one is, the earlier since
        const list = (await h.on(A)).waiting;
        assert.deepEqual(list.map(w => [w.by, w.what, w.level, w.ready, w.kind]), [
            ['batch', 'batch\'s job', lists.levels[own], true, 'waiter'],
            ['idle job', 'a want', lists.levels[own2], true, 'want'],
            ['suite', 'both', lists.levels[own2], true, 'want'],
        ]);
        assert.ok(list[0].since < list[1].since && list[2].since < list[1].since && list[2].lastAt >= list[1].lastAt, JSON.stringify(list));
        for (const w of list) fields(w, ['by', 'what', 'level', 'ready', 'since', 'kind', 'lastAt'], 'one who waits');
    });

    rule('13. /state: its fields, every reservation (the app\'s own refuses nobody), every turn being stopped', async h => {
        let s = await h.state();
        for (const k of ['machines', 'advice', 'pins', 'stops', 'pinApps', 'hub2', 'startedAt']) assert.ok(k in s, `/state has ${k}`);
        assert.deepEqual(Object.keys(s.machines), lists.machines);
        for (const m of lists.machines) assert.deepEqual(s.machines[m], { holder: null, want: null, implicit: [], waiting: [], pin: null, unclaimed: null });
        assert.deepEqual([s.advice, s.pins, s.stops], [{}, [], []]);
        for (const e of s.pinApps) { fields(e, ['app', 'name', 'level'], 'pinApps'); assert.ok(typeof e.name === 'string' && e.name, e.app); }
        assert.deepEqual(Object.fromEntries(s.pinApps.map(e => [e.app, e.level])), { ...lists.levels });
        same(s.hub2, { ok: true, url: h.fake.url }, { times: ['at'] });
        isTime(s.startedAt, 'startedAt');

        h.fake.reserveByUser(lists.app, A, 30);
        h.fake.reserveByUser(other.name, B, 30);
        const id = await h.turn(other.name, B, `${theirs}: a render`);
        h.fake.stopGrant(id);
        await h.settle();
        s = await h.state();
        assert.deepEqual(s.pins, [s.machines[A].pin, s.machines[B].pin]);
        pinIs(s.pins[0], { machine: A, app: mine.kinds[0].kind, kinds: mine.kinds.map(k => k.kind), hubApp: lists.app, by: 'you' });
        assert.equal(s.pins[1].hubApp, other.name);
        await h.passes(A, 'suite', own2).then(h.free);
        await h.passes(A, 'their desk', theirs).then(h.free);        // not even another app's kind
        assert.equal(s.machines[B].holder, null, 'a turn being stopped holds nothing');
        assert.equal(s.stops.length, 1);
        const { text, ...stop } = s.stops[0];
        assert.ok(text.startsWith(`Stopping ${other.name} on `), text);
        same(stop, { id, machine: B, target: id, app: theirs, hubApp: other.name, by: 'Control hub', until: null, status: 'stopping' }, { times: ['at'] });
    });

    rule('14. the hub does not answer: every system counts as in use, asks are judged by the holders last seen', async h => {
        await h.held(A, 'desk', own);
        h.fake.reserveByUser(other.name, B, 30);
        const id = await h.turn(other.name, C, `${theirs}: a render`);
        h.fake.stopGrant(id);
        await h.settle();
        let s = await h.state();
        assert.deepEqual([s.machines[A].holder.by, s.pins.length, s.stops.length, s.hub2.ok], ['desk', 1, 1, true]);
        await h.fake.close();
        await h.settle();
        s = await h.state();
        for (const m of lists.machines) {
            assert.deepEqual(s.machines[m], { holder: null, want: null, implicit: [{ machine: m, by: 'Control hub not answering', level: 100, unknown: true }], waiting: [], pin: null, unclaimed: null });
        }
        assert.deepEqual([s.advice, s.pins, s.stops], [{}, [], []]);
        same(s.hub2, { ok: false, url: h.fake.url }, { times: ['at'] });
        assert.deepEqual(Object.fromEntries(s.pinApps.map(e => [e.app, e.level])), { ...lists.levels });
        const b = await h.refused('held by desk', A, 'suite', own2);
        assert.equal(b.holder.by, 'desk');
        await h.passes(B, 'suite', own2);                            // no reservation is known
        assert.equal((await h.send('POST', '/want', { machine: B, by: 'suite', level: own2 })).status, 200);
    });

    return cases;
}

module.exports = { contract };
