import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { listFiles, pickRun, sha256 } from './collect-ci-evidence.mjs';
import { judge, mutationScore, renderStatus, REQUIRED_JOBS, signerIdentity } from './verify-ci-evidence.mjs';

const SHA = 'a'.repeat(40);
const made = [];
after(() => made.forEach((dir) => rmSync(dir, { recursive: true, force: true })));

const run = (extra = {}) => ({ url: 'https://example.org/run', headSha: SHA, status: 'completed', conclusion: 'success', ...extra });
const goodRuns = () => [
  { workflow: 'ci.yml', required: true, run: run(), jobs: REQUIRED_JOBS.map((name) => ({ name, conclusion: 'success' })), artifacts: [] },
  { workflow: 'codeql.yml', required: true, run: run(), jobs: [{ name: 'Analyze', conclusion: 'success' }], artifacts: [] },
  { workflow: 'mutation.yml', required: false, run: run(), jobs: [], artifacts: [{ name: 'stryker-report', included: true }] },
];

const report = (killed, survived) => JSON.stringify({ files: { 'a.cs': { mutants: [...Array(killed).fill({ status: 'Killed' }), ...Array(survived).fill({ status: 'Survived' })] } } });

function archive({ workflows = goodRuns(), files = {}, tamper } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'evidence-test-'));
  made.push(dir);
  const all = {
    'thresholds/stryker-config.json': JSON.stringify({ 'stryker-config': { thresholds: { break: 80 } } }),
    'files/mutation/stryker-report/x/reports/mutation-report.json': report(9, 1),
    ...files,
  };
  for (const [path, content] of Object.entries(all)) {
    mkdirSync(dirname(join(dir, path)), { recursive: true });
    writeFileSync(join(dir, path), content);
  }
  const manifest = { schema: 1, sha: SHA, collectedAt: '2026-12-22T00:00:00Z', workflows, files: listFiles(dir).map((path) => ({ path, sha256: sha256(readFileSync(join(dir, path))) })) };
  writeFileSync(join(dir, 'ci-evidence.json'), JSON.stringify(manifest));
  tamper?.(dir);
  return dir;
}

test('a good archive passes, and what is not in it is listed as not checked', () => {
  const result = judge(archive(), SHA);
  assert.deepEqual(result.failures, []);
  assert.ok(result.notChecked.some((n) => n.startsWith('coverage, unit tests')));
  assert.ok(result.checked.some((c) => c.startsWith('mutation score 90.00%')));
});

test('another commit, a skipped job, a changed file and a low score fail', () => {
  assert.ok(judge(archive(), 'b'.repeat(40)).failures.length > 0);
  const skipped = goodRuns();
  skipped[0].jobs.find((j) => j.name === 'make check').conclusion = 'skipped';
  assert.match(judge(archive({ workflows: skipped }), SHA).failures.join('\n'), /"make check" is skipped/);
  const changed = archive({ tamper: (dir) => writeFileSync(join(dir, 'thresholds/stryker-config.json'), '{}') });
  assert.match(judge(changed, SHA).failures.join('\n'), /does not match its checksum/);
  const added = archive({ tamper: (dir) => writeFileSync(join(dir, 'extra.txt'), 'x') });
  assert.match(judge(added, SHA).failures.join('\n'), /not in the manifest/);
  const low = archive({ files: { 'files/mutation/stryker-report/x/reports/mutation-report.json': report(7, 3) } });
  assert.match(judge(low, SHA).failures.join('\n'), /below 80%/);
});

test('a missing run of CodeQL fails, a failed weekly run is only reported', () => {
  const noCodeql = goodRuns().filter((w) => w.workflow !== 'codeql.yml');
  assert.match(judge(archive({ workflows: noCodeql }), SHA).failures.join('\n'), /codeql\.yml: no run/);
  const weekly = goodRuns();
  weekly[2].run = run({ conclusion: 'failure' });
  const result = judge(archive({ workflows: weekly }), SHA);
  assert.deepEqual(result.failures, []);
  assert.match(result.notChecked.join('\n'), /mutation\.yml: the latest run on main finished as failure/);
});

test('coverage below the floor and a failed test fail', () => {
  const dir = archive({
    files: {
      'thresholds/coverage-baseline.json': JSON.stringify({ backend: { 'Vinette.Core': 90 }, backendWithIntegration: {}, frontend: {} }),
      'files/ci/coverage-and-reports/coverage.xml': '<package name="Vinette.Core"><class filename="src/Vinette.Core/A.cs"><line number="1" hits="0"/></class></package>',
      'files/ci/coverage-and-reports/a.trx': '<Counters total="2" executed="2" passed="1" failed="1" />',
    },
  });
  const failures = judge(dir, SHA).failures.join('\n');
  assert.match(failures, /below the floor 90%/);
  assert.match(failures, /1 failed of 2/);
});

test('the mandatory jobs are the ones the gate of ci.yml waits for', () => {
  const ci = readFileSync(fileURLToPath(new URL('../.github/workflows/ci.yml', import.meta.url)), 'utf8').replaceAll('\r\n', '\n');
  const ids = /needs: \[(dependencies[^\]]*)\]/.exec(ci)[1].split(',').map((s) => s.trim());
  const names = ids.map((id) => new RegExp(`^  ${id}:\\n(?:    #.*\\n)*    name: (.+)$`, 'm').exec(ci)[1]);
  assert.deepEqual([...REQUIRED_JOBS].sort(), ['CI result', ...names].sort());
});

test('only a push of this commit counts for a required workflow, the latest run on main for the others', () => {
  const runs = [
    { head_branch: 'main', head_sha: SHA, event: 'push', status: 'completed', created_at: '1' },
    { head_branch: 'main', head_sha: 'b', event: 'schedule', status: 'completed', created_at: '3' },
    { head_branch: 'main', head_sha: 'c', event: 'pull_request', status: 'completed', created_at: '4' },
  ];
  assert.equal(pickRun(runs, { required: true, sha: SHA }).created_at, '1');
  assert.equal(pickRun(runs, { required: false, sha: SHA }).created_at, '3');
  assert.equal(pickRun([], { required: false, sha: SHA }), null);
});

test('the signer is the release of that tag, and nothing else', () => {
  const identity = new RegExp(signerIdentity('F1nn17/Vinette', 'v1.2.3'));
  assert.ok(identity.test('https://github.com/F1nn17/Vinette/.github/workflows/release.yml@refs/tags/v1.2.3'));
  assert.ok(!identity.test('https://github.com/F1nn17/Vinette/.github/workflows/release.yml@refs/tags/v1.2.30'));
  assert.ok(!identity.test('https://github.com/evil/Vinette/.github/workflows/release.yml@refs/tags/v1.2.3'));
});

test('a mutation report without mutants has no score, and the status page says what failed', () => {
  assert.equal(mutationScore({ files: {} }), null);
  const text = renderStatus(judge(archive(), 'b'.repeat(40)));
  assert.match(text, /НЕ выполнены/);
  assert.match(text, /## Что не выполнено/);
});
