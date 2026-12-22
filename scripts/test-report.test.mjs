import assert from 'node:assert/strict';
import { test } from 'node:test';
import { check, parseJunit, parsePlaywright, parseTrx, toMarkdown , flakyMarkdown, flakyTitles } from './test-report.mjs';

const trx = (executed, passed, failed, notExecuted) =>
  `<TestRun><ResultSummary><Counters total="${executed + notExecuted}" executed="${executed}" passed="${passed}" failed="${failed}" error="0" timeout="0" aborted="0" notExecuted="${notExecuted}" /></ResultSummary></TestRun>`;

test('reads the counters of a TRX file', () => {
  assert.deepEqual(parseTrx('Core', trx(10, 9, 1, 2)), { name: 'Core', executed: 10, passed: 9, failed: 1, skipped: 2, retried: 0 });
  assert.ok(parseTrx('Core', '<TestRun/>').broken);
});

test('reads the totals of a JUnit file', () => {
  const s = parseJunit('fe', '<testsuites tests="20" failures="1" errors="0" skipped="3"><testsuite/></testsuites>');
  assert.deepEqual(s, { name: 'fe', executed: 17, passed: 16, failed: 1, skipped: 3, retried: 0 });
});

test('reads the stats of Playwright and counts the retried', () => {
  const s = parsePlaywright('e2e', JSON.stringify({ stats: { expected: 50, unexpected: 0, flaky: 2, skipped: 1 } }));
  assert.deepEqual(s, { name: 'e2e', executed: 52, passed: 52, failed: 0, skipped: 1, retried: 2 });
});

test('a failure, an empty suite and missing tests are problems', () => {
  const suites = [parseTrx('A', trx(100, 99, 1, 0)), parseTrx('B', trx(0, 0, 0, 5)), parseTrx('C', trx(50, 50, 0, 0))];
  const problems = check(suites, { A: 100, C: 100, D: 10 });
  assert.deepEqual(problems, [
    'A: 1 test(s) failed',
    'B: no test was executed',
    'C: 50 tests executed, the floor is 100 (at least 90 are expected)',
    'D: expected in the report, not found',
  ]);
});

test('a suite within the share of its floor is fine', () => {
  assert.deepEqual(check([parseTrx('A', trx(95, 95, 0, 0))], { A: 100 }), []);
});

test('renders a table with retries', () => {
  assert.match(toMarkdown([parsePlaywright('e2e', JSON.stringify({ stats: { expected: 1, unexpected: 0, flaky: 1, skipped: 0 } }))]), /\| e2e \| 2 \| 2 \| 0 \| 0 \| 1 \|/);
});

test('names the scenarios that passed only on a retry, with their file and group', () => {
  const report = JSON.stringify({
    suites: [
      {
        title: 'auth.spec.ts',
        suites: [
          {
            title: 'signing in',
            specs: [
              { title: 'with a wrong password', tests: [{ status: 'flaky' }] },
              { title: 'with a right one', tests: [{ status: 'expected' }] },
            ],
          },
        ],
      },
    ],
  });
  const titles = flakyTitles(report);
  assert.deepEqual(titles, ['auth.spec.ts › signing in › with a wrong password']);
  assert.match(flakyMarkdown(titles), /Flaky scenarios[\s\S]*with a wrong password/);
});

test('says nothing when no scenario was flaky', () => {
  assert.equal(flakyMarkdown(flakyTitles('{"suites":[]}')), '');
});
