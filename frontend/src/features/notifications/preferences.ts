import { useSyncExternalStore } from 'react';

/**
 * What the user chose about notifications of new mail (VIN-230). It is a choice of this browser, not of the account: the
 * browser's permission is per browser too, so it is kept here (localStorage) and not on the server. Off until the user turns it on.
 */
export interface NotificationPreferences {
  /** Whether new mail is announced while the application is open in the background. */
  enabled: boolean;
  /** Whether the notification names the sender and the subject. Off: it only says that there is new mail. */
  details: boolean;
}

export const ENABLED_KEY = 'vinette.notifications';
export const DETAILS_KEY = 'vinette.notifications.details';

const listeners = new Set<() => void>();
let cached: NotificationPreferences | null = null;

function read(): NotificationPreferences {
  try {
    return {
      enabled: localStorage.getItem(ENABLED_KEY) === '1',
      details: localStorage.getItem(DETAILS_KEY) === '1',
    };
  } catch {
    return { enabled: false, details: false };
  }
}

/** The current choice (a stable object until it changes). */
export function notificationPreferences(): NotificationPreferences {
  return (cached ??= read());
}

export function setNotificationPreferences(change: Partial<NotificationPreferences>): void {
  const next = { ...notificationPreferences(), ...change };
  try {
    localStorage.setItem(ENABLED_KEY, next.enabled ? '1' : '0');
    localStorage.setItem(DETAILS_KEY, next.details ? '1' : '0');
  } catch {
    // storage is not available: the choice lasts until the page is closed
  }
  cached = next;
  listeners.forEach((listener) => listener());
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  const onStorage = (event: StorageEvent) => {
    if (event.key === ENABLED_KEY || event.key === DETAILS_KEY || event.key === null) {
      cached = null; // another tab changed it
      listener();
    }
  };
  window.addEventListener('storage', onStorage);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('storage', onStorage);
  };
}

export function useNotificationPreferences(): NotificationPreferences {
  return useSyncExternalStore(subscribe, notificationPreferences, notificationPreferences);
}

/** For tests: forget what was read, so the next read looks at the storage again. */
export function resetNotificationPreferencesForTests(): void {
  cached = null;
}
