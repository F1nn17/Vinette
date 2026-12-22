import assert from 'node:assert/strict';
import { test } from 'node:test';
import { countLines, isSource, longFiles } from './check-file-size.mjs';

test('counts lines with and without a final line end', () => {
  assert.equal(countLines(''), 0);
  assert.equal(countLines('a\nb\n'), 2);
  assert.equal(countLines('a\nb'), 2);
});

test('looks at hand-written source only', () => {
  assert.ok(isSource('backend/src/Vinette.Core/A.cs'));
  assert.ok(isSource('frontend/src/app/routes.tsx'));
  assert.ok(!isSource('frontend/src/shared/api/schema.d.ts'));
  assert.ok(!isSource('frontend/pnpm-lock.yaml'));
  assert.ok(!isSource('docs/a.ts'));
});

test('names the files over the limit, longest first', () => {
  const file = (path, lines) => ({ path, text: 'x\n'.repeat(lines) });
  assert.deepEqual(longFiles([file('a', 3), file('b', 5), file('c', 2)], 2), [
    { path: 'b', lines: 5 },
    { path: 'a', lines: 3 },
  ]);
});
