// Where the S/MIME certificate of the user lives (VIN-270): in this browser only, in IndexedDB, as the file the user gave (a PKCS#12 file, already protected by its
// own password). The password is not stored at all. Per browser profile and per mailbox; nothing here is ever sent to the server.
export interface OwnIdentity {
  /** The mailbox the certificate is for. */
  address: string;
  /** The .p12 / .pfx file as it was given (encrypted by its password). */
  file: Uint8Array;
  /** Who it was issued to, for the settings screen. */
  name: string;
  emails: string[];
  /** The end of validity, milliseconds since 1970. */
  notAfter: number;
}

export interface SmimeStore {
  get(address: string): Promise<OwnIdentity | undefined>;
  set(identity: OwnIdentity): Promise<void>;
  remove(address: string): Promise<void>;
}

const DB_NAME = 'vinette-smime';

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
    // A deletion counts only when the transaction is committed: "the keys are gone" must be true when it is said (VIN-352).
    remove: async (address) => {
      const own = await store('readwrite');
      const committed = done(own.transaction);
      own.delete(address);
      await committed;
    },
  };
}

export function memoryStore(): SmimeStore {
  const own = new Map<string, OwnIdentity>();
  return {
    get: (address) => Promise.resolve(own.get(address)),
    set: (identity) => (own.set(identity.address, identity), Promise.resolve()),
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
