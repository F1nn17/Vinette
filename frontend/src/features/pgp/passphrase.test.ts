import { describe, expect, it } from 'vitest';
import { MIN_PASSPHRASE, passphraseStrength } from './passphrase';

describe('passphraseStrength', () => {
  it('asks for at least 12 characters', () => {
    expect(MIN_PASSPHRASE).toBe(12);
    expect(passphraseStrength('')).toBe('short');
    expect(passphraseStrength('Abcdef1!xyz')).toBe('short'); // 11
    expect(passphraseStrength('Abcdef1!xyzq')).not.toBe('short'); // 12
  });

  it('counts characters, not UTF-16 units', () => {
    expect(passphraseStrength('😀'.repeat(11))).toBe('short');
    expect(passphraseStrength('😀'.repeat(12))).not.toBe('short');
  });

  it('calls a repeated character weak even when long', () => {
    expect(passphraseStrength('a'.repeat(30))).toBe('weak');
    expect(passphraseStrength('abababababab')).toBe('weak');
  });

  it('rates a longer, varied password higher', () => {
    expect(passphraseStrength('correct horse battery')).toBe('good');
    expect(passphraseStrength('Tr0ub4dor&3xyz')).toBe('good');
    expect(passphraseStrength('lowercaseonlyx')).toBe('fair');
  });

  it('works for Cyrillic', () => {
    expect(passphraseStrength('синий трактор пел громко')).toBe('good');
  });
});
