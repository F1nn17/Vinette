// Monitoring files (VIN-288): the alert rules and the dashboard exist twice, in deploy/observability (for everyone) and in the chart's files/ (for Helm), and
// they must be the same bytes; every Vinette metric they use must be described in docs/observability.md, so that a renamed or misspelled metric is found here
// and not by an alert that never fires. The pure functions are tested in check-observability.test.mjs.
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const FILES = ['prometheus-rules.yaml', 'grafana-dashboard.json'];

/** The `vinette_*` metric names that a text uses (as Prometheus names them: dots and units turned into underscores). */
export function vinetteMetrics(text) {
  return [...new Set([...text.matchAll(/\bvinette_[a-z0-9_]+/g)].map((m) => m[0]))].sort();
}

/** The metrics that the text uses and the documentation never mentions. A histogram is documented by its base name: the suffixes of one are ignored. */
export function undocumented(used, docs) {
  const strip = (name) => name.replace(/_(bucket|count|sum)$/, '');
  return used.filter((name) => !docs.includes(name) && !docs.includes(strip(name)));
}

export function normalized(text) {
  return text.replace(/\r\n/g, '\n');
}

function main() {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
  const problems = [];
  const docsPath = join(root, 'docs', 'observability.md');
  const docs = existsSync(docsPath) ? readFileSync(docsPath, 'utf8') : '';
  if (!docs) problems.push('docs/observability.md is missing');
  for (const file of FILES) {
    const source = join(root, 'deploy', 'observability', file);
    const copy = join(root, 'deploy', 'helm', 'vinette', 'files', file);
    if (!existsSync(source)) {
      problems.push(`deploy/observability/${file} is missing`);
      continue;
    }
    const text = normalized(readFileSync(source, 'utf8'));
    if (!existsSync(copy) || normalized(readFileSync(copy, 'utf8')) !== text) {
      problems.push(`deploy/helm/vinette/files/${file} differs from deploy/observability/${file}: copy the file over`);
    }
    if (file.endsWith('.json')) {
      try {
        const dashboard = JSON.parse(text);
        if (!Array.isArray(dashboard.panels) || dashboard.panels.length === 0) problems.push(`${file} has no panels`);
      } catch (error) {
        problems.push(`${file} is not valid JSON: ${error.message}`);
      }
    }
    for (const name of undocumented(vinetteMetrics(text), docs)) problems.push(`${file} uses ${name}, which docs/observability.md does not describe`);
  }
  if (problems.length > 0) {
    console.error(problems.map((p) => `check-observability: ${p}`).join('\n'));
    process.exit(1);
  }
  console.log('check-observability: the monitoring files agree and every metric is described.');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
