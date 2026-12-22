/** A new key password is at least this long (VIN-307, ASVS: a locked key is only as strong as its password). */
export const MIN_PASSPHRASE = 12;

export type Strength = 'short' | 'weak' | 'fair' | 'good';

/**
 * A rough, local estimate of how hard a password is to guess (nothing is sent anywhere, no word lists).
 * Length counts most; a password that is only one repeated character, or very few different ones, is weak.
 */
export function passphraseStrength(passphrase: string): Strength {
  const length = [...passphrase].length;
  if (length < MIN_PASSPHRASE) return 'short';
  const different = new Set(passphrase).size;
  const kinds = [/\p{Ll}/u, /\p{Lu}/u, /\p{Nd}/u, /[^\p{L}\p{Nd}]/u].filter((re) =>
    re.test(passphrase),
  ).length;
  if (different < 6) return 'weak';
  if (length >= 20 && different >= 10) return 'good';
  if (length >= 14 && kinds >= 3 && different >= 8) return 'good';
  if (kinds >= 2 || different >= 9) return 'fair';
  return 'weak';
}
