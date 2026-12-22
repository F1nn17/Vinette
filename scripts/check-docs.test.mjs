import assert from 'node:assert/strict';
import { test } from 'node:test';
import { checkLinks, checkMakeTargets, checkMilestones, expandIds, linksOf, makeTargets, namedTargets } from './check-docs.mjs';

const roadmap = (row, ...tasks) => ['| Веха | Задачи | Готово |', '| --- | --- | --- |', row, '', ...tasks].join('\n');

test('ids are expanded from ranges and lists', () => {
  assert.deepEqual(expandIds('VIN-016 … VIN-018, VIN-137'), [16, 17, 18, 137]);
  assert.deepEqual(expandIds('VIN-194, VIN-195'), [194, 195]);
});

test('a milestone row that matches its task lines is fine, a dropped task is not counted', () => {
  const text = roadmap('| M1 Тест | VIN-001 … VIN-003 | 2 из 2 |', '- [x] **VIN-001 · a**', '- [x] **VIN-002 · b**', '- [-] **VIN-003 · c**');
  assert.deepEqual(checkMilestones(text), []);
});

test('an id of the range without a task line yet is an open task', () => {
  const text = roadmap('| M1 Тест | VIN-001 … VIN-003 | 1 из 3 |', '- [x] **VIN-001 · a**');
  assert.deepEqual(checkMilestones(text), []);
  assert.match(checkMilestones(roadmap('| M1 Тест | VIN-001 … VIN-003 | 1 из 1 |', '- [x] **VIN-001 · a**'))[0], /says 1 из 1, the task lines say 1 из 3/);
});

test('a wrong count and a task listed twice are problems', () => {
  const wrong = roadmap('| M1 Тест | VIN-001 … VIN-002 | 2 из 2 |', '- [x] **VIN-001 · a**', '- [ ] **VIN-002 · b**');
  assert.match(checkMilestones(wrong)[0], /^M1: the table says 2 из 2, the task lines say 1 из 2/);
  const twice = roadmap('| M1 Тест | VIN-001 | 1 из 1 |', '- [x] **VIN-001 · a**', '- [x] **VIN-001 · a**');
  assert.deepEqual(checkMilestones(twice), ['VIN-001 is listed 2 times in ROADMAP.md']);
});

test('links: web, mail and anchor-only are skipped, code is skipped, anchors and queries are cut', () => {
  const text = ['[a](https://x.y/z) [b](mailto:a@b.c) [c](#top) [d](docs/a.md#part) [e](b.md "title")', '`[f](skipped.md)`', '```', '[g](skipped.md)', '```'].join('\n');
  assert.deepEqual(linksOf(text), ['docs/a.md', 'b.md']);
});

test('a link to a missing file is reported, relative to the file that holds it', () => {
  const files = [{ path: 'docs/a.md', text: '[ok](b.md) [up](../README.md) [lost](gone.md) [root](/ROADMAP.md)' }];
  const present = new Set(['docs/b.md', 'README.md', 'ROADMAP.md']);
  assert.deepEqual(checkLinks(files, (path) => present.has(path)), ['docs/a.md: the link "gone.md" points at nothing']);
});

test('Makefile targets are found, variables and .PHONY are not', () => {
  const makefile = ['.PHONY: a b', 'CC := x', 'a: b ## doc', '\techo', 'b c: ', '\techo'].join('\n');
  assert.deepEqual([...makeTargets(makefile)].sort(), ['a', 'b', 'c']);
});

test('named make targets are checked, plain words are not', () => {
  assert.deepEqual([...namedTargets('Run `make check` or `make e2e` then `make`, and we make things.')].sort(), ['check', 'e2e']);
  const problems = checkMakeTargets([{ path: 'AGENTS.md', text: '`make check` `make nope`' }], 'check:\n');
  assert.deepEqual(problems, ['AGENTS.md: "make nope" is not a target of the Makefile']);
});
