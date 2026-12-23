import { expect, test, type Page } from './test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi, waitForAppReady } from './helpers';
import { remove, saveMail } from './mail-helpers';

// The dark theme (VIN-214): the choice in the settings, kept in this browser; "as in the system" follows the browser; every key screen passes axe
// (AA contrast) in the dark theme; the body of a mail stays on its own light page.

const dark = (page: Page) => expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
const light = (page: Page) =>
  expect(page.locator('html')).not.toHaveAttribute('data-theme', 'dark');

test.describe('theme: the choice', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  test('"Тёмная" applies at once, survives a reload, and "Как в системе" goes back to the browser', async ({
    page,
  }) => {
    await page.goto('/settings');
    await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();
    await light(page);

    await page.getByRole('button', { name: 'Тёмная', exact: true }).click();
    await dark(page);
    await page.reload();
    await waitForAppReady(page);
    await dark(page);

    await page.getByRole('button', { name: 'Как в системе', exact: true }).click();
    await light(page);
  });

  test('a message is turned dark in the dark theme', async ({ page }) => {
    // A mail written for a white page (light, no pictures): the one that is mostly a picture or has a dark design stays as written (VIN-253), so the mail
    // is made here rather than taken from the list, where the seeded newsletter with pictures comes first and e2e piles up other mail.
    const subject = `Тема e2e ${Date.now()}`;
    saveMail(
      accounts.bob.address,
      'INBOX',
      [
        'From: Sender <sender@vinette.test>',
        `To: ${accounts.bob.address}`,
        `Subject: ${subject}`,
        `Message-ID: <theme-${Date.now()}@vinette.test>`,
        `Date: ${new Date().toUTCString()}`,
        'MIME-Version: 1.0',
        'Content-Type: text/html; charset=utf-8',
        '',
        '<html><body><h1>Heading</h1><p>A light page with a little text.</p></body></html>',
        '',
      ].join('\r\n'),
    );
    try {
      await page.emulateMedia({ colorScheme: 'dark' });
      await page.goto('/mail/inbox');
      await dark(page);
      await page.locator('a[href^="/mail/inbox/"]', { hasText: subject }).first().click();
      const frame = page.locator('iframe');
      await expect(frame).toBeVisible();
      await expect(frame).toHaveCSS('filter', /invert/);
    } finally {
      await remove(page, subject).catch(() => undefined);
    }
  });
});

test.describe('theme: accessibility in the dark theme', () => {
  test.use({ colorScheme: 'dark' });

  test('the sign-in screen', async ({ page }) => {
    await page.goto('/login');
    await waitForAppReady(page);
    await dark(page);
    await expect(page.getByRole('button', { name: 'Войти', exact: true })).toBeVisible();
    await expectAccessible(page, 'dark: sign-in');
  });

  // The list a `select` opens is drawn by the browser: it takes its colours from the field itself, and a see-through field gives a light list in the dark
  // theme. The list is a window of its own that a screenshot of the page does not hold, so what it is drawn from is checked.
  test('the list of the addresses of "От" is drawn in the colours of the dark theme', async ({
    page,
  }) => {
    await signIn(page, accounts.bob);
    await page.goto('/compose');
    const from = page.getByLabel('От', { exact: true });
    await expect(from).toBeVisible();
    await expect(from).toHaveCSS('color-scheme', 'dark');
    await expect(from).toHaveCSS('background-color', 'rgb(26, 28, 33)'); // --surface of the dark theme
    await expect(from).toHaveCSS('color', 'rgb(241, 242, 244)'); // --ink
    await signOutViaApi(page);
  });

  test('the list, the new message and the settings', async ({ page }) => {
    await signIn(page, accounts.bob);
    await dark(page);
    await expect(page.getByRole('checkbox').first()).toBeVisible();
    await expectAccessible(page, 'dark: the list');

    await page.goto('/compose');
    await expect(page.getByRole('button', { name: 'Отправить', exact: true })).toBeVisible();
    await expectAccessible(page, 'dark: the new message');

    await page.goto('/settings');
    await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();
    await expectAccessible(page, 'dark: the settings');

    await page.goto('/filters');
    await expect(page.getByRole('heading', { level: 1, name: 'Фильтры' })).toBeVisible();
    await expectAccessible(page, 'dark: the filters');
    await signOutViaApi(page);
  });
});
