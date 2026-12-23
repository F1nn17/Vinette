import { randomUUID } from 'node:crypto';
import { expect, test, type Page } from './test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, submitLogin } from './helpers';

// Signing out of a browser that keeps keys (VIN-352): the question, the box that is off, keys that stay unless it is ticked. The key is made by the application
// itself in Settings; its password is made up for this run.

test.use({ actionTimeout: 15_000 });

const PASSPHRASE = `e2e ${randomUUID()}`;

/** Signs in again where signing out left the page: the application comes back to the screen it was left from. */
async function signInAgain(page: Page) {
  await expect(page).toHaveURL(/\/login$/);
  await submitLogin(page, accounts.bob.address, accounts.bob.password);
  await expect(page).not.toHaveURL(/\/login$/);
  await page.goto('/settings');
}

async function openMenuAndSignOut(page: Page) {
  await page.getByRole('button', { name: /Меню аккаунта/ }).click();
  await page.getByRole('menuitem', { name: 'Выйти', exact: true }).click();
}

test('signing out asks about the keys and deletes them only when told to', async ({ page }) => {
  test.setTimeout(120_000);
  await signIn(page, accounts.bob);
  await page.goto('/settings');
  await page.getByRole('button', { name: 'Создать ключ' }).click();
  const create = page.getByRole('dialog');
  await create.getByLabel('Пароль к ключу', { exact: true }).fill(PASSPHRASE);
  await create.getByLabel('Пароль ещё раз').fill(PASSPHRASE);
  await create.getByRole('button', { name: 'Создать ключ' }).click();
  await expect(page.getByText(/Отпечаток:/)).toBeVisible();

  // Kept: the box is off, and the key is there after the next sign-in
  await openMenuAndSignOut(page);
  const question = page.getByRole('dialog', { name: 'Выйти из почты?' });
  const box = question.getByRole('checkbox', { name: 'Удалить ключи из этого браузера' });
  await expect(box).not.toBeChecked();
  await expectAccessible(page, 'the question about the keys');
  await question.getByRole('button', { name: 'Выйти' }).click();

  await signInAgain(page);
  await expect(page.getByText(/Отпечаток:/)).toBeVisible();

  // Deleted: ticked, the next sign-in finds no key and signing out asks nothing
  await openMenuAndSignOut(page);
  await box.check();
  await question.getByRole('button', { name: 'Выйти' }).click();

  await signInAgain(page);
  await expect(page.getByRole('button', { name: 'Создать ключ' })).toBeVisible();
  await openMenuAndSignOut(page);
  await expect(page).toHaveURL(/\/login$/);
});
