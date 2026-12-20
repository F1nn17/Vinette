import assert from 'node:assert/strict';
import { test } from 'node:test';
import { analyse, toMarkdown } from './check-nuget-audit.mjs';

const project = (packages, problems) => ({
  path: 'p.csproj',
  ...(problems ? { problems } : {}),
  frameworks: [{ framework: 'net11.0', transitivePackages: packages }],
});

test('a clean report passes', () => {
  assert.deepEqual(analyse({ projects: [{ path: 'a' }, { path: 'b' }] }).failures, []);
});

test('high and critical advisories fail, moderate and low are listed only', () => {
  const report = {
    projects: [
      project([
        { id: 'A', resolvedVersion: '1.0', vulnerabilities: [{ severity: 'Moderate', advisoryurl: 'u1' }] },
        { id: 'B', resolvedVersion: '2.0', vulnerabilities: [{ severity: 'High', advisoryurl: 'u2' }] },
        { id: 'C', resolvedVersion: '3.0', vulnerabilities: [{ severity: 'Critical', advisoryurl: 'u3' }] },
      ]),
    ],
  };
  const result = analyse(report);
  assert.equal(result.advisories.length, 3);
  assert.deepEqual(result.failures, ['B 2.0: High advisory u2', 'C 3.0: Critical advisory u3']);
  assert.match(toMarkdown(result), /\| A \| 1.0 \| Moderate \| u1 \|/);
});

test('a problem of the tool or an empty report fails closed', () => {
  assert.deepEqual(analyse({ projects: [{ path: 'a', problems: [{ level: 'error', text: 'unreachable source' }] }] }).failures, ['the tool reported a error: unreachable source']);
  assert.deepEqual(analyse({ projects: [] }).failures, ['the report lists no project']);
  assert.deepEqual(analyse({}).failures, ['the report lists no project']);
});
