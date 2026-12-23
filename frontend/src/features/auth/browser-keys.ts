// The private keys this browser holds for a mailbox, as the sign-out needs them (VIN-352). Only the two stores are imported: the code that works with keys stays
// out of the first load.
import { pgpStore } from '@/features/pgp/store';
import { smimeStore } from '@/features/smime/store';

/** True when a private key or certificate of the mailbox is stored here. A store that cannot be read counts as empty: signing out must not depend on it. */
export async function hasBrowserKeys(address: string): Promise<boolean> {
  const mailbox = address.toLowerCase();
  const found = await Promise.allSettled([
    pgpStore().getOwn(mailbox),
    smimeStore().get(mailbox),
  ]);
  return found.some((r) => r.status === 'fulfilled' && r.value !== undefined);
}

/** Deletes the private keys of the mailbox (the public keys of other people stay). Rejects when something could not be deleted. */
export async function deleteBrowserKeys(address: string): Promise<void> {
  const mailbox = address.toLowerCase();
  await Promise.all([pgpStore().removeOwn(mailbox), smimeStore().remove(mailbox)]);
}
