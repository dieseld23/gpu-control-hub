'use strict';
// The hand-over files between an app's parts are its own-order helper's to write (12-13); the shared clients never do.
const test = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');

test('hand-over: the shared clients never write a hand-over file', () => {
    for (const f of ['client.js', 'seat.js', 'hub_client.py', 'Hub.psm1']) {
        const text = fs.readFileSync(path.join(__dirname, '..', f), 'utf8');
        assert.ok(!/busy\.json|wanted\.json/.test(text), f);
    }
});

