import type { components } from '@/shared/api/schema';

export interface Branding {
  name: string;
  headline?: string | null;
  tagline?: string | null;
  accent: string;
  poweredBy: boolean;
  logoUrl: string;
  faviconUrl: string;
}

export const DEFAULT_NAME = 'Vinette';
export const DEFAULT_LOGO_URL = '/icons/vinette.svg';

const DEFAULT_BRANDING: Branding = {
  name: DEFAULT_NAME,
  accent: '#8E2043',
  poweredBy: true,
  logoUrl: DEFAULT_LOGO_URL,
  faviconUrl: '/favicon.svg',
};

/** Branding injected by the server into index.html (see #vinette-config); defaults in dev. */
export function getBranding(): Branding {
  try {
    const el = document.getElementById('vinette-config');
    if (el?.textContent) {
      const parsed = JSON.parse(el.textContent) as { branding?: Partial<Branding> };
      return { ...DEFAULT_BRANDING, ...parsed.branding };
    }
  } catch {
    // fall through to defaults
  }
  return DEFAULT_BRANDING;
}

/** How people sign in (`GET /api/v1/auth/config`); the server also writes it into index.html. */
export type AuthConfig = components['schemas']['AuthConfigResponse'];

/** The sign-in mode injected by the server into index.html; null in dev, where the page does not come from the server. */
export function getEmbeddedAuthConfig(): AuthConfig | null {
  try {
    const el = document.getElementById('vinette-config');
    if (el?.textContent) {
      const parsed = JSON.parse(el.textContent) as { auth?: AuthConfig };
      if (parsed.auth && typeof parsed.auth.mode === 'string') return parsed.auth;
    }
  } catch {
    // no usable block: ask the server
  }
  return null;
}

/** Darkens a #RRGGBB color; used to derive the hover shade of a custom accent. */
export function darken(hex: string, amount = 0.25): string {
  const n = parseInt(hex.slice(1), 16);
  const channel = (shift: number) =>
    Math.round(((n >> shift) & 0xff) * (1 - amount))
      .toString(16)
      .padStart(2, '0');
  return `#${channel(16)}${channel(8)}${channel(0)}`;
}

/** The surface of the dark theme (`--surface` in tokens.css): a custom accent must be readable on it. */
const DARK_SURFACE = '#1a1c21';
/** The text on an accent button in the dark theme (`--on-accent`). */
const DARK_ON_ACCENT = '#15171c';

function luminance(hex: string): number {
  const n = parseInt(hex.slice(1), 16);
  const channel = (shift: number) => {
    const c = ((n >> shift) & 0xff) / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * channel(16) + 0.7152 * channel(8) + 0.0722 * channel(0);
}

/** The WCAG contrast ratio of two #RRGGBB colors. */
export function contrast(a: string, b: string): number {
  const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (light! + 0.05) / (dark! + 0.05);
}

/** Mixes a #RRGGBB color with white. */
export function lighten(hex: string, amount: number): string {
  const n = parseInt(hex.slice(1), 16);
  const channel = (shift: number) =>
    Math.round(((n >> shift) & 0xff) * (1 - amount) + 255 * amount)
      .toString(16)
      .padStart(2, '0');
  return `#${channel(16)}${channel(8)}${channel(0)}`;
}

/**
 * The accent for the dark theme: the organization's accent, lightened until it reads as text on the dark surface (4.5 : 1) and carries
 * dark text on a button (4.5 : 1 as well). A dark accent that is lightened a lot looks different, but it stays the same hue.
 */
export function accentForDark(hex: string): string {
  for (let step = 0; step <= 20; step++) {
    const candidate = lighten(hex, step * 0.05);
    if (contrast(candidate, DARK_SURFACE) >= 4.5 && contrast(DARK_ON_ACCENT, candidate) >= 4.5) {
      return candidate;
    }
  }
  return lighten(hex, 1);
}

/**
 * Overrides the accent tokens at runtime (white-label). The default accent keeps the exact shades of the spec in both themes
 * (tokens.css has the dark ones); a custom one is derived: as it is in the light theme, lightened in the dark one.
 */
export function applyBranding(theme: 'light' | 'dark' = 'light'): void {
  const { accent } = getBranding();
  const style = document.documentElement.style;
  if (accent.toLowerCase() === DEFAULT_BRANDING.accent.toLowerCase()) {
    for (const name of ['--accent', '--accent-hover', '--accent-soft']) style.removeProperty(name);
    return;
  }
  const shade = theme === 'dark' ? accentForDark(accent) : accent;
  style.setProperty('--accent', shade);
  style.setProperty('--accent-hover', theme === 'dark' ? lighten(shade, 0.15) : darken(accent));
  style.setProperty('--accent-soft', theme === 'dark' ? `${shade}24` : `${accent}17`);
}
