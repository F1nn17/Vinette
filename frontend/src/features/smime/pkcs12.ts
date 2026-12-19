// Opening a PKCS#12 file (.p12 / .pfx, RFC 7292) in the browser (VIN-270): the user's certificate and its private key. Only what the browser's own crypto can do is
// supported: the password-based encryption of modern files (PBES2 with PBKDF2 and AES), and the MAC of every flavour. The old protection of Windows and OpenSSL 1.x
// exports (3DES, RC2, RC4) is recognised and refused with a message that says what to do; nothing here is sent anywhere.
import {
  Asn1Error,
  bytesEqual,
  concat,
  expectSequence,
  intOf,
  isContext,
  isUniversal,
  octetContent,
  octets,
  oidOf,
  parse,
  type Asn1,
} from './asn1';
import { SmimeError } from './errors';
import { parsePkcs8Rsa } from './rsa';
import { parseCertificate, sameRsaKey, type Certificate } from './x509';

const OID_DATA = '1.2.840.113549.1.7.1';
const OID_ENCRYPTED_DATA = '1.2.840.113549.1.7.6';
const OID_KEY_BAG = '1.2.840.113549.1.12.10.1.1';
const OID_SHROUDED_KEY_BAG = '1.2.840.113549.1.12.10.1.2';
const OID_CERT_BAG = '1.2.840.113549.1.12.10.1.3';
const OID_X509 = '1.2.840.113549.1.9.22.1';
const OID_PBES2 = '1.2.840.113549.1.5.13';
const OID_PBKDF2 = '1.2.840.113549.1.5.12';
const OID_PBMAC1 = '1.2.840.113549.1.5.14';
const PKCS12_PBE_PREFIX = '1.2.840.113549.1.12.1.';
const PBE_PREFIX = '1.2.840.113549.1.5.'; // pbeWithMD5AndDES-CBC and the like

const HMAC_HASHES: Record<string, string> = {
  '1.2.840.113549.2.7': 'SHA-1',
  '1.2.840.113549.2.9': 'SHA-256',
  '1.2.840.113549.2.10': 'SHA-384',
  '1.2.840.113549.2.11': 'SHA-512',
};
const DIGESTS: Record<string, { name: string; size: number; block: number }> = {
  '1.3.14.3.2.26': { name: 'SHA-1', size: 20, block: 64 },
  '2.16.840.1.101.3.4.2.1': { name: 'SHA-256', size: 32, block: 64 },
  '2.16.840.1.101.3.4.2.2': { name: 'SHA-384', size: 48, block: 128 },
  '2.16.840.1.101.3.4.2.3': { name: 'SHA-512', size: 64, block: 128 },
};
const AES: Record<string, number> = {
  '2.16.840.1.101.3.4.1.2': 128,
  '2.16.840.1.101.3.4.1.22': 192,
  '2.16.840.1.101.3.4.1.42': 256,
};

/** What a PKCS#12 file holds that S/MIME uses: the key of the user and the certificate that belongs to it (with the rest of its chain). */
export interface Pkcs12Identity {
  /** The private key as PKCS#8 (RSA). */
  pkcs8: Uint8Array;
  certificate: Certificate;
  /** The other certificates of the file (the chain), without the user's own. */
  chain: Certificate[];
}

const subtle = () => globalThis.crypto.subtle;
const buf = (b: Uint8Array) => b as unknown as BufferSource;

/** The password as PKCS#12 wants it for its own key derivation: UTF-16 big-endian with a terminating zero character. */
function bmpPassword(password: string): Uint8Array {
  const out = new Uint8Array((password.length + 1) * 2);
  for (let i = 0; i < password.length; i++) {
    const c = password.charCodeAt(i);
    out[2 * i] = c >> 8;
    out[2 * i + 1] = c & 0xff;
  }
  return out;
}

/** The key derivation of PKCS#12 (RFC 7292 appendix B). `id` is 1 for a key, 2 for an IV, 3 for a MAC key. */
export async function pkcs12Kdf(
  password: string,
  salt: Uint8Array,
  iterations: number,
  id: number,
  length: number,
  hash: { name: string; size: number; block: number },
): Promise<Uint8Array> {
  const v = hash.block;
  const u = hash.size;
  const repeat = (data: Uint8Array) => {
    if (data.length === 0) return new Uint8Array(0);
    const out = new Uint8Array(v * Math.ceil(data.length / v));
    for (let i = 0; i < out.length; i++) out[i] = data[i % data.length]!;
    return out;
  };
  const d = new Uint8Array(v).fill(id);
  const input = concat(repeat(salt), repeat(bmpPassword(password)));
  const result = new Uint8Array(Math.ceil(length / u) * u);
  for (let block = 0; block < result.length / u; block++) {
    let a: Uint8Array = new Uint8Array(await subtle().digest(hash.name, buf(concat(d, input))));
    for (let r = 1; r < iterations; r++)
      a = new Uint8Array(await subtle().digest(hash.name, buf(a)));
    result.set(a, block * u);
    const b = repeat(a).subarray(0, v);
    for (let j = 0; j < input.length / v; j++) {
      let carry = 1;
      for (let k = v - 1; k >= 0; k--) {
        const sum = input[j * v + k]! + b[k]! + carry;
        input[j * v + k] = sum & 0xff;
        carry = sum >> 8;
      }
    }
  }
  return result.slice(0, length);
}

/** Decrypts what a PBES2 algorithm identifier describes (PBKDF2 and AES-CBC). Anything older is `legacy`; a wrong password shows as `badPassword` through the padding. */
async function decryptPbes2(
  parameters: Asn1,
  password: string,
  data: Uint8Array,
): Promise<Uint8Array> {
  const kdf = expectSequence(parameters.children[0]);
  const scheme = expectSequence(parameters.children[1]);
  if (oidOf(kdf.children[0]) !== OID_PBKDF2) throw new SmimeError('legacy');
  const params = expectSequence(kdf.children[1]);
  const salt = octets(params.children[0]);
  const iterations = intOf(params.children[1]);
  let rest = params.children.slice(2);
  if (rest[0] && isUniversal(rest[0], 2)) rest = rest.slice(1); // key length: implied by the cipher
  const prf = rest[0] ? oidOf(expectSequence(rest[0]).children[0]) : '1.2.840.113549.2.7';
  const hash = HMAC_HASHES[prf];
  const bits = AES[oidOf(scheme.children[0])];
  if (!hash || !bits || iterations < 1 || iterations > 10_000_000) throw new SmimeError('legacy');
  const base = await subtle().importKey(
    'raw',
    buf(new TextEncoder().encode(password)),
    'PBKDF2',
    false,
    ['deriveBits'],
  );
  const keyBytes = await subtle().deriveBits(
    { name: 'PBKDF2', hash, salt: buf(salt), iterations },
    base,
    bits,
  );
  const key = await subtle().importKey('raw', keyBytes, 'AES-CBC', false, ['decrypt']);
  try {
    return new Uint8Array(
      await subtle().decrypt(
        { name: 'AES-CBC', iv: buf(octets(scheme.children[1])) },
        key,
        buf(data),
      ),
    );
  } catch {
    throw new SmimeError('badPassword');
  }
}

async function decryptWith(
  algorithm: Asn1,
  password: string,
  data: Uint8Array,
): Promise<Uint8Array> {
  const oid = oidOf(algorithm.children[0]);
  if (oid === OID_PBES2) return decryptPbes2(expectSequence(algorithm.children[1]), password, data);
  if (oid.startsWith(PKCS12_PBE_PREFIX) || oid.startsWith(PBE_PREFIX))
    throw new SmimeError('legacy');
  throw new SmimeError('badFile');
}

interface Bags {
  keys: Uint8Array[];
  certificates: Certificate[];
}

async function readBags(contents: Uint8Array, password: string, bags: Bags): Promise<void> {
  for (const bag of expectSequence(parse(contents)).children) {
    const id = oidOf(bag.children[0]);
    const value = bag.children[1];
    if (!value || !isContext(value, 0)) throw new Asn1Error('bad bag');
    const inner = value.children[0]!;
    if (id === OID_KEY_BAG) {
      bags.keys.push(inner.raw);
    } else if (id === OID_SHROUDED_KEY_BAG) {
      const shrouded = expectSequence(inner);
      bags.keys.push(
        await decryptWith(
          expectSequence(shrouded.children[0]),
          password,
          octets(shrouded.children[1]),
        ),
      );
    } else if (id === OID_CERT_BAG) {
      const certBag = expectSequence(inner);
      if (oidOf(certBag.children[0]) === OID_X509) {
        bags.certificates.push(parseCertificate(octets(certBag.children[1]!.children[0])));
      }
    }
  }
}

async function checkMac(pfx: Asn1, authSafe: Uint8Array, password: string): Promise<void> {
  const macData = pfx.children[2];
  if (!macData) return;
  const mac = expectSequence(macData);
  const digestInfo = expectSequence(mac.children[0]);
  const algorithm = expectSequence(digestInfo.children[0]);
  const algorithmOid = oidOf(algorithm.children[0]);
  if (algorithmOid === OID_PBMAC1) throw new SmimeError('legacy');
  const hash = DIGESTS[algorithmOid];
  if (!hash) throw new SmimeError('badFile');
  const salt = octets(mac.children[1]);
  const iterations = mac.children[2] ? intOf(mac.children[2]) : 1;
  if (iterations < 1 || iterations > 10_000_000) throw new SmimeError('badFile');
  const key = await pkcs12Kdf(password, salt, iterations, 3, hash.size, hash);
  const hmacKey = await subtle().importKey(
    'raw',
    buf(key),
    { name: 'HMAC', hash: hash.name },
    false,
    ['sign'],
  );
  const expected = new Uint8Array(await subtle().sign('HMAC', hmacKey, buf(authSafe)));
  if (!bytesEqual(expected, octets(digestInfo.children[1]))) throw new SmimeError('badPassword');
}

/**
 * Opens a .p12 / .pfx file: checks the password by the MAC, decrypts what is encrypted, and finds the RSA key and the certificate that belongs to it. Throws
 * {@link SmimeError}: `badFile`, `badPassword`, `legacy` (3DES, RC2 or RC4 protection), `notRsa`, `noCertificate`.
 */
export async function openPkcs12(file: Uint8Array, password: string): Promise<Pkcs12Identity> {
  try {
    const pfx = expectSequence(parse(file));
    const authSafeInfo = expectSequence(pfx.children[1]);
    if (oidOf(authSafeInfo.children[0]) !== OID_DATA) throw new SmimeError('badFile');
    const authSafe = octetContent(authSafeInfo.children[1]!.children[0]!);
    await checkMac(pfx, authSafe, password);
    const bags: Bags = { keys: [], certificates: [] };
    for (const info of expectSequence(parse(authSafe)).children) {
      const type = oidOf(info.children[0]);
      const content = info.children[1]?.children[0];
      if (!content) continue;
      if (type === OID_DATA) {
        await readBags(octetContent(content), password, bags);
      } else if (type === OID_ENCRYPTED_DATA) {
        const encrypted = expectSequence(content.children[1]);
        const algorithm = expectSequence(encrypted.children[1]);
        const data = encrypted.children[2];
        if (!data) throw new Asn1Error('no data');
        await readBags(await decryptWith(algorithm, password, octetContent(data)), password, bags);
      }
    }
    const pkcs8 = bags.keys[0];
    if (!pkcs8) throw new SmimeError('noCertificate');
    const key = parsePkcs8Rsa(pkcs8);
    const certificate = bags.certificates.find((c) => sameRsaKey(c, key.modulus));
    if (!certificate) throw new SmimeError('noCertificate');
    return { pkcs8, certificate, chain: bags.certificates.filter((c) => c !== certificate) };
  } catch (e) {
    if (e instanceof SmimeError) throw e;
    throw new SmimeError('badFile');
  }
}
