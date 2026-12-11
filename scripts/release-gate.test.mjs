import assert from 'node:assert/strict';
import { test } from 'node:test';
import { judge, lookOnce, waitForGate } from './release-gate.mjs';

const run = (status, conclusion, extra = {}) => ({ status, conclusion, head_branch: 'main', created_at: '2026-12-11T10:00:00Z', ...extra });

test('a completed successful run of main passes', () => {
  assert.equal(judge([run('completed', 'success')]).state, 'pass');
});

test('no run yet waits, because the API may not know the run of a fresh commit', () => {
  assert.equal(judge([]).state, 'wait');
  assert.equal(judge(undefined).state, 'wait');
});

test('a run that is queued or running waits', () => {
  assert.equal(judge([run('in_progress', null)]).state, 'wait');
  assert.equal(judge([run('queued', null)]).state, 'wait');
});

test('failure, cancelled, skipped, timed out and anything but success fail', () => {
  for (const conclusion of ['failure', 'cancelled', 'skipped', 'timed_out', 'neutral', 'action_required', null]) {
    assert.equal(judge([run('completed', conclusion)]).state, 'fail', String(conclusion));
  }
});

test('a run of a pull request or of another branch does not count', () => {
  assert.equal(judge([run('completed', 'success', { head_branch: 'feature' })]).state, 'wait');
});

test('the newest run decides: a failed run that was run again and passed is not held against the commit', () => {
  const runs = [run('completed', 'failure', { created_at: '2026-12-11T10:00:00Z' }), run('completed', 'success', { created_at: '2026-12-11T10:30:00Z' })];
  assert.equal(judge(runs).state, 'pass');
  assert.equal(judge([...runs].reverse()).state, 'pass');
  const worse = [run('completed', 'success', { created_at: '2026-12-11T10:00:00Z' }), run('completed', 'failure', { created_at: '2026-12-11T10:30:00Z' })];
  assert.equal(judge(worse).state, 'fail');
});

test('every required workflow must pass, and one failure outweighs a wait', async () => {
  const answers = { 'ci.yml': [run('completed', 'success')], 'codeql.yml': [run('in_progress', null)] };
  const fetchRuns = async (_repo, workflow) => answers[workflow];
  assert.equal((await lookOnce({ repository: 'o/r', sha: 'abc', fetchRuns })).state, 'wait');
  answers['codeql.yml'] = [run('completed', 'failure')];
  assert.equal((await lookOnce({ repository: 'o/r', sha: 'abc', fetchRuns })).state, 'fail');
  answers['codeql.yml'] = [run('completed', 'success')];
  assert.equal((await lookOnce({ repository: 'o/r', sha: 'abc', fetchRuns })).state, 'pass');
});

test('the gate waits while the run goes on and passes when it succeeds', async () => {
  let looks = 0;
  const fetchRuns = async () => (++looks < 4 ? [run('in_progress', null)] : [run('completed', 'success')]);
  let clock = 0;
  const outcome = await waitForGate({ repository: 'o/r', sha: 'abc', fetchRuns, sleep: async (ms) => { clock += ms; }, now: () => clock, timeoutMs: 600_000, pollMs: 30_000 });
  assert.equal(outcome.state, 'pass');
  assert.ok(looks >= 4);
});

test('the gate gives up when the time is up and a run never appears', async () => {
  let clock = 0;
  const outcome = await waitForGate({ repository: 'o/r', sha: 'abc', fetchRuns: async () => [], sleep: async (ms) => { clock += ms; }, now: () => clock, timeoutMs: 120_000, pollMs: 30_000 });
  assert.equal(outcome.state, 'fail');
  assert.ok(outcome.result.every((r) => /gave up/.test(r.reason)));
});

test('the gate stops at once on a failure', async () => {
  let looks = 0;
  const outcome = await waitForGate({ repository: 'o/r', sha: 'abc', fetchRuns: async () => { looks++; return [run('completed', 'failure')]; }, sleep: async () => {}, now: () => 0, timeoutMs: 600_000, pollMs: 30_000 });
  assert.equal(outcome.state, 'fail');
  assert.equal(looks, REQUIRED_COUNT);
});

const REQUIRED_COUNT = 2; // ci.yml and codeql.yml, looked at once
