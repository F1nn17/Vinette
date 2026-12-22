// @vitest-environment node
import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import { sessionEnded } from '@/shared/lib/session-end';
import { generateKeyPair } from './crypto';
import { lockAll, unlockedKeyOf, unlockOwn } from './keyring';
import { memoryStore, setPgpStore } from './store';

// VIN-300: a key opened with its passphrase must not outlive the session that opened it.
describe('the PGP key and the end of the session', () => {
  let pair: { publicKey: string; privateKey: string };
  beforeAll(async () => {
    pair = await generateKeyPair('Anna', 'anna@vinette.test', 'phrase for the test');
  }, 60_000);
  afterEach(() => {
    lockAll();
    setPgpStore(undefined);
  });

  it('is locked again when the session ends', async () => {
    const store = memoryStore();
    setPgpStore(store);
    await store.setOwn({
      address: 'anna@vinette.test',
      privateKey: pair.privateKey,
      publicKey: pair.publicKey,
      fingerprint: 'X',
    });
    await unlockOwn('anna@vinette.test', 'phrase for the test');
    expect(unlockedKeyOf('anna@vinette.test')).toBeDefined();
    sessionEnded();
    expect(unlockedKeyOf('anna@vinette.test')).toBeUndefined();
  });
});
