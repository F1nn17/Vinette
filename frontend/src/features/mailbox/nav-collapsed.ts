import { useSyncExternalStore } from 'react';

/** Whether the folder panel of a desktop is folded to a rail of icons. Kept in this browser only, like the theme: a phone and a desktop may differ. */
export const NAV_COLLAPSED_KEY = 'vinette-nav-collapsed';

const listeners = new Set<() => void>();
/** The choice of this page when the browser keeps no storage (a private window): it lasts until the page is closed. */
let memory: boolean | null = null;

function read(): boolean {
  if (memory !== null) return memory;
  try {
    return localStorage.getItem(NAV_COLLAPSED_KEY) === '1';
  } catch {
    return false;
  }
}

export function setNavCollapsed(value: boolean): void {
  try {
    if (value) localStorage.setItem(NAV_COLLAPSED_KEY, '1');
    else localStorage.removeItem(NAV_COLLAPSED_KEY);
    memory = null;
  } catch {
    memory = value;
  }
  listeners.forEach((listener) => listener());
}

function subscribe(onChange: () => void) {
  listeners.add(onChange);
  window.addEventListener('storage', onChange);
  return () => {
    listeners.delete(onChange);
    window.removeEventListener('storage', onChange);
  };
}

export function useNavCollapsed(): boolean {
  return useSyncExternalStore(subscribe, read, () => false);
}
