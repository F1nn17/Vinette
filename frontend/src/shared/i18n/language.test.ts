import {
  applyDocumentLanguage,
  initialLanguage,
  languageFor,
  rememberedLanguage,
  rememberLanguage,
} from './language';

afterEach(() => {
  localStorage.clear();
  vi.restoreAllMocks();
});

describe('languageFor', () => {
  it('takes the chosen language, else the browser language if the application has it, else Russian', () => {
    expect(languageFor('en-GB', 'ru-RU')).toBe('en-GB');
    expect(languageFor('en-US', 'en-GB')).toBe('en-US');
    expect(languageFor(null, 'en-GB')).toBe('en-GB');
    expect(languageFor(null, 'en-AU')).toBe('en-GB');
    expect(languageFor(null, 'en-IE')).toBe('en-GB');
    expect(languageFor('', 'EN-us')).toBe('en-US');
    expect(languageFor(null, 'en-CA')).toBe('en-US');
    expect(languageFor(null, 'en')).toBe('en-US');
    // the plain "en" of before the two Englishes is American English
    expect(languageFor('en', 'ru-RU')).toBe('en-US');
    expect(languageFor(undefined, 'ru')).toBe('ru');
    expect(languageFor(null, 'it-IT')).toBe('ru');
    expect(languageFor('it', 'ru')).toBe('ru');
    expect(languageFor(null, 'de-AT')).toBe('de');
    expect(languageFor(null, 'fr_CA')).toBe('fr');
    expect(languageFor(null, 'es-419')).toBe('es');
    expect(languageFor(null, 'hy-AM')).toBe('hy');
    expect(languageFor(null, '')).toBe('ru');
  });
});

describe('the remembered language', () => {
  it('is kept for an explicit choice and forgotten for "same as the browser"', () => {
    expect(rememberedLanguage()).toBeNull();

    rememberLanguage('en');
    expect(rememberedLanguage()).toBe('en-US');

    rememberLanguage('');
    expect(rememberedLanguage()).toBeNull();
    rememberLanguage('en');
    rememberLanguage(null);
    expect(rememberedLanguage()).toBeNull();
  });

  it('ignores a language the application does not have', () => {
    localStorage.setItem('vinette.language', 'it');

    expect(rememberedLanguage()).toBeNull();
    rememberLanguage('it');
    expect(localStorage.getItem('vinette.language')).toBeNull();
  });

  it('is the start language, else the browser one; a browser that keeps nothing is no problem', () => {
    vi.spyOn(navigator, 'language', 'get').mockReturnValue('en-US');
    expect(initialLanguage()).toBe('en-US');

    rememberLanguage('ru');
    expect(initialLanguage()).toBe('ru');

    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    expect(initialLanguage()).toBe('en-US');
    expect(() => rememberLanguage('ru')).not.toThrow();
  });
});

describe('applyDocumentLanguage', () => {
  it('tells the page which language it is in', () => {
    applyDocumentLanguage('en');
    expect(document.documentElement.lang).toBe('en');
    applyDocumentLanguage('ru');
    expect(document.documentElement.lang).toBe('ru');
  });
});
