import i18n, { type BackendModule } from 'i18next';
import { initReactI18next } from 'react-i18next';
import {
  applyDocumentLanguage,
  DEFAULT_LANGUAGE,
  initialLanguage,
  type Language,
} from './language';
import ru from './ru.json';

/**
 * The dictionaries other than the default one are separate files, loaded when their language is needed (VIN-231): the first page carries one
 * dictionary, not six. A language is added with its file and one line here (docs/translating.md).
 */
const LOADERS: Record<
  Exclude<Language, typeof DEFAULT_LANGUAGE>,
  () => Promise<{ default: object }>
> = {
  'en-US': () => import('./en-US.json'),
  'en-GB': () => import('./en-GB.json'),
  de: () => import('./de.json'),
  fr: () => import('./fr.json'),
  es: () => import('./es.json'),
  hy: () => import('./hy.json'),
};

const lazyDictionaries: BackendModule = {
  type: 'backend',
  init() {},
  read(language, _namespace, callback) {
    const load = (LOADERS as Record<string, (() => Promise<{ default: object }>) | undefined>)[
      language
    ];
    if (!load) {
      callback(new Error(`No dictionary for ${language}`), null);
      return;
    }
    load().then(
      (module) => callback(null, module.default),
      (error: unknown) => callback(error instanceof Error ? error : new Error(String(error)), null),
    );
  },
};

/** Resolves when the dictionary of the first language is there: the page is drawn after it, so it never flashes in another language. */
export const i18nReady = i18n
  .use(lazyDictionaries)
  .use(initReactI18next)
  .init({
    resources: { [DEFAULT_LANGUAGE]: { translation: ru } },
    partialBundledLanguages: true,
    // The remembered choice, else the browser's language; the settings correct it once they are read after sign-in (`LanguageSync`).
    lng: initialLanguage(),
    // British English is an overlay: the texts it does not spell differently come from American English.
    fallbackLng: { 'en-GB': ['en-US', DEFAULT_LANGUAGE], default: [DEFAULT_LANGUAGE] },
    load: 'currentOnly',
    interpolation: { escapeValue: false },
  });

applyDocumentLanguage(i18n.language);
i18n.on('languageChanged', applyDocumentLanguage);

export default i18n;
