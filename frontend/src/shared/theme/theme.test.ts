import {
  applyTheme,
  readThemePreference,
  resolveTheme,
  setThemePreference,
  THEME_STORAGE_KEY,
} from './theme';

function systemIs(dark: boolean) {
  vi.stubGlobal(
    'matchMedia',
    vi.fn(() => ({ matches: dark, addEventListener: vi.fn(), removeEventListener: vi.fn() })),
  );
}

beforeEach(() => {
  localStorage.clear();
  document.documentElement.removeAttribute('data-theme');
  document.documentElement.removeAttribute('style');
  systemIs(false);
});
afterEach(() => vi.unstubAllGlobals());

describe('theme', () => {
  it('follows the system until the user chooses', () => {
    expect(readThemePreference()).toBe('system');

    systemIs(true);
    expect(resolveTheme('system')).toBe('dark');
    systemIs(false);
    expect(resolveTheme('system')).toBe('light');
  });

  it('puts the dark theme on the page and takes it off', () => {
    setThemePreference('dark');
    expect(document.documentElement).toHaveAttribute('data-theme', 'dark');
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('dark');

    setThemePreference('light');
    expect(document.documentElement).not.toHaveAttribute('data-theme');
  });

  it('"as in the system" forgets the choice and takes the system theme', () => {
    setThemePreference('light');
    systemIs(true);

    setThemePreference('system');

    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBeNull();
    expect(document.documentElement).toHaveAttribute('data-theme', 'dark');
  });

  it('an explicit choice wins over the system', () => {
    systemIs(true);
    setThemePreference('light');

    expect(applyTheme()).toBe('light');
  });

  it('ignores a value it does not know', () => {
    localStorage.setItem(THEME_STORAGE_KEY, 'purple');

    expect(readThemePreference()).toBe('system');
  });
});
