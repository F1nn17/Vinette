#!/usr/bin/env node
// What can be checked by a machine before the owner puts the tag of a release (VIN-303); what cannot is printed as a list for the owner to tick.
// It changes nothing, tags nothing, and does not look at GitHub: green CI of the commit is checked by the release itself (scripts/release-gate.mjs).
// Usage: node scripts/release-checklist.mjs   (make release-check); exit code 1 when an automated item fails.
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkMilestones } from './check-docs.mjs';

/** Rows of the milestone table of ROADMAP.md that are not closed ("N из M" with N < M). */
export function openMilestones(roadmap) {
  const open = [];
  for (const line of roadmap.split(/\r?\n/)) {
    const row = /^\| (M\d+) ([^|]*)\| ([^|]*)\| (\d+) из (\d+) \|/.exec(line);
    if (row && Number(row[4]) < Number(row[5])) open.push(`${row[1]} ${row[2].trim()}: ${row[4]} из ${row[5]}`);
  }
  return open;
}

/** The text of the section [Unreleased] of CHANGELOG.md without the headings and blank lines; a release with nothing to say has no notes. */
export function unreleasedEntries(changelog) {
  const lines = changelog.split(/\r?\n/);
  const start = lines.findIndex((l) => l.startsWith('## [Unreleased]'));
  if (start < 0) return [];
  const entries = [];
  for (const line of lines.slice(start + 1)) {
    if (line.startsWith('## [')) break;
    if (line.trim() !== '' && !line.startsWith('#')) entries.push(line);
  }
  return entries;
}

/** Whether the changelog already has the dated section of this version. */
export function isCut(changelog, version) {
  return changelog.split(/\r?\n/).some((line) => line.startsWith(`## [${version}] - `));
}

/** What is wrong with security.txt (RFC 9116) at the moment of a release: a contact, and an end that is at least 90 days and at most a year away. */
export function securityTxtProblems(text, now) {
  const fields = text.split(/\r?\n/).filter((l) => !l.startsWith('#'));
  const problems = [];
  if (!fields.some((l) => /^Contact: (https|mailto):/.test(l))) problems.push('no Contact field');
  const expires = Date.parse(fields.find((l) => l.startsWith('Expires: '))?.slice('Expires: '.length) ?? '');
  const days = (expires - now.getTime()) / 86_400_000;
  if (Number.isNaN(days)) problems.push('no readable Expires field');
  else if (days < 90) problems.push('Expires is less than 90 days away: put a new date');
  else if (days > 366) problems.push('Expires is more than a year away');
  return problems;
}

/** What only the owner can tick; the order is the order of the release. */
export const MANUAL = [
  'The latest CI run on main is green (CI result, CodeQL), and the scheduled runs of the last week too: Image scan, Scorecard, Long tests, Upgrade test.',
  'The dry run of the release (Actions → "Release dry run") is green on main.',
  'A pre-release tag (vX.Y.Z-rc.1) was put by you, went through the whole release workflow, and `scripts/verify-release.sh X.Y.Z-rc.1` passed (docs/releasing.md).',
  'The security review of the changes since the last release is done: docs/threat-model.md and docs/security-audit.md are current, nothing in them is open.',
  'The pilot checklist (docs/pilot-checklist.md) is ticked, and the table of the target hardware in docs/performance.md is filled in with measured values, not suggestions.',
  'A backup of the production data was made and restored once on a spare machine (docs/backup-restore.md); the way back from this release is known (docs/upgrade.md, docs/disaster-recovery.md).',
  'The version is raised (backend/Directory.Build.props, frontend/package.json, deploy/helm/vinette/Chart.yaml) and [Unreleased] of CHANGELOG.md is moved to [X.Y.Z] in one commit: `make check-version`.',
];

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
  const read = (name) => readFileSync(join(root, name), 'utf8');
  let failed = false;
  const report = (ok, text, details = []) => {
    console.log(`${ok ? '[ok]  ' : '[FAIL]'} ${text}`);
    for (const d of details) console.log(`         ${d}`);
    if (!ok) failed = true;
  };

  const version = spawnSync(process.execPath, [join(root, 'scripts', 'check-version.mjs')], { encoding: 'utf8' });
  report(version.status === 0, 'Backend, frontend and Helm chart carry one version', version.status === 0 ? [] : [(version.stderr || version.stdout).trim()]);

  const roadmap = read('ROADMAP.md');
  const open = openMilestones(roadmap);
  report(open.length === 0, 'Every milestone of ROADMAP.md is closed', open);

  const counters = checkMilestones(roadmap);
  report(counters.length === 0, 'The counters of the milestones agree with the tasks', counters);

  const changelog = read('CHANGELOG.md');
  const release = read('backend/Directory.Build.props').match(/<VersionPrefix>\s*([^<\s]+)/)?.[1];
  const ready = unreleasedEntries(changelog).length > 0 || isCut(changelog, release);
  report(ready, 'The section [Unreleased] of CHANGELOG.md has entries (before the release is cut) — or has been moved to [X.Y.Z] (after)', ready ? [] : [`empty, and there is no section [${release}]: there is nothing to release`]);

  const securityTxt = securityTxtProblems(read('frontend/public/.well-known/security.txt'), new Date());
  report(securityTxt.length === 0, 'security.txt names a contact and does not run out soon', securityTxt);

  console.log('\nOnly you can tick these:');
  for (const item of MANUAL) console.log(`  [ ] ${item}`);
  process.exit(failed ? 1 : 0);
}
