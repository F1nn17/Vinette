import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { COMMIT, FILES, load } from "./fetch-wycheproof.mjs";

const body = Buffer.from('{"testGroups":[]}');
const sum = createHash("sha256").update(body).digest("hex");
const get = async () => new Response(body);

async function inFolder(run) {
  const folder = mkdtempSync(join(tmpdir(), "wycheproof-"));
  try {
    await run(folder);
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
}

test("pins a full commit and a SHA-256 for each of the three key sizes", () => {
  assert.match(COMMIT, /^[0-9a-f]{40}$/);
  assert.deepEqual(
    Object.keys(FILES),
    [2048, 3072, 4096].map((bits) => `rsa_pkcs1_${bits}_test.json`),
  );
  for (const value of Object.values(FILES))
    assert.match(value, /^[0-9a-f]{64}$/);
});

test("writes a file whose sum is the pinned one, loaded from the pinned commit", () =>
  inFolder(async (folder) => {
    const urls = [];
    await load(folder, {
      files: { "a.json": sum },
      get: (url) => (urls.push(url), get()),
    });
    assert.ok(existsSync(join(folder, "a.json")));
    assert.ok(urls[0].includes(`/${COMMIT}/`));
  }));

test("fails and writes nothing when the sum differs", () =>
  inFolder(async (folder) => {
    await assert.rejects(
      load(folder, { files: { "a.json": "0".repeat(64) }, get }),
      /a\.json: SHA-256/,
    );
    assert.ok(!existsSync(join(folder, "a.json")));
  }));

test("fails on an HTTP error", () =>
  inFolder(async (folder) => {
    await assert.rejects(
      load(folder, {
        files: { "a.json": sum },
        get: async () => new Response("", { status: 404 }),
      }),
      /HTTP 404/,
    );
  }));
