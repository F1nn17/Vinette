// @vitest-environment node
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { bytesEqual, concat, expectSequence, octets, oidOf, parse } from './asn1';
import { decryptEnveloped, signDetached } from './cms';
import { SmimeError } from './errors';
import { makeEnvelope, makeIdentity, makeP12, random, type Made } from './fixtures';
import { openPkcs12, pkcs12Kdf, type Pkcs12Identity } from './pkcs12';
import { signMime } from './smime-build';
import { parseCertificate } from './x509';

// Real RSA keys and thousands of hashes a file: on a loaded machine that takes longer than the default 5 s. The limit only has to catch a hang (VIN-356).
vi.setConfig({ testTimeout: 60_000 });

const hex = (bytes: Uint8Array) =>
  Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
const fromHex = (value: string) =>
  Uint8Array.from(value.match(/../g) ?? [], (h) => parseInt(h, 16));
const subtle = () => globalThis.crypto.subtle;
const buf = (b: Uint8Array) => b as unknown as BufferSource;

let anna: Made;
let identity: Pkcs12Identity;

beforeAll(async () => {
  anna = await makeIdentity('anna@example.org', { commonName: 'Анна Тестова' });
  identity = await openPkcs12(await makeP12(anna, 'secret pass'), 'secret pass');
}, 60_000);

describe('the key derivation of PKCS#12', () => {
  it('gives the values of the known test vectors (password "smeg")', async () => {
    const sha1 = { name: 'SHA-1', size: 20, block: 64 };
    const salt = fromHex('0a58cf64530d823f');
    expect(hex(await pkcs12Kdf('smeg', salt, 1, 1, 24, sha1))).toBe(
      '8aaae6297b6cb04642ab5b077851284eb7128f1a2a7fbca3',
    );
    expect(hex(await pkcs12Kdf('smeg', salt, 1, 2, 8, sha1))).toBe('79993dfe048d3b76');
  });
});

describe('a PKCS#12 file', () => {
  it('gives the certificate and the key that belong together', () => {
    expect(identity.certificate.emails).toEqual(['anna@example.org']);
    expect(identity.certificate.commonName).toBe('Анна Тестова');
    expect(identity.certificate.notAfter.getUTCFullYear()).toBe(2049);
    expect(bytesEqual(identity.pkcs8, anna.pkcs8)).toBe(true);
    expect(identity.chain).toHaveLength(0);
  });

  it('keeps the rest of the chain apart from the own certificate', async () => {
    const other = await makeIdentity('ca@example.org');
    const opened = await openPkcs12(await makeP12(anna, 'pw', [other.certificate]), 'pw');
    expect(opened.certificate.emails).toEqual(['anna@example.org']);
    expect(opened.chain.map((c) => c.emails[0])).toEqual(['ca@example.org']);
  });

  it('says that the password is wrong, whether it is the MAC or the padding that shows it', async () => {
    const file = await makeP12(anna, 'right');
    await expect(openPkcs12(file, 'wrong')).rejects.toMatchObject({ kind: 'badPassword' });
    await expect(openPkcs12(file, '')).rejects.toMatchObject({ kind: 'badPassword' });
  }, 30_000);

  it('says that it is not a PKCS#12 file when it is not', async () => {
    await expect(openPkcs12(new TextEncoder().encode('hello'), 'x')).rejects.toMatchObject({
      kind: 'badFile',
    });
    await expect(openPkcs12(new Uint8Array(0), 'x')).rejects.toMatchObject({ kind: 'badFile' });
    await expect(openPkcs12(random(300), 'x')).rejects.toMatchObject({ kind: 'badFile' });
  });

  it('recognises the old protection of Windows and OpenSSL 1 exports and says what to do', async () => {
    await expect(
      openPkcs12(await makeP12(anna, 'pw', [], { legacy: true }), 'pw'),
    ).rejects.toMatchObject({
      kind: 'legacy',
    });
  });

  it('refuses a key that is not RSA', async () => {
    const ec = await subtle().generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign']);
    const fake: Made = {
      ...anna,
      pkcs8: new Uint8Array(await subtle().exportKey('pkcs8', ec.privateKey)),
    };
    await expect(openPkcs12(await makeP12(fake, 'pw'), 'pw')).rejects.toMatchObject({
      kind: 'notRsa',
    });
  });

  it('refuses a file whose certificate is not the one of the key', async () => {
    const stranger = await makeIdentity('b@example.org');
    const fake: Made = { ...anna, certificate: stranger.certificate };
    await expect(openPkcs12(await makeP12(fake, 'pw'), 'pw')).rejects.toMatchObject({
      kind: 'noCertificate',
    });
  });
});

describe('a message wrapped for the certificate', () => {
  const secret = new TextEncoder().encode(
    'Content-Type: text/plain; charset=utf-8\r\n\r\nПривет, это секрет.\r\n',
  );

  it.each([
    ['PKCS#1 v1.5 and AES-256', { wrap: 'v15', cipher: 'aes-256-cbc' }],
    ['PKCS#1 v1.5 and AES-128', { wrap: 'v15', cipher: 'aes-128-cbc' }],
    ['OAEP with SHA-1', { wrap: 'oaep-sha1' }],
    ['OAEP with SHA-256', { wrap: 'oaep-sha256' }],
    ['a recipient named by its key identifier', { by: 'ski' }],
    ['BER with indefinite lengths and pieces of content', { ber: true }],
  ] as const)('is opened: %s', async (_label, options) => {
    const bySki = 'by' in options && options.by === 'ski';
    const made = bySki ? await makeIdentity('anna@example.org', { subjectKeyId: true }) : anna;
    const own = bySki ? await openPkcs12(await makeP12(made, 'pw'), 'pw') : identity;
    const message = await makeEnvelope(secret, made, options);

    expect(await decryptEnveloped(message, own)).toEqual(secret);
  });

  it('is told apart when it is for somebody else', async () => {
    const stranger = await makeIdentity('bob@example.org', { serial: 99 });

    await expect(
      decryptEnveloped(await makeEnvelope(secret, stranger), identity),
    ).rejects.toMatchObject({
      kind: 'notForYou',
    });
  });

  it('is not opened when it is damaged, whatever way', async () => {
    const message = await makeEnvelope(secret, anna);
    const flipped = Uint8Array.from(message);
    flipped[flipped.length - 5]! ^= 0xff; // inside the encrypted content: the padding or the text breaks
    const truncated = message.subarray(0, message.length - 30);
    for (const bad of [
      flipped,
      truncated,
      new Uint8Array(0),
      random(200),
      new TextEncoder().encode('MIME-Version: 1.0'),
    ]) {
      const result = await decryptEnveloped(bad, identity).then(
        (opened) => opened,
        (e: unknown) => e,
      );
      expect(
        result instanceof SmimeError ||
          (result instanceof Uint8Array && !bytesEqual(result, secret)),
      ).toBe(true);
    }
  });

  it('is not opened when it was encrypted the old way (3DES), and says so as "cannot open"', async () => {
    await expect(
      decryptEnveloped(await makeEnvelope(secret, anna, { cipher: 'des-ede3-cbc' }), identity),
    ).rejects.toMatchObject({ kind: 'cannotDecrypt' });
  });
});

describe('a signed message', () => {
  const entity =
    'Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n0J/RgNC40LLQtdGC';

  /** Takes the signature apart with the reader under test kept out of the checks that matter: the digest and the signature are checked with the browser's own crypto. */
  async function verify(
    signature: Uint8Array,
    content: string,
    publicKey: CryptoKey,
  ): Promise<boolean> {
    const info = expectSequence(parse(signature));
    expect(oidOf(info.children[0])).toBe('1.2.840.113549.1.7.2');
    const signed = expectSequence(info.children[1]!.children[0]);
    const signerInfo = expectSequence(signed.children[4]!.children[0]);
    const attributes = signerInfo.children[3]!;
    expect(attributes.cls).toBe(2); // [0] IMPLICIT
    const asSet = concat(Uint8Array.of(0x31), attributes.raw.subarray(1)); // the signature is over the SET form
    const digest = attributes.children.find(
      (a) => oidOf(a.children[0]) === '1.2.840.113549.1.9.4',
    )!;
    const expected = new Uint8Array(
      await subtle().digest('SHA-256', buf(new TextEncoder().encode(content))),
    );
    if (!bytesEqual(octets(digest.children[1]!.children[0]), expected)) return false;
    return subtle().verify(
      'RSASSA-PKCS1-v1_5',
      publicKey,
      buf(octets(signerInfo.children[5])),
      buf(asSet),
    );
  }

  it('has a signature that is good for the content and for no other', async () => {
    const signature = await signDetached(new TextEncoder().encode(entity), identity);

    expect(await verify(signature, entity, anna.publicKey)).toBe(true);
    expect(await verify(signature, entity + ' ', anna.publicKey)).toBe(false);
    expect(await verify(signature, entity, (await makeIdentity('x@example.org')).publicKey)).toBe(
      false,
    );
  });

  it('names the signer by issuer and serial number and carries the certificate', async () => {
    const info = expectSequence(
      parse(await signDetached(new TextEncoder().encode(entity), identity)),
    );
    const signed = expectSequence(info.children[1]!.children[0]);
    const certificates = signed.children[3]!;
    expect(certificates.cls).toBe(2);
    expect(parseCertificate(certificates.children[0]!.raw).emails).toEqual(['anna@example.org']);
    const signerInfo = signed.children[4]!.children[0]!;
    expect(bytesEqual(signerInfo.children[1]!.children[0]!.raw, identity.certificate.issuer)).toBe(
      true,
    );
    expect(
      bytesEqual(signerInfo.children[1]!.children[1]!.raw, identity.certificate.serialDer),
    ).toBe(true);
  });

  it('is put in a multipart/signed message with the content untouched', async () => {
    const body = await signMime(entity, identity);

    expect(body).toMatch(
      /^Content-Type: multipart\/signed; protocol="application\/pkcs7-signature"; micalg=sha-256; boundary="vinette-[0-9a-f]{24}"\r\n\r\n--vinette-/,
    );
    expect(body).toContain('\r\n' + entity + '\r\n--vinette-');
    expect(body).toContain('Content-Type: application/pkcs7-signature; name="smime.p7s"');
    expect(body.endsWith('--\r\n')).toBe(true);
    // seven-bit text with CRLF line ends only: the server writes it into the mail as it is
    expect(/^[\x20-\x7e\r\n\t]*$/.test(body)).toBe(true);
    expect(body.replace(/\r\n/g, '')).not.toMatch(/[\r\n]/);
  });
});
