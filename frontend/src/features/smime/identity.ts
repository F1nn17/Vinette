import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useContext, useEffect, useState } from 'react';
import { SessionContext } from '@/features/auth/session-context';
import { unwrapSecret, wrapSecret } from '@/shared/lib/key-wrap';
import { onSessionEnd } from '@/shared/lib/session-end';
import { SmimeError } from './errors';
import type { Pkcs12Identity } from './pkcs12';
import { smimeStore, type OwnIdentity } from './store';

/** Certificates opened with their password, kept in memory until the page is closed or locked. Never stored, never sent. */
const unlocked = new Map<string, Pkcs12Identity>();
// The reading of the file (and the code it needs) is fetched only when a file is opened: the editor and the settings carry just this small part.
const openFile = async (file: Uint8Array, password: string) =>
  (await import('./pkcs12')).openPkcs12(file, password);
const listeners = new Set<() => void>();
const changed = () => listeners.forEach((l) => l());

export function lockSmime(): void {
  unlocked.clear();
  changed();
}

// Signing out (or losing the session) locks the certificate again.
onSessionEnd(lockSmime);

export function unlockedIdentityOf(address: string): Pkcs12Identity | undefined {
  return unlocked.get(address);
}

const context = (address: string) => `vinette:smime:${address}`;

/** The file of a record; a wrong password shows here already when the record is sealed. */
async function fileOf(own: OwnIdentity, password: string): Promise<Uint8Array> {
  if (!own.wrapped) return own.file!; // a record has one or the other
  try {
    return await unwrapSecret(own.wrapped, password, context(own.address));
  } catch {
    throw new SmimeError('badPassword');
  }
}

/** A record from before VIN-351 gets its seal, now that the password is known to be right. If that fails, the old record stays and opens as before. */
async function sealOld(own: OwnIdentity, password: string): Promise<void> {
  const { file, wrapped, ...rest } = own;
  if (wrapped || !file) return;
  try {
    const next = { ...rest, wrapped: await wrapSecret(file, password, context(own.address)) };
    await smimeStore().replaceUnsealed(next);
  } catch {
    // tried again at the next unlocking
  }
}

/** Opens the stored file of the mailbox with its password and keeps the result for this page. Throws {@link SmimeError}. */
export async function unlockSmime(address: string, password: string): Promise<Pkcs12Identity> {
  const own = await smimeStore().get(address);
  if (!own) throw new SmimeError('noCertificate');
  const identity = await openFile(await fileOf(own, password), password);
  await sealOld(own, password);
  unlocked.set(address, identity);
  changed();
  return identity;
}

/** Whether a message from `address` may be signed with the certificate: it is valid now and it names that address. */
export function checkSigner(identity: Pkcs12Identity, address: string, now = new Date()): void {
  const c = identity.certificate;
  if (now < c.notBefore || now > c.notAfter || !c.emails.includes(address.toLowerCase())) {
    throw new SmimeError('certificate');
  }
}

export interface SmimeRing {
  loading: boolean;
  address: string;
  own: OwnIdentity | undefined;
  isUnlocked: boolean;
  /** Reads the file with its password (a wrong password or a file that cannot be read throws {@link SmimeError}) and keeps it. */
  add: (file: Uint8Array, password: string) => Promise<void>;
  remove: () => Promise<void>;
}

/** The S/MIME certificate of the signed-in mailbox, kept in this browser (VIN-270). */
export function useSmime(): SmimeRing {
  const me = useContext(SessionContext)?.address;
  const address = (me ?? '').toLowerCase();
  const queryClient = useQueryClient();
  const query = useQuery({
    queryKey: ['smime', 'own', address],
    enabled: !!address,
    queryFn: () =>
      smimeStore()
        .get(address)
        .then((k) => k ?? null),
    staleTime: Infinity,
  });
  const [, tick] = useState(0);
  useEffect(() => {
    const l = () => tick((n) => n + 1);
    listeners.add(l);
    return () => void listeners.delete(l);
  }, []);
  const reload = () => queryClient.invalidateQueries({ queryKey: ['smime'] });
  return {
    loading: query.isPending && !!address,
    address,
    own: query.data ?? undefined,
    isUnlocked: unlocked.has(address),
    async add(file, password) {
      const identity = await openFile(file, password);
      const c = identity.certificate;
      await smimeStore().set({
        address,
        wrapped: await wrapSecret(file, password, context(address)),
        name: c.commonName,
        emails: c.emails,
        notAfter: c.notAfter.getTime(),
      });
      unlocked.set(address, identity);
      changed();
      await reload();
    },
    async remove() {
      await smimeStore().remove(address);
      unlocked.delete(address);
      changed();
      await reload();
    },
  };
}
