// S/MIME messages in the browser (VIN-270, RFC 5652 / RFC 8551): opening an enveloped (encrypted) message with the certificate key of the user, and signing a message
// with it. RSA only. The key never leaves this module as anything but the result of the operation; nothing here is sent anywhere. What cannot be done with the
// browser's own crypto and a few lines of arithmetic (3DES and RC2 content encryption, elliptic-curve keys, key agreement) is refused as `cannotDecrypt`.
import {
  Asn1Error,
  bytesEqual,
  concat,
  der,
  expectSequence,
  isContext,
  isUniversal,
  magnitude,
  octetContent,
  octets,
  oidOf,
  parse,
  tlv,
  type Asn1,
} from './asn1';
import { SmimeError } from './errors';
import type { Pkcs12Identity } from './pkcs12';
import { parsePkcs8Rsa, rsaPkcs1Decrypt } from './rsa';
import type { Certificate } from './x509';

const OID_ENVELOPED_DATA = '1.2.840.113549.1.7.3';
const OID_RSA = '1.2.840.113549.1.1.1';
const OID_OAEP = '1.2.840.113549.1.1.7';
const OID_MGF1 = '1.2.840.113549.1.1.8';
const OID_P_SPECIFIED = '1.2.840.113549.1.1.9';
const OID_SHA256_RSA = '1.2.840.113549.1.1.11';
const OID_DATA = '1.2.840.113549.1.7.1';
const OID_SIGNED_DATA = '1.2.840.113549.1.7.2';
const OID_SHA256 = '2.16.840.1.101.3.4.2.1';
const OID_CONTENT_TYPE = '1.2.840.113549.1.9.3';
const OID_MESSAGE_DIGEST = '1.2.840.113549.1.9.4';
const OID_SIGNING_TIME = '1.2.840.113549.1.9.5';
const AES: Record<string, number> = {
  '2.16.840.1.101.3.4.1.2': 16,
  '2.16.840.1.101.3.4.1.22': 24,
  '2.16.840.1.101.3.4.1.42': 32,
};
const OAEP_HASHES: Record<string, string> = {
  '1.3.14.3.2.26': 'SHA-1',
  '2.16.840.1.101.3.4.2.1': 'SHA-256',
  '2.16.840.1.101.3.4.2.2': 'SHA-384',
  '2.16.840.1.101.3.4.2.3': 'SHA-512',
};

const subtle = () => globalThis.crypto.subtle;
const buf = (b: Uint8Array) => b as unknown as BufferSource;

/** Whether the recipient identifier of a message names this certificate: its issuer and serial number, or its subject key identifier. */
function names(recipient: Asn1, own: Certificate): boolean {
  if (isUniversal(recipient, 16)) {
    return (
      bytesEqual(recipient.children[0]!.raw, own.issuer) &&
      bytesEqual(magnitude(recipient.children[1]!.value), own.serial)
    );
  }
  return (
    isContext(recipient, 0) &&
    own.subjectKeyId !== null &&
    bytesEqual(recipient.value, own.subjectKeyId)
  );
}

async function unwrapKey(
  algorithm: Asn1,
  encryptedKey: Uint8Array,
  pkcs8: Uint8Array,
): Promise<Uint8Array> {
  const oid = oidOf(algorithm.children[0]);
  if (oid === OID_RSA) return rsaPkcs1Decrypt(parsePkcs8Rsa(pkcs8), encryptedKey);
  if (oid === OID_OAEP) {
    let hash = 'SHA-1';
    const parameters = algorithm.children[1];
    for (const field of parameters && isUniversal(parameters, 16) ? parameters.children : []) {
      const inner = field.children[0];
      if (isContext(field, 0) && inner) hash = OAEP_HASHES[oidOf(inner.children[0])] ?? '';
      if (isContext(field, 1) && inner) {
        // The mask generation must use the same hash: that is all the browser's crypto does.
        const mgfHash = inner.children[1]
          ? OAEP_HASHES[oidOf(inner.children[1].children[0])]
          : 'SHA-1';
        if (oidOf(inner.children[0]) !== OID_MGF1 || mgfHash !== hash)
          throw new SmimeError('cannotDecrypt');
      }
      if (isContext(field, 2) && inner) {
        const label = inner.children[1];
        if (oidOf(inner.children[0]) !== OID_P_SPECIFIED || (label && octets(label).length > 0))
          throw new SmimeError('cannotDecrypt');
      }
    }
    if (!hash) throw new SmimeError('cannotDecrypt');
    const key = await subtle().importKey('pkcs8', buf(pkcs8), { name: 'RSA-OAEP', hash }, false, [
      'decrypt',
    ]);
    return new Uint8Array(await subtle().decrypt({ name: 'RSA-OAEP' }, key, buf(encryptedKey)));
  }
  throw new SmimeError('cannotDecrypt');
}

/**
 * Opens an enveloped S/MIME message (`application/pkcs7-mime`, DER or BER) with the identity of the user and gives the content: a MIME entity as bytes. The key of
 * the message is unwrapped with RSA (PKCS#1 v1.5 or OAEP) and the content is decrypted with AES-CBC. A message that is not for this certificate is `notForYou`;
 * every other failure is `cannotDecrypt`.
 */
export async function decryptEnveloped(
  message: Uint8Array,
  identity: Pkcs12Identity,
): Promise<Uint8Array> {
  let envelope: Asn1;
  try {
    const info = expectSequence(parse(message));
    if (
      oidOf(info.children[0]) !== OID_ENVELOPED_DATA ||
      !info.children[1] ||
      !isContext(info.children[1], 0)
    )
      throw new Asn1Error('not enveloped data');
    envelope = expectSequence(info.children[1].children[0]);
  } catch {
    throw new SmimeError('cannotDecrypt');
  }
  try {
    let i = 1;
    if (envelope.children[i] && isContext(envelope.children[i]!, 0)) i++; // originatorInfo
    const recipients = envelope.children[i++];
    const content = expectSequence(envelope.children[i]);
    if (!recipients || !isUniversal(recipients, 17)) throw new Asn1Error('no recipients');
    const mine = recipients.children.find(
      (r) => isUniversal(r, 16) && names(r.children[1]!, identity.certificate),
    );
    if (!mine) throw new SmimeError('notForYou');
    const contentKey = await unwrapKey(
      expectSequence(mine.children[2]),
      octets(mine.children[3]),
      identity.pkcs8,
    );

    const algorithm = expectSequence(content.children[1]);
    const keyLength = AES[oidOf(algorithm.children[0])];
    const encrypted = content.children[2];
    if (!keyLength || !encrypted || !isContext(encrypted, 0)) throw new SmimeError('cannotDecrypt');
    const iv = octets(algorithm.children[1]);
    if (contentKey.length !== keyLength || iv.length !== 16) throw new SmimeError('cannotDecrypt');
    const key = await subtle().importKey('raw', buf(contentKey), 'AES-CBC', false, ['decrypt']);
    return new Uint8Array(
      await subtle().decrypt({ name: 'AES-CBC', iv: buf(iv) }, key, buf(octetContent(encrypted))),
    );
  } catch (e) {
    throw e instanceof SmimeError ? e : new SmimeError('cannotDecrypt');
  }
}

/**
 * A detached S/MIME signature (`application/pkcs7-signature`) over `content` (RFC 8551 section 3.5): CMS SignedData with the signed attributes, the certificate of
 * the signer and the rest of its chain, RSA with SHA-256. `content` is exactly the bytes that go in the first part of the `multipart/signed` message.
 */
export async function signDetached(
  content: Uint8Array,
  identity: Pkcs12Identity,
  now = new Date(),
): Promise<Uint8Array> {
  const digest = new Uint8Array(await subtle().digest('SHA-256', buf(content)));
  const attribute = (oid: string, value: Uint8Array) => der.seq(der.oid(oid), der.set(value));
  const attributes = [
    attribute(OID_CONTENT_TYPE, der.oid(OID_DATA)),
    attribute(OID_SIGNING_TIME, der.utcTime(now)),
    attribute(OID_MESSAGE_DIGEST, der.octets(digest)),
  ];
  // What is signed is the attributes as a SET (tag 0x31); what goes in the message is the same bytes as [0] IMPLICIT (tag 0xA0).
  const body = concat(...[...attributes].sort(compare));
  const signedAttributes = tlv(0x31, body);
  const key = await subtle().importKey(
    'pkcs8',
    buf(identity.pkcs8),
    { name: 'RSASSA-PKCS1-v1_5', hash: 'SHA-256' },
    false,
    ['sign'],
  );
  const signature = new Uint8Array(
    await subtle().sign('RSASSA-PKCS1-v1_5', key, buf(signedAttributes)),
  );
  const certificates = [identity.certificate, ...identity.chain].map((c) => c.der);
  const signer = der.seq(
    der.int(1),
    der.seq(identity.certificate.issuer, identity.certificate.serialDer),
    der.seq(der.oid(OID_SHA256), der.null()),
    tlv(0xa0, body),
    der.seq(der.oid(OID_SHA256_RSA), der.null()),
    der.octets(signature),
  );
  const signedData = der.seq(
    der.int(1),
    der.set(der.seq(der.oid(OID_SHA256), der.null())),
    der.seq(der.oid(OID_DATA)),
    tlv(0xa0, concat(...certificates)),
    der.set(signer),
  );
  return der.seq(der.oid(OID_SIGNED_DATA), der.context(0, signedData));
}

function compare(a: Uint8Array, b: Uint8Array): number {
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; i++) if (a[i] !== b[i]) return a[i]! - b[i]!;
  return a.length - b.length;
}
