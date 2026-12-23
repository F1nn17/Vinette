// Test report for the job summary and the guard against "nothing ran" (VIN-280, A05).
//
//   node scripts/test-report.mjs --trx backend/TestResults --junit frontend/test-results/junit.xml --playwright frontend/test-results/report.json [--label integration] [--summary file.md]
//
// Reads TRX files (backend, one per test project), a JUnit file (vitest) and the JSON report of Playwright, prints executed / passed / failed /
// skipped / retried per suite and fails when
//   - a test failed,
//   - a suite executed no test at all (a renamed trait, a broken filter, a crashed host that wrote an empty file),
//   - a suite executed fewer tests than 90% of the floor in scripts/test-baseline.json (tests that silently stopped running; the floor goes up
//     with `--update`, lowering it is a visible change in review).
// The pure functions are tested in test-report.test.mjs.
import { appendFileSync, existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const baselineFile = join(root, 'scripts', 'test-baseline.json');

/** Share of the floor below which a suite counts as "tests went missing". */
export const FLOOR_SHARE = 0.9;

const int = (value) => Number.parseInt(value ?? '0', 10) || 0;
const attr = (tag, name) => new RegExp(`\\b${name}="([^"]*)"`).exec(tag)?.[1];

/** `<Counters total executed passed failed ... notExecuted>` of a TRX file. `skipped` are the tests that were found but not run. */
export function parseTrx(name, xml) {
  const counters = /<Counters\b[^>]*>/.exec(xml)?.[0];
  if (!counters) return { name, executed: 0, passed: 0, failed: 0, skipped: 0, retried: 0, broken: 'no counters in the file' };
  const failed = int(attr(counters, 'failed')) + int(attr(counters, 'error')) + int(attr(counters, 'timeout')) + int(attr(counters, 'aborted'));
  return {
    name,
    executed: int(attr(counters, 'executed')),
    passed: int(attr(counters, 'passed')),
    failed,
    skipped: int(attr(counters, 'notExecuted')),
    retried: 0,
  };
}

/** The totals of a JUnit file: `<testsuites tests failures errors skipped>` (the first tag that carries them). */
export function parseJunit(name, xml) {
  const tag = /<testsuites\b[^>]*>/.exec(xml)?.[0] ?? /<testsuite\b[^>]*>/.exec(xml)?.[0];
  if (!tag) return { name, executed: 0, passed: 0, failed: 0, skipped: 0, retried: 0, broken: 'no totals in the file' };
  const tests = int(attr(tag, 'tests'));
  const failed = int(attr(tag, 'failures')) + int(attr(tag, 'errors'));
  const skipped = int(attr(tag, 'skipped'));
  return { name, executed: tests - skipped, passed: tests - skipped - failed, failed, skipped, retried: 0 };
}

/** The full titles of the scenarios of a Playwright report that passed only after a retry ("flaky"). */
export function flakyTitles(json) {
  const found = [];
  const walk = (suite, path) => {
    const here = suite.title ? [...path, suite.title] : path;
    for (const spec of suite.specs ?? []) {
      if (spec.tests?.some((t) => t.status === 'flaky')) found.push([...here, spec.title].join(' › '));
    }
    for (const child of suite.suites ?? []) walk(child, here);
  };
  for (const suite of JSON.parse(json).suites ?? []) walk(suite, []);
  return found;
}

/** The section of the job summary about flaky scenarios, empty when there are none. */
export function flakyMarkdown(titles) {
  if (titles.length === 0) return '';
  const lines = ['### Flaky scenarios (passed on a retry)', '', ...titles.map((t) => `- ${t}`), '', 'Fix each one, or quarantine it with an owner and an expiry date (docs/testing.md).'];
  return lines.join('\n') + '\n';
}

/** `stats` of the JSON report of Playwright: expected = passed, unexpected = failed, flaky = passed after a retry. */
export function parsePlaywright(name, json) {
  const stats = JSON.parse(json).stats;
  if (!stats) return { name, executed: 0, passed: 0, failed: 0, skipped: 0, retried: 0, broken: 'no stats in the file' };
  const flaky = stats.flaky ?? 0;
  return {
    name,
    executed: (stats.expected ?? 0) + (stats.unexpected ?? 0) + flaky,
    passed: (stats.expected ?? 0) + flaky,
    failed: stats.unexpected ?? 0,
    skipped: stats.skipped ?? 0,
    retried: flaky,
  };
}

/** Problems of a set of suites against the floors. */
export function check(suites, floors) {
  const problems = [];
  for (const s of suites) {
    if (s.broken) problems.push(`${s.name}: ${s.broken}`);
    if (s.failed > 0) problems.push(`${s.name}: ${s.failed} test(s) failed`);
    if (s.executed === 0) problems.push(`${s.name}: no test was executed`);
    const floor = floors[s.name];
    if (floor !== undefined && s.executed < Math.floor(floor * FLOOR_SHARE)) {
      problems.push(`${s.name}: ${s.executed} tests executed, the floor is ${floor} (at least ${Math.floor(floor * FLOOR_SHARE)} are expected)`);
    }
  }
  for (const name of Object.keys(floors)) {
    if (!suites.some((s) => s.name === name) && floors[name] > 0) problems.push(`${name}: expected in the report, not found`);
  }
  return problems;
}

export function toMarkdown(suites) {
  const lines = ['### Tests', '', '| Suite | Executed | Passed | Failed | Skipped | Retried |', '| --- | --- | --- | --- | --- | --- |'];
  for (const s of suites) lines.push(`| ${s.name} | ${s.executed} | ${s.passed} | ${s.failed} | ${s.skipped} | ${s.retried} |`);
  return lines.join('\n') + '\n';
}

function main() {
  const args = process.argv.slice(2);
  const values = (name) => args.flatMap((a, i) => (a === name ? [args[i + 1]] : []));
  const suites = [];
  // The same test projects run twice (without and with the integration tests): the label keeps their floors apart.
  const label = values('--label')[0] ? ` (${values('--label')[0]})` : '';
  for (const dir of values('--trx')) {
    for (const file of existsSync(dir) ? readdirSync(dir).filter((f) => f.endsWith('.trx')) : []) {
      suites.push(parseTrx(basename(file, '.trx').replace(/_net\d+.*$/, '') + label, readFileSync(join(dir, file), 'utf8')));
    }
  }
  for (const file of values('--junit')) if (existsSync(file)) suites.push(parseJunit('frontend (vitest)', readFileSync(file, 'utf8')));
  for (const file of values('--playwright')) if (existsSync(file)) suites.push(parsePlaywright(`e2e (playwright)${label}`, readFileSync(file, 'utf8')));

  const baseline = existsSync(baselineFile) ? JSON.parse(readFileSync(baselineFile, 'utf8')) : {};
  // Only the suites this call is about: a call that read no backend report does not ask for the backend floors.
  const asked = new Set(suites.map((s) => s.name));
  const floors = Object.fromEntries(Object.entries(baseline).filter(([name]) => asked.has(name) || args.includes('--all')));
  const flaky = values('--playwright').filter((file) => existsSync(file)).flatMap((file) => flakyTitles(readFileSync(file, 'utf8')));
  const markdown = [toMarkdown(suites), flakyMarkdown(flaky)].filter(Boolean).join('\n');
  console.log(markdown);
  // A warning on the run page, so that a scenario that only passed on a retry is seen without opening the summary.
  if (process.env.GITHUB_ACTIONS) for (const title of flaky) console.log(`::warning title=Flaky e2e scenario::${title.replaceAll('%', '%25').replaceAll('\n', ' ')}`);
  const summary = values('--summary')[0] ?? process.env.GITHUB_STEP_SUMMARY;
  if (summary) appendFileSync(summary, markdown + '\n');
  if (args.includes('--update')) {
    for (const s of suites) if (!s.broken && s.executed > (baseline[s.name] ?? 0)) baseline[s.name] = s.executed;
    writeFileSync(baselineFile, JSON.stringify(baseline, null, 2) + '\n');
    console.log('Floors written to scripts/test-baseline.json');
  }
  const problems = suites.length === 0 ? ['no test report found'] : check(suites, floors);
  for (const p of problems) console.error(`tests: ${p}`);
  if (problems.length > 0) process.exit(1);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
