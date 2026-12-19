/** The languages the application has; no choice (an empty one) follows the browser. */
export const LANGUAGES = ['ru', 'en-US', 'en-GB', 'de', 'fr', 'es', 'hy'] as const;
export type Language = (typeof LANGUAGES)[number];

/** The language of the first screens when nothing else is known; Russian is the default of the application. */
export const DEFAULT_LANGUAGE: Language = 'ru';

/** Where the last explicit choice is kept in the browser, so that the sign-in screen and the first paint already speak that language. */
const STORAGE_KEY = 'vinette.language';

/**
 * The language a stored or typed tag stands for, or undefined. The old plain "en" (before the two Englishes, VIN-252) is American English; a
 * regional English other than the two (en-AU, en-NZ, en-IE, en-ZA…) is British (those spell like it), any other English is American.
 */
export function normaliseLanguage(tag: string | null | undefined): Language | undefined {
  if (!tag) return undefined;
  const own = LANGUAGES.find((l) => l.toLowerCase() === tag.toLowerCase());
  if (own) return own;
  const [primary, region] = tag.toLowerCase().split(/[-_]/);
  if (primary === 'en')
    return region && region !== 'us' && region.length === 2 && region !== 'ca' && region !== 'ph'
      ? 'en-GB'
      : 'en-US';
  return LANGUAGES.find((l) => l === primary);
}

/** The language to show for a choice: the chosen one, or, for none, the browser's if the application has it, else Russian. */
export function languageFor(
  choice: string | null | undefined,
  browser: string = typeof navigator === 'undefined' ? '' : navigator.language,
): Language {
  return normaliseLanguage(choice) ?? normaliseLanguage(browser) ?? DEFAULT_LANGUAGE;
}

/** The language the user chose last in this browser, if any (the browser may keep nothing: then none). */
export function rememberedLanguage(): Language | null {
  try {
    const stored = localStorage.getItem(STORAGE_KEY);
    return normaliseLanguage(stored) ?? null;
  } catch {
    return null;
  }
}

/** Keeps an explicit choice in the browser; no choice (follow the browser) forgets it. */
export function rememberLanguage(choice: string | null | undefined): void {
  try {
    const own = normaliseLanguage(choice);
    if (own) localStorage.setItem(STORAGE_KEY, own);
    else localStorage.removeItem(STORAGE_KEY);
  } catch {
    // the browser keeps nothing: the next start follows the browser, which is harmless
  }
}

/** The language to start with: the remembered choice, else the browser's. */
export function initialLanguage(): Language {
  return rememberedLanguage() ?? languageFor(null);
}

/** Tells the browser and assistive technology which language the page is in (spelling, hyphenation, screen reader voice). */
export function applyDocumentLanguage(language: string): void {
  if (typeof document !== 'undefined') document.documentElement.lang = language;
}
