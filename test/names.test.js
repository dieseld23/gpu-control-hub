'use strict';
// This folder names no app, no person, no system and no address of a real network (AGENTS.md, "Rules for changes"). Three
// checks over every file git tracks here and every new one it does not ignore: each line, and the file's name. Of a symbolic
// link the target is looked at: git keeps it as text. A repository inside this one is reported: git lists nothing in it.
//
// The words of the first check stand in no tracked file. They are a list of its own, one regex per line in any case, # for a
// comment: the file env HUB_PRIVATE_WORDS names (it must be there), else .private-words.txt in the main work tree's folder (a
// work copy finds it there too): the C# tests read the same list. The check says which one it read. Without a list it is skipped and says where it looked. When it finds an ordinary
// word, make the pattern in the list narrower. An exception here would not do: the C# test reads that list too.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { M1, M2, M3 } = require('./made-up.js');

const HERE = path.join(__dirname, '..');

// What may stand here all the same. file: these files only (left out: every file); dir: the folder looked at.
const EXCEPTIONS = [
    // the name the assistant looks for, as a file's name and where a text speaks of that file
    { texts: () => ['CLAUDE.md'] },
    // a program's version is four numbers with dots too
    { file: ['src/Hub.App/app.manifest'], texts: () => [`version="${[1, 0, 0, 0].join('.')}"`] },
];

// ---- the folder ----

/** git in dir. A hook's own GIT_DIR and the like must not point it at another repository. */
const git = (dir, ...args) => execFileSync('git', ['-C', dir, ...args], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'],
    env: Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^GIT_/i.test(k))) });
/** The main work tree's folder. (Without --path-format the main one itself only answers ".git".) */
const mainFolder = dir => path.dirname(path.normalize(git(dir, 'rev-parse', '--path-format=absolute', '--git-common-dir').trim()));
/** The files to look at. An untracked list of words is none of them; one that was committed is, and is found by its own words. */
function filesOf(dir) {
    const files = git(dir, 'ls-files', '-z', '-t', '--cached', '--others', '--exclude-standard').split('\0').filter(Boolean);
    return [...new Set(files.filter(f => f !== '? .private-words.txt').map(f => f.slice(2)))]
        .filter(f => kindOf(dir, f));
}
/** What stands where git lists a file: 'file'; 'link'; 'repository', one of its own, of which git lists the folder and no file in
 *  it; null: nothing any more (deleted, or a folder is in its place, and that is not committed yet). */
function kindOf(dir, file) {
    const full = path.join(dir, file), st = fs.lstatSync(full, { throwIfNoEntry: false });
    if (file.endsWith('/') || (st?.isDirectory() && fs.existsSync(path.join(full, '.git')))) return 'repository';   // a new one; a tracked one
    if (!st || st.isDirectory()) return null;
    return st.isSymbolicLink() ? 'link' : 'file';
}

/** A file's text without its mark: UTF-16 by the mark or by its zero bytes (Windows PowerShell 5.1 writes it), else UTF-8. */
function read(file) {
    const b = fs.readFileSync(file), big = b[0] === 0xFE && b[1] === 0xFF, little = b[0] === 0xFF && b[1] === 0xFE;
    const text = big ? b.subarray(0, b.length & ~1).swap16().toString('utf16le') : b.toString(little ? 'utf16le' : 'utf8');
    return text.replace(/^\uFEFF|\0/g, '');
}

/** This text as a whole word, a path with either slash, one or two of them. */
const wholeText = text => new RegExp('(?<![\\w-])' + text.split(/[\\/]+/).map(p => p.replace(/[.*+?^${}()|[\]]/g, '\\$&')).join('[\\\\/]+') + '(?![\\w-])', 'gi');

/** A file's name and lines without what the exceptions allow. -> [{where, text (as it stands), left (to look at)}] */
function textsOf(dir, file) {
    const mine = EXCEPTIONS.filter(e => !e.file || e.file.includes(file));
    const full = path.join(dir, file), lines = (kindOf(dir, file) === 'link' ? fs.readlinkSync(full) : read(full)).split('\n');
    const allowed = mine.flatMap(e => e.texts(dir)).map(wholeText);
    const all = [{ where: `${file} (its name)`, text: file }, ...lines.map((text, i) => ({ where: `${file}:${i + 1}`, text }))];
    return all.map(t => ({ ...t, left: allowed.reduce((s, re) => s.replace(re, ' '), t.text) }));
}

/** Every place where one of these regexes is found, and every repository inside this one: nobody looked into it. */
function hitsOf(dir, regexes) {
    const files = filesOf(dir), inner = files.filter(f => kindOf(dir, f) === 'repository');
    const hits = inner.map(f => `${f} [a repository of its own]: not looked into (ignore it, or move it out)`);
    for (const { where, text, left } of files.filter(f => !inner.includes(f)).flatMap(f => textsOf(dir, f))) {
        const re = regexes.find(r => r.test(left));
        if (re) hits.push(`${where} [${re.source.slice(0, 40)}]: ${text.trim().slice(0, 140)}`);
    }
    return hits;
}
/** Fails with every line in its message (a compared list would be cut short). */
const none = (hits, what) => assert.ok(hits.length === 0, `${hits.length} places ${what}:\n${hits.join('\n')}`);

// ---- the three checks ----

function privateWords(t, dir, env = process.env) {
    const main = mainFolder(dir), named = env.HUB_PRIVATE_WORDS;
    const places = named ? [named] : [path.join(main, '.private-words.txt')];
    const list = places.find(p => fs.existsSync(p));
    assert.ok(list || !named, `HUB_PRIVATE_WORDS names a file that is not there: ${named}`);   // another list would pass for it
    if (!list) return t.skip(`no list of private words: looked for ${places.join(', ')}`);
    t.diagnostic(`words from ${list}`);
    const words = read(list).split('\n').map(l => l.trim()).filter(l => l && !l.startsWith('#')).map(l => new RegExp(l, 'i'));
    assert.ok(words.length, `the list of private words is empty: ${list}`);
    none(hitsOf(dir, words), 'carry a private word');
}

const EXAMPLES = ['192.0.2.', '198.51.100.', '203.0.113.'];   // the ranges set aside for examples: no real network has them
/** One of these beginnings of an address, as a regex with s between the numbers. */
const oneOf = (starts, s) => `(${starts.map(a => a.replaceAll('.', s)).join('|')})`;

/** Four numbers with s between them, the last one may be x or *: every IPv4 address but an example, loopback and 0.0.0.0. More than
 *  four in a row are a version or a time. */
const realAddress = s => new RegExp(String.raw`(?<!\d${s}?)(?!${oneOf([...EXAMPLES, '127.', '0.0.0.0'], s)})(\d{1,3}${s}){3}(\d{1,3}(?!${s}?\d)|[x*])`, 'i');
const REAL_ADDRESS = [realAddress('\\.'), realAddress('-')];   // with dots; with dashes, as in a system's key
const realAddresses = dir => none(hitsOf(dir, REAL_ADDRESS), `carry an address of a real network (for an example take ${EXAMPLES.map(a => a + 'x').join(', ')})`);

// An example address with dots where a system's key belongs: a real hub refuses the dots.
const EXAMPLE = oneOf(EXAMPLES, '\\.') + '\\d';
const DOTTED_KEY = [
    new RegExp(String.raw`(\b(machines?|anyOf|target)|in line for)[\s"'\x60:=@([]*(["'\x60]?[\w-]+["'\x60]?\s*,\s*)*["'\x60]?` + EXAMPLE, 'i'),   // the key, or a later one of a list
    new RegExp(String.raw`\b(claim|Seat|addressOf|address_of)\(\s*["'\x60]` + EXAMPLE),
];
const dottedKeys = dir => none(hitsOf(dir, DOTTED_KEY), 'write a system\'s key with dots (dashes: ' + M1 + ')');

test('no file carries a private word', t => privateWords(t, HERE));
test('no file carries an address of a real network', () => realAddresses(HERE));
test('no file writes the key of a system as a dotted address', () => dottedKeys(HERE));

// ---- the checks themselves, on made-up repositories ----

/** A repository <temp>/zebra/<name> with these files (none committed); its private word is "zebra", so its own path is one. */
function repo(t, files, { list = '.private-words.txt', add = true } = {}) {
    const top = fs.mkdtempSync(path.join(os.tmpdir(), 'names-'));
    t.after(() => fs.rmSync(top, { recursive: true, force: true }));
    const dir = path.join(top, 'zebra', 'hub');
    fs.mkdirSync(dir, { recursive: true });
    git(dir, 'init', '-q');
    const put = (f, text) => { fs.mkdirSync(path.dirname(path.join(dir, f)), { recursive: true }); fs.writeFileSync(path.join(dir, f), text); };
    put('.gitignore', '.private-words.txt\nlogs/\n');
    if (list) put(list, '# the words\n\nzebra\n\\bstripe\\b\n');
    for (const [f, text] of Object.entries(files)) put(f, typeof text === 'function' ? text(mainFolder(dir)) : text);
    if (add) git(dir, 'add', '-A');
    return dir;
}
/** The places a check names, without the regex and the text; [] when it passes. What fails for another reason is thrown on. */
function found(check) {
    try { check(); return []; } catch (e) { if (!/^\d+ places /.test(e.message)) throw e; return e.message.split('\n').slice(1).map(l => l.split(' [')[0]); }
}
const noSkip = { skip: m => assert.fail(`skipped: ${m}`), diagnostic() {} };
const words = (dir, env = {}) => found(() => privateWords(noSkip, dir, env));
const commit = dir => git(dir, '-c', 'user.name=t', '-c', 'user.email=t@example.com', 'commit', '-q', '-m', 'x');

test('a private word is found in a line and in a name, in a new file too, in none that is ignored', t => {
    const dir = repo(t, { 'a.js': '// fine\n// the ZEBRA\n// a pinstripe\n', 'docs/zebra.md': 'fine\n', 'logs/run.log': 'zebra\n' });
    fs.writeFileSync(path.join(dir, 'new.py'), 'x = "stripe"\n');
    assert.deepEqual(words(dir).sort(), ['a.js:2', 'docs/zebra.md (its name)', 'new.py:1']);
    fs.rmSync(path.join(dir, 'a.js'));   // deleted and not committed yet: no error
    assert.deepEqual(words(dir).sort(), ['docs/zebra.md (its name)', 'new.py:1']);
    fs.mkdirSync(path.join(dir, 'a.js'));   // and a folder in its place: its files count
    fs.writeFileSync(path.join(dir, 'a.js', 'b.js'), 'zebra\n');
    assert.deepEqual(words(dir).sort(), ['a.js/b.js:1', 'docs/zebra.md (its name)', 'new.py:1']);
});

test('UTF-16 is read too, with a mark and without one: a file, and the list', t => {
    const MARK = '\uFEFF', little = s => Buffer.from(s, 'utf16le'), big = s => little(s).swap16();
    const forms = { 'utf8.txt': s => s, 'utf8-mark.txt': s => MARK + s, 'little.txt': s => little(MARK + s), 'big.txt': s => big(MARK + s), 'little-bare.txt': little, 'big-bare.txt': big };
    const dir = repo(t, Object.fromEntries(Object.entries(forms).map(([f, as]) => [f, as('zebra\nfine\nthe zebra\n')])));
    const all = Object.keys(forms).flatMap(f => [`${f}:1`, `${f}:3`]).sort();
    assert.deepEqual(words(dir).sort(), all);
    for (const f of ['utf8-mark.txt', 'little.txt', 'big.txt']) {
        fs.writeFileSync(path.join(dir, '.private-words.txt'), forms[f]('^(the )?zebra$'));   // (a mark is no part of the first line)
        assert.deepEqual(words(dir).sort(), all, `the list written as ${f}`);
    }
});

test('a repository inside this one is reported by each check, a new one and a tracked one', t => {
    const dir = repo(t, { 'a.js': 'fine\n' }), inner = path.join(dir, 'inner');
    git(dir, 'init', '-q', inner);
    fs.writeFileSync(path.join(inner, 'b.js'), 'fine\n');
    assert.deepEqual([words(dir), found(() => realAddresses(dir)), found(() => dottedKeys(dir))], [['inner/'], ['inner/'], ['inner/']]);
    git(inner, 'add', '-A');
    commit(inner);
    git(dir, 'add', '-A');
    assert.deepEqual(words(dir), ['inner']);
    if (process.platform !== 'win32') return;
    fs.symlinkSync(inner, path.join(dir, 'way'), 'junction');   // a folder to git, a link to Node: its target says nothing of what is in it
    assert.deepEqual(words(dir).sort(), ['inner', 'way/']);
});

test('of a symbolic link the target is looked at, a new one and a tracked one', t => {
    const dir = repo(t, { 'a.js': 'fine\n' });
    try { fs.symlinkSync('zebra/gone.txt', path.join(dir, 'link')); } catch (e) { if (e.code !== 'EPERM') throw e; return t.skip('this account may make no symbolic link'); }
    assert.deepEqual(words(dir), ['link:1']);
    git(dir, 'add', '-A');
    assert.deepEqual(words(dir), ['link:1']);
});

test('the list: the named file, which must be there, else the main folder\'s; a work copy finds it; none: skipped', t => {
    const dir = repo(t, { 'a.js': 'zebra\nquagga\n' }, { list: null });
    const says = env => { const said = []; found(() => privateWords({ skip: m => said.push(m), diagnostic: m => said.push(m) }, dir, env)); return said; };
    const [skipped] = says({});
    assert.ok(skipped.includes(path.join(dir, '.private-words.txt')), skipped);

    commit(dir);
    git(dir, 'worktree', 'add', '-q', path.join(dir, '..', 'copy'));
    fs.writeFileSync(path.join(dir, '.private-words.txt'), 'quagga\n');
    assert.deepEqual([words(dir), words(path.join(dir, '..', 'copy'))], [['a.js:2'], ['a.js:2']], 'and is no file to check itself');
    const own = path.join(dir, 'logs', 'own.txt');
    fs.mkdirSync(path.dirname(own));
    assert.throws(() => words(dir, { HUB_PRIVATE_WORDS: own }), { message: `HUB_PRIVATE_WORDS names a file that is not there: ${own}` });
    fs.writeFileSync(own, 'zebra|quagga\n');
    assert.deepEqual(words(dir, { HUB_PRIVATE_WORDS: own }), ['a.js:1', 'a.js:2']);
    assert.deepEqual([says({ HUB_PRIVATE_WORDS: own }), says({})], [[`words from ${own}`], [`words from ${path.join(dir, '.private-words.txt')}`]]);
    git(dir, 'add', '-f', '.private-words.txt');
    assert.deepEqual(words(dir), ['.private-words.txt:1', 'a.js:2'], 'a list that is committed');
});

test('each exception passes where it belongs, and nowhere else', t => {
    const dir = repo(t, { 'seat.js': "x = 'ZEBRA_HUB_URL'\n", 'CLAUDE.md': '@AGENTS.md\n', 'AGENTS.md': 'see CLAUDE.md\nno other CLAUDE\n' });
    fs.writeFileSync(path.join(dir, '.private-words.txt'), 'zebra\nclaude\n');
    assert.deepEqual(words(dir).sort(), ['seat.js:1', 'AGENTS.md:2'].sort());
});

test('an address of a real network is found, with dots or with dashes; an example address, loopback, a version and a time are not', t => {
    const ip = (...n) => n.join('.'), key = (...n) => n.join('-');
    const bad = [ip(10, 1, 2, 3), `http://${ip(172, 16, 0, 1)}:80/`, ip(172, 31, 9, 9), `ssh ${ip(192, 168, 1, 5)}.`, ip(192, 168, 1, 'x'), ip(192, 168, 1, 'X'), ip(172, 15, 0, 1), ip(172, 32, 0, 1), ip(110, 1, 2, 3),
        ip(169, 254, 7, 9), ip(100, 101, 102, 103), ip(8, 8, 4, 4), ip(192, 0, 25, 3), `--machine ${key(192, 168, 1, 5)}`, `alpha-${key(10, 1, 2, 3)}.log`, key(10, 1, 2, '*'), `${ip(10, 1, 2, 3)}-${ip(10, 1, 2, 9)}`];
    const good = [ip(192, 0, 2, 10), ip(198, 51, 100, 2), ip(203, 0, 113, 7), M1, M2, M3, `alpha-${M1}.log`, ip(192, 0, 2, 'x'), `${ip(127, 0, 0, 1)}:80`, ip(0, 0, 0, 0),
        ip(10, 0, 26300), ip(1, 10, 1, 2, 3), key(2026, 12, 23), key(2026, 12, 23, 1234), key(2026, 12, 23, 14, 30, 59)];
    const dir = repo(t, { 'bad.md': bad.join('\n'), 'good.md': good.join('\n'), 'src/Hub.App/app.manifest': `<assemblyIdentity version="${ip(1, 0, 0, 0)}" name="x"/>\n${ip(1, 0, 0, 0)}`, [`${bad[0]}.txt`]: '' });
    assert.deepEqual(found(() => realAddresses(dir)).sort(), [`${bad[0]}.txt (its name)`, 'src/Hub.App/app.manifest:2', ...bad.map((_, i) => `bad.md:${i + 1}`)].sort());
});

test('a dotted address in the place of a key is found, a key with dashes and an address in the place of one are not', t => {
    const a = M1.replace(/-/g, '.'), b = M2.replace(/-/g, '.');
    const bad = [`{ machine: '${a}' }`, `machines: ['pc', '${a}']`, `anyOf: ["${M1}", "${b}"]`, `--machine ${a} --level x`, `-Machine '${a}'`, `state.machines['${a}']`,
        `/address?target=${a}`, `in line for ${a}: 1st`, `hub.claim('${a}', 'x')`, `new Seat("${a}")`, `addressOf('${a}')`, `address_of('${a}')`, `--machine ${M1},${b}`];
    const good = [`{ machine: '${M1}', address: '${a}' }`, `networks: [{ label: 'Wi-Fi', address: '${a}' }]`, `{ ok: true, address: '${a}' }`, `addressOf('${M1}')`, `the machine at ${a}`];
    const dir = repo(t, { 'bad.md': bad.join('\n'), 'good.md': good.join('\n') });
    assert.deepEqual(found(() => dottedKeys(dir)), bad.map((_, i) => `bad.md:${i + 1}`));
});
