// The quarantine of unstable e2e scenarios (VIN-282): frontend/e2e/quarantine.json. A scenario that fails at random is taken out of the run
// (playwright.config.ts), but only for a while and only with a name next to it: an owner, a reason, a task and a date. An expired entry fails the lint,
// so a quarantine cannot become a place where tests go to be forgotten. The pure function is tested in check-quarantine.test.mjs.
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

/** Longest time a scenario may stay in quarantine from today, in days. */
export const MAX_DAYS = 30;

export function validate(entries, today = new Date()) {
  const problems = [];
  if (!Array.isArray(entries)) return ['"entries" has to be a list'];
  const day = (date) => Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate());
  entries.forEach((entry, index) => {
    const label = `entry ${index + 1}${entry?.test ? ` (${entry.test})` : ''}`;
    for (const field of ['test', 'owner', 'reason', 'task', 'expires']) {
      if (typeof entry?.[field] !== 'string' || entry[field].trim() === '') problems.push(`${label}: "${field}" is missing`);
    }
    if (typeof entry?.task === 'string' && !/^VIN-\d+$/.test(entry.task)) problems.push(`${label}: "task" has to be a task id like VIN-123`);
    if (typeof entry?.expires === 'string') {
      const expires = /^\d{4}-\d{2}-\d{2}$/.test(entry.expires) ? new Date(`${entry.expires}T00:00:00Z`) : null;
      if (!expires || Number.isNaN(expires.getTime())) problems.push(`${label}: "expires" has to be a date YYYY-MM-DD`);
      else if (day(expires) < day(today)) problems.push(`${label}: expired on ${entry.expires}: fix the scenario or remove it`);
      else if ((day(expires) - day(today)) / 86_400_000 > MAX_DAYS) problems.push(`${label}: expires later than ${MAX_DAYS} days from today`);
    }
  });
  return problems;
}

function main() {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
  const entries = JSON.parse(readFileSync(join(root, 'frontend', 'e2e', 'quarantine.json'), 'utf8')).entries;
  const problems = validate(entries);
  for (const problem of problems) console.error(`quarantine: ${problem}`);
  if (problems.length > 0) process.exit(1);
  console.log(`e2e quarantine: ${entries.length} scenario(s), none expired.`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
