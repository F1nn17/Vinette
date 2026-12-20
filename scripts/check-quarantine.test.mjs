import assert from 'node:assert/strict';
import { test } from 'node:test';
import { validate } from './check-quarantine.mjs';

const today = new Date('2026-12-20T10:00:00Z');
const good = { test: 'calendar.spec.ts › moves', owner: 'someone', reason: 'timing', task: 'VIN-300', expires: '2027-01-10' };

test('an empty quarantine and a complete entry are fine', () => {
  assert.deepEqual(validate([], today), []);
  assert.deepEqual(validate([good], today), []);
  assert.deepEqual(validate([{ ...good, expires: '2026-12-20' }], today), []);
});

test('missing fields, a bad task and a bad date are problems', () => {
  const problems = validate([{ test: 'a', expires: 'tomorrow', task: 'issue 4' }], today);
  assert.equal(problems.filter((p) => p.includes('is missing')).length, 2);
  assert.ok(problems.some((p) => p.includes('"task" has to be a task id')));
  assert.ok(problems.some((p) => p.includes('"expires" has to be a date')));
});

test('an expired entry and one that is too long fail', () => {
  assert.match(validate([{ ...good, expires: '2026-12-19' }], today)[0], /expired on 2026-12-19/);
  assert.match(validate([{ ...good, expires: '2027-02-01' }], today)[0], /later than 30 days/);
});

test('the list has to be a list', () => {
  assert.deepEqual(validate({}, today), ['"entries" has to be a list']);
});
