// @vitest-environment node
import { beforeAll, describe, expect, it } from 'vitest';
import {
  decryptMessage,
  encryptText,
  formatFingerprint,
  generateKeyPair,
  PgpError,
  protectPrivate,
  publicFromPrivate,
  publicKeyInfo,
  signText,
  unlock,
  verifyCleartext,
} from './crypto';

let alice: { publicKey: string; privateKey: string };
let bob: { publicKey: string; privateKey: string };

beforeAll(async () => {
  alice = await generateKeyPair('Alice', 'Alice@Vinette.test', 'alice phrase');
  bob = await generateKeyPair('Bob', 'bob@vinette.test', 'bob phrase');
}, 60_000);

describe('OpenPGP in the browser', () => {
  it('makes a key pair whose private half is locked', async () => {
    expect(alice.privateKey).toContain('BEGIN PGP PRIVATE KEY BLOCK');
    await expect(unlock(alice.privateKey, 'wrong')).rejects.toMatchObject({
      kind: 'badPassphrase',
    });
    await expect(unlock(alice.privateKey, 'alice phrase')).resolves.toBeDefined();
  });

  it('reads the fingerprint and the addresses of a public key', async () => {
    const info = await publicKeyInfo(alice.publicKey);
    expect(info.addresses).toEqual(['alice@vinette.test']);
    expect(info.name).toBe('Alice');
    expect(info.fingerprint).toMatch(/^[0-9A-F]{40}$/);
    expect(await publicKeyInfo(await publicFromPrivate(alice.privateKey))).toEqual(info);
  });

  it('refuses a private key or nonsense where a public key is wanted', async () => {
    await expect(publicKeyInfo(alice.privateKey)).rejects.toBeInstanceOf(PgpError);
    await expect(publicKeyInfo('not a key')).rejects.toMatchObject({ kind: 'badKey' });
  });

  it('encrypts to the recipient and decrypts with their key, checking the signature', async () => {
    const aliceKey = await unlock(alice.privateKey, 'alice phrase');
    const bobKey = await unlock(bob.privateKey, 'bob phrase');
    const armored = await encryptText('Secret plans', [bob.publicKey, alice.publicKey], aliceKey);
    expect(armored).toContain('BEGIN PGP MESSAGE');
    expect(armored).not.toContain('Secret plans');

    const opened = await decryptMessage(armored, bobKey, [alice.publicKey]);
    expect(opened).toMatchObject({ text: 'Secret plans', signature: 'good' });
    // the sender can read the copy too
    expect((await decryptMessage(armored, aliceKey, [])).text).toBe('Secret plans');
  });

  it('says "unknown" for a signature by a key the reader has not got', async () => {
    const aliceKey = await unlock(alice.privateKey, 'alice phrase');
    const bobKey = await unlock(bob.privateKey, 'bob phrase');
    const armored = await encryptText('Hi', [bob.publicKey], aliceKey);
    expect((await decryptMessage(armored, bobKey, [])).signature).toBe('unknown');
  });

  it('says "bad" for a signature that another key made', async () => {
    const aliceKey = await unlock(alice.privateKey, 'alice phrase');
    const bobKey = await unlock(bob.privateKey, 'bob phrase');
    const armored = await encryptText('Hi', [bob.publicKey], aliceKey);
    // the reader thinks the sender is Bob (his key), but Alice signed
    expect((await decryptMessage(armored, bobKey, [bob.publicKey])).signature).toBe('bad');
  });

  it('cannot decrypt with a key the message was not made for', async () => {
    const aliceKey = await unlock(alice.privateKey, 'alice phrase');
    const armored = await encryptText('Hi', [bob.publicKey]);
    await expect(decryptMessage(armored, aliceKey, [])).rejects.toMatchObject({
      kind: 'cannotDecrypt',
    });
  });

  it('signs a text so that it stays readable and verifies, and notices a change', async () => {
    const aliceKey = await unlock(alice.privateKey, 'alice phrase');
    const signed = await signText('Pay 100 to account A.', aliceKey);
    expect(signed).toContain('Pay 100 to account A.');
    expect(await verifyCleartext(signed, [alice.publicKey])).toEqual({
      text: 'Pay 100 to account A.',
      signature: 'good',
    });
    const changed = signed.replace('account A', 'account B');
    expect((await verifyCleartext(changed, [alice.publicKey])).signature).toBe('bad');
  });

  it('locks an imported key that has no passphrase', async () => {
    const pgp = await import('openpgp');
    const { privateKey } = await pgp.generateKey({
      type: 'ecc',
      curve: 'curve25519Legacy',
      userIDs: [{ email: 'c@vinette.test' }],
      format: 'armored' as const,
    });
    const locked = await protectPrivate(privateKey, 'new phrase');
    await expect(unlock(locked, 'new phrase')).resolves.toBeDefined();
    await expect(unlock(locked, 'other')).rejects.toMatchObject({ kind: 'badPassphrase' });
  });

  it('groups a fingerprint by four', () => {
    expect(formatFingerprint('ABCDEF0123')).toBe('ABCD EF01 23');
  });
});
