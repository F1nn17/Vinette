// NuGet advisories from the structured report of `dotnet list package --vulnerable --include-transitive --format json --output-version 1` (VIN-282).
//
//   dotnet list Vinette.sln package --vulnerable --include-transitive --format json --output-version 1 > audit.json
//   node scripts/check-nuget-audit.mjs audit.json
//
// Fails (closed) when a package has a HIGH or CRITICAL advisory, when the tool reported a problem (the vulnerability source could not be reached: an
// unanswered audit is not a clean one) and when the report lists no project at all. The older text parsing passed in all three cases but the first.
import { appendFileSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const FAIL_ON = new Set(['high', 'critical']);

/** Walks the report and collects { id, version, severity, url } of every advisory, and the problems the tool reported. */
export function analyse(report) {
  const advisories = [];
  const problems = [];
  const walk = (node) => {
    if (Array.isArray(node)) return node.forEach(walk);
    if (node === null || typeof node !== 'object') return;
    if (Array.isArray(node.vulnerabilities)) {
      for (const v of node.vulnerabilities) {
        advisories.push({ id: node.id, version: node.resolvedVersion ?? node.requestedVersion, severity: String(v.severity ?? 'unknown'), url: v.advisoryurl });
      }
    }
    if (Array.isArray(node.problems)) {
      for (const p of node.problems) problems.push(`${p.level ?? 'problem'}: ${p.text ?? JSON.stringify(p)}`);
    }
    Object.values(node).forEach(walk);
  };
  walk(report);
  const projects = Array.isArray(report?.projects) ? report.projects.length : 0;
  const failures = [];
  if (projects === 0) failures.push('the report lists no project');
  for (const p of problems) failures.push(`the tool reported a ${p}`);
  for (const a of advisories) if (FAIL_ON.has(a.severity.toLowerCase()) || a.severity === 'unknown') failures.push(`${a.id} ${a.version}: ${a.severity} advisory ${a.url ?? ''}`.trim());
  return { advisories, problems, projects, failures };
}

export function toMarkdown({ advisories, projects }) {
  const lines = ['### NuGet advisories', '', `${projects} projects; ${advisories.length} advisories (HIGH and CRITICAL fail the job).`, ''];
  if (advisories.length > 0) {
    lines.push('| Package | Version | Severity | Advisory |', '| --- | --- | --- | --- |');
    for (const a of advisories) lines.push(`| ${a.id} | ${a.version} | ${a.severity} | ${a.url ?? ''} |`);
  }
  return lines.join('\n') + '\n';
}

function main() {
  const file = process.argv[2];
  if (!file) {
    console.error('usage: check-nuget-audit.mjs audit.json');
    process.exit(2);
  }
  let report;
  try {
    report = JSON.parse(readFileSync(file, 'utf8'));
  } catch (error) {
    console.error(`nuget audit: ${file} is not a JSON report (${error.message})`);
    process.exit(1);
  }
  const result = analyse(report);
  const markdown = toMarkdown(result);
  console.log(markdown);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, markdown + '\n');
  for (const failure of result.failures) console.error(`nuget audit: ${failure}`);
  if (result.failures.length > 0) process.exit(1);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
