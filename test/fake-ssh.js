// A fake ssh for seat-ssh.test.js (run by seat.js through SEAT_SSH_SHIM). Logs its arguments (one JSON line per call) to
// FAKE_SSH_LOG. A call whose last argument starts with "kill " is the remote kill: FAKE_SSH_KILL_HANG makes it hang;
// FAKE_SSH_DIE_ON_TERM makes the "remote command" end when it gets -TERM. Any other call is the run: it prints a warning,
// the SEAT_PGID marker (stderr), a real stderr line and READY, then lives until the die file exists (or 60 s).
const fs = require('node:fs');
const a = process.argv.slice(2);
const log = process.env.FAKE_SSH_LOG;
fs.appendFileSync(log, JSON.stringify(a) + '\n');
const last = a[a.length - 1] || '';
const dieFile = log + '.die';
if (/^kill /.test(last)) {
    if (process.env.FAKE_SSH_KILL_HANG) setInterval(() => {}, 1000);
    else {
        if (/-TERM/.test(last) && process.env.FAKE_SSH_DIE_ON_TERM) fs.writeFileSync(dieFile, 'x');
        if (/-KILL/.test(last)) fs.writeFileSync(dieFile, 'x');
        process.exit(0);
    }
} else {
    process.stderr.write('Warning: hello\n');
    if (process.env.FAKE_SSH_SPLIT) { process.stderr.write('SEAT_PG'); setTimeout(() => { process.stderr.write('ID=4242\n'); process.stderr.write('real stderr\n'); }, 300); }
    else process.stderr.write('SEAT_PGID=4242\n');
    if (!process.env.FAKE_SSH_SPLIT) process.stderr.write('real stderr\n');
    if (process.env.FAKE_SSH_SPLIT) setTimeout(() => console.log('READY'), 500); else console.log('READY');
    if (process.env.FAKE_SSH_EXIT) setTimeout(() => process.exit(0), 300);
    const t0 = Date.now();
    setInterval(() => { if (fs.existsSync(dieFile) || Date.now() - t0 > 60000) process.exit(143); }, 100);
}
