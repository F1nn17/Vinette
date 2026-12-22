import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useContext, useEffect, useState } from 'react';
import { SessionContext } from '@/features/auth/session-context';
import { onSessionEnd } from '@/shared/lib/session-end';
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

// Signing out (or losing the session) locks the keys again: nothing opened with a passphrase outlives the user in the page.
onSessionEnd(lockAll);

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
  // Outside a session (a test, a screen shown on its own) there is no mailbox, and so no keys.
  const me = useContext(SessionContext)?.address;
  const address = (me ?? '').toLowerCase();
  const queryClient = useQueryClient();
  const ownQuery = useQuery({
    queryKey: ['pgp', 'own', address],
    enabled: !!address,
    queryFn: () =>
      pgpStore()
        .getOwn(address)
        .then((k) => k ?? null),
    staleTime: Infinity,
  });
  const publicQuery = useQuery({
    queryKey: ['pgp', 'public', address],
    enabled: !!address,
    queryFn: () => pgpStore().listPublic(address),
    staleTime: Infinity,
  });
  const [, tick] = useState(0);
  const own = ownQuery.data ?? undefined;
  const publicKeys = publicQuery.data ?? [];
  const loading = ownQuery.isPending || publicQuery.isPending;
  const reload = () => queryClient.invalidateQueries({ queryKey: ['pgp'] });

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
      await pgpStore().setOwn({
        address,
        privateKey: pair.privateKey,
        publicKey: pair.publicKey,
        fingerprint: info.fingerprint,
      });
      unlocked.delete(address);
      changed();
      await reload();
    },
    async importOwn(armoredPrivate, passphrase) {
      const locked = await protectPrivate(armoredPrivate, passphrase);
      await unlock(locked, passphrase); // a wrong passphrase is told now, not at the first use
      const publicKey = await publicFromPrivate(locked);
      const info = await publicKeyInfo(publicKey);
      await pgpStore().setOwn({
        address,
        privateKey: locked,
        publicKey,
        fingerprint: info.fingerprint,
      });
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
      const entry: PublicKeyEntry = {
        owner: address,
        fingerprint: info.fingerprint,
        armored,
        addresses: info.addresses,
        name: info.name,
      };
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
