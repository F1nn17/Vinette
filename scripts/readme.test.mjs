import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

// The README is the first thing a visitor reads: it must not say that there is no mail functionality (VIN-162).
test('the README does not claim that the project is only a skeleton', () => {
  const readme = readFileSync(new URL('../README.md', import.meta.url), 'utf8');
  assert.doesNotMatch(readme, /каркас проекта/i);
  assert.doesNotMatch(readme, /почтовой функциональности пока нет/i);
  assert.match(readme, /## Что умеет/);
});
