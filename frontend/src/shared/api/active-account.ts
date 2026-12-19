import { useSyncExternalStore } from 'react';

/**
 * The mailbox the screen shows when more than one is connected (VIN-248): the handle the server gave it, or null for the mailbox the
 * user signed in with. It lives in `sessionStorage`: a reload keeps it, another tab starts on the main mailbox, and closing the
 * browser forgets it (the handle means nothing without the session anyway).
 */
const STORAGE_KEY = 'vinette.account';

/** The header the API reads it from (`X-Vinette-Account`), and the query parameter for the links a header cannot be set on. */
export const ACCOUNT_HEADER = 'X-Vinette-Account';
export const ACCOUNT_QUERY = 'account';

/** What the API answers about the user himself, never about one of the mailboxes: the header would only confuse it. */
const EXEMPT_PREFIXES = [
  '/api/v1/me',
  '/api/v1/auth',
  '/api/v1/accounts',
  '/api/v1/csrf',
  '/api/v1/health',
];

type Listener = () => void;
const listeners = new Set<Listener>();

function read(): string | null {
  try {
    return window.sessionStorage.getItem(STORAGE_KEY) || null;
  } catch {
    return null;
  }
}

let current: string | null = read();

export const getActiveAccount = (): string | null => current;

/** Switches the screen to a connected mailbox (`null`: the main one). Callers drop what was cached for the other one. */
export function setActiveAccount(handle: string | null): void {
  if (handle === current) return;
  current = handle;
  try {
    if (handle) window.sessionStorage.setItem(STORAGE_KEY, handle);
    else window.sessionStorage.removeItem(STORAGE_KEY);
  } catch {
    // storage unavailable: the choice then lasts until the page is reloaded
  }
  for (const listener of listeners) listener();
}

const subscribe = (listener: Listener) => {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
};

export const useActiveAccount = (): string | null =>
  useSyncExternalStore(subscribe, getActiveAccount, () => null);

/** Whether a call to `path` is for the active mailbox (everything except what is about the user himself). */
export function isAccountPath(path: string): boolean {
  return !EXEMPT_PREFIXES.some(
    (prefix) => path === prefix || path.startsWith(prefix + '/') || path.startsWith(prefix + '?'),
  );
}

/** `path` with the active mailbox named in it, for a link the browser opens by itself (a download); unchanged for the main mailbox. */
export function withActiveAccount(path: string): string {
  const handle = current;
  if (!handle || !isAccountPath(path)) return path;
  return `${path}${path.includes('?') ? '&' : '?'}${ACCOUNT_QUERY}=${encodeURIComponent(handle)}`;
}
