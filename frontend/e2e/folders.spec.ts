import { expect, test } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// Managing folders (VIN-210): make one in the settings, see it in the sidebar, rename it, hide it, delete it after a confirmation. The scenario removes
// what it made.

test('a folder is made, renamed, hidden and deleted in the settings', async ({ page }) => {
  const name = `E2E ${Date.now()}`;
  const renamed = `${name} B`;
  await signIn(page, accounts.bob);
  await page.goto('/settings');
  await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();

  await page.getByRole('button', { name: 'Новая папка' }).click();
  await page.getByRole('dialog').getByLabel('Название').fill(name);
  await page.getByRole('dialog').getByRole('button', { name: 'Создать' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
  await expect(page.getByRole('navigation').getByRole('link', { name })).toBeVisible();

  await page.getByRole('button', { name: `Переименовать или переместить «${name}»` }).click();
  await page.getByRole('dialog').getByLabel('Название').fill(renamed);
  await page.getByRole('dialog').getByRole('button', { name: 'Сохранить' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
  await expect(page.getByRole('navigation').getByRole('link', { name: renamed })).toBeVisible();

  await page.getByRole('button', { name: `Скрыть «${renamed}» из боковой панели` }).click();
  await expect(page.getByRole('navigation').getByRole('link', { name: renamed })).toBeHidden();
  await expect(
    page.getByRole('listitem').filter({ hasText: renamed }).getByText('скрыта'),
  ).toBeVisible();

  await page.getByRole('button', { name: `Удалить «${renamed}»` }).click();
  await expect(page.getByRole('dialog').getByText(/навсегда/)).toBeVisible();
  await page.getByRole('dialog').getByRole('button', { name: 'Удалить папку' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
  await expect(page.getByText(renamed)).toBeHidden();

  await signOutViaApi(page);
});
