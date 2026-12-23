// Where the keys live (VIN-226): in this browser only, in IndexedDB. The private key is stored already locked with the user's passphrase; the passphrase is
// not stored at all. The store is per browser profile and per mailbox address; nothing here is ever sent to the server.
export interface OwnKey {
  /** The mailbox the key belongs to. */
  address: string;
  /** Armored, locked with the passphrase. */
  privateKey: string;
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
  removeOwn(address: string): Promise<void>;
  listPublic(owner: string): Promise<PublicKeyEntry[]>;
  putPublic(entry: PublicKeyEntry): Promise<void>;
  removePublic(owner: string, fingerprint: string): Promise<void>;
}

const DB_NAME = 'vinette-pgp';

function request<T>(r: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error ?? new Error('IndexedDB failed'));
  });
}

function done(t: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    t.oncomplete = () => resolve();
    t.onabort = () => reject(t.error ?? new Error('IndexedDB failed'));
    t.onerror = () => reject(t.error ?? new Error('IndexedDB failed'));
  });
}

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
    // A deletion counts only when the transaction is committed: "the keys are gone" must be true when it is said (VIN-352).
    removeOwn: async (address) => {
      const own = await store('own', 'readwrite');
      const committed = done(own.transaction);
      own.delete(address);
      await committed;
    },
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
