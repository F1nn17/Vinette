// @vitest-environment node
/// <reference types="node" />
// Interoperability with GnuPG (VIN-300): what the browser makes, the other program reads, and the other way round. The keys are made on the spot in a temporary
// folder (`GNUPGHOME`) and nothing of it is kept. Skipped when there is no `gpg` on the machine (the CI machines have it).
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import {
  decryptMessage,
  encryptEntity,
  encryptText,
  generateKeyPair,
  protectPrivate,
  publicKeyInfo,
  signEntity,
  signText,
  unlock,
  verifyCleartext,
  verifyDetached,
  type UnlockedKey,
} from './crypto';
import { innerEntity } from './mime-build';

const available = spawnSync('gpg', ['--version']).status === 0;

/** The GnuPG of Git for Windows (MSYS) wants `/c/Users/...` in `GNUPGHOME`, not `C:\Users\...`; elsewhere the path is used as it is. */
function homeForGpg(path: string): string {
  const m = process.platform === 'win32' ? /^([A-Za-z]):[\\/](.*)$/.exec(path) : null;
  return m ? `/${m[1]!.toLowerCase()}/${m[2]!.replace(/\\/g, '/')}` : path;
}

interface Result {
  status: number | null;
  out: Buffer;
  err: string;
}

describe.skipIf(!available)('GnuPG and the browser code', () => {
  let home: string;
  let homeDir: string;
  let work: string;
  let ours: { publicKey: string; privateKey: string };
  let key: UnlockedKey;
  let theirPublic: string;
  let theirFingerprint: string;

  const gpg = (args: string[], input?: Buffer | string): Result => {
    const r = spawnSync(
      'gpg',
      ['--batch', '--yes', '--no-tty', '--pinentry-mode', 'loopback', '--passphrase', '', ...args],
      { env: { ...process.env, GNUPGHOME: home }, input, maxBuffer: 16 * 1024 * 1024 },
    );
    return { status: r.status, out: r.stdout, err: r.stderr.toString() };
  };
  const ok = (args: string[], input?: Buffer | string): Buffer => {
    const r = gpg(args, input);
    if (r.status !== 0) throw new Error(`gpg ${args.join(' ')} failed: ${r.err}`);
    return r.out;
  };

  beforeAll(async () => {
    homeDir = mkdtempSync(join(tmpdir(), 'vgpg-'));
    home = homeForGpg(homeDir);
    work = mkdtempSync(join(tmpdir(), 'vgpgw-'));
    ok(['--quick-generate-key', 'Gina <gina@example.org>', 'default', 'default', 'never']);
    theirPublic = ok(['--armor', '--export', 'gina@example.org']).toString();
    theirFingerprint = ok(['--with-colons', '--list-keys', 'gina@example.org'])
      .toString()
      .split('\n')
      .find((l) => l.startsWith('fpr:'))!
      .split(':')[9]!;

    ours = await generateKeyPair('Anna', 'anna@example.org', 'a phrase for the test');
    key = await unlock(ours.privateKey, 'a phrase for the test');
    // The GnuPG side knows the public key of the browser's user and trusts it (a test, not a real keyring).
    ok(['--import'], ours.publicKey);
    ok(['--trust-model', 'always', '--list-keys']);
  }, 120_000);

  afterAll(() => {
    gpg(['--batch', '--yes', '--kill', 'gpg-agent']);
    spawnSync('gpgconf', ['--kill', 'gpg-agent'], { env: { ...process.env, GNUPGHOME: home } });
    for (const dir of [homeDir, work]) if (dir) rmSync(dir, { recursive: true, force: true });
  });

  const always = ['--trust-model', 'always'];

  it('reads the key of GnuPG: the same fingerprint and address', async () => {
    const info = await publicKeyInfo(theirPublic);
    expect(info.fingerprint).toBe(theirFingerprint.toUpperCase());
    expect(info.addresses).toEqual(['gina@example.org']);
  });

  it('GnuPG reads the key of the browser: the same fingerprint', async () => {
    const info = await publicKeyInfo(ours.publicKey);
    const listing = ok(['--with-colons', '--list-keys', 'anna@example.org']).toString();
    expect(listing).toContain(info.fingerprint);
  });

  it('GnuPG opens a message the browser encrypted and signed, and the signature is good', async () => {
    const armored = await encryptText('Привет, Gina!\nВторая строка.', [theirPublic], key);
    const r = gpg(['--decrypt', '--status-fd', '2'], armored);
    expect(r.status).toBe(0);
    expect(r.out.toString().replace(/\r\n/g, '\n')).toBe('Привет, Gina!\nВторая строка.');
    expect(r.err).toContain('GOODSIG');
  });

  it('the browser opens a message GnuPG encrypted and signed, and the signature is good', async () => {
    const armored = ok(
      [
        '--armor',
        '--encrypt',
        '--sign',
        ...always,
        '--local-user',
        'gina@example.org',
        '-r',
        'anna@example.org',
      ],
      'Hello from GnuPG\r\nline two\r\n',
    ).toString();
    const opened = await decryptMessage(armored, key, [theirPublic]);
    expect(opened.text).toBe('Hello from GnuPG\nline two\n');
    expect(opened.signature).toBe('good');
  });

  it('says the signature is unknown when the sender key is not given', async () => {
    const armored = ok(
      ['--armor', '--encrypt', '--sign', ...always, '--local-user', 'gina@example.org'].concat([
        '-r',
        'anna@example.org',
      ]),
      'signed by someone',
    ).toString();
    expect((await decryptMessage(armored, key, [])).signature).toBe('unknown');
  });

  it('opens a file GnuPG encrypted, byte for byte', async () => {
    const bytes = Uint8Array.from({ length: 4096 }, (_, i) => (i * 31 + 7) % 256);
    writeFileSync(join(work, 'blob.bin'), bytes);
    const armored = ok([
      '--armor',
      '--encrypt',
      ...always,
      '-r',
      'anna@example.org',
      '--output',
      '-',
      join(work, 'blob.bin'),
    ]).toString();
    const opened = await decryptMessage(armored, key, []);
    expect(Buffer.from(opened.bytes!).equals(Buffer.from(bytes))).toBe(true);
  });

  it('gives one and the same error for a damaged message', async () => {
    const armored = await encryptText('secret', [ours.publicKey]);
    const lines = armored.split('\n');
    const at = Math.floor(lines.length / 2);
    lines[at] = lines[at]!.replace(/[A-Za-z]/, (c) => (c === 'A' ? 'B' : 'A'));
    await expect(decryptMessage(lines.join('\n'), key, [])).rejects.toMatchObject({
      kind: 'cannotDecrypt',
    });
    await expect(
      decryptMessage('-----BEGIN PGP MESSAGE-----\n\nAAAA\n-----END PGP MESSAGE-----', key, []),
    ).rejects.toMatchObject({
      kind: 'cannotDecrypt',
    });
  });

  it('reads a cleartext signature of GnuPG and GnuPG reads one of the browser', async () => {
    const theirs = ok(
      ['--clearsign', '--local-user', 'gina@example.org'],
      'Plain and signed.\n',
    ).toString();
    const checked = await verifyCleartext(theirs, [theirPublic]);
    expect(checked.signature).toBe('good');
    expect(checked.text.trim()).toBe('Plain and signed.');

    const mine = await signText('Written in the browser.\n', key);
    const r = gpg(['--verify', '--status-fd', '2'], mine);
    expect(r.status).toBe(0);
    expect(r.err).toContain('GOODSIG');
  });

  it('a signature is bad when the text changes', async () => {
    const theirs = ok(
      ['--clearsign', '--local-user', 'gina@example.org'],
      'Plain and signed.\n',
    ).toString();
    expect((await verifyCleartext(theirs.replace('Plain', 'Plaim'), [theirPublic])).signature).toBe(
      'bad',
    );
  });

  it('PGP/MIME: GnuPG verifies the detached signature of the browser, the browser verifies the one of GnuPG', async () => {
    const entity = innerEntity('Текст письма', [
      {
        fileName: 'файл.txt',
        contentType: 'text/plain',
        bytes: new TextEncoder().encode('вложение'),
      },
    ]);
    const { armored, micalg } = await signEntity(entity, key);
    expect(micalg).toMatch(/^pgp-sha(256|384|512)$/);
    writeFileSync(join(work, 'entity.txt'), entity);
    writeFileSync(join(work, 'entity.asc'), armored);
    const r = gpg([
      '--verify',
      '--status-fd',
      '2',
      join(work, 'entity.asc'),
      join(work, 'entity.txt'),
    ]);
    expect(r.status).toBe(0);
    expect(r.err).toContain('GOODSIG');

    const theirSignature = ok([
      '--armor',
      '--detach-sign',
      '--local-user',
      'gina@example.org',
      '--output',
      '-',
      join(work, 'entity.txt'),
    ]).toString();
    expect(await verifyDetached(entity, theirSignature, [theirPublic])).toBe('good');
    expect(await verifyDetached(entity + ' ', theirSignature, [theirPublic])).toBe('bad');
  });

  it('PGP/MIME: the encrypted entity with a file goes through GnuPG whole', async () => {
    const file = Uint8Array.from({ length: 3000 }, (_, i) => (i * 13) % 256);
    const entity = innerEntity('Письмо с файлом', [
      { fileName: 'data.bin', contentType: 'application/octet-stream', bytes: file },
    ]);
    const armored = await encryptEntity(entity, [theirPublic, ours.publicKey], key);
    const r = gpg(['--decrypt', '--status-fd', '2'], armored);
    expect(r.status).toBe(0);
    // GnuPG gives a text-mode literal back with the line ends of its machine; the entity itself is CRLF, so compare the lines.
    expect(r.out.toString().replace(/\r\n/g, '\n')).toBe(entity.replace(/\r\n/g, '\n'));
    expect(r.err).toContain('GOODSIG');
  });

  it('opens the key GnuPG exported without a passphrase after it is locked with one', async () => {
    const secret = ok(['--armor', '--export-secret-keys', 'gina@example.org']).toString();
    const locked = await protectPrivate(secret, 'new phrase');
    expect(locked).not.toBe(secret);
    await expect(unlock(locked, 'wrong')).rejects.toMatchObject({ kind: 'badPassphrase' });
    const opened = await unlock(locked, 'new phrase');
    const armored = ok(
      ['--armor', '--encrypt', ...always, '-r', 'gina@example.org'],
      'for Gina',
    ).toString();
    expect((await decryptMessage(armored, opened, [])).text).toBe('for Gina');
  });

  it('GnuPG names the file of the Web Key Directory the way the server does (the vector of WkdTests.cs)', () => {
    ok(['--quick-generate-key', 'Joe Doe <Joe.Doe@Example.ORG>', 'default', 'default', 'never']);
    const listing = ok(['--with-wkd-hash', '--list-keys', 'joe.doe@example.org']).toString();
    expect(listing).toContain('iy9q119eutrkn8s1mk4r39qejnbu3n5q@example.org');
  });
});
