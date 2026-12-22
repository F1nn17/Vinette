import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { BUDGET_KB, exceeded, firstLoad, measure } from './bundle-size.mjs';

const performanceDoc = readFileSync(new URL('../docs/performance.md', import.meta.url), 'utf8');

/** The rows of the budget log in docs/performance.md: | date | budget | from | to | reason | owner |. */
export function budgetLog(markdown) {
  const section = markdown.split(/^## Журнал бюджетов\s*$/m)[1]?.split(/^## /m)[0] ?? '';
  return section
    .split('\n')
    .map((line) => line.split('|').map((cell) => cell.trim()))
    .filter((cells) => /^\d{4}-\d{2}-\d{2}$/.test(cells[1] ?? ''))
    .map(([, date, name, from, to, reason, owner]) => ({ date, name, from: Number(from), to: Number(to), reason, owner }));
}

/** A dist directory with an entry chunk, a lazy chunk and a stylesheet; the content is random so that it does not compress away. */
function dist({ entryKb = 10, lazyKb = 20, cssKb = 2 } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'bundle-'));
  mkdirSync(join(dir, 'assets'));
  const noise = (kb) => Buffer.from(Array.from({ length: kb * 1024 }, () => Math.floor(Math.random() * 256)));
  writeFileSync(join(dir, 'index.html'), '<html><head><script type="module" crossorigin src="/assets/index-AAA.js"></script><link rel="modulepreload" href="/assets/vendor-BBB.js"><link rel="stylesheet" href="/assets/index-CCC.css"></head></html>');
  writeFileSync(join(dir, 'assets', 'index-AAA.js'), noise(entryKb));
  writeFileSync(join(dir, 'assets', 'vendor-BBB.js'), noise(entryKb));
  writeFileSync(join(dir, 'assets', 'Compose-DDD.js'), noise(lazyKb));
  writeFileSync(join(dir, 'assets', 'index-CCC.css'), noise(cssKb));
  writeFileSync(join(dir, 'assets', 'font.woff2'), noise(50)); // fonts are not part of the budget
  return dir;
}

test('the entry scripts and preloaded chunks of index.html are the first load', () => {
  const html = '<script type="module" src="/assets/a.js"></script><link rel="modulepreload" href="/assets/b.js"><link rel="stylesheet" href="/assets/c.css">';
  assert.deepEqual([...firstLoad(html)].sort(), ['assets/a.js', 'assets/b.js']);
});

test('the sizes split into the first load, the biggest later chunk, the total and the styles; fonts are left out', () => {
  const dir = dist({ entryKb: 10, lazyKb: 20, cssKb: 2 });
  try {
    const { sizes } = measure(dir);
    const kb = (n) => n / 1024;
    assert.ok(kb(sizes.entryJs) > 19 && kb(sizes.entryJs) < 22, 'entry = two chunks of 10 KB');
    assert.ok(kb(sizes.lazyJs) > 19.5 && kb(sizes.lazyJs) < 21, 'lazy = the 20 KB chunk');
    assert.ok(kb(sizes.totalJs) > 39 && kb(sizes.totalJs) < 43);
    assert.ok(kb(sizes.css) > 1.9 && kb(sizes.css) < 2.2);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('nothing is over the budget for a small build, and what is over is named', () => {
  const small = dist();
  const big = dist({ entryKb: 280, lazyKb: 170, cssKb: 20 }); // entry 560, lazy 170, total 730, css 20
  try {
    assert.deepEqual(exceeded(measure(small).sizes), []);
    assert.deepEqual(exceeded(measure(big).sizes).map((x) => x.name).sort(), ['css', 'entryJs', 'lazyJs', 'totalJs']);
  } finally {
    rmSync(small, { recursive: true, force: true });
    rmSync(big, { recursive: true, force: true });
  }
});

test('the budgets are the ones the documentation states', () => {
  assert.deepEqual(BUDGET_KB, { entryJs: 247, lazyJs: 142, totalJs: 672, css: 9 });
});

test('every budget change has a row in the log of docs/performance.md with a reason and an owner', () => {
  const log = budgetLog(performanceDoc);
  for (const [name, kb] of Object.entries(BUDGET_KB)) {
    const rows = log.filter((row) => row.name === name);
    assert.ok(rows.length > 0, `${name}: no row in the budget log`);
    assert.equal(rows.at(-1).to, kb, `${name}: the budget is ${kb} KB, the last row of the log says ${rows.at(-1).to} KB; add a row`);
  }
  for (const row of log) {
    assert.ok(Object.hasOwn(BUDGET_KB, row.name), `unknown budget ${row.name} in the log`);
    assert.ok(row.reason.length >= 20, `${row.name} ${row.date}: the reason is missing or too short`);
    assert.ok(row.owner.length > 0, `${row.name} ${row.date}: the owner is missing`);
  }
});

test('the log parser reads rows and ignores the rest', () => {
  const md = '## Журнал бюджетов\n\n| Дата | Бюджет | Было | Стало | Причина | Кто |\n| --- | --- | --- | --- | --- | --- |\n| 2026-01-02 | css | 12 | 9 | снижение по измеренному | владелец |\n\n## Дальше\n| 2026-01-03 | css | 1 | 2 | x | y |';
  assert.deepEqual(budgetLog(md), [{ date: '2026-01-02', name: 'css', from: 12, to: 9, reason: 'снижение по измеренному', owner: 'владелец' }]);
});
