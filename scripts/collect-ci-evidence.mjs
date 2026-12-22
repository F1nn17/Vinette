// Collects what CI proved about one commit into a directory, so that someone without access to GitHub Actions can read it (VIN-340, docs/releasing.md,
// "Доказательства CI"): the jobs and their results, the links to the runs and the reports the runs kept. The directory is zipped and signed by the
// workflow; scripts/verify-ci-evidence.mjs checks it.
//
//   node scripts/collect-ci-evidence.mjs --out DIR --sha SHA [--version X.Y.Z] [--wait-minutes 30]
//
// Reads GITHUB_REPOSITORY and GH_TOKEN (actions: read). Needs `unzip`. Nothing is made up: a run or a report that is not there is written down as missing.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');

/** `required`: the run for exactly this commit has to be there. The others run on a schedule: the latest one on main is taken, whatever its commit. */
export const SOURCES = [
  { workflow: 'ci.yml', required: true, artifacts: ['coverage-and-reports', 'coverage-integration', 'trx-integration', 'e2e-report-json', 'lighthouse-report', 'nuget-audit'] },
  { workflow: 'codeql.yml', required: true, artifacts: [] },
  { workflow: 'mutation.yml', required: false, artifacts: ['stryker-report'] },
  { workflow: 'api-fuzz.yml', required: false, artifacts: ['api-scan-reports'] },
  { workflow: 'dr-drill.yml', required: false, artifacts: ['dr-drill-report', 'dr-sentinel-report'] },
  { workflow: 'scorecard.yml', required: false, artifacts: ['scorecard-sarif'] },
  { workflow: 'fuzz.yml', required: false, artifacts: [] },
  { workflow: 'long-tests.yml', required: false, artifacts: [] },
];

/** The files of the repository that say where the thresholds are, copied as they were at the commit. */
export const THRESHOLDS = ['scripts/coverage-baseline.json', 'scripts/test-baseline.json', 'backend/stryker-config.json', 'frontend/lighthouserc.json'];

/** The newest run that counts: for a required workflow the push to main of this commit, for the others the latest finished run on main. */
export function pickRun(runs, { required, sha }) {
  const counted = (runs ?? []).filter((run) => run.head_branch === 'main' && (required ? run.head_sha === sha && run.event === 'push' : run.event !== 'pull_request' && run.status === 'completed'));
  return [...counted].sort((a, b) => String(b.created_at).localeCompare(String(a.created_at)))[0] ?? null;
}

export function listFiles(dir) {
  return readdirSync(dir, { withFileTypes: true, recursive: true })
    .filter((entry) => entry.isFile())
    .map((entry) => relative(dir, join(entry.parentPath, entry.name)).replaceAll('\\', '/'))
    .sort();
}

export const sha256 = (data) => createHash('sha256').update(data).digest('hex');

async function api(repository, path) {
  const response = await fetch(path.startsWith('https://') ? path : `https://api.github.com/repos/${repository}${path}`, {
    headers: { accept: 'application/vnd.github+json', authorization: `Bearer ${process.env.GH_TOKEN}`, 'x-github-api-version': '2022-11-28' },
  });
  return response;
}

async function json(repository, path) {
  const response = await api(repository, path);
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`GitHub answered ${response.status} for ${path}`);
  return response.json();
}

async function findRun(repository, source, sha, deadline) {
  const query = source.required ? `head_sha=${sha}&event=push&per_page=20` : 'branch=main&status=completed&per_page=30';
  for (;;) {
    const runs = (await json(repository, `/actions/workflows/${source.workflow}/runs?${query}`))?.workflow_runs;
    const run = pickRun(runs, { required: source.required, sha });
    if (!source.required || run?.status === 'completed' || Date.now() >= deadline) return run;
    console.log(`${source.workflow}: waiting for the run of this commit`);
    await new Promise((done) => setTimeout(done, 30_000));
  }
}

async function download(repository, artifact, into) {
  const response = await api(repository, artifact.archive_download_url);
  if (!response.ok) throw new Error(`GitHub answered ${response.status} for the artifact ${artifact.name}`);
  const scratch = mkdtempSync(join(tmpdir(), 'evidence-'));
  const zip = join(scratch, 'artifact.zip');
  writeFileSync(zip, Buffer.from(await response.arrayBuffer()));
  mkdirSync(into, { recursive: true });
  execFileSync('unzip', ['-q', '-o', zip, '-d', into]);
  rmSync(scratch, { recursive: true, force: true });
}

export async function collect({ repository, sha, version, out, waitMinutes = 0 }) {
  mkdirSync(join(out, 'thresholds'), { recursive: true });
  for (const file of THRESHOLDS) copyFileSync(join(root, file), join(out, 'thresholds', file.split('/').pop()));
  const deadline = Date.now() + waitMinutes * 60_000;
  const workflows = [];
  for (const source of SOURCES) {
    const run = await findRun(repository, source, sha, deadline);
    const entry = { workflow: source.workflow, required: source.required, run: null, jobs: [], artifacts: [] };
    workflows.push(entry);
    if (!run) {
      entry.artifacts = source.artifacts.map((name) => ({ name, included: false }));
      console.log(`${source.workflow}: no run`);
      continue;
    }
    entry.run = { id: run.id, url: run.html_url, headSha: run.head_sha, event: run.event, status: run.status, conclusion: run.conclusion, createdAt: run.created_at };
    const jobs = (await json(repository, `/actions/runs/${run.id}/jobs?per_page=100&filter=latest`))?.jobs ?? [];
    entry.jobs = jobs.map((job) => ({ name: job.name, conclusion: job.conclusion, url: job.html_url }));
    const artifacts = (await json(repository, `/actions/runs/${run.id}/artifacts?per_page=100`))?.artifacts ?? [];
    for (const name of source.artifacts) {
      const artifact = artifacts.find((a) => a.name === name && !a.expired);
      if (artifact) await download(repository, artifact, join(out, 'files', source.workflow.replace(/\.yml$/, ''), name));
      entry.artifacts.push({ name, included: Boolean(artifact) });
    }
    console.log(`${source.workflow}: ${run.conclusion ?? run.status} (${run.head_sha.slice(0, 7)})`);
  }
  const files = listFiles(out).map((path) => ({ path, sha256: sha256(readFileSync(join(out, path))) }));
  const manifest = { schema: 1, repository, sha, version: version ?? null, collectedAt: new Date().toISOString(), workflows, files };
  writeFileSync(join(out, 'ci-evidence.json'), JSON.stringify(manifest, null, 2) + '\n');
  return manifest;
}

async function main() {
  const args = process.argv.slice(2);
  const option = (name) => (args.includes(name) ? args[args.indexOf(name) + 1] : undefined);
  const out = option('--out');
  const sha = option('--sha') ?? process.env.GITHUB_SHA;
  const repository = process.env.GITHUB_REPOSITORY;
  if (!out || !sha || !repository || !process.env.GH_TOKEN) {
    console.error('Needed: --out DIR, --sha SHA (or GITHUB_SHA), GITHUB_REPOSITORY and GH_TOKEN.');
    process.exit(2);
  }
  await collect({ repository, sha, version: option('--version'), out: resolve(out), waitMinutes: Number(option('--wait-minutes') ?? 0) });
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await main();
