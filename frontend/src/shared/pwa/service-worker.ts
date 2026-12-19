import { useSyncExternalStore } from 'react';

/**
 * The service worker of the application (public/sw.js, VIN-230) and its updates. The worker keeps the static files so that the
 * installed application opens without a network; nothing of the mail is ever stored by it (docs/adr/0029).
 * A new version does not replace the running one on its own: it waits, the screen offers "Update", and only then the page is
 * reloaded on the new one, so that nobody loses a message they are writing.
 */
export const SERVICE_WORKER_URL = '/sw.js';

let waiting: ServiceWorker | null = null;
const listeners = new Set<() => void>();

function setWaiting(worker: ServiceWorker | null) {
  waiting = worker;
  listeners.forEach((listener) => listener());
}

/** Whether a new version of the application is downloaded and waits for the user's word. */
export function useUpdateReady(): boolean {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
    () => waiting !== null,
    () => false,
  );
}

/** Switches to the waiting version; the page reloads itself when the new worker has taken over. */
export function applyUpdate(): void {
  waiting?.postMessage({ type: 'SKIP_WAITING' });
}

/** How often an open application asks whether there is a new version (it also asks on every start). */
export const UPDATE_CHECK_MS = 60 * 60 * 1000;

function watch(registration: ServiceWorkerRegistration) {
  const check = () => {
    // A worker that has finished installing while another one still controls the page is the update.
    if (registration.waiting && navigator.serviceWorker.controller)
      setWaiting(registration.waiting);
  };
  check();
  registration.addEventListener('updatefound', () => {
    const next = registration.installing;
    next?.addEventListener('statechange', () => {
      if (next.state === 'installed') check();
    });
  });
  setInterval(() => void registration.update().catch(() => undefined), UPDATE_CHECK_MS);
}

/**
 * Registers the worker. Only in a built application: the development server has no worker, and where the browser has none (or the
 * page is not secure) the application simply works without it.
 */
export async function registerServiceWorker(): Promise<void> {
  if (!import.meta.env.PROD || !('serviceWorker' in navigator)) return;
  try {
    const registration = await navigator.serviceWorker.register(SERVICE_WORKER_URL, { scope: '/' });
    watch(registration);
    let reloading = false;
    navigator.serviceWorker.addEventListener('controllerchange', () => {
      // The first worker takes over a page that had none (no controller before): nothing to reload then.
      if (reloading || !waiting) return;
      reloading = true;
      window.location.reload();
    });
  } catch {
    // no worker: the application is the same, only without the offline shell
  }
}

/** For tests. */
export function resetUpdateStateForTests(worker: ServiceWorker | null = null): void {
  setWaiting(worker);
}
