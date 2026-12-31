'use strict';
// The made-up apps, job kinds, ranks and systems of this folder's tests: one place for all three suites. No real app,
// system or person has these names. Tests take them through stand-ins.js (LISTS, M1, M2, M3), the Python suite through
// "node test/stand-ins.js --print-lists".
//
//   Alpha    has its own-order helper: alpha-own (100), alpha-night (60), alpha-check (40, quiet), alpha-idle (30),
//            alpha-train (20, quiet) pass its own order first; alpha-chat and alpha-batch are plain and have no number
//   Bravo    bravo-render (90), bravo-aid (70): plain
//   Charlie  charlie-clip (80): plain
//   Delta    a rank without kinds
// A number is what Alpha's helper says about a kind (/state pinApps); the hub knows none.

/** The systems' keys as the hub takes them (small letters, digits and dashes, 20 at most): example addresses with dashes. */
const M1 = '192-0-2-10', M2 = '192-0-2-20', M3 = '198-51-100-30';

const kind = (name, background, ownOrder) => ({ kind: name, background, ownOrder });

/** A fresh copy each time: a test may change what it gets.
 *  apps, ranks, machines, stopTakes: for the hub's stand-in (fake-hub.js); app (whose helper it is), machines, levels,
 *  quiet (minutes the user must have been away): for the helper's (fake-helper.js). */
const lists = () => ({
    app: 'Alpha',
    apps: [
        { name: 'Alpha', about: 'chat, and batch jobs in quiet hours', machines: ['pc', M1, M2], kinds: [
            kind('alpha-own', false, true), kind('alpha-night', true, true), kind('alpha-check', true, true), kind('alpha-idle', true, true),
            kind('alpha-train', true, true), kind('alpha-chat', false, false), kind('alpha-batch', true, false)] },
        { name: 'Bravo', about: 'renders', machines: ['pc', M1, M2], kinds: [kind('bravo-render', false, false), kind('bravo-aid', false, false)] },
        { name: 'Charlie', about: 'clips', machines: ['pc', M2], kinds: [kind('charlie-clip', false, false)] },
    ],
    ranks: ['Alpha', 'Bravo', 'Charlie', 'Delta'],
    machines: ['pc', M1, M2, M3],
    stopTakes: { pc: 3, [M1]: 10, [M2]: 10 },
    levels: { 'alpha-own': 100, 'bravo-render': 90, 'charlie-clip': 80, 'bravo-aid': 70, 'alpha-night': 60, 'alpha-check': 40, 'alpha-idle': 30, 'alpha-train': 20 },
    quiet: { 'alpha-check': 5, 'alpha-train': 15 },
});

module.exports = { lists, M1, M2, M3 };
