// Test helper for Hub.tests.ps1: a pretend hub on a random port that answers GET /state at once, the end of a waiter
// (DELETE /want/<id>) only after 1.5 s (slower than a client's 1 s) and a claim release (POST /done) after 0.6 s (L16 fix 1). Prints "PORT <n>"; stops when stdin closes. Never port 8070.
const http = require('node:http');
const srv = http.createServer((req, res) => {
    const send = () => { res.writeHead(200, { 'content-type': 'application/json' }); res.end(req.url === '/state' ? JSON.stringify({ machines: {}, startedAt: 'x' }) : JSON.stringify(req.url === '/done' ? { ok: true } : { id: 'late', asked: null })); };
    if (req.method === 'DELETE') { req.resume(); setTimeout(send, 1500); } else if (req.url === '/done') { req.resume(); setTimeout(send, 600); } else { req.resume(); send(); }
});
srv.listen(0, '127.0.0.1', () => {
    process.stdout.write(`PORT ${srv.address().port}\n`);
    const end = () => process.exit(0);
    process.stdin.on('end', end); process.stdin.on('close', end); process.stdin.resume();
});
