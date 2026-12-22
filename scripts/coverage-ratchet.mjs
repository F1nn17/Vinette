// Coverage ratchet (VIN-280): line coverage of every backend project and of the frontend may not fall below the numbers in
// scripts/coverage-baseline.json. The numbers only go up: when a change raises coverage, `--update` writes the new floor.
//
//   node scripts/coverage-ratchet.mjs [--section backendWithIntegration] [--backend backend/TestResults] [--frontend frontend/coverage] [--update] [--summary file.md]
//
// Backend input: Cobertura files from `dotnet test ... --coverlet --coverlet-output-format cobertura` (every test project writes its own; lines are
// merged, a line counts as covered when any run hit it). Frontend input: `coverage-summary.json` from vitest (json-summary reporter).
// The pure functions are tested in coverage-ratchet.test.mjs.
import { existsSync, readdirSync, readFileSync, writeFileSync, appendFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const baselineFile = join(root, 'scripts', 'coverage-baseline.json');

/** How far below the floor a run may land before it fails: noise from timing-dependent lines, not a license to lose tests. */
export const TOLERANCE = 0.3;

/**
 * The path of a file inside its project. Reports of different test projects name the same file differently (`src/Vinette.Core/Mail/Mbox.cs` against the
 * repository's `backend/`, `Mail/Mbox.cs` against the project itself): without one spelling the file is counted twice and half of it looks untested.
 */
function projectPath(pkg, filename, sources) {
  let path = filename.replaceAll('\\', '/');
  const marker = `src/${pkg}/`;
  if (!path.includes(marker) && sources.length === 1) path = sources[0] + path;
  const at = path.lastIndexOf(marker);
  return at < 0 ? path : path.slice(at + marker.length);
}

/**
 * Reads every `<class filename=...>` and its `<line number hits>` out of a Cobertura document: Map("Package|file" -> Map(line -> hits)).
 * The file names in the report are relative to the sources, so the package (the assembly) is part of the key.
 */
export function parseCobertura(xml) {
  const files = new Map();
  const sources = [...xml.matchAll(/<source>([^<]*)<\/source>/g)].map(([, source]) => source.replaceAll('\\', '/').replace(/\/?$/, '/'));
  for (const [, pkg, packageBody] of xml.matchAll(/<package\b[^>]*?\bname="([^"]+)"[^>]*>([\s\S]*?)<\/package>/g)) {
    for (const [, filename, body] of packageBody.matchAll(/<class\b[^>]*?\bfilename="([^"]+)"[^>]*>([\s\S]*?)<\/class>/g)) {
      const key = `${pkg}|${projectPath(pkg, filename, sources)}`;
      const lines = files.get(key) ?? new Map();
      for (const [, line, hits] of body.matchAll(/<line\b[^>]*?\bnumber="(\d+)"[^>]*?\bhits="(\d+)"/g)) {
        lines.set(Number(line), Math.max(lines.get(Number(line)) ?? 0, Number(hits)));
      }
      files.set(key, lines);
    }
  }
  return files;
}

/** Merges several runs: a line is hit when any run hit it. */
export function mergeCoverage(runs) {
  const merged = new Map();
  for (const run of runs) {
    for (const [file, lines] of run) {
      const into = merged.get(file) ?? new Map();
      for (const [line, hits] of lines) into.set(line, Math.max(into.get(line) ?? 0, hits));
      merged.set(file, into);
    }
  }
  return merged;
}

/** The product project a key belongs to (`Vinette.Core|A.cs` -> `Vinette.Core`); test projects, tools and third-party packages are not counted. */
export function projectOf(key) {
  const pkg = key.split('|')[0];
  return /^Vinette\.(Core|Mail|Api)$/.test(pkg) ? pkg : null;
}

/** Percentage of covered lines per project, rounded to two places. */
export function projectCoverage(merged) {
  const totals = new Map();
  for (const [file, lines] of merged) {
    const project = projectOf(file);
    if (!project) continue;
    const entry = totals.get(project) ?? { covered: 0, total: 0 };
    for (const hits of lines.values()) {
      entry.total += 1;
      if (hits > 0) entry.covered += 1;
    }
    totals.set(project, entry);
  }
  const result = {};
  for (const [project, { covered, total }] of [...totals].sort(([a], [b]) => a.localeCompare(b))) {
    if (total > 0) result[project] = Math.round((covered / total) * 10000) / 100;
  }
  return result;
}

/** Compares the current numbers with the floors. Returns { rows, failures, raised }. A number that has no floor yet is only reported. */
export function compare(current, baseline) {
  const rows = [];
  const failures = [];
  const raised = {};
  for (const [name, value] of Object.entries(current)) {
    const floor = baseline[name];
    const status = floor === undefined ? 'new' : value + TOLERANCE < floor ? 'below' : value > floor ? 'up' : 'ok';
    rows.push({ name, value, floor, status });
    if (status === 'below') failures.push(`${name}: ${value}% is below the floor ${floor}%`);
    if (floor === undefined || value > floor) raised[name] = value;
  }
  for (const name of Object.keys(baseline)) {
    if (!(name in current)) failures.push(`${name}: no coverage was measured (the floor is ${baseline[name]}%)`);
  }
  return { rows, failures, raised };
}

export function toMarkdown(title, rows) {
  const lines = [`### ${title}`, '', '| Part | Lines covered | Floor | |', '| --- | --- | --- | --- |'];
  for (const { name, value, floor, status } of rows) {
    lines.push(`| ${name} | ${value}% | ${floor === undefined ? '—' : `${floor}%`} | ${status} |`);
  }
  return lines.join('\n') + '\n';
}

function findFiles(dir, predicate, found = []) {
  if (!existsSync(dir)) return found;
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) findFiles(path, predicate, found);
    else if (predicate(entry.name)) found.push(path);
  }
  return found;
}

function main() {
  const args = process.argv.slice(2);
  const option = (name, fallback) => (args.includes(name) ? args[args.indexOf(name) + 1] : fallback);
  const update = args.includes('--update');
  const baseline = JSON.parse(readFileSync(baselineFile, 'utf8'));
  const sections = [];
  const failures = [];
  // The unit run and the run that also has the integration tests are held against their own floors (`--section backendWithIntegration`, which has no front end).
  const section = option('--section', 'backend');

  const backendDir = resolve(root, option('--backend', 'backend'));
  const reports = findFiles(backendDir, (name) => /^coverage.*\.xml$/.test(name));
  if (reports.length === 0) {
    failures.push(`No Cobertura reports under ${backendDir}: the backend tests did not run with --coverlet`);
  } else {
    const current = projectCoverage(mergeCoverage(reports.map((file) => parseCobertura(readFileSync(file, 'utf8')))));
    const result = compare(current, baseline[section] ?? {});
    sections.push(toMarkdown(section === 'backend' ? 'Backend coverage' : 'Backend coverage with the integration tests', result.rows));
    failures.push(...result.failures);
    if (update) baseline[section] = { ...baseline[section], ...result.raised };
  }

  const summaryFile = join(resolve(root, option('--frontend', 'frontend/coverage')), 'coverage-summary.json');
  if (section !== 'backend') {
    // Nothing to read: the front end has no integration run.
  } else if (!existsSync(summaryFile)) {
    failures.push(`${summaryFile} not found: the frontend tests did not run with coverage`);
  } else {
    const total = JSON.parse(readFileSync(summaryFile, 'utf8')).total;
    const current = { lines: total.lines.pct, statements: total.statements.pct, branches: total.branches.pct, functions: total.functions.pct };
    const result = compare(current, baseline.frontend ?? {});
    sections.push(toMarkdown('Frontend coverage', result.rows));
    failures.push(...result.failures);
    if (update) baseline.frontend = { ...baseline.frontend, ...result.raised };
  }

  const markdown = sections.join('\n');
  console.log(markdown);
  const summaryPath = option('--summary', process.env.GITHUB_STEP_SUMMARY);
  if (summaryPath) appendFileSync(summaryPath, markdown + '\n');
  if (update) {
    writeFileSync(baselineFile, JSON.stringify(baseline, null, 2) + '\n');
    console.log('Floors written to scripts/coverage-baseline.json');
  }
  if (failures.length > 0) {
    for (const failure of failures) console.error(`coverage: ${failure}`);
    process.exit(1);
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
