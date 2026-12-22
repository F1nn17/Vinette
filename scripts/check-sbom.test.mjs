import assert from 'node:assert/strict';
import { test } from 'node:test';
import { checkCycloneDx, checkSpdx, MIN_COMPONENTS } from './check-sbom.mjs';

const many = (n, make) => Array.from({ length: n }, (_, i) => make(i));
const spdx = (over = {}) => ({ spdxVersion: 'SPDX-2.3', SPDXID: 'SPDXRef-DOCUMENT', packages: many(MIN_COMPONENTS, (i) => ({ name: `p${i}` })), ...over });
const cdx = (over = {}) => ({ bomFormat: 'CycloneDX', specVersion: '1.6', components: many(MIN_COMPONENTS, (i) => ({ name: `c${i}` })), ...over });

test('a complete SPDX document has no problems', () => {
  assert.deepEqual(checkSpdx(JSON.stringify(spdx())), []);
});

test('a complete CycloneDX document has no problems', () => {
  assert.deepEqual(checkCycloneDx(JSON.stringify(cdx())), []);
});

test('text that is not JSON is a problem in both formats', () => {
  assert.equal(checkSpdx('Error: no such image').length, 1);
  assert.equal(checkCycloneDx('').length, 1);
});

test('an empty list of components is a problem', () => {
  assert.match(checkSpdx(JSON.stringify(spdx({ packages: [] }))).join(), /0 packages/);
  assert.match(checkCycloneDx(JSON.stringify(cdx({ components: [] }))).join(), /0 components/);
});

test('a document of another format is a problem', () => {
  assert.match(checkSpdx(JSON.stringify(cdx())).join(), /spdxVersion/);
  assert.match(checkCycloneDx(JSON.stringify(spdx())).join(), /bomFormat/);
});
