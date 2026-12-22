import assert from 'node:assert/strict';
import { test } from 'node:test';
import { compare, mergeCoverage, parseCobertura, projectCoverage, projectOf, toMarkdown, TOLERANCE } from './coverage-ratchet.mjs';

const xml = (file, lines) => {
  const [pkg, name] = file.split('|');
  return `<coverage><packages><package name="${pkg}"><classes><class name="X" filename="X"><lines>${lines
    .map(([n, h]) => `<line number="${n}" hits="${h}" branch="False" />`)
    .join('')}</lines></class></classes></package></packages></coverage>`.replace('filename="X"', `filename="${name}"`);
};

test('parses lines and hits per file', () => {
  const parsed = parseCobertura(xml('Vinette.Core|Sub\\A.cs', [[1, 3], [2, 0]]));
  assert.deepEqual([...parsed.get('Vinette.Core|Sub/A.cs')], [[1, 3], [2, 0]]);
});

test('a line hit by any run is covered', () => {
  const file = 'Vinette.Core|A.cs';
  const merged = mergeCoverage([parseCobertura(xml(file, [[1, 1], [2, 0]])), parseCobertura(xml(file, [[1, 0], [2, 2]]))]);
  assert.deepEqual(projectCoverage(merged), { 'Vinette.Core': 100 });
});

test('only product projects are counted', () => {
  assert.equal(projectOf('Vinette.Mail|Imap/X.cs'), 'Vinette.Mail');
  assert.equal(projectOf('Vinette.Core.Tests|X.cs'), null);
  assert.equal(projectOf('Vinette.TestSupport|X.cs'), null);
  assert.equal(projectOf('Docker.DotNet|X.cs'), null);
});

test('computes the share per project', () => {
  const merged = mergeCoverage([
    parseCobertura(xml('Vinette.Core|A.cs', [[1, 1], [2, 0], [3, 0], [4, 1]])),
    parseCobertura(xml('Vinette.Api|B.cs', [[1, 0]])),
  ]);
  assert.deepEqual(projectCoverage(merged), { 'Vinette.Api': 0, 'Vinette.Core': 50 });
});

test('fails below the floor, passes within the tolerance and above', () => {
  const baseline = { a: 80, b: 70, c: 60, gone: 50 };
  const { failures, raised, rows } = compare({ a: 80 - TOLERANCE + 0.05, b: 75, c: 50, fresh: 10 }, baseline);
  assert.equal(failures.length, 2);
  assert.match(failures[0], /^c: 50% is below the floor 60%/);
  assert.match(failures[1], /^gone: no coverage was measured/);
  assert.deepEqual(raised, { b: 75, fresh: 10 });
  assert.deepEqual(rows.map((r) => r.status), ['ok', 'up', 'below', 'new']);
});

test('renders a table', () => {
  assert.match(toMarkdown('T', [{ name: 'a', value: 1, floor: undefined, status: 'new' }]), /\| a \| 1% \| — \| new \|/);
});

test('a file named differently by two reports is counted once', () => {
  const report = (source, filename, hits) =>
    `<coverage><sources>${source.map((s) => `<source>${s}</source>`).join('')}</sources><packages><package name="Vinette.Core"><classes><class name="X" filename="${filename}"><lines><line number="1" hits="${hits}" /></lines></class></classes></package></packages></coverage>`;
  const merged = mergeCoverage([
    parseCobertura(report(['/_/src/', '/repo/backend/'], 'src/Vinette.Core/Mail/Mbox.cs', 0)),
    parseCobertura(report(['/repo/backend/src/Vinette.Core/'], 'Mail/Mbox.cs', 1)),
  ]);
  assert.deepEqual([...merged.keys()], ['Vinette.Core|Mail/Mbox.cs']);
  assert.deepEqual(projectCoverage(merged), { 'Vinette.Core': 100 });
});
