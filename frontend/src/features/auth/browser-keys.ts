// The private keys this browser holds for the mailboxes of a session, as the sign-out needs them (VIN-352). Only the two stores are imported: the code that works with keys stays
// out of the first load.
import { pgpStore } from '@/features/pgp/store';
import { smimeStore } from '@/features/smime/store';

/** True when a private key or certificate of any of the mailboxes is stored here. A store that cannot be read counts as empty: signing out must not depend on it. */
export async function hasBrowserKeys(addresses: string[]): Promise<boolean> {
  const found = await Promise.allSettled(
    addresses.flatMap((address) => {
      const mailbox = address.toLowerCase();
      return [pgpStore().getOwn(mailbox), smimeStore().get(mailbox)];
    }),
  );
  return found.some((r) => r.status === 'fulfilled' && r.value !== undefined);
}

/** Deletes the private keys of the mailboxes (the public keys of other people stay). Rejects when something could not be deleted. */
export async function deleteBrowserKeys(addresses: string[]): Promise<void> {
  await Promise.all(
    addresses.flatMap((address) => {
      const mailbox = address.toLowerCase();
      return [pgpStore().removeOwn(mailbox), smimeStore().remove(mailbox)];
    }),
  );
}
