import assert from 'node:assert/strict';
import { test } from 'node:test';
import { renderThirdParty } from './third-party.mjs';

test('the list is sorted by ecosystem (npm, then NuGet), name and version, and a package that appears twice is listed once', () => {
  const text = renderThirdParty([
    { ecosystem: 'npm', name: 'react', version: '19.0.0', license: 'MIT' },
    { ecosystem: 'nuget', name: 'MailKit', version: '4.0.0', license: 'MIT' },
    { ecosystem: 'npm', name: 'react', version: '19.0.0', license: 'MIT' },
    { ecosystem: 'npm', name: 'react', version: '9.0.0', license: 'MIT' },
    { ecosystem: 'npm', name: 'clsx', version: '2.1.0', license: 'MIT' },
  ]);
  const rows = text.split('\n').filter((line) => line.startsWith('| ') && !line.startsWith('| Ecosystem') && !line.startsWith('| ---'));
  assert.deepEqual(rows, [
    '| npm | clsx | 2.1.0 | MIT |',
    '| npm | react | 9.0.0 | MIT |',
    '| npm | react | 19.0.0 | MIT |',
    '| NuGet | MailKit | 4.0.0 | MIT |',
  ]);
});

test('the output does not depend on the order of the input', () => {
  const a = { ecosystem: 'npm', name: 'a', version: '1', license: 'MIT' };
  const b = { ecosystem: 'nuget', name: 'b', version: '1', license: 'Apache-2.0' };
  assert.equal(renderThirdParty([a, b]), renderThirdParty([b, a]));
});
