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
  /** The public exponent: blinding and the check of the result need it. */
  e: bigint;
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
    const [, n, e, d, p, q, dp, dq, qi] = key.children.map((c) =>
      isUniversal(c, 2) ? bytesToBigInt(c.value) : 0n,
    );
    if (intOf(key.children[0]) !== 0 || !n || !e || !d || !p || !q || !dp || !dq || !qi)
      throw new Asn1Error('bad RSA key');
    const modulus = key.children[1]!.value;
    let start = 0;
    while (start < modulus.length - 1 && modulus[start] === 0) start++;
    return {
      n,
      e,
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

/** `a⁻¹ mod m` by the extended Euclidean algorithm, or `null` when `a` and `m` are not coprime. */
export function modInverse(a: bigint, m: bigint): bigint | null {
  let [r0, r1] = [m, ((a % m) + m) % m];
  let [t0, t1] = [0n, 1n];
  while (r1 !== 0n) {
    const q = r0 / r1;
    [r0, r1] = [r1, r0 - q * r1];
    [t0, t1] = [t1, t0 - q * t1];
  }
  return r0 === 1n ? ((t0 % m) + m) % m : null;
}

/** The private-key operation `c^d mod n` by the Chinese remainder theorem, on the value as it is. */
function rsaPrivateRaw(key: RsaPrivateKey, c: bigint): bigint {
  const m1 = modPow(c, key.dp, key.p);
  const m2 = modPow(c, key.dq, key.q);
  const h = (key.qi * (((m1 - m2) % key.p) + key.p)) % key.p;
  return m2 + h * key.q;
}

/** A random number below `n` that has an inverse modulo `n`, with the inverse. */
function blindingFactor(n: bigint, size: number): { r: bigint; inverse: bigint } {
  for (;;) {
    const r = bytesToBigInt(globalThis.crypto.getRandomValues(new Uint8Array(size))) % n;
    if (r < 2n) continue;
    const inverse = modInverse(r, n);
    if (inverse !== null) return { r, inverse };
  }
}

/**
 * The private-key operation `c^d mod n`, blinded: the secret exponent is applied not to `c` but to `c·rᵉ` for a fresh random `r`, and the result is multiplied by
 * `r⁻¹`. The BigInt arithmetic of the browser takes time that depends on its operands; blinding makes the operands unknown to anyone who measures. The result is
 * checked (`mᵉ = c`) before it is used, so a fault never gives out a half-correct value.
 */
export function rsaPrivate(key: RsaPrivateKey, c: bigint): bigint {
  if (c >= key.n) throw new SmimeError('cannotDecrypt');
  const { r, inverse } = blindingFactor(key.n, key.size);
  const blinded = (c * modPow(r, key.e, key.n)) % key.n;
  const m = (rsaPrivateRaw(key, blinded) * inverse) % key.n;
  if (modPow(m, key.e, key.n) !== c % key.n) throw new SmimeError('cannotDecrypt');
  return m;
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
  // Every byte is looked at whatever the content, and the outcome is one flag, so the time and the error do not tell where the padding went wrong (Bleichenbacher).
  let separator = 0;
  let found = 0;
  for (let i = 2; i < em.length; i++) {
    const isZero = em[i] === 0 ? 1 : 0;
    const first = isZero & (found ^ 1);
    separator += first * i;
    found |= isZero;
  }
  const valid = (em[0] === 0 ? 1 : 0) & (em[1] === 2 ? 1 : 0) & found & (separator >= 10 ? 1 : 0);
  if (valid !== 1) throw new SmimeError('cannotDecrypt');
  return em.slice(separator + 1);
}
