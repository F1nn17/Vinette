// @vitest-environment node
/// <reference types="node" />
// The hand-written RSA of S/MIME (VIN-278): blinding, the check of the padding, and the published test vectors of Project Wycheproof (Apache-2.0, not kept in the
// repository: the files carry private keys, so they are read from the folder in WYCHEPROOF_DIR when it is set; `node scripts/fetch-wycheproof.mjs <folder>` loads them).
// With the variable set, a missing file is a failure, not a skip (VIN-314); the nightly job of long-tests.yml sets it.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { beforeAll, describe, expect, it } from 'vitest';
import { bytesToBigInt } from './asn1';
import { SmimeError } from './errors';
import { makeIdentity, random } from './fixtures';
import {
  modInverse,
  modPow,
  parsePkcs8Rsa,
  rsaPkcs1Decrypt,
  rsaPrivate,
  type RsaPrivateKey,
} from './rsa';

const fromHex = (value: string) =>
  Uint8Array.from(value.match(/../g) ?? [], (h) => parseInt(h, 16));
const toBig = (bytes: Uint8Array) => bytesToBigInt(bytes);

function bytesOf(value: bigint, size: number): Uint8Array {
  const out = new Uint8Array(size);
  for (let i = size - 1, v = value; i >= 0; i--, v >>= 8n) out[i] = Number(v & 0xffn);
  return out;
}

/** The public operation for the tests: `em^e mod n` as bytes. */
const encryptRaw = (key: RsaPrivateKey, em: Uint8Array) =>
  bytesOf(modPow(toBig(em), key.e, key.n), key.size);

/** `00 02 <padding> 00 <message>` with the given padding bytes. */
function padded(key: RsaPrivateKey, message: Uint8Array, padding: Uint8Array): Uint8Array {
  const em = new Uint8Array(key.size);
  em[1] = 2;
  em.set(padding, 2);
  em[2 + padding.length] = 0;
  em.set(message, 3 + padding.length);
  return em;
}

const nonZero = (n: number) => random(n).map((b) => b || 1);

let key: RsaPrivateKey;

beforeAll(async () => {
  key = parsePkcs8Rsa((await makeIdentity('rsa@example.org')).pkcs8);
}, 60_000);

describe('the private-key operation', () => {
  it('reads the public exponent of the key', () => {
    expect(key.e).toBe(65537n);
  });

  it('gives what the plain exponentiation gives, with the blinding in between', () => {
    for (let i = 0; i < 5; i++) {
      const c = toBig(random(key.size)) % key.n;
      expect(rsaPrivate(key, c)).toBe(modPow(c, key.d, key.n));
    }
    expect(rsaPrivate(key, 0n)).toBe(0n);
    expect(rsaPrivate(key, 1n)).toBe(1n);
    expect(rsaPrivate(key, key.n - 1n)).toBe(key.n - 1n);
  });

  it('refuses a value that is not below the modulus', () => {
    expect(() => rsaPrivate(key, key.n)).toThrow(SmimeError);
    expect(() => rsaPrivate(key, key.n + 5n)).toThrow(SmimeError);
  });

  it('refuses to give out a wrong result when a part of the key is damaged (a fault)', () => {
    const damaged: RsaPrivateKey = { ...key, dq: key.dq + 2n };
    expect(() => rsaPrivate(damaged, toBig(random(key.size)) % key.n)).toThrow(SmimeError);
  });
});

describe('the modular inverse', () => {
  it('inverts what is coprime and says null for what is not', () => {
    expect((3n * modInverse(3n, 7n)!) % 7n).toBe(1n);
    expect(modInverse(4n, 8n)).toBeNull();
    expect(modInverse(0n, 7n)).toBeNull();
    const r = toBig(random(key.size)) % key.n;
    const inverse = modInverse(r, key.n);
    if (inverse !== null) expect((r * inverse) % key.n).toBe(1n);
  });
});

describe('PKCS#1 v1.5 decryption', () => {
  const message = new TextEncoder().encode('session key 0123');

  it('opens a correct block, also with an empty message', () => {
    const good = encryptRaw(key, padded(key, message, nonZero(key.size - 3 - message.length)));
    expect(rsaPkcs1Decrypt(key, good)).toEqual(message);
    const empty = encryptRaw(key, padded(key, new Uint8Array(0), nonZero(key.size - 3)));
    expect(rsaPkcs1Decrypt(key, empty)).toEqual(new Uint8Array(0));
  });

  it('keeps the message that itself holds zero bytes: the first zero ends the padding', () => {
    const tricky = Uint8Array.of(0, 1, 0, 2, 0);
    const block = encryptRaw(key, padded(key, tricky, nonZero(key.size - 3 - tricky.length)));
    expect(rsaPkcs1Decrypt(key, block)).toEqual(tricky);
  });

  const mistakes: [string, () => Uint8Array][] = [
    [
      'the first byte is not 0',
      () => {
        const em = padded(key, message, nonZero(key.size - 3 - message.length));
        em[0] = 1;
        return em;
      },
    ],
    [
      'the second byte is not 2',
      () => {
        const em = padded(key, message, nonZero(key.size - 3 - message.length));
        em[1] = 1;
        return em;
      },
    ],
    ['the padding is shorter than 8 bytes', () => padded(key, message, nonZero(7))],
    [
      'there is no zero after the padding',
      () => {
        const em = new Uint8Array(key.size);
        em[1] = 2;
        em.set(nonZero(key.size - 2), 2);
        return em;
      },
    ],
  ];

  it.each(mistakes)('is refused the same way when %s', (_label, make) => {
    const block = encryptRaw(key, make());
    let error: unknown;
    try {
      rsaPkcs1Decrypt(key, block);
    } catch (e) {
      error = e;
    }
    expect(error).toBeInstanceOf(SmimeError);
    expect(error).toMatchObject({ kind: 'cannotDecrypt', message: expect.any(String) });
  });

  it('gives one and the same error whatever is wrong', () => {
    const texts = new Set<string>();
    for (const [, make] of mistakes) {
      try {
        rsaPkcs1Decrypt(key, encryptRaw(key, make()));
      } catch (e) {
        texts.add(`${(e as SmimeError).kind}:${(e as Error).message}`);
      }
    }
    try {
      rsaPkcs1Decrypt(key, random(key.size - 1));
    } catch (e) {
      texts.add(`${(e as SmimeError).kind}:${(e as Error).message}`);
    }
    expect(texts.size).toBe(1);
  });
});

// The published vectors: valid messages are given back, every invalid block is refused with `cannotDecrypt` and nothing else.
interface Vector {
  tcId: number;
  comment: string;
  msg: string;
  ct: string;
  result: 'valid' | 'invalid' | 'acceptable';
}
interface Group {
  privateKeyPkcs8: string;
  tests: Vector[];
}

const folder = process.env.WYCHEPROOF_DIR;
describe.skipIf(!folder)('the test vectors of Project Wycheproof (RSAES-PKCS1-v1_5)', () => {
  for (const bits of [2048, 3072, 4096]) {
    it(`${bits}-bit keys`, () => {
      const name = `rsa_pkcs1_${bits}_test.json`;
      // Throws when the file is not there: a folder that was asked for and not loaded must not pass.
      const data = JSON.parse(readFileSync(join(folder!, name), 'utf8')) as {
        numberOfTests: number;
        testGroups: Group[];
      };
      let count = 0;
      for (const group of data.testGroups) {
        const groupKey = parsePkcs8Rsa(fromHex(group.privateKeyPkcs8));
        for (const test of group.tests) {
          count++;
          const label = `tcId ${test.tcId}: ${test.comment}`;
          let out: Uint8Array | undefined;
          let error: unknown;
          try {
            out = rsaPkcs1Decrypt(groupKey, fromHex(test.ct));
          } catch (e) {
            error = e;
          }
          if (test.result === 'valid') {
            expect(error, label).toBeUndefined();
            expect(out, label).toEqual(fromHex(test.msg));
          } else if (test.result === 'invalid') {
            expect(out, label).toBeUndefined();
            expect(error, label).toBeInstanceOf(SmimeError);
            expect((error as SmimeError).kind, label).toBe('cannotDecrypt');
          }
        }
      }
      console.log(`Wycheproof ${name}: ${count} vectors checked`);
      expect(count).toBeGreaterThan(50);
      expect(count).toBe(data.numberOfTests);
    });
  }
});
