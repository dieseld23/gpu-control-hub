'use strict';
// A fake GPU control hub for the client tests: records every call, answers from queues the test fills.
// require('./fake-hub.js').start({ key }) -> { url, log, next, close }; or `node fake-hub.js [key]` prints the address and
// serves until its stdin closes (for the Python and PowerShell tests). POST /_test/next {ask|checkin|wait: answer}, GET /_test/log.
const http = require('node:http');

function start({ key = 'test-key' } = {}) {
    const log = [];
    const next = { ask: [], checkin: [], address: [], wait: [] };
    const server = http.createServer((req, res) => {
        const chunks = [];
        req.on('data', c => chunks.push(c));
        req.on('end', () => {
            let body = null;
            try { body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : null; } catch { body = 'not json'; }
            const send = (code, out) => { const t = JSON.stringify(out); res.writeHead(code, { 'content-type': 'application/json' }); res.end(t); };
            const p = req.url.split('?')[0];
            if (p === '/_test/log') return send(200, log);
            if (p === '/_test/next') { for (const k of Object.keys(body || {})) next[k].push(body[k]); return send(200, { ok: true }); }
            const q = req.url.split('?')[1];
            log.push({ method: req.method, path: p, key: req.headers['x-hub-key'] ?? null, body, ...(q ? { query: q } : {}) });
            if (req.method !== 'GET' && key && req.headers['x-hub-key'] !== key) return send(401, { ok: false, why: 'this needs the app key' });
            if (p === '/register') return send(200, { ok: true, rank: 1 });
            // _status: answer with that code; _repeat: keep giving this answer (it stays at the front)
            const queued = (q, dflt) => { const a = (q[0] && q[0]._repeat ? q[0] : q.shift()) ?? dflt; const { _status = 200, _repeat, ...rest } = a; return send(_status, rest); };
            if (p === '/ask') return queued(next.ask, { ok: true, id: 'g-1', waitSec: 0, checkInSec: 1 });
            if (p === '/checkin') return send(200, next.checkin.shift() ?? { ok: true, stop: false, askAgain: false });
            if (p === '/wait') return queued(next.wait, { ok: true, waiting: false, machine: 'pc', waitSec: 0, checkInSec: 1 });
            if (p === '/done') return send(200, { ok: true });
            if (p === '/address') return queued(next.address, { ok: true, address: '192.0.2.26', via: 'Ethernet' });
            return send(404, { ok: false, why: 'unknown' });
        });
    });
    return new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve({
        url: `http://127.0.0.1:${server.address().port}`,
        log, next,
        close: () => new Promise(r => server.close(r)),
    })));
}

module.exports = { start };

if (require.main === module) {
    start({ key: process.argv[2] ?? 'test-key' }).then(f => {
        process.stdout.write(f.url + '\n');
        process.stdin.resume();
        process.stdin.on('end', () => f.close().then(() => process.exit(0)));
    });
}
