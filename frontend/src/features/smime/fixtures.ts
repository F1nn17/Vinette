// Makers of S/MIME material for tests (VIN-270): a key pair and a self-signed certificate made on the spot, a PKCS#12 file around them, an enveloped message for
// them. Nothing here is a fixture file: nothing that looks like a key is ever written to the repository. Only for tests; only the browser's own crypto is used.
import { bytesToBigInt, concat, der, tlv } from './asn1';
import { pkcs12Kdf } from './pkcs12';
import { modPow } from './rsa';

const subtle = () => globalThis.crypto.subtle;
const buf = (b: Uint8Array) => b as unknown as BufferSource;
export const random = (n: number) => globalThis.crypto.getRandomValues(new Uint8Array(n));

export interface Made {
  pkcs8: Uint8Array;
  certificate: Uint8Array;
  /** The public key as SPKI. */
  spki: Uint8Array;
  /** What signs for this key (to check signatures made by the code under test). */
  publicKey: CryptoKey;
}

const text = (tag: number, value: string) => tlv(tag, new TextEncoder().encode(value));
const name = (commonName: string, email: string) =>
  der.seq(
    der.setOf(der.seq(der.oid('2.5.4.3'), der.utf8(commonName))),
    der.setOf(der.seq(der.oid('1.2.840.113549.1.9.1'), text(0x16, email))),
  );

/** A self-signed RSA certificate for `email` (2048 bit). `serial` and the validity are chosen by the test. */
export async function makeIdentity(
  email: string,
  options: {
    commonName?: string;
    serial?: number;
    notBefore?: Date;
    notAfter?: Date;
    subjectKeyId?: boolean;
  } = {},
): Promise<Made> {
  const pair = await subtle().generateKey(
    {
      name: 'RSASSA-PKCS1-v1_5',
      modulusLength: 2048,
      publicExponent: Uint8Array.of(1, 0, 1),
      hash: 'SHA-256',
    },
    true,
    ['sign', 'verify'],
  );
  const spki = new Uint8Array(await subtle().exportKey('spki', pair.publicKey));
  const pkcs8 = new Uint8Array(await subtle().exportKey('pkcs8', pair.privateKey));
  const subject = name(options.commonName ?? 'Test Person', email);
  const extensions = [
    der.seq(der.oid('2.5.29.17'), der.octets(der.seq(tlv(0x81, new TextEncoder().encode(email))))),
    ...(options.subjectKeyId
      ? [der.seq(der.oid('2.5.29.14'), der.octets(der.octets(new Uint8Array(20).fill(7))))]
      : []),
  ];
  const tbs = der.seq(
    der.context(0, der.int(2)),
    der.int(options.serial ?? 4242),
    der.seq(der.oid('1.2.840.113549.1.1.11'), der.null()),
    subject,
    der.seq(
      der.utcTime(options.notBefore ?? new Date('2020-01-01T00:00:00Z')),
      der.utcTime(options.notAfter ?? new Date('2049-01-01T00:00:00Z')),
    ),
    subject,
    spki,
    der.context(3, der.seq(...extensions)),
  );
  const signature = new Uint8Array(
    await subtle().sign('RSASSA-PKCS1-v1_5', pair.privateKey, buf(tbs)),
  );
  const certificate = der.seq(
    tbs,
    der.seq(der.oid('1.2.840.113549.1.1.11'), der.null()),
    tlv(0x03, concat(Uint8Array.of(0), signature)),
  );
  return { pkcs8, certificate, spki, publicKey: pair.publicKey };
}

const SHA256 = { name: 'SHA-256', size: 32, block: 64 };

async function aesCbcEncrypt(
  key: Uint8Array,
  iv: Uint8Array,
  data: Uint8Array,
): Promise<Uint8Array> {
  const k = await subtle().importKey('raw', buf(key), 'AES-CBC', false, ['encrypt']);
  return new Uint8Array(await subtle().encrypt({ name: 'AES-CBC', iv: buf(iv) }, k, buf(data)));
}

/** A modern PKCS#12 file (PBES2 with PBKDF2-SHA256 and AES-256-CBC for the key and the certificates, a SHA-256 MAC), as OpenSSL 3 writes it. */
export async function makeP12(
  made: Made,
  password: string,
  extra: Uint8Array[] = [],
  options: {
    legacy?: boolean;
    /** Iteration counts written into the file in place of the ones used (for files the reader must refuse before it computes anything). */
    declared?: { mac?: number; key?: number };
  } = {},
): Promise<Uint8Array> {
  const salt = random(16);
  const iv = random(16);
  const iterations = 2048;
  const base = await subtle().importKey(
    'raw',
    buf(new TextEncoder().encode(password)),
    'PBKDF2',
    false,
    ['deriveBits'],
  );
  const aesKey = new Uint8Array(
    await subtle().deriveBits(
      { name: 'PBKDF2', hash: 'SHA-256', salt: buf(salt), iterations },
      base,
      256,
    ),
  );
  const encrypt = (data: Uint8Array) => aesCbcEncrypt(aesKey, iv, data);
  // A "legacy" file names the old 3DES protection of Windows and OpenSSL 1 exports; the bytes behind it are not really encrypted that way (the reader must refuse before it tries).
  const pbes2 = options.legacy
    ? der.seq(
        der.oid('1.2.840.113549.1.12.1.3'),
        der.seq(der.octets(salt.subarray(0, 8)), der.int(2048)),
      )
    : der.seq(
        der.oid('1.2.840.113549.1.5.13'),
        der.seq(
          der.seq(
            der.oid('1.2.840.113549.1.5.12'),
            der.seq(
              der.octets(salt),
              der.int(options.declared?.key ?? iterations),
              der.int(32),
              der.seq(der.oid('1.2.840.113549.2.9'), der.null()),
            ),
          ),
          der.seq(der.oid('2.16.840.1.101.3.4.1.42'), der.octets(iv)),
        ),
      );
  const bag = (oid: string, value: Uint8Array) => der.seq(der.oid(oid), der.context(0, value));
  const keyBag = bag(
    '1.2.840.113549.1.12.10.1.2',
    der.seq(pbes2, der.octets(await encrypt(made.pkcs8))),
  );
  const certBag = (cert: Uint8Array) =>
    bag(
      '1.2.840.113549.1.12.10.1.3',
      der.seq(der.oid('1.2.840.113549.1.9.22.1'), der.context(0, der.octets(cert))),
    );
  const certs = der.seq(...[made.certificate, ...extra].map(certBag));
  const authSafe = der.seq(
    der.seq(der.oid('1.2.840.113549.1.7.1'), der.context(0, der.octets(der.seq(keyBag)))),
    der.seq(
      der.oid('1.2.840.113549.1.7.6'),
      der.context(
        0,
        der.seq(
          der.int(0),
          der.seq(der.oid('1.2.840.113549.1.7.1'), pbes2, tlv(0x80, await encrypt(certs))),
        ),
      ),
    ),
  );
  const macSalt = random(8);
  const macKey = await pkcs12Kdf(password, macSalt, 2048, 3, 32, SHA256);
  const hmac = await subtle().importKey(
    'raw',
    buf(macKey),
    { name: 'HMAC', hash: 'SHA-256' },
    false,
    ['sign'],
  );
  const mac = new Uint8Array(await subtle().sign('HMAC', hmac, buf(authSafe)));
  return der.seq(
    der.int(3),
    der.seq(der.oid('1.2.840.113549.1.7.1'), der.context(0, der.octets(authSafe))),
    der.seq(
      der.seq(der.seq(der.oid('2.16.840.1.101.3.4.2.1'), der.null()), der.octets(mac)),
      der.octets(macSalt),
      der.int(options.declared?.mac ?? 2048),
    ),
  );
}

export interface EnvelopeOptions {
  /** `v15` (rsaEncryption, what most programs use) or `oaep` (SHA-1 or SHA-256). */
  wrap?: 'v15' | 'oaep-sha1' | 'oaep-sha256';
  /** The recipient is named by `issuer` and serial number (default) or by `ski` (needs `subjectKeyId` in the certificate). */
  by?: 'issuer' | 'ski';
  /** The cipher: `aes-128-cbc`, `aes-256-cbc` (default) or `des-ede3-cbc` (named only: the browser cannot open it). */
  cipher?: 'aes-128-cbc' | 'aes-256-cbc' | 'des-ede3-cbc';
  /** The envelope is written in BER with indefinite lengths and the content in pieces, as some programs do. */
  ber?: boolean;
}

const CIPHERS = {
  'aes-128-cbc': { oid: '2.16.840.1.101.3.4.1.2', key: 16, iv: 16 },
  'aes-256-cbc': { oid: '2.16.840.1.101.3.4.1.42', key: 32, iv: 16 },
  'des-ede3-cbc': { oid: '1.2.840.113549.3.7', key: 24, iv: 8 },
} as const;

/** The public half of an RSA key from its SPKI: modulus and exponent. */
function rsaPublic(spki: Uint8Array): { n: bigint; e: bigint; size: number } {
  const body = readTlv(spki).content;
  const bits = readTlv(body, readTlv(body).end).content; // the BIT STRING after the algorithm
  const rsa = readTlv(bits.subarray(1));
  const n = readTlv(rsa.content);
  const e = readTlv(rsa.content, n.end);
  let nb = n.content;
  while (nb[0] === 0) nb = nb.subarray(1);
  return { n: bytesToBigInt(nb), e: bytesToBigInt(e.content), size: nb.length };
}

/** RSAES-PKCS1-v1_5 encryption (the other half of what the code under test decrypts). */
function pkcs1Encrypt(spki: Uint8Array, message: Uint8Array): Uint8Array {
  const { n, e, size } = rsaPublic(spki);
  const padding = random(size - 3 - message.length).map((b) => b || 1);
  const em = concat(Uint8Array.of(0, 2), padding, Uint8Array.of(0), message);
  let c = modPow(bytesToBigInt(em), e, n);
  const out = new Uint8Array(size);
  for (let i = size - 1; i >= 0; i--) {
    out[i] = Number(c & 0xffn);
    c >>= 8n;
  }
  return out;
}

async function oaepEncrypt(
  spki: Uint8Array,
  message: Uint8Array,
  hash: 'SHA-1' | 'SHA-256',
): Promise<Uint8Array> {
  const key = await subtle().importKey('spki', buf(spki), { name: 'RSA-OAEP', hash }, false, [
    'encrypt',
  ]);
  return new Uint8Array(await subtle().encrypt({ name: 'RSA-OAEP' }, key, buf(message)));
}

/** An enveloped S/MIME message (`application/pkcs7-mime` content) for the certificate, holding `content`. */
export async function makeEnvelope(
  content: Uint8Array,
  recipient: Made,
  options: EnvelopeOptions = {},
): Promise<Uint8Array> {
  const kind = options.cipher ?? 'aes-256-cbc';
  const cipher = CIPHERS[kind];
  const contentKey = random(cipher.key);
  const iv = random(cipher.iv);
  // The 3DES cipher is only named: the reader must refuse it before looking at the bytes.
  const encrypted =
    kind === 'des-ede3-cbc'
      ? random(content.length + 8)
      : await aesCbcEncrypt(contentKey, iv, content);

  const wrap = options.wrap ?? 'v15';
  const wrapped =
    wrap === 'v15'
      ? pkcs1Encrypt(recipient.spki, contentKey)
      : await oaepEncrypt(recipient.spki, contentKey, wrap === 'oaep-sha1' ? 'SHA-1' : 'SHA-256');
  const sha256 = der.seq(der.oid('2.16.840.1.101.3.4.2.1'), der.null());
  const keyAlgorithm =
    wrap === 'v15'
      ? der.seq(der.oid('1.2.840.113549.1.1.1'), der.null())
      : der.seq(
          der.oid('1.2.840.113549.1.1.7'),
          der.seq(
            ...(wrap === 'oaep-sha1'
              ? []
              : [
                  der.context(0, sha256),
                  der.context(1, der.seq(der.oid('1.2.840.113549.1.1.8'), sha256)),
                ]),
          ),
        );
  const parsed = issuerAndSerial(recipient.certificate);
  const rid =
    options.by === 'ski'
      ? tlv(0x80, new Uint8Array(20).fill(7))
      : der.seq(parsed.issuer, parsed.serialDer);
  const version = options.by === 'ski' ? 2 : 0;
  const recipientInfo = der.seq(der.int(version), rid, keyAlgorithm, der.octets(wrapped));
  const encryptedContent = options.ber
    ? tlv(0xa0, concat(der.octets(encrypted.subarray(0, 16)), der.octets(encrypted.subarray(16))))
    : tlv(0x80, encrypted);
  const envelope = der.seq(
    der.int(version),
    der.set(recipientInfo),
    der.seq(
      der.oid('1.2.840.113549.1.7.1'),
      der.seq(der.oid(cipher.oid), der.octets(iv)),
      encryptedContent,
    ),
  );
  const result = der.seq(der.oid('1.2.840.113549.1.7.3'), der.context(0, envelope));
  return options.ber ? indefinite(result) : result;
}

function readTlv(bytes: Uint8Array, from = 0) {
  let pos = from + 1;
  let length = bytes[pos++]!;
  if (length & 0x80) {
    const count = length & 0x7f;
    length = 0;
    for (let i = 0; i < count; i++) length = length * 256 + bytes[pos++]!;
  }
  return {
    whole: bytes.subarray(from, pos + length),
    content: bytes.subarray(pos, pos + length),
    end: pos + length,
  };
}

/** The issuer and serial number straight from the certificate, with the reader under test kept out of it. */
function issuerAndSerial(certificate: Uint8Array) {
  const tbs = readTlv(readTlv(certificate).content);
  const serial =
    tbs.content[0] === 0xa0 ? readTlv(tbs.content, readTlv(tbs.content).end) : readTlv(tbs.content);
  const algorithm = readTlv(tbs.content, serial.end);
  const issuer = readTlv(tbs.content, algorithm.end);
  return { serialDer: serial.whole, issuer: issuer.whole };
}

/** Rewrites the outermost constructed elements with indefinite lengths (BER), the way streaming encoders do. */
function indefinite(encoded: Uint8Array): Uint8Array {
  const outer = readTlv(encoded);
  const oid = readTlv(outer.content);
  const wrapper = readTlv(outer.content, oid.end); // [0]
  const envelope = readTlv(wrapper.content);
  return concat(
    Uint8Array.of(0x30, 0x80),
    oid.whole,
    Uint8Array.of(0xa0, 0x80),
    Uint8Array.of(0x30, 0x80),
    envelope.content,
    Uint8Array.of(0, 0, 0, 0, 0, 0),
  );
}
