// Where the S/MIME certificate of the user lives (VIN-270): in this browser only, in IndexedDB, as the file the user gave (a PKCS#12 file, already protected by its
// own password). The password is not stored at all. Per browser profile and per mailbox; nothing here is ever sent to the server.
import { remove, replaceIf, request } from '@/shared/lib/idb';
import type { Wrapped } from '@/shared/lib/key-wrap';

export interface OwnIdentity {
  /** The mailbox the certificate is for. */
  address: string;
  /** The .p12 / .pfx file, sealed again under its own password (VIN-351). */
  wrapped?: Wrapped;
  /** A record from before VIN-351: the file as it was given. Sealed at the next correct password. */
  file?: Uint8Array;
  /** Who it was issued to, for the settings screen. */
  name: string;
  emails: string[];
  /** The end of validity, milliseconds since 1970. */
  notAfter: number;
}

export interface SmimeStore {
  get(address: string): Promise<OwnIdentity | undefined>;
  set(identity: OwnIdentity): Promise<void>;
  /** Writes `next` only if the record is still an unsealed one: a deleted or replaced one must not come back. */
  replaceUnsealed(next: OwnIdentity): Promise<void>;
  remove(address: string): Promise<void>;
}

const DB_NAME = 'vinette-smime';

function open(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const r = indexedDB.open(DB_NAME, 1);
    r.onupgradeneeded = () => r.result.createObjectStore('own', { keyPath: 'address' });
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error ?? new Error('IndexedDB failed'));
  });
}

export function indexedDbStore(): SmimeStore {
  let db: Promise<IDBDatabase> | undefined;
  const store = async (mode: IDBTransactionMode) =>
    (await (db ??= open())).transaction('own', mode).objectStore('own');
  return {
    get: async (address) =>
      (await request((await store('readonly')).get(address))) as OwnIdentity | undefined,
    set: async (identity) => void (await request((await store('readwrite')).put(identity))),
    replaceUnsealed: async (next) =>
      replaceIf<OwnIdentity>(
        await store('readwrite'),
        next.address,
        (found) => !!found?.file, // only the old form is replaced, and only the old versions wrote it
        next,
      ),
    remove: async (address) => remove(await store('readwrite'), address),
  };
}

export function memoryStore(): SmimeStore {
  const own = new Map<string, OwnIdentity>();
  return {
    get: (address) => Promise.resolve(own.get(address)),
    set: (identity) => (own.set(identity.address, identity), Promise.resolve()),
    replaceUnsealed: (next) => {
      if (own.get(next.address)?.file) own.set(next.address, next);
      return Promise.resolve();
    },
    remove: (address) => (own.delete(address), Promise.resolve()),
  };
}

let shared: SmimeStore | undefined;

export function smimeStore(): SmimeStore {
  shared ??= typeof indexedDB === 'undefined' ? memoryStore() : indexedDbStore();
  return shared;
}

/** For tests: use another store. */
export function setSmimeStore(next: SmimeStore | undefined): void {
  shared = next;
}
