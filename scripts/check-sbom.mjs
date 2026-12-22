#!/usr/bin/env node
// The SBOMs of the image are what they should be (VIN-303): the dry run of the release and the release itself make one list of components in two formats,
// and an empty or broken file is as bad as none. Usage: node scripts/check-sbom.mjs SPDX.json CYCLONEDX.json
// The pure functions are tested in check-sbom.test.mjs.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

/** An image of an ASP.NET application has hundreds of packages; below this the list is certainly not the list of the image. */
export const MIN_COMPONENTS = 20;

/** Problems of an SPDX JSON document (an empty list is a good one). */
export function checkSpdx(text) {
  let doc;
  try {
    doc = JSON.parse(text);
  } catch {
    return ['SPDX: not a JSON document'];
  }
  const problems = [];
  if (typeof doc.spdxVersion !== 'string' || !doc.spdxVersion.startsWith('SPDX-')) problems.push('SPDX: no spdxVersion');
  if (!doc.SPDXID) problems.push('SPDX: no SPDXID');
  const count = Array.isArray(doc.packages) ? doc.packages.length : 0;
  if (count < MIN_COMPONENTS) problems.push(`SPDX: ${count} packages, at least ${MIN_COMPONENTS} expected`);
  return problems;
}

/** Problems of a CycloneDX JSON document. */
export function checkCycloneDx(text) {
  let doc;
  try {
    doc = JSON.parse(text);
  } catch {
    return ['CycloneDX: not a JSON document'];
  }
  const problems = [];
  if (doc.bomFormat !== 'CycloneDX') problems.push('CycloneDX: bomFormat is not CycloneDX');
  if (!doc.specVersion) problems.push('CycloneDX: no specVersion');
  const count = Array.isArray(doc.components) ? doc.components.length : 0;
  if (count < MIN_COMPONENTS) problems.push(`CycloneDX: ${count} components, at least ${MIN_COMPONENTS} expected`);
  return problems;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [spdx, cyclonedx] = process.argv.slice(2);
  if (!spdx || !cyclonedx) {
    console.error('usage: check-sbom.mjs SPDX.json CYCLONEDX.json');
    process.exit(2);
  }
  const problems = [...checkSpdx(readFileSync(spdx, 'utf8')), ...checkCycloneDx(readFileSync(cyclonedx, 'utf8'))];
  if (problems.length > 0) {
    for (const p of problems) console.error(p);
    process.exit(1);
  }
  console.log('SBOMs checked: SPDX and CycloneDX both list the components of the image.');
}
