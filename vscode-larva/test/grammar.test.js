const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { load, flatten, expressions, tokenize, scopesOf } = require('./textmate');

const root = path.join(__dirname, '..');
const repository = path.join(root, '..');
const manifest = load(path.join(root, 'package.json'));
const queen = { repository: {}, ...load(path.join(root, 'syntaxes', 'queen.tmLanguage.json')) };
const tqueen = { repository: {}, ...load(path.join(root, 'syntaxes', 'tqueen.tmLanguage.json')) };

/** `has(word, scope)`: the word is in that scope where it first is in the text (null: in none). */
const checker = (lines) => (word, scope, occurrence = 1) => {
    const scopes = scopesOf(lines, word, occurrence);
    if (scope === null)
        assert.deepEqual(scopes, [], `${word}: plain expected, it is ${scopes.join(' ')}`);
    else
        assert.ok(scopes.some(s => s.startsWith(scope)), `${word}: ${scope} expected, it is ${scopes.join(' ') || 'plain'}`);
};

test('the grammars: every include names a rule, and every expression is one the engine reads', () => {
    for (const grammar of [queen, tqueen]) {
        flatten(grammar, grammar.patterns);
        for (const { where, source } of expressions(grammar))
            assert.doesNotThrow(() => new RegExp(source, 'd'), `${where}: ${source}`);
    }
});

test('a .queen file: its version, chunks, keys, values and comments', () => {
    const has = checker(tokenize(queen, [
        'queen 1.0;',
        '// A project.',
        'chunk PROJ:',
        '   name: MyApp, type: exe,',
        '   version: v1.2, url: https://example.org/x, // where it is',
        '   description: "A program: with a colon",',
        '   fast: true, workers: 8,',
        '   output: $[name + ".exe"]',
        '/* the rest',
        '   is left */',
        'chunk DEPS:',
        '   gc.collector: MyApp.Memory.Collector',
    ].join('\n')));
    has('queen 1.0', 'keyword.other');
    has('1.0;', 'constant.numeric');
    has('// A project.', 'comment.line');
    has('chunk PROJ', 'keyword.other');
    has('PROJ', 'entity.name.section');
    has('name:', 'variable.other.property');
    has('type:', 'variable.other.property');
    has('MyApp,', null);
    has('v1.2', 'constant.numeric');
    // The `//` of an address is no comment; the one after the entry is.
    has('//example.org', null);
    has('// where it is', 'comment.line');
    has('"A program', 'string.quoted.double');
    has('with a colon', 'string.quoted.double');
    has('true', 'constant.language');
    has('8,', 'constant.numeric');
    has('$[', 'meta.embedded.expression');
    has('name + ', 'meta.embedded.expression');
    has('is left', 'comment.block');
    has('DEPS', 'entity.name.section');
    has('gc.collector', 'variable.other.property');
});

test('a .tqueen file: the profile, its chunks, keys, value types and conditions', () => {
    const has = checker(tokenize(tqueen, [
        'tqueen 1.0;',
        'profile package extends project: "A Hive package."',
        'open chunks',
        '/// The project.',
        'chunk PROJ required:',
        '   name: TEXT = $folder  example "MyApp"',
        '   type: [exe, library] = exe',
        '   gc.collector: TYPE(implements System.Runtime.IGarbageCollector)  required when gc == custom',
        '   optimization: INT(0..3) = 2  // how much',
        '   icon: BYTES  only when type != library',
        'rules:',
        '   error "no name" when not exists PROJ.name',
    ].join('\n')));
    has('tqueen 1.0', 'keyword.other');
    has('profile package', 'keyword.other');
    has('package extends', 'entity.name.type');
    has('extends', 'keyword.other');
    has('project:', 'entity.name.type');
    has('"A Hive', 'string.quoted.double');
    has('open chunks', 'keyword.other');
    has('/// The project.', 'comment.line.documentation');
    has('PROJ required', 'entity.name.section');
    has('required:', 'keyword.other');
    has('name: TEXT', 'variable.other.property');
    has('$folder', 'variable.language');
    has('example "MyApp"', 'keyword.other');
    has('gc.collector', 'variable.other.property');
    has('implements', 'keyword.other');
    has('when gc', 'keyword.other');
    has('== custom', 'keyword.operator');
    has('0..3', 'constant.numeric');
    has('..3', 'keyword.operator');
    has('// how much', 'comment.line.double-slash');
    has('rules:', 'keyword.other');
    has('error "no name"', 'keyword.other');
    has('not exists', 'keyword.other');
});

test('every value type a profile is written with is colored (the ones Larva.Build reads)', () => {
    const parser = fs.readFileSync(path.join(repository, 'Larva.Build', 'Profiles', 'ProfileParser.cs'), 'utf8');
    const types = /TypeKeywords = \[([^\]]*)\]/.exec(parser)[1].match(/[A-Z]+/g);
    assert.ok(types.length >= 18, `the parser's value types were found (${types.length})`);
    for (const type of types) {
        const scopes = scopesOf(tokenize(tqueen, `   key: ${type}`), type);
        assert.ok(scopes.some(s => s.startsWith('support.type')), `${type} is a value type the grammar does not color`);
    }
});

test('the profiles Larva comes with are read whole: every key of theirs is a key, every chunk a chunk', () => {
    for (const profile of fs.readdirSync(path.join(repository, 'Profiles'))) {
        const text = fs.readFileSync(path.join(repository, 'Profiles', profile, 'template.tqueen'), 'utf8').replaceAll('\r', '');
        for (const { line, scopes } of tokenize(tqueen, text)) {
            const key = /^\s+([a-z_][\w.]*):/.exec(line);
            if (key)
                assert.ok(scopes[line.indexOf(key[1])].some(s => s.startsWith('variable.other.property')), `${profile}: ${line.trim()}`);
            const chunk = /^chunk ([A-Z_]+)/.exec(line);
            if (chunk)
                assert.ok(scopes[6].some(s => s.startsWith('entity.name.section')), `${profile}: ${line.trim()}`);
        }
    }
});

test('the manifest: every file it names exists, and every command it declares is registered', () => {
    const contributes = manifest.contributes;
    const files = [manifest.main, manifest.icon];
    for (const language of contributes.languages) {
        if (language.configuration)
            files.push(language.configuration);
        files.push(language.icon.light, language.icon.dark);
    }
    files.push(...contributes.grammars.map(g => g.path), ...contributes.snippets.map(s => s.path));
    for (const file of files)
        assert.ok(fs.existsSync(path.join(root, file)), `${file} is named by package.json and is not there`);

    const code = ['extension.js', 'profiles.js', 'commands.js'].map(f => fs.readFileSync(path.join(root, f), 'utf8')).join('\n');
    const registered = new Set([...code.matchAll(/registerCommand\('([\w.]+)'/g)].map(m => m[1]));
    const declared = new Set(contributes.commands.map(c => c.command));
    assert.deepEqual([...declared].filter(c => !registered.has(c)), [], 'declared and never registered');
    assert.deepEqual([...registered].filter(c => !declared.has(c)), [], 'registered and never declared');
    // What a menu runs is a command that exists.
    const run = Object.values(contributes.menus).flat().map(item => item.command).filter(Boolean);
    assert.deepEqual(run.filter(c => !declared.has(c)), [], 'run by a menu and never declared');
});

test('the snippets: each has a prefix of its own, a body and a description', () => {
    for (const { path: file } of manifest.contributes.snippets) {
        const prefixes = new Set();
        for (const [name, snippet] of Object.entries(load(path.join(root, file)))) {
            assert.ok(snippet.prefix && !prefixes.has(snippet.prefix), `${file}: ${name} has a prefix of its own`);
            prefixes.add(snippet.prefix);
            assert.ok([].concat(snippet.body).join('').trim().length > 0 && snippet.description, `${file}: ${name}`);
        }
    }
});
