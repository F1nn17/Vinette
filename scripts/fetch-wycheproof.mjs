#!/usr/bin/env node
// Loads the RSAES-PKCS1-v1_5 test vectors of Project Wycheproof (https://github.com/C2SP/wycheproof, Apache-2.0) into a folder, for the S/MIME tests (VIN-278):
//   node scripts/fetch-wycheproof.mjs <folder>   then   WYCHEPROOF_DIR=<folder> pnpm test src/features/smime/rsa.test.ts   (in frontend/)
// The files hold private keys of the vectors, so they are not kept in the repository (a secret scanner would rightly stop them); load them outside of it.
import { mkdir, writeFile } from "node:fs/promises";
import { join } from "node:path";

const folder = process.argv[2];
if (!folder) {
  console.error("Usage: node scripts/fetch-wycheproof.mjs <folder>");
  process.exit(2);
}
await mkdir(folder, { recursive: true });
for (const bits of [2048, 3072, 4096]) {
  const name = `rsa_pkcs1_${bits}_test.json`;
  const response = await fetch(
    `https://raw.githubusercontent.com/C2SP/wycheproof/main/testvectors_v1/${name}`,
  );
  if (!response.ok) throw new Error(`${name}: HTTP ${response.status}`);
  await writeFile(
    join(folder, name),
    Buffer.from(await response.arrayBuffer()),
  );
  console.log(`loaded ${name}`);
}
