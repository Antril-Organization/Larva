// The parts of profiles.js that need no editor: profile names, where a repository's profile goes, a new template.
const test = require('node:test');
const assert = require('node:assert');
const path = require('path');
const { profileNameProblem, profileTemplatePath, profileSkeleton, kindLabel } = require('../profiles');

test('a profile name is lower-case letters, digits and -, and not one of larva\'s own', () => {
  assert.strictEqual(profileNameProblem('nest'), null);
  assert.strictEqual(profileNameProblem('my-tool2'), null);
  assert.match(profileNameProblem('Nest'), /lower-case/);
  assert.match(profileNameProblem('my.tool'), /lower-case/);
  assert.match(profileNameProblem(''), /lower-case/);
  assert.match(profileNameProblem('project'), /larva's own/);
  assert.match(profileNameProblem('package'), /larva's own/);
});

test('a repository\'s profile goes in .larva/profiles/<name>/template.tqueen', () => {
  assert.strictEqual(profileTemplatePath(path.join('r', 'repo'), 'nest'), path.join('r', 'repo', '.larva', 'profiles', 'nest', 'template.tqueen'));
});

test('a new template declares its profile and a chunk', () => {
  const text = profileSkeleton('shop');
  assert.match(text, /^tqueen 1\.0;\n/);
  assert.match(text, /\nprofile shop: "What a shop\.queen says\."\n/);
  assert.match(text, /\nchunk SETTINGS:\n {3}\/\/\/ /);
});

test('where a profile comes from reads as a word', () => {
  assert.strictEqual(kindLabel('builtin'), 'larva');
  assert.strictEqual(kindLabel('tool'), 'tool');
  assert.strictEqual(kindLabel('repository'), 'repository');
  assert.strictEqual(kindLabel('global'), 'installed');
});
