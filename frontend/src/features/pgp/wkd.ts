import { ApiError, apiGet } from '@/shared/api/client';
import type { components } from '@/shared/api/schema';
import { armorBinaryKey, publicKeyInfo, PgpError } from './crypto';

type WkdKey = components['schemas']['WkdKeyDto'];

/** A key found on the recipient's own domain (VIN-269). It is only a candidate: the user sees the fingerprint and decides. */
export interface FoundKey {
  armored: string;
  /** Upper case, without spaces. */
  fingerprint: string;
  name: string;
}

export class WkdError extends Error {
  constructor(readonly kind: 'notFound' | 'off' | 'tooMany' | 'mismatch' | 'failed') {
    super(kind);
  }
}

/**
 * Asks the server to look the key of an address up in the Web Key Directory of its domain, then reads it here: only a public key that names this very address
 * is passed on. Whatever the domain published is untrusted until the user compares the fingerprint.
 */
export async function findKey(address: string, signal?: AbortSignal): Promise<FoundKey> {
  let found: WkdKey;
  try {
    found = await apiGet<WkdKey>(`/api/v1/pgp/wkd?address=${encodeURIComponent(address)}`, signal);
  } catch (e) {
    if (e instanceof ApiError) {
      if (e.code === 'wkd_not_found') throw new WkdError('notFound');
      if (e.code === 'wkd_disabled') throw new WkdError('off');
      if (e.status === 429) throw new WkdError('tooMany');
    }
    throw new WkdError('failed');
  }
  try {
    const raw = atob(found.key);
    const bytes = Uint8Array.from(raw, (c) => c.charCodeAt(0));
    const armored = await armorBinaryKey(bytes);
    const info = await publicKeyInfo(armored);
    if (!info.addresses.includes(address.trim().toLowerCase())) throw new WkdError('mismatch');
    return { armored, fingerprint: info.fingerprint, name: info.name };
  } catch (e) {
    if (e instanceof WkdError) throw e;
    if (e instanceof PgpError || e instanceof DOMException) throw new WkdError('failed');
    throw new WkdError('failed');
  }
}
