// Long source files (VIN-316): every tracked source file over 800 lines is named, and on GitHub marked with a warning in the pull request. A warning, never a
// failure: the number says "look at splitting this", it does not decide. The pure functions are tested in check-file-size.test.mjs.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const MAX_LINES = 800;

/** Hand-written source: not the generated types of the API, not documents, data or lock files. */
export function isSource(path) {
  return /\.(cs|ts|tsx|mjs|sh)$/.test(path) && !path.endsWith('.d.ts') && /^(backend|frontend|scripts)\//.test(path);
}

export function countLines(text) {
  if (text === '') return 0;
  return text.split('\n').length - (text.endsWith('\n') ? 1 : 0);
}

/** The files over the limit, longest first: [{ path, lines }]. */
export function longFiles(files, limit = MAX_LINES) {
  return files
    .map(({ path, text }) => ({ path, lines: countLines(text) }))
    .filter(({ lines }) => lines > limit)
    .sort((a, b) => b.lines - a.lines || a.path.localeCompare(b.path));
}

function main() {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
  const tracked = execFileSync('git', ['ls-files'], { cwd: root, encoding: 'utf8' }).split('\n').filter(isSource);
  const found = longFiles(tracked.map((path) => ({ path, text: readFileSync(join(root, path), 'utf8') })));
  for (const { path, lines } of found) {
    const message = `${lines} lines, over ${MAX_LINES}: consider splitting the file`;
    console.log(process.env.GITHUB_ACTIONS ? `::warning file=${path},title=Long file::${message}` : `${path}: ${message}`);
  }
  console.log(`file size: ${found.length} source file(s) over ${MAX_LINES} lines (a warning, not a failure).`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
