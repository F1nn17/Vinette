// @vitest-environment node
/// <reference types="node" />
// Real files made by OpenSSL (VIN-278): a .p12 export and an `openssl smime -encrypt` message, made on the spot in a temporary folder with a key made on the spot;
// nothing of it is kept. Skipped when there is no `openssl` on the machine (CI has it).
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { decryptEnveloped, signDetached } from './cms';
import { SmimeError } from './errors';
import { signMime } from './smime-build';
import { openPkcs12, type Pkcs12Identity } from './pkcs12';

const available = spawnSync('openssl', ['version']).status === 0;
const run = (dir: string, ...args: string[]) =>
  execFileSync('openssl', args, { cwd: dir, stdio: ['ignore', 'pipe', 'pipe'] });

const secret = 'Content-Type: text/plain; charset=utf-8\r\n\r\nПривет, это секрет.\r\n';
const password = 'p4ss w0rd';

describe.skipIf(!available)('files made by OpenSSL', () => {
  let dir: string;
  let identity: Pkcs12Identity;

  beforeAll(async () => {
    dir = mkdtempSync(join(tmpdir(), 'vinette-openssl-'));
    run(
      dir,
      'req',
      '-x509',
      '-newkey',
      'rsa:2048',
      '-nodes',
      '-keyout',
      'k.pem',
      '-out',
      'c.pem',
      '-days',
      '2',
      '-subj',
      '/CN=Test Person/emailAddress=anna@example.org',
      '-addext',
      'subjectAltName=email:anna@example.org',
    );
    run(
      dir,
      'pkcs12',
      '-export',
      '-inkey',
      'k.pem',
      '-in',
      'c.pem',
      '-out',
      'id.p12',
      '-passout',
      `pass:${password}`,
    );
    writeFileSync(join(dir, 'secret.txt'), secret);
    identity = await openPkcs12(new Uint8Array(readFileSync(join(dir, 'id.p12'))), password);
  }, 60_000);

  afterAll(() => {
    if (dir) rmSync(dir, { recursive: true, force: true });
  });

  it('opens the .p12 export of the installed OpenSSL', () => {
    expect(identity.certificate.emails).toEqual(['anna@example.org']);
    expect(identity.certificate.commonName).toBe('Test Person');
  });

  it('says that the password is wrong for the .p12 export', async () => {
    await expect(
      openPkcs12(new Uint8Array(readFileSync(join(dir, 'id.p12'))), 'nope'),
    ).rejects.toMatchObject({ kind: 'badPassword' });
  });

  it.each([
    ['AES-256, DER', ['-aes256', '-outform', 'DER']],
    ['AES-128, DER', ['-aes128', '-outform', 'DER']],
    ['AES-256 with a key identifier, DER', ['-aes256', '-outform', 'DER', '-keyid']],
  ])('opens the message of `openssl smime -encrypt`: %s', async (_label, flags) => {
    run(
      dir,
      'smime',
      '-encrypt',
      ...(flags as string[]),
      '-binary',
      '-in',
      'secret.txt',
      '-out',
      'm.der',
      'c.pem',
    );
    const message = new Uint8Array(readFileSync(join(dir, 'm.der')));
    expect(new TextDecoder().decode(await decryptEnveloped(message, identity))).toBe(secret);
  });

  it('opens the message of `openssl cms -encrypt` with OAEP', async () => {
    run(
      dir,
      'cms',
      '-encrypt',
      '-aes256',
      '-recip',
      'c.pem',
      '-keyopt',
      'rsa_padding_mode:oaep',
      '-binary',
      '-outform',
      'DER',
      '-in',
      'secret.txt',
      '-out',
      'o.der',
    );
    const message = new Uint8Array(readFileSync(join(dir, 'o.der')));
    expect(new TextDecoder().decode(await decryptEnveloped(message, identity))).toBe(secret);
  });

  it('opens the message of `openssl cms -encrypt` with OAEP and SHA-256', async () => {
    run(
      dir,
      'cms',
      '-encrypt',
      '-aes128',
      '-recip',
      'c.pem',
      '-keyopt',
      'rsa_padding_mode:oaep',
      '-keyopt',
      'rsa_oaep_md:sha256',
      '-keyopt',
      'rsa_mgf1_md:sha256',
      '-binary',
      '-outform',
      'DER',
      '-in',
      'secret.txt',
      '-out',
      'o256.der',
    );
    const message = new Uint8Array(readFileSync(join(dir, 'o256.der')));
    expect(new TextDecoder().decode(await decryptEnveloped(message, identity))).toBe(secret);
  });

  it('says plainly, and does not crash, on a message that is authenticated AES-GCM (not supported)', async () => {
    run(
      dir,
      'cms',
      '-encrypt',
      '-aes-256-gcm',
      '-recip',
      'c.pem',
      '-binary',
      '-outform',
      'DER',
      '-in',
      'secret.txt',
      '-out',
      'gcm.der',
    );
    const message = new Uint8Array(readFileSync(join(dir, 'gcm.der')));
    await expect(decryptEnveloped(message, identity)).rejects.toMatchObject({
      kind: 'cannotDecrypt',
    });
  });

  it('says a message is not for you when it is for another certificate', async () => {
    run(
      dir,
      'req',
      '-x509',
      '-newkey',
      'rsa:2048',
      '-nodes',
      '-keyout',
      'k2.pem',
      '-out',
      'c2.pem',
      '-days',
      '2',
      '-subj',
      '/CN=Other Person/emailAddress=boris@example.org',
    );
    run(
      dir,
      'smime',
      '-encrypt',
      '-aes256',
      '-outform',
      'DER',
      '-binary',
      '-in',
      'secret.txt',
      '-out',
      'm2.der',
      'c2.pem',
    );
    const message = new Uint8Array(readFileSync(join(dir, 'm2.der')));
    await expect(decryptEnveloped(message, identity)).rejects.toMatchObject({ kind: 'notForYou' });
  });

  it('never crashes and never tells apart the ways a damaged message fails', async () => {
    run(
      dir,
      'smime',
      '-encrypt',
      '-aes256',
      '-outform',
      'DER',
      '-binary',
      '-in',
      'secret.txt',
      '-out',
      'bad.der',
      'c.pem',
    );
    const good = new Uint8Array(readFileSync(join(dir, 'bad.der')));
    const kinds = new Set<string>();
    let opened = 0;
    for (let at = 0; at < good.length; at += 7) {
      const damaged = good.slice();
      damaged[at] = damaged[at]! ^ 0x55;
      try {
        await decryptEnveloped(damaged, identity);
        // CBC does not authenticate: a change that leaves the padding right gives a changed text. This is why a message that matters is signed as well.
        opened++;
      } catch (e) {
        expect(e).toBeInstanceOf(SmimeError);
        kinds.add((e as SmimeError).kind);
      }
    }
    // Only two answers exist: "not for you" (the name of the recipient is damaged) and "cannot open" (everything else); no third kind tells what went wrong inside.
    expect([...kinds].every((k) => k === 'cannotDecrypt' || k === 'notForYou')).toBe(true);
    expect(opened).toBeLessThan(good.length / 7 / 2);
  });

  it('OpenSSL verifies the detached signature of the browser code, and refuses it when the text changed', () => {
    return (async () => {
      const content = 'Content-Type: text/plain; charset=utf-8\r\n\r\nSigned text.\r\n';
      writeFileSync(join(dir, 'content.txt'), content);
      writeFileSync(
        join(dir, 'sig.der'),
        await signDetached(new TextEncoder().encode(content), identity),
      );
      const verify = (file: string) =>
        spawnSync(
          'openssl',
          [
            'cms',
            '-verify',
            '-inform',
            'DER',
            '-in',
            'sig.der',
            '-content',
            file,
            '-binary',
            '-noverify',
            '-out',
            join(dir, 'verified.out'),
          ],
          { cwd: dir },
        );
      expect(verify('content.txt').status).toBe(0);
      writeFileSync(join(dir, 'changed.txt'), content.replace('Signed', 'Signet'));
      expect(verify('changed.txt').status).not.toBe(0);
    })();
  });

  it('OpenSSL verifies a whole `multipart/signed` message of the browser code', async () => {
    const entity =
      'Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n0J/RgNC40LLQtdGC\r\n';
    const body = await signMime(entity.replace(/\r\n$/, ''), identity);
    writeFileSync(
      join(dir, 'signed.eml'),
      `From: anna@example.org\r\nTo: boris@example.org\r\nMIME-Version: 1.0\r\n${body}`,
    );
    const r = spawnSync(
      'openssl',
      ['smime', '-verify', '-noverify', '-in', 'signed.eml', '-out', join(dir, 'signed.out')],
      { cwd: dir },
    );
    expect(r.status).toBe(0);
    expect(r.stderr.toString()).toContain('Verification successful');
  });
});
