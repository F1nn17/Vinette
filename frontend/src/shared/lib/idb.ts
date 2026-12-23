// The little of IndexedDB that the stores of keys share.
const failed = () => new Error('IndexedDB failed');

export function request<T>(r: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error ?? failed());
  });
}

function committed(t: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    t.oncomplete = () => resolve();
    t.onabort = t.onerror = () => reject(t.error ?? failed());
  });
}

/** A deletion counts only when the transaction is committed: "the keys are gone" must be true when it is said (VIN-352). */
export function remove(store: IDBObjectStore, key: IDBValidKey): Promise<void> {
  const done = committed(store.transaction);
  store.delete(key);
  return done;
}

/**
 * Writes `next` only if the record under `key` is still the one `same` expects, in one transaction: the record is the old one or the new one, never half
 * of each, and one that was deleted meanwhile does not come back (VIN-351).
 */
export function replaceIf<T>(
  store: IDBObjectStore,
  key: IDBValidKey,
  same: (found: T | undefined) => boolean,
  next: T,
): Promise<void> {
  const done = committed(store.transaction);
  const found = store.get(key);
  found.onsuccess = () => {
    if (same(found.result as T | undefined)) store.put(next);
  };
  return done;
}
