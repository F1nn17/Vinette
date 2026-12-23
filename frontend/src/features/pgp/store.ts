// Where the keys live (VIN-226): in this browser only, in IndexedDB. The private key is stored already locked with the user's passphrase; the passphrase is
// not stored at all. The store is per browser profile and per mailbox address; nothing here is ever sent to the server.
import { remove, replaceIf, request } from '@/shared/lib/idb';
import type { Wrapped } from '@/shared/lib/key-wrap';

export interface OwnKey {
  /** The mailbox the key belongs to. */
  address: string;
  /** The armored key, locked with the passphrase, sealed again under it (VIN-351). */
  wrapped?: Wrapped;
  /** A record from before VIN-351: the armored key as OpenPGP locked it. Sealed at the next correct passphrase. */
  privateKey?: string;
  publicKey: string;
  fingerprint: string;
}

export interface PublicKeyEntry {
  /** The mailbox of the user whose address book this is. */
  owner: string;
  fingerprint: string;
  armored: string;
  addresses: string[];
  name: string;
}

export interface PgpStore {
  getOwn(address: string): Promise<OwnKey | undefined>;
  setOwn(key: OwnKey): Promise<void>;
  /** Writes `next` only if the record still holds the unsealed key `expected`: a key deleted or replaced meanwhile must not come back. */
  replaceOwn(expected: string, next: OwnKey): Promise<void>;
  removeOwn(address: string): Promise<void>;
  listPublic(owner: string): Promise<PublicKeyEntry[]>;
  putPublic(entry: PublicKeyEntry): Promise<void>;
  removePublic(owner: string, fingerprint: string): Promise<void>;
}

const DB_NAME = 'vinette-pgp';

function open(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const r = indexedDB.open(DB_NAME, 1);
    r.onupgradeneeded = () => {
      r.result.createObjectStore('own', { keyPath: 'address' });
      r.result.createObjectStore('public', { keyPath: ['owner', 'fingerprint'] });
    };
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error ?? new Error('IndexedDB failed'));
  });
}

/** The store in IndexedDB. */
export function indexedDbStore(): PgpStore {
  let db: Promise<IDBDatabase> | undefined;
  const store = async (name: 'own' | 'public', mode: IDBTransactionMode) =>
    (await (db ??= open())).transaction(name, mode).objectStore(name);
  return {
    getOwn: async (address) =>
      (await request((await store('own', 'readonly')).get(address))) as OwnKey | undefined,
    setOwn: async (key) => void (await request((await store('own', 'readwrite')).put(key))),
    replaceOwn: async (expected, next) =>
      replaceIf<OwnKey>(
        await store('own', 'readwrite'),
        next.address,
        (found) => found?.privateKey === expected,
        next,
      ),
    removeOwn: async (address) => remove(await store('own', 'readwrite'), address),
    listPublic: async (owner) =>
      ((await request((await store('public', 'readonly')).getAll())) as PublicKeyEntry[]).filter(
        (e) => e.owner === owner,
      ),
    putPublic: async (entry) =>
      void (await request((await store('public', 'readwrite')).put(entry))),
    removePublic: async (owner, fingerprint) =>
      void (await request((await store('public', 'readwrite')).delete([owner, fingerprint]))),
  };
}

/** A store in memory (tests; a browser without IndexedDB). */
export function memoryStore(): PgpStore {
  const own = new Map<string, OwnKey>();
  const pub = new Map<string, PublicKeyEntry>();
  const id = (owner: string, fingerprint: string) => `${owner}|${fingerprint}`;
  return {
    getOwn: (address) => Promise.resolve(own.get(address)),
    setOwn: (key) => (own.set(key.address, key), Promise.resolve()),
    replaceOwn: (expected, next) => {
      if (own.get(next.address)?.privateKey === expected) own.set(next.address, next);
      return Promise.resolve();
    },
    removeOwn: (address) => (own.delete(address), Promise.resolve()),
    listPublic: (owner) => Promise.resolve([...pub.values()].filter((e) => e.owner === owner)),
    putPublic: (e) => (pub.set(id(e.owner, e.fingerprint), e), Promise.resolve()),
    removePublic: (owner, fingerprint) => (pub.delete(id(owner, fingerprint)), Promise.resolve()),
  };
}

let shared: PgpStore | undefined;

/** The store of this browser. */
export function pgpStore(): PgpStore {
  shared ??= typeof indexedDB === 'undefined' ? memoryStore() : indexedDbStore();
  return shared;
}

/** For tests: use another store. */
export function setPgpStore(next: PgpStore | undefined): void {
  shared = next;
}
