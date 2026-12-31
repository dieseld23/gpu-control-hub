// The helpers' settings from the environment, CONTROL_HUB_<NAME>: URL (the hub), STATUS_URL (the status helper), KEEP_DIR,
// KEEP_CHECKIN_MS, NODE_EXE, SETTINGS_FILE, SPEND_FILE. '' when unset (hub_client.py and Hub.psm1 read the same names).
'use strict';
const fs = require('fs');
const path = require('path');
const env = name => process.env['CONTROL_HUB_' + name] || '';

// places.json beside this file says where this PC keeps the few files and folders the helpers share with other programs:
// data, one place for the JS, Python and PowerShell helpers (12-23). A key that is missing, or no readable file: a
// place inside the hub's own folder (dir).
function placeFrom(places, key, dir, own) {
    const p = places && typeof places[key] === 'string' ? places[key].trim() : '';
    return p || (own.length ? path.join(dir, ...own) : '');   // no place of its own given: nothing, not a guess
}
/** places.json, read at every ask, so a running program follows a place that moved -> {places, problem}. No file: no places.
 *  One that is there but can't be read (locked, damaged): no places either, and problem says why. */
function readPlaces() {
    try {
        const v = JSON.parse(fs.readFileSync(path.join(__dirname, 'places.json'), 'utf8').replace(/^\uFEFF/, ''));
        if (v && typeof v === 'object' && !Array.isArray(v)) return { places: v, problem: '' };
        return { places: {}, problem: 'not in the expected form' };
    } catch (e) { return { places: {}, problem: e && e.code === 'ENOENT' ? '' : String((e && e.code) || 'damaged') }; }
}
/** place('settingsFile', 'data', 'api-limit.json'): the place places.json names, else data\api-limit.json beside this file;
 *  place('node'): the place it names, else '' */
const place = (key, ...own) => placeFrom(readPlaces().places, key, __dirname, own);
/** The same for a file where a wrong place does harm (money): throws when places.json is there but can't be read. */
function surePlace(what, key, ...own) {
    const { places, problem } = readPlaces();
    if (problem) throw new Error(`places.json can't be read (${problem}), so ${what}'s place isn't known`);
    return placeFrom(places, key, __dirname, own);
}
module.exports = { env, place, surePlace, placeFrom };
