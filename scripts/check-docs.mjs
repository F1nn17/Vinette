// The documents do not drift from the repository (VIN-297, audit N-08). Three checks, no dependencies:
//  1. the milestone table in ROADMAP.md: "N из M" equals the number of closed ([x]) and counted (everything but [-], dropped; an id without a line yet is an open one) tasks of the listed ids;
//  2. every relative link in the Markdown files points at a file or a folder that exists;
//  3. every `make <target>` that AGENTS.md and README.md name is a target of the Makefile.
// The pure functions are tested in check-docs.test.mjs.
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

/** Ids written as `VIN-016 … VIN-028, VIN-137` become a list of numbers. */
export function expandIds(spec) {
  const ids = [];
  for (const part of spec.split(',')) {
    const found = [...part.matchAll(/VIN-(\d+)/g)].map((m) => Number(m[1]));
    if (found.length === 2) for (let id = found[0]; id <= found[1]; id++) ids.push(id);
    else if (found.length === 1) ids.push(found[0]);
  }
  return ids;
}

/** Counts of the milestone table against the task lines `- [x] **VIN-123 · …**`. */
export function checkMilestones(roadmap) {
  const lines = roadmap.split(/\r?\n/);
  const state = new Map();
  for (const line of lines) {
    const task = /^- \[(.)\] \*\*VIN-(\d+)\b/.exec(line);
    if (task) state.set(Number(task[2]), [...(state.get(Number(task[2])) ?? []), task[1]]);
  }
  const problems = [];
  for (const [id, marks] of state) if (marks.length > 1) problems.push(`VIN-${String(id).padStart(3, '0')} is listed ${marks.length} times in ROADMAP.md`);
  for (const line of lines) {
    const row = /^\| (M\d+) [^|]*\| ([^|]*)\| (\d+) из (\d+) \|/.exec(line);
    if (!row) continue;
    // An id of the range that has no task line yet (planned, taken by a branch that is not merged) is an open task: it counts in the total, not in the done.
    const ids = expandIds(row[2]);
    const done = ids.filter((id) => state.get(id)?.[0] === 'x').length;
    const total = ids.filter((id) => state.get(id)?.[0] !== '-').length;
    if (done !== Number(row[3]) || total !== Number(row[4])) {
      problems.push(`${row[1]}: the table says ${row[3]} из ${row[4]}, the task lines say ${done} из ${total}`);
    }
  }
  return problems;
}

/** Relative links `](path)` and `](path#anchor)` of one Markdown text; code blocks and inline code are skipped. */
export function linksOf(markdown) {
  const links = [];
  let fenced = false;
  for (const line of markdown.split(/\r?\n/)) {
    if (/^\s*(```|~~~)/.test(line)) {
      fenced = !fenced;
      continue;
    }
    if (fenced) continue;
    const text = line.replace(/`[^`]*`/g, '');
    for (const m of text.matchAll(/\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g)) {
      const target = m[1];
      if (/^([a-z][a-z0-9+.-]*:|#|\/\/)/i.test(target)) continue;
      links.push(decodeURI(target.split('#')[0].split('?')[0]));
    }
  }
  return links.filter((link) => link !== '');
}

export function checkLinks(files, exists) {
  const problems = [];
  for (const { path, text } of files) {
    for (const link of linksOf(text)) {
      const target = link.startsWith('/') ? link.slice(1) : join(dirname(path), link);
      if (!exists(target.replace(/\\/g, '/'))) problems.push(`${path}: the link "${link}" points at nothing`);
    }
  }
  return problems;
}

export function makeTargets(makefile) {
  const targets = new Set();
  for (const line of makefile.split(/\r?\n/)) {
    const rule = /^([A-Za-z0-9_.-]+(?:\s+[A-Za-z0-9_.-]+)*)\s*:(?!=)/.exec(line);
    if (rule && !line.startsWith('.PHONY')) for (const name of rule[1].split(/\s+/)) targets.add(name);
  }
  return targets;
}

/** `make xyz` in inline code of the text: the names the reader is told to run. */
export function namedTargets(markdown) {
  const names = new Set();
  for (const m of markdown.matchAll(/`make ([a-z][a-z0-9-]*)(?=[\s`])/g)) names.add(m[1]);
  return names;
}

export function checkMakeTargets(files, makefile) {
  const known = makeTargets(makefile);
  const problems = [];
  for (const { path, text } of files) {
    for (const name of namedTargets(text)) if (!known.has(name)) problems.push(`${path}: "make ${name}" is not a target of the Makefile`);
  }
  return problems;
}

function markdownFiles(root, folder, out = []) {
  for (const name of readdirSync(join(root, folder))) {
    if (['node_modules', '.git', '.claude', 'bin', 'obj', 'dist', 'graphify-out', 'test-results', 'playwright-report'].includes(name)) continue;
    const path = join(folder, name);
    if (statSync(join(root, path)).isDirectory()) markdownFiles(root, path, out);
    else if (name.endsWith('.md')) out.push(path.replace(/\\/g, '/'));
  }
  return out;
}

function main() {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
  const read = (path) => readFileSync(join(root, path), 'utf8');
  const top = readdirSync(root).filter((name) => name.endsWith('.md'));
  const paths = [...top, ...markdownFiles(root, 'docs'), ...markdownFiles(root, 'deploy')];
  const files = paths.map((path) => ({ path, text: read(path) }));
  const problems = [
    ...checkMilestones(read('ROADMAP.md')),
    ...checkLinks(files, (path) => existsSync(join(root, path))),
    ...checkMakeTargets(files.filter((f) => ['AGENTS.md', 'README.md', 'CONTRIBUTING.md'].includes(f.path)), read('Makefile')),
  ];
  for (const problem of problems) console.error(`docs: ${problem}`);
  if (problems.length > 0) process.exit(1);
  console.log(`docs: ${files.length} Markdown files, the milestone table, the links and the make targets agree (${relative(root, root) || '.'}).`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
