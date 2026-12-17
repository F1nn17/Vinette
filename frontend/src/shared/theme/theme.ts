import { useSyncExternalStore } from 'react';
import { applyBranding } from '@/shared/lib/branding';

/** What the user chose: a theme, or "as in the system". It is kept in this browser only: a phone and a desktop may differ. */
export type ThemePreference = 'system' | 'light' | 'dark';
export type ResolvedTheme = 'light' | 'dark';

export const THEME_PREFERENCES: readonly ThemePreference[] = ['system', 'light', 'dark'];
/** The same key is read by `public/theme-init.js`, which sets the theme before the first paint. */
export const THEME_STORAGE_KEY = 'vinette-theme';

const DARK_QUERY = '(prefers-color-scheme: dark)';

const listeners = new Set<() => void>();
/** The choice of this page when the browser keeps no storage (a private window): it lasts until the page is closed. */
let memory: ThemePreference | null = null;

export function readThemePreference(): ThemePreference {
  if (memory) return memory;
  try {
    const saved = localStorage.getItem(THEME_STORAGE_KEY);
    return saved === 'light' || saved === 'dark' ? saved : 'system';
  } catch {
    return 'system';
  }
}

function systemIsDark(): boolean {
  return typeof window.matchMedia === 'function' && window.matchMedia(DARK_QUERY).matches;
}

export function resolveTheme(preference: ThemePreference): ResolvedTheme {
  if (preference === 'system') return systemIsDark() ? 'dark' : 'light';
  return preference;
}

/** Puts the theme on the page: the `data-theme` the tokens look at, and the accent that suits it. */
export function applyTheme(): ResolvedTheme {
  const theme = resolveTheme(readThemePreference());
  const root = document.documentElement;
  if (theme === 'dark') root.setAttribute('data-theme', 'dark');
  else root.removeAttribute('data-theme');
  applyBranding(theme);
  listeners.forEach((listener) => listener());
  return theme;
}

/** Remembers the choice and applies it at once. */
export function setThemePreference(preference: ThemePreference): void {
  memory = null;
  try {
    if (preference === 'system') localStorage.removeItem(THEME_STORAGE_KEY);
    else localStorage.setItem(THEME_STORAGE_KEY, preference);
  } catch {
    memory = preference;
  }
  applyTheme();
}

/** Applies the theme at start and follows the system (for "as in the system") and other tabs of this browser. */
export function initTheme(): void {
  applyTheme();
  if (typeof window.matchMedia === 'function') {
    window.matchMedia(DARK_QUERY).addEventListener('change', () => applyTheme());
  }
  window.addEventListener('storage', (event) => {
    if (event.key === THEME_STORAGE_KEY || event.key === null) {
      memory = null;
      applyTheme();
    }
  });
}

const subscribe = (listener: () => void) => {
  listeners.add(listener);
  return () => listeners.delete(listener);
};

/** The user's choice, for the settings. */
export function useThemePreference(): ThemePreference {
  return useSyncExternalStore(subscribe, readThemePreference);
}

/** The theme in effect, for what is drawn in code (the frame of a mail). */
export function useResolvedTheme(): ResolvedTheme {
  return useSyncExternalStore(subscribe, () =>
    document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light',
  );
}
