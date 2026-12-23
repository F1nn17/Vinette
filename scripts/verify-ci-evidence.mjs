// Checks an archive of CI evidence (VIN-340, docs/releasing.md, "Доказательства CI") the way someone outside the project would: the signature, the commit,
// the files, the results of the mandatory jobs and the thresholds, recomputed from the reports.
//
//   node scripts/verify-ci-evidence.mjs ci-evidence-X.Y.Z.zip --tag vX.Y.Z      (the signature is ci-evidence-X.Y.Z.zip.sigstore.json next to it)
//   node scripts/verify-ci-evidence.mjs ARCHIVE|DIR --sha SHA [--bundle FILE] [--no-signature] [--status docs/ci-status.md]
//
// Needs cosign (unless --no-signature) and `unzip` or a `tar` that reads zip files. Exit code: 0 everything checked holds, 1 something does not.
// What could not be checked is listed as such and does not fail the run; it is not proven either.
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { listFiles, sha256 } from './collect-ci-evidence.mjs';
import { compare, mergeCoverage, parseCobertura, projectCoverage } from './coverage-ratchet.mjs';
import { parseJunit, parsePlaywright, parseTrx } from './test-report.mjs';

/** The jobs that a commit cannot do without: those the job "CI result" of ci.yml waits for, and itself (a test compares the list with ci.yml). */
export const REQUIRED_JOBS = [
  'CI result',
  'Dependency audit',
  'make check',
  'Coverage and test reports',
  'Coverage with the integration tests',
  'Integration tests (Dovecot in Docker)',
  'End-to-end tests (Playwright)',
  'Helm chart (lint and install in kind)',
  'Secrets in the history (gitleaks)',
  'Docker image build',
  'Backup and restore',
];

/** The score Stryker prints: killed and timed out out of everything a test could have noticed. Null when the report has no such mutant. */
export function mutationScore(report) {
  let detected = 0;
  let undetected = 0;
  for (const file of Object.values(report.files ?? {})) {
    for (const { status } of file.mutants ?? []) {
      if (status === 'Killed' || status === 'Timeout') detected += 1;
      else if (status === 'Survived' || status === 'NoCoverage') undetected += 1;
    }
  }
  return detected + undetected === 0 ? null : (detected / (detected + undetected)) * 100;
}

/** Results of the runs: what the manifest says, held against the commit it claims to be about. */
export function judgeRuns(manifest, sha) {
  const failures = [];
  const notChecked = [];
  if (manifest.sha !== sha) failures.push(`the evidence is about ${manifest.sha}, not ${sha}`);
  for (const workflow of ['ci.yml', 'codeql.yml']) {
    const entry = manifest.workflows.find((w) => w.workflow === workflow);
    if (!entry?.run) {
      failures.push(`${workflow}: no run of this commit`);
      continue;
    }
    if (entry.run.headSha !== manifest.sha) failures.push(`${workflow}: the run is of another commit (${entry.run.headSha})`);
    if (entry.run.conclusion !== 'success') failures.push(`${workflow}: the run finished as ${entry.run.conclusion ?? entry.run.status}`);
    const names = workflow === 'ci.yml' ? REQUIRED_JOBS : entry.jobs.map((j) => j.name);
    if (names.length === 0) failures.push(`${workflow}: the run has no jobs`);
    for (const name of names) {
      const job = entry.jobs.find((j) => j.name === name);
      if (job?.conclusion !== 'success') failures.push(`${workflow}: the job "${name}" ${job ? `is ${job.conclusion}` : 'did not run'}`);
    }
  }
  for (const entry of manifest.workflows.filter((w) => !w.required)) {
    if (!entry.run) notChecked.push(`${entry.workflow}: no run on main`);
    else if (entry.run.conclusion !== 'success') notChecked.push(`${entry.workflow}: the latest run on main finished as ${entry.run.conclusion} (${entry.run.url})`);
    else if (entry.run.headSha !== manifest.sha) notChecked.push(`${entry.workflow}: the latest run on main is of an earlier commit, ${entry.run.headSha.slice(0, 7)}`);
  }
  for (const entry of manifest.workflows) {
    for (const artifact of entry.artifacts.filter((a) => !a.included)) notChecked.push(`${entry.workflow}: the report ${artifact.name} is not in the archive`);
  }
  return { failures, notChecked };
}

/** The files are those the manifest lists, unchanged, and no others. */
export function judgeFiles(dir, manifest) {
  const failures = [];
  const listed = new Map(manifest.files.map((f) => [f.path, f.sha256]));
  const present = listFiles(dir).filter((path) => path !== 'ci-evidence.json');
  for (const path of present) {
    if (!listed.has(path)) failures.push(`${path} is in the archive but not in the manifest`);
    else if (sha256(readFileSync(join(dir, path))) !== listed.get(path)) failures.push(`${path} does not match its checksum in the manifest`);
  }
  for (const path of listed.keys()) if (!present.includes(path)) failures.push(`${path} is in the manifest but not in the archive`);
  return failures;
}

/** The thresholds, recomputed from the reports in the archive against the floors of the commit. */
export function judgeThresholds(dir) {
  const failures = [];
  const notChecked = [];
  const checked = [];
  const paths = listFiles(dir);
  const read = (path) => readFileSync(join(dir, path), 'utf8');
  const under = (prefix, pattern) => paths.filter((p) => p.startsWith(prefix) && pattern.test(basename(p)));
  const floors = (name) => (existsSync(join(dir, 'thresholds', name)) ? JSON.parse(read(`thresholds/${name}`)) : null);

  const coverageFloors = floors('coverage-baseline.json');
  const unit = under('files/ci/coverage-and-reports/', /^coverage.*\.xml$/);
  const integration = under('files/ci/coverage-integration/', /^coverage.*\.xml$/);
  const coverage = (title, reports, section) => {
    if (!coverageFloors || reports.length === 0) return notChecked.push(`${title}: no reports`);
    const result = compare(projectCoverage(mergeCoverage(reports.map((p) => parseCobertura(read(p))))), coverageFloors[section] ?? {});
    failures.push(...result.failures.map((f) => `${title}: ${f}`));
    return checked.push(`${title}: ${result.rows.map((r) => `${r.name} ${r.value}% (floor ${r.floor}%)`).join(', ')}`);
  };
  coverage('coverage, unit tests', unit, 'backend');
  coverage('coverage, with integration tests', integration.length > 0 ? [...unit, ...integration] : [], 'backendWithIntegration');

  const [summary] = under('files/ci/coverage-and-reports/', /^coverage-summary\.json$/);
  if (!coverageFloors || !summary) notChecked.push('coverage, frontend: no report');
  else {
    const total = JSON.parse(read(summary)).total;
    const current = { lines: total.lines.pct, statements: total.statements.pct, branches: total.branches.pct, functions: total.functions.pct };
    const result = compare(current, coverageFloors.frontend ?? {});
    failures.push(...result.failures.map((f) => `coverage, frontend: ${f}`));
    checked.push(`coverage, frontend: lines ${total.lines.pct}%`);
  }

  const tests = [
    ...under('files/ci/', /\.trx$/).map((p) => parseTrx(p, read(p))),
    ...under('files/ci/', /^junit\.xml$/).map((p) => parseJunit(p, read(p))),
    ...under('files/ci/e2e-report-json/', /^report\.json$/).map((p) => parsePlaywright(p, read(p))),
  ];
  if (tests.length === 0) notChecked.push('test reports: none in the archive');
  else {
    for (const t of tests) if (t.broken || t.failed > 0 || t.executed === 0) failures.push(`${t.name}: ${t.broken ?? `${t.failed} failed of ${t.executed} executed`}`);
    checked.push(`test reports: ${tests.length} files, ${tests.reduce((n, t) => n + t.executed, 0)} tests executed`);
  }

  const threshold = floors('stryker-config.json')?.['stryker-config']?.thresholds?.break;
  const [mutation] = under('files/mutation/', /^mutation-report\.json$/);
  const score = mutation ? mutationScore(JSON.parse(read(mutation))) : null;
  if (threshold === undefined || score === null) notChecked.push('mutation score: no report');
  else if (score < threshold) failures.push(`mutation score ${score.toFixed(2)}% is below ${threshold}%`);
  else checked.push(`mutation score ${score.toFixed(2)}% (threshold ${threshold}%, of the run listed for mutation.yml)`);

  return { failures, notChecked, checked };
}

export function judge(dir, sha) {
  const manifest = JSON.parse(readFileSync(join(dir, 'ci-evidence.json'), 'utf8'));
  const files = judgeFiles(dir, manifest);
  const runs = judgeRuns(manifest, sha);
  const thresholds = judgeThresholds(dir);
  return {
    manifest,
    checked: thresholds.checked,
    failures: [...files, ...runs.failures, ...thresholds.failures],
    notChecked: [...runs.notChecked, ...thresholds.notChecked],
  };
}

/** docs/ci-status.md: the latest evidence collected for main. */
export function renderStatus({ manifest, failures, notChecked }) {
  const rows = manifest.workflows.map((w) => `| ${w.workflow} | ${w.run ? (w.run.conclusion ?? w.run.status) : 'нет запуска'} | ${w.run ? `[${w.run.headSha.slice(0, 7)}](${w.run.url})` : '—'} |`);
  return [
    '# Состояние CI ветки main',
    '',
    'Файл пишет рабочий процесс [ci-evidence.yml](../.github/workflows/ci-evidence.yml) раз в неделю; руками не править. Как проверить архив с отчётами — [releasing.md](releasing.md#доказательства-ci).',
    '',
    `- Дата сбора (UTC): ${manifest.collectedAt.slice(0, 10)}`,
    `- Коммит: \`${manifest.sha}\``,
    `- Итог обязательных проверок и порогов: ${failures.length === 0 ? 'выполнены' : 'НЕ выполнены'}`,
    '',
    '| Рабочий процесс | Результат | Запуск |',
    '| --- | --- | --- |',
    ...rows,
    '',
    ...(failures.length > 0 ? ['## Что не выполнено', '', ...failures.map((f) => `- ${f}`), ''] : []),
    ...(notChecked.length > 0 ? ['## Не проверено', '', ...notChecked.map((n) => `- ${n}`), ''] : []),
  ].join('\n');
}

/** Who may have signed: the release workflow (for a tag, that very tag) or the weekly collection on main. */
export function signerIdentity(repository, tag) {
  const base = `^https://github\\.com/${repository.replaceAll('.', '\\.')}/\\.github/workflows/`;
  if (tag) return `${base}release\\.yml@refs/tags/${tag.replaceAll('.', '\\.')}$`;
  return `${base}(release\\.yml@refs/tags/v.*|ci-evidence\\.yml@refs/heads/main)$`;
}

function extract(archive, into) {
  try {
    execFileSync('unzip', ['-q', archive, '-d', into]);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    execFileSync('tar', ['-xf', archive, '-C', into]);
  }
}

function main() {
  const args = process.argv.slice(2);
  const option = (name) => (args.includes(name) ? args[args.indexOf(name) + 1] : undefined);
  const [input] = args;
  const tag = option('--tag');
  const sha = option('--sha') ?? (tag ? execFileSync('git', ['rev-parse', `${tag}^{commit}`], { encoding: 'utf8' }).trim() : undefined);
  if (!input || input.startsWith('--') || !sha) {
    console.error('Usage: node scripts/verify-ci-evidence.mjs ARCHIVE|DIR (--tag vX.Y.Z | --sha SHA) [--bundle FILE] [--no-signature] [--status FILE]');
    process.exit(2);
  }

  let dir = resolve(input);
  let scratch;
  if (statSync(dir).isDirectory()) {
    console.log('Signature: not checked (a directory was given).');
  } else {
    // Before anything is unpacked: an archive that is not ours is not read.
    if (args.includes('--no-signature')) console.log('Signature: NOT CHECKED (--no-signature).');
    else {
      const repository = option('--repository') ?? 'F1nn17/Vinette';
      try {
        execFileSync('cosign', ['verify-blob', dir, '--bundle', option('--bundle') ?? `${dir}.sigstore.json`, '--certificate-oidc-issuer', 'https://token.actions.githubusercontent.com', '--certificate-identity-regexp', signerIdentity(repository, tag)], { stdio: ['ignore', 'ignore', 'inherit'] });
      } catch (error) {
        // A missing tool is said in one line, not with a stack; either way the archive is not read.
        console.error(error.code === 'ENOENT' ? 'cosign was not found: install it, or run with --no-signature (the signature is then NOT checked).' : 'The signature does not verify: the archive is not read.');
        process.exit(1);
      }
      console.log('Signature: ok.');
    }
    scratch = mkdtempSync(join(tmpdir(), 'evidence-'));
    extract(dir, scratch);
    dir = scratch;
  }

  const result = judge(dir, sha);
  if (scratch) rmSync(scratch, { recursive: true, force: true });
  for (const line of result.checked) console.log(`ok: ${line}`);
  for (const line of result.notChecked) console.log(`not checked: ${line}`);
  const status = option('--status');
  if (status) writeFileSync(status, renderStatus(result));
  for (const line of result.failures) console.error(`FAIL: ${line}`);
  if (result.failures.length > 0) process.exit(1);
  console.log(`The mandatory jobs of ${sha} succeeded and the thresholds that could be checked hold.`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
