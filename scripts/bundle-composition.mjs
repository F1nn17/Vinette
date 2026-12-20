// What is in the first load (VIN-279): groups the modules of the files that index.html loads at once by package or by source folder.
// Needs a build with the stats file:  cd frontend && ANALYZE=1 pnpm build   then   node scripts/bundle-composition.mjs
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { firstLoad } from './bundle-size.mjs';

const dist = process.argv[2] ?? 'frontend/dist';
const stats = JSON.parse(readFileSync(join(dist, 'stats.json'), 'utf8'));
const first = firstLoad(readFileSync(join(dist, 'index.html'), 'utf8'));

/** A readable group for a module path: the npm package, or the folder of the source (features/<name>, shared/<name>). */
export function group(id) {
  const path = id.replaceAll('\\', '/');
  const pkg = path.match(/node_modules\/(?:\.pnpm\/[^/]+\/node_modules\/)?((?:@[^/]+\/)?[^/]+)\//g);
  if (pkg) return pkg.at(-1).replace(/^node_modules\/(?:\.pnpm\/[^/]+\/node_modules\/)?/, '').replace(/\/$/, '');
  const src = path.match(/frontend\/src\/(features\/[^/]+|shared\/[^/]+|app|styles|[^/]+)/);
  return src ? src[1] : 'other';
}

const totals = new Map();
let sum = 0;
for (const meta of Object.values(stats.nodeMetas)) {
  for (const [chunk, uid] of Object.entries(meta.moduleParts)) {
    if (!first.has(chunk)) continue;
    const size = stats.nodeParts[uid].gzipLength;
    const key = group(meta.id);
    totals.set(key, (totals.get(key) ?? 0) + size);
    sum += size;
  }
}
console.log('Group'.padEnd(36), 'KB gzip (modules alone; the files gzip a little better as a whole)');
for (const [key, size] of [...totals].sort((a, b) => b[1] - a[1]).slice(0, Number(process.argv[3] ?? 40)))
  console.log(key.padEnd(36), (size / 1024).toFixed(1).padStart(6), `${((size / sum) * 100).toFixed(0)} %`);
console.log('Sum'.padEnd(36), (sum / 1024).toFixed(1).padStart(6));
