// @vitest-environment node
/// <reference types="node" />
// Real files made by OpenSSL (VIN-278): a .p12 export and an `openssl smime -encrypt` message, made on the spot in a temporary folder with a key made on the spot;
// nothing of it is kept. Skipped when there is no `openssl` on the machine (CI has it).
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { decryptEnveloped } from './cms';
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
});
