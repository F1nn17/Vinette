// The gate before a release is published (VIN-169): the tag must point at a commit of main, and the workflows that check the code (CI with the integration
// and end-to-end tests, CodeQL) must have finished successfully for exactly that commit. Without it a tag on a commit whose tests were still running
// (or had failed) would be published.
//
//   node scripts/release-gate.mjs     reads GITHUB_SHA, GITHUB_REPOSITORY and GH_TOKEN; waits for up to GATE_TIMEOUT_MINUTES (default 45)
//
// The decision is a pure function (`judge`) so that it can be tested with made-up answers of the API.
import { execFileSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';

export const REQUIRED_WORKFLOWS = ['ci.yml', 'codeql.yml'];

/**
 * What the runs of one workflow say about one commit.
 * @param {Array<{status: string, conclusion: string|null, head_branch?: string, created_at?: string}>} runs push runs of the workflow for the commit
 * @returns {{state: 'pass'|'wait'|'fail', reason: string}}
 */
export function judge(runs) {
  // Only a push to main counts: a run for a pull request has the commit of the branch, not the commit that was merged.
  const onMain = (runs ?? []).filter((run) => run.head_branch === 'main');
  if (onMain.length === 0) {
    return { state: 'wait', reason: 'no run for this commit yet' };
  }
  // The newest run decides: an old failed one that was run again is not held against the commit.
  const latest = [...onMain].sort((a, b) => String(b.created_at).localeCompare(String(a.created_at)))[0];
  if (latest.status !== 'completed') {
    return { state: 'wait', reason: `still ${latest.status}` };
  }
  if (latest.conclusion === 'success') {
    return { state: 'pass', reason: 'success' };
  }
  return { state: 'fail', reason: `finished as ${latest.conclusion}` };
}

/** Looks at every required workflow once: the worst answer wins (fail, then wait, then pass). */
export async function lookOnce({ repository, sha, fetchRuns }) {
  const result = [];
  for (const workflow of REQUIRED_WORKFLOWS) {
    const runs = await fetchRuns(repository, workflow, sha);
    result.push({ workflow, ...judge(runs) });
  }
  const state = result.some((r) => r.state === 'fail') ? 'fail' : result.some((r) => r.state === 'wait') ? 'wait' : 'pass';
  return { state, result };
}

/** Looks again and again until every workflow passes, one fails, or the time is up. */
export async function waitForGate({ repository, sha, fetchRuns, sleep, now, timeoutMs, pollMs, log = () => {} }) {
  const deadline = now() + timeoutMs;
  for (;;) {
    const { state, result } = await lookOnce({ repository, sha, fetchRuns });
    for (const r of result) {
      log(`${r.workflow}: ${r.state} (${r.reason})`);
    }
    if (state !== 'wait') {
      return { state, result };
    }
    if (now() + pollMs > deadline) {
      return { state: 'fail', result: result.map((r) => (r.state === 'wait' ? { ...r, state: 'fail', reason: `${r.reason}; gave up waiting` } : r)) };
    }
    await sleep(pollMs);
  }
}

async function fetchRunsFromGitHub(repository, workflow, sha) {
  const url = `https://api.github.com/repos/${repository}/actions/workflows/${workflow}/runs?head_sha=${sha}&event=push&per_page=20`;
  const response = await fetch(url, {
    headers: {
      accept: 'application/vnd.github+json',
      authorization: `Bearer ${process.env.GH_TOKEN}`,
      'x-github-api-version': '2022-11-28',
    },
  });
  if (!response.ok) {
    throw new Error(`GitHub answered ${response.status} for ${workflow}`);
  }
  return (await response.json()).workflow_runs;
}

function isOnMain(sha) {
  try {
    execFileSync('git', ['merge-base', '--is-ancestor', sha, 'origin/main'], { stdio: 'ignore' });
    return true;
  } catch {
    return false;
  }
}

async function main() {
  const { GITHUB_SHA: sha, GITHUB_REPOSITORY: repository } = process.env;
  if (!sha || !repository || !process.env.GH_TOKEN) {
    console.error('GITHUB_SHA, GITHUB_REPOSITORY and GH_TOKEN are needed.');
    process.exit(2);
  }
  if (!isOnMain(sha)) {
    console.error(`The tag points at ${sha}, which is not a commit of main: only what is in main is released.`);
    process.exit(1);
  }
  const minutes = Number(process.env.GATE_TIMEOUT_MINUTES ?? 45);
  const { state } = await waitForGate({
    repository,
    sha,
    fetchRuns: fetchRunsFromGitHub,
    sleep: (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
    now: Date.now,
    timeoutMs: minutes * 60_000,
    pollMs: 30_000,
    log: (line) => console.log(line),
  });
  if (state !== 'pass') {
    console.error('The checks of this commit did not all pass, so nothing is published. Fix it, or wait for the run, and tag again.');
    process.exit(1);
  }
  console.log('CI and CodeQL passed for this commit.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  await main();
}
