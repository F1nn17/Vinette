#!/usr/bin/env node
// Loads the RSAES-PKCS1-v1_5 test vectors of Project Wycheproof (https://github.com/C2SP/wycheproof, Apache-2.0) into a folder, for the S/MIME tests (VIN-278):
//   node scripts/fetch-wycheproof.mjs <folder>   then   WYCHEPROOF_DIR=<folder> pnpm vitest run src/features/smime/rsa.test.ts   (in frontend/)
// The files hold private keys of the vectors, so they are not kept in the repository (a secret scanner would rightly stop them); load them outside of it.
// The commit and the SHA-256 of every file are pinned (VIN-314): what is not byte for byte what was reviewed is an error and is not written.
// To move to newer vectors, change COMMIT, run `sha256sum` over the new files and put the sums here.
import { createHash } from "node:crypto";
import { mkdir, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

export const COMMIT = "cb2308fa39a7451e03405ef4796d62dc9924d82d";

export const FILES = {
  "rsa_pkcs1_2048_test.json":
    "28466c4390f1f8943754a990ba36397ebbac628117d91b57f87e1ba200b932f3",
  "rsa_pkcs1_3072_test.json":
    "c85a9f9d431789e1b9243bdc7d71bf0160ee5a5b40be2e1ada892b98e21eb4ab",
  "rsa_pkcs1_4096_test.json":
    "80046c2964ff551e054cdd5bb7c1d2c3758b1a0225b1a5b3bd6ace8ee0a7219b",
};

export function verify(name, bytes, expected) {
  const actual = createHash("sha256").update(bytes).digest("hex");
  if (actual !== expected)
    throw new Error(`${name}: SHA-256 is ${actual}, expected ${expected}`);
}

export async function load(folder, { files = FILES, get = fetch } = {}) {
  await mkdir(folder, { recursive: true });
  for (const [name, sum] of Object.entries(files)) {
    const response = await get(
      `https://raw.githubusercontent.com/C2SP/wycheproof/${COMMIT}/testvectors_v1/${name}`,
    );
    if (!response.ok) throw new Error(`${name}: HTTP ${response.status}`);
    const bytes = Buffer.from(await response.arrayBuffer());
    verify(name, bytes, sum);
    await writeFile(join(folder, name), bytes);
    console.log(`loaded ${name} (${sum})`);
  }
}

if (
  process.argv[1] &&
  resolve(process.argv[1]) === fileURLToPath(import.meta.url)
) {
  const folder = process.argv[2];
  if (!folder) {
    console.error("Usage: node scripts/fetch-wycheproof.mjs <folder>");
    process.exit(2);
  }
  await load(folder);
}
