import { expect, test } from '@playwright/test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi } from './helpers';

// The languages of the interface (VIN-231): each one can be chosen in the settings, the screen speaks it at once, the document says which
// language it is in, the choice survives a reload, and the screen in that language passes the same accessibility audit.

const languages = [
  { code: 'de', name: 'Deutsch', title: 'Einstellungen', language: 'Sprache' },
  { code: 'fr', name: 'Français', title: 'Réglages', language: 'Langue' },
  { code: 'es', name: 'Español', title: 'Ajustes', language: 'Idioma' },
  { code: 'hy', name: 'Հայերեն', title: 'Կարգավորումներ', language: 'Լեզու' },
  { code: 'en-US', name: 'English (US)', title: 'Settings', language: 'Language' },
  { code: 'en-GB', name: 'English (UK)', title: 'Settings', language: 'Language' },
] as const;

test.describe('languages', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.alice);
  });

  test.afterEach(async ({ page }) => {
    await page.evaluate(async () => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      await fetch('/api/v1/settings', {
        method: 'PATCH',
        headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
        body: JSON.stringify({ language: '' }),
      });
    });
    await signOutViaApi(page);
  });

  for (const { code, name, title, language } of languages) {
    test(`${name}: chosen in the settings, spoken at once, kept after a reload, accessible`, async ({
      page,
    }) => {
      await page.goto('/settings');
      await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();

      const saved = page.waitForResponse(
        (r) => r.url().endsWith('/api/v1/settings') && r.request().method() === 'PATCH',
      );
      await page.getByRole('combobox', { name: 'Язык' }).selectOption(code);
      await saved;

      await expect(page.getByRole('heading', { level: 1, name: title })).toBeVisible();
      await expect(page.getByRole('combobox', { name: language })).toHaveValue(code);
      await expect(page.locator('html')).toHaveAttribute('lang', code);
      await expectAccessible(page, `settings in ${name}`);

      await page.reload();
      await expect(page.getByRole('heading', { level: 1, name: title })).toBeVisible();
      await expect(page.locator('html')).toHaveAttribute('lang', code);

      // the mailbox itself is in that language too, not only the settings
      await page.goto('/mail/inbox');
      await expect(page.getByRole('navigation').first()).toBeVisible();
      await expect(page.getByText('Входящие', { exact: true })).toHaveCount(0);
      await expectAccessible(page, `inbox in ${name}`);
    });
  }
});
