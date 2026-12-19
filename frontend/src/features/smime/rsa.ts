import {
  Asn1Error,
  bytesToBigInt,
  expectSequence,
  intOf,
  isUniversal,
  octets,
  oidOf,
  parse,
} from './asn1';
import { SmimeError } from './errors';

/** An RSA private key read from a PKCS#8 structure: what a private-key operation needs. */
export interface RsaPrivateKey {
  n: bigint;
  d: bigint;
  p: bigint;
  q: bigint;
  dp: bigint;
  dq: bigint;
  qi: bigint;
  /** The modulus in bytes, without sign padding. */
  modulus: Uint8Array;
  /** The size of the modulus in bytes. */
  size: number;
}

const OID_RSA = '1.2.840.113549.1.1.1';

export function modPow(base: bigint, exponent: bigint, modulus: bigint): bigint {
  let result = 1n;
  let b = base % modulus;
  let e = exponent;
  while (e > 0n) {
    if (e & 1n) result = (result * b) % modulus;
    e >>= 1n;
    if (e > 0n) b = (b * b) % modulus;
  }
  return result;
}

/** The RSA key of a PKCS#8 `PrivateKeyInfo`. Other kinds of key are `notRsa`. */
export function parsePkcs8Rsa(pkcs8: Uint8Array): RsaPrivateKey {
  try {
    const info = expectSequence(parse(pkcs8));
    const algorithm = expectSequence(info.children[1]);
    if (oidOf(algorithm.children[0]) !== OID_RSA) throw new SmimeError('notRsa');
    const key = expectSequence(parse(octets(info.children[2])));
    const [, n, , d, p, q, dp, dq, qi] = key.children.map((c) =>
      isUniversal(c, 2) ? bytesToBigInt(c.value) : 0n,
    );
    if (intOf(key.children[0]) !== 0 || !n || !d || !p || !q || !dp || !dq || !qi)
      throw new Asn1Error('bad RSA key');
    const modulus = key.children[1]!.value;
    let start = 0;
    while (start < modulus.length - 1 && modulus[start] === 0) start++;
    return {
      n,
      d,
      p,
      q,
      dp,
      dq,
      qi,
      modulus: modulus.subarray(start),
      size: modulus.length - start,
    };
  } catch (e) {
    if (e instanceof SmimeError) throw e;
    throw new SmimeError('badFile');
  }
}

/** The private-key operation `c^d mod n`, by the Chinese remainder theorem. */
export function rsaPrivate(key: RsaPrivateKey, c: bigint): bigint {
  if (c >= key.n) throw new SmimeError('cannotDecrypt');
  const m1 = modPow(c, key.dp, key.p);
  const m2 = modPow(c, key.dq, key.q);
  const h = (key.qi * (((m1 - m2) % key.p) + key.p)) % key.p;
  return m2 + h * key.q;
}

function toBytes(value: bigint, size: number): Uint8Array {
  const out = new Uint8Array(size);
  let v = value;
  for (let i = size - 1; i >= 0; i--) {
    out[i] = Number(v & 0xffn);
    v >>= 8n;
  }
  if (v !== 0n) throw new SmimeError('cannotDecrypt');
  return out;
}

/**
 * RSAES-PKCS1-v1_5 decryption (RFC 8017 section 7.2.2), which the browser's own crypto does not offer but most S/MIME programs use to wrap the key of a message. Every kind
 * of failure is the same `cannotDecrypt`, so that nothing is learned from which check failed. This runs on the user's own key on their own machine, on mail they chose to open.
 */
export function rsaPkcs1Decrypt(key: RsaPrivateKey, encrypted: Uint8Array): Uint8Array {
  if (encrypted.length !== key.size) throw new SmimeError('cannotDecrypt');
  const em = toBytes(rsaPrivate(key, bytesToBigInt(encrypted)), key.size);
  let ok = em[0] === 0 && em[1] === 2;
  let separator = -1;
  for (let i = 2; i < em.length; i++) {
    if (em[i] === 0) {
      separator = i;
      break;
    }
  }
  ok &&= separator >= 10;
  if (!ok) throw new SmimeError('cannotDecrypt');
  return em.slice(separator + 1);
}
