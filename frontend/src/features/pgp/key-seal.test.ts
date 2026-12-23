// @vitest-environment node
/// <reference types="node" />
// VIN-351: the stored private key is sealed with PBKDF2 and AES-GCM; old records are sealed at the next right passphrase and are never lost on the way.
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest';
import { makeIdentity, makeP12 } from '@/features/smime/fixtures';
import { lockSmime, unlockSmime } from '@/features/smime/identity';
import { memoryStore as smimeMemory, setSmimeStore } from '@/features/smime/store';
import { unwrapSecret, WRAP_ITERATIONS, wrapSecret } from '@/shared/lib/key-wrap';
import { generateKeyPair } from './crypto';
import { lockAll, unlockedKeyOf, unlockOwn } from './keyring';
import { memoryStore, setPgpStore, type OwnKey, type PgpStore } from './store';

const ADDRESS = 'anna@vinette.test';
const passphrase = `seal ${randomUUID()}`;
const gpgThere = spawnSync('gpg', ['--version']).status === 0;

/** The record as the versions before VIN-351 wrote it. */
let old: OwnKey & { privateKey: string };
let store: PgpStore;

beforeAll(async () => {
  const pair = await generateKeyPair('Anna', ADDRESS, passphrase);
  old = { address: ADDRESS, fingerprint: 'F', ...pair };
}, 60_000);

beforeEach(async () => {
  store = memoryStore();
  setPgpStore(store);
  await store.setOwn(old);
});

afterEach(() => {
  lockAll();
  lockSmime();
  setPgpStore(undefined);
  setSmimeStore(undefined);
});

describe('the seal of a stored secret', () => {
  it('opens with the right password and for the right mailbox only', async () => {
    const secret = new TextEncoder().encode('secret');
    const wrapped = await wrapSecret(secret, passphrase, 'a');

    expect(wrapped.iterations).toBe(WRAP_ITERATIONS);
    expect(WRAP_ITERATIONS).toBeGreaterThanOrEqual(600_000);
    expect(await unwrapSecret(wrapped, passphrase, 'a')).toEqual(secret);
    await expect(unwrapSecret(wrapped, `${passphrase}x`, 'a')).rejects.toThrow();
    await expect(unwrapSecret(wrapped, passphrase, 'b')).rejects.toThrow();
    await expect(unwrapSecret({ ...wrapped, iterations: 1e9 }, passphrase, 'a')).rejects.toThrow();
  }, 30_000);
});

describe('a PGP key stored before VIN-351', () => {
  it('is sealed at the right passphrase and opens as before', async () => {
    await unlockOwn(ADDRESS, passphrase);

    const sealed = await store.getOwn(ADDRESS);
    expect(sealed?.privateKey).toBeUndefined();
    expect(sealed?.wrapped?.iterations).toBe(WRAP_ITERATIONS);
    expect(sealed?.publicKey).toBe(old.publicKey);

    lockAll();
    await unlockOwn(ADDRESS, passphrase);
    expect(unlockedKeyOf(ADDRESS)).toBeDefined();
    await expect(unlockOwn(ADDRESS, 'another passphrase')).rejects.toMatchObject({
      kind: 'badPassphrase',
    });
  }, 30_000);

  it('stays as it was after a wrong passphrase', async () => {
    await expect(unlockOwn(ADDRESS, 'another passphrase')).rejects.toMatchObject({
      kind: 'badPassphrase',
    });
    expect(await store.getOwn(ADDRESS)).toEqual(old);
  });

  it('stays as it was, and still opens, when the sealed one cannot be written', async () => {
    store.replaceOwn = () => Promise.reject(new Error('quota'));

    await unlockOwn(ADDRESS, passphrase);

    expect(unlockedKeyOf(ADDRESS)).toBeDefined();
    expect(await store.getOwn(ADDRESS)).toEqual(old);
  }, 30_000);

  it('does not come back when it was deleted while being sealed', async () => {
    const replace = store.replaceOwn;
    store.replaceOwn = async (expected, next) => {
      await store.removeOwn(ADDRESS); // signing out with "delete the keys" in another tab
      await replace(expected, next);
    };

    await unlockOwn(ADDRESS, passphrase);

    expect(await store.getOwn(ADDRESS)).toBeUndefined();
  }, 30_000);
});

describe('a certificate stored before VIN-351', () => {
  it('is sealed at the right password, which stays the password of the file', async () => {
    const smime = smimeMemory();
    setSmimeStore(smime);
    const file = await makeP12(await makeIdentity(ADDRESS), passphrase);
    await smime.set({ address: ADDRESS, file, name: 'Anna', emails: [ADDRESS], notAfter: 0 });

    await expect(unlockSmime(ADDRESS, 'wrong')).rejects.toMatchObject({ kind: 'badPassword' });
    expect((await smime.get(ADDRESS))?.file).toBe(file);

    await unlockSmime(ADDRESS, passphrase);
    const sealed = await smime.get(ADDRESS);
    expect(sealed?.file).toBeUndefined();
    expect(sealed?.wrapped?.iterations).toBe(WRAP_ITERATIONS);

    lockSmime();
    await expect(unlockSmime(ADDRESS, 'wrong')).rejects.toMatchObject({ kind: 'badPassword' });
    await expect(unlockSmime(ADDRESS, passphrase)).resolves.toBeDefined();
  }, 60_000);
});

describe.skipIf(!gpgThere)('the key taken out of the seal', () => {
  let home: string;
  let homeDir: string;
  beforeAll(() => {
    homeDir = mkdtempSync(join(tmpdir(), 'vseal-'));
    // The GnuPG of Git for Windows wants `/c/Users/...` in GNUPGHOME.
    const m = process.platform === 'win32' ? /^([A-Za-z]):[\\/](.*)$/.exec(homeDir) : null;
    home = m ? `/${m[1]!.toLowerCase()}/${m[2]!.replace(/\\/g, '/')}` : homeDir;
  });
  afterAll(() => {
    spawnSync('gpgconf', ['--kill', 'all'], { env: { ...process.env, GNUPGHOME: home } });
    rmSync(homeDir, { recursive: true, force: true });
  });

  it('is an OpenPGP key that GnuPG takes in and signs with, under the same passphrase', async () => {
    await unlockOwn(ADDRESS, passphrase);
    const sealed = (await store.getOwn(ADDRESS))!;
    const armored = new TextDecoder().decode(
      await unwrapSecret(sealed.wrapped!, passphrase, `vinette:pgp:${ADDRESS}`),
    );
    expect(armored).toBe(old.privateKey);

    const gpg = (args: string[], input: string) =>
      spawnSync(
        'gpg',
        ['--batch', '--no-tty', '--pinentry-mode', 'loopback', '--passphrase', passphrase, ...args],
        { env: { ...process.env, GNUPGHOME: home }, input },
      );
    expect(gpg(['--import'], armored).status).toBe(0);
    expect(gpg(['--clearsign'], 'hello\n').status).toBe(0);
  }, 60_000);
});
