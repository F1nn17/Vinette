import { useCallback, useEffect, useState } from 'react';
import { useSession } from '@/features/auth/session-context';
import {
  generateKeyPair,
  protectPrivate,
  publicFromPrivate,
  publicKeyInfo,
  unlock,
  type UnlockedKey,
} from './crypto';
import { pgpStore, type OwnKey, type PublicKeyEntry } from './store';

/** Keys opened with a passphrase, kept in memory only until the page is closed or locked. Never stored, never sent. */
const unlocked = new Map<string, UnlockedKey>();
const listeners = new Set<() => void>();

function changed() {
  for (const l of listeners) l();
}

export function lockAll(): void {
  unlocked.clear();
  changed();
}

export function unlockedKeyOf(address: string): UnlockedKey | undefined {
  return unlocked.get(address);
}

/** Opens the own key of the mailbox with the passphrase and keeps it for this page. Throws `PgpError('badPassphrase')`. */
export async function unlockOwn(address: string, passphrase: string): Promise<UnlockedKey> {
  const own = await pgpStore().getOwn(address);
  if (!own) throw new Error('no key');
  const key = await unlock(own.privateKey, passphrase);
  unlocked.set(address, key);
  changed();
  return key;
}

export interface Keyring {
  loading: boolean;
  address: string;
  own: OwnKey | undefined;
  isUnlocked: boolean;
  publicKeys: PublicKeyEntry[];
  create: (name: string, passphrase: string) => Promise<void>;
  importOwn: (armoredPrivate: string, passphrase: string) => Promise<void>;
  removeOwn: () => Promise<void>;
  addPublic: (armored: string) => Promise<PublicKeyEntry>;
  removePublic: (fingerprint: string) => Promise<void>;
  /** Public keys that fit an address (lower case), the newest first. */
  keysFor: (address: string) => PublicKeyEntry[];
}

/** The keys of the signed-in mailbox, kept in this browser (VIN-226). */
export function useKeyring(): Keyring {
  const { address: me } = useSession();
  const address = (me ?? '').toLowerCase();
  const [own, setOwn] = useState<OwnKey | undefined>();
  const [publicKeys, setPublicKeys] = useState<PublicKeyEntry[]>([]);
  const [loading, setLoading] = useState(true);
  const [, tick] = useState(0);

  const reload = useCallback(async () => {
    if (!address) return;
    const store = pgpStore();
    setOwn(await store.getOwn(address));
    setPublicKeys(await store.listPublic(address));
    setLoading(false);
  }, [address]);

  useEffect(() => {
    // eslint-disable-next-line @typescript-eslint/no-floating-promises
    void reload();
  }, [reload]);

  useEffect(() => {
    const l = () => tick((n) => n + 1);
    listeners.add(l);
    return () => void listeners.delete(l);
  }, []);

  return {
    loading,
    address,
    own,
    isUnlocked: unlocked.has(address),
    publicKeys,
    keysFor: (a) => publicKeys.filter((k) => k.addresses.includes(a.toLowerCase())),
    async create(name, passphrase) {
      const pair = await generateKeyPair(name, address, passphrase);
      const info = await publicKeyInfo(pair.publicKey);
      await pgpStore().setOwn({ address, privateKey: pair.privateKey, publicKey: pair.publicKey, fingerprint: info.fingerprint });
      unlocked.delete(address);
      changed();
      await reload();
    },
    async importOwn(armoredPrivate, passphrase) {
      const locked = await protectPrivate(armoredPrivate, passphrase);
      await unlock(locked, passphrase); // a wrong passphrase is told now, not at the first use
      const publicKey = await publicFromPrivate(locked);
      const info = await publicKeyInfo(publicKey);
      await pgpStore().setOwn({ address, privateKey: locked, publicKey, fingerprint: info.fingerprint });
      unlocked.delete(address);
      changed();
      await reload();
    },
    async removeOwn() {
      await pgpStore().removeOwn(address);
      unlocked.delete(address);
      changed();
      await reload();
    },
    async addPublic(armored) {
      const info = await publicKeyInfo(armored);
      const entry: PublicKeyEntry = { owner: address, fingerprint: info.fingerprint, armored, addresses: info.addresses, name: info.name };
      await pgpStore().putPublic(entry);
      await reload();
      return entry;
    },
    async removePublic(fingerprint) {
      await pgpStore().removePublic(address, fingerprint);
      await reload();
    },
  };
}
