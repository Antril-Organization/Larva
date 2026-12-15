// A small reader of TextMate grammars, enough for this extension's: `match` rules, `begin`/`end` rules with their
// own patterns, captures, `contentName` and `#name` includes. It gives, for every character of a text, the scopes it is in.
// (The grammars keep to the regular expressions JavaScript shares with the editor's engine.)
const fs = require('node:fs');

function load(file) {
    return JSON.parse(fs.readFileSync(file, 'utf8'));
}

/** The rules a list of patterns stands for, each include replaced by what it names. */
function flatten(grammar, patterns, seen = new Set()) {
    const rules = [];
    for (const pattern of patterns ?? []) {
        if (pattern.include) {
            if (!pattern.include.startsWith('#'))
                continue;
            const name = pattern.include.slice(1);
            if (!(name in grammar.repository))
                throw new Error(`include of ${pattern.include}, which the grammar does not have`);
            if (seen.has(name))
                continue;
            rules.push(...flatten(grammar, [grammar.repository[name]], new Set([...seen, name])));
        } else if (pattern.match || pattern.begin) {
            rules.push(pattern);
        } else {
            rules.push(...flatten(grammar, pattern.patterns, seen));
        }
    }
    return rules;
}

/** Every regular expression of the grammar, with where it is. */
function expressions(node, where = '$', found = []) {
    if (Array.isArray(node)) {
        node.forEach((item, index) => expressions(item, `${where}[${index}]`, found));
    } else if (node && typeof node === 'object') {
        for (const [key, value] of Object.entries(node)) {
            if (['match', 'begin', 'end'].includes(key) && typeof value === 'string')
                found.push({ where: `${where}.${key}`, source: value });
            else
                expressions(value, `${where}.${key}`, found);
        }
    }
    return found;
}

/** The scopes of every character of `text`: one array of scope names per character, per line. */
function tokenize(grammar, text) {
    const top = flatten(grammar, grammar.patterns);
    const stack = [];
    const lines = [];
    for (const line of text.split('\n')) {
        const scopes = Array.from({ length: line.length }, () => stack.flatMap(frame => [frame.rule.name, frame.rule.contentName].filter(Boolean)));
        const mark = (from, to, name) => {
            if (name)
                for (let at = from; at < to; at++)
                    scopes[at].push(name);
        };
        const captured = (match, captures) => {
            for (const [index, capture] of Object.entries(captures ?? {}))
                if (match.indices[index])
                    mark(match.indices[index][0], match.indices[index][1], capture.name);
        };
        let position = 0;
        while (position <= line.length) {
            const frame = stack.at(-1);
            const candidates = frame ? [{ end: frame }, ...frame.inner.map(rule => ({ rule }))] : top.map(rule => ({ rule }));
            let best = null;
            for (const candidate of candidates) {
                const source = candidate.end ? candidate.end.rule.end : candidate.rule.match ?? candidate.rule.begin;
                const expression = new RegExp(source, 'dg');
                expression.lastIndex = position;
                const match = expression.exec(line);
                if (match && (!best || match.index < best.match.index))
                    best = { ...candidate, match };
            }
            if (!best)
                break;
            const { match } = best;
            const to = match.index + match[0].length;
            if (best.end) {
                // What is inside (contentName) ends where the end starts.
                if (best.end.rule.contentName)
                    for (let at = match.index; at < line.length; at++) {
                        const inside = scopes[at].lastIndexOf(best.end.rule.contentName);
                        if (inside >= 0)
                            scopes[at].splice(inside, 1);
                    }
                captured(match, best.end.rule.endCaptures ?? best.end.rule.captures);
                stack.pop();
            } else if (best.rule.match) {
                mark(match.index, to, best.rule.name);
                captured(match, best.rule.captures);
            } else {
                mark(match.index, to, best.rule.name);
                captured(match, best.rule.beginCaptures ?? best.rule.captures);
                stack.push({ rule: best.rule, inner: flatten(grammar, best.rule.patterns) });
                for (let at = to; at < line.length; at++)
                    scopes[at].push(...[best.rule.name, best.rule.contentName].filter(Boolean));
            }
            position = to > position ? to : position + 1;
            if (best.end && best.end.rule.name)
                for (let at = to; at < line.length; at++)
                    scopes[at].splice(scopes[at].lastIndexOf(best.end.rule.name), 1);
        }
        lines.push({ line, scopes });
    }
    return lines;
}

/** The scopes of `word` where it first is in the tokenized text (at its `occurrence`-th place). */
function scopesOf(lines, word, occurrence = 1) {
    for (const { line, scopes } of lines) {
        let at = -1;
        while ((at = line.indexOf(word, at + 1)) >= 0)
            if (--occurrence === 0)
                return scopes[at];
    }
    throw new Error(`the text has no ${word}`);
}

module.exports = { load, flatten, expressions, tokenize, scopesOf };
