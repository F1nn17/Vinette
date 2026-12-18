import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// Advanced search and saved searches (VIN-217): the real backend and a real Dovecot with the test mails of `make seed`. Bob's mailbox.

const rows = (page: Page) => page.locator('a[href^="/mail/@search/"][href*="/INBOX"]');

async function openForm(page: Page) {
  await page.getByRole('button', { name: 'Расширенный поиск' }).click();
  await expect(page.getByRole('dialog', { name: 'Расширенный поиск' })).toBeVisible();
}

test.describe('advanced search', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  test('finds mail from the form, saves the search, opens it from the sidebar and deletes it', async ({
    page,
  }) => {
    await openForm(page);
    await expect(page.getByRole('button', { name: 'Найти' })).toBeDisabled();
    await page.getByLabel('Слова', { exact: true }).fill('квартал');
    await page.getByRole('button', { name: 'Найти' }).click();

    await expect(page).toHaveURL(/\/mail\/@search\/new\?.*q=/);
    await expect(page.getByRole('heading', { level: 1, name: 'Результаты поиска' })).toBeVisible();
    await expect(page.getByRole('link', { name: /Отчёт за квартал/ })).toBeVisible();
    await expect(page.getByText(/Найдено писем: \d+/)).toBeVisible();

    // the open message keeps the search in the address
    await page.getByRole('link', { name: /Отчёт за квартал/ }).click();
    await expect(page.getByRole('heading', { level: 1, name: 'Отчёт за квартал' })).toBeVisible();

    await page.getByRole('button', { name: 'Сохранить поиск' }).click();
    await page.getByLabel('Название').fill('Кварталы e2e');
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();

    const saved = page.getByRole('link', { name: 'Кварталы e2e' });
    await expect(saved).toBeVisible();
    await expect(page).toHaveURL(/\/mail\/@search\/[^/?]+$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Кварталы e2e' })).toBeVisible();

    // a reload keeps the saved search
    await page.reload();
    await expect(page.getByRole('link', { name: /Отчёт за квартал/ })).toBeVisible();
    await expect(saved).toHaveAttribute('aria-current', 'page');

    await page.getByRole('button', { name: 'Удалить поиск' }).click();
    await expect(page).toHaveURL(/\/mail\/inbox/);
    await expect(page.getByRole('link', { name: 'Кварталы e2e' })).toHaveCount(0);
  });

  test('says so when nothing matches', async ({ page }) => {
    await openForm(page);
    await page.getByLabel('Слова', { exact: true }).fill('квартал');
    await page.getByLabel('От кого').fill('nobody-by-this-name');
    await page.getByRole('button', { name: 'Найти' }).click();

    await expect(page.getByText('По этим условиям писем не нашлось.')).toBeVisible();
    await expect(rows(page)).toHaveCount(0);
  });
});
