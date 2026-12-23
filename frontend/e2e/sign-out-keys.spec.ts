import { randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import * as openpgp from 'openpgp';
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
  // The settings have another "Create a key" (keys for scripts): this one is in the card of the keys for mail
  const keys = page.locator('section[aria-labelledby="settings-pgp"]');
  await keys.getByRole('button', { name: 'Создать ключ' }).click();
  const create = page.getByRole('dialog');
  await create.getByLabel('Пароль к ключу', { exact: true }).fill(PASSPHRASE);
  await create.getByLabel('Пароль ещё раз').fill(PASSPHRASE);
  await create.getByRole('button', { name: 'Создать ключ' }).click();
  await expect(page.getByText(/Отпечаток:/)).toBeVisible();

  // The stored key is sealed: downloading it asks for its password, and what comes out is an ordinary OpenPGP key
  await keys.getByRole('button', { name: 'Скачать копию ключа' }).click();
  const ask = page.getByRole('dialog', { name: 'Скачать копию ключа' });
  await ask.getByLabel('Пароль к ключу').fill(PASSPHRASE);
  await expectAccessible(page, 'the password for the download');
  const [file] = await Promise.all([
    page.waitForEvent('download'),
    ask.getByRole('button', { name: 'Скачать копию ключа' }).click(),
  ]);
  const armored = await readFile(await file.path(), 'utf8');
  const key = await openpgp.readPrivateKey({ armoredKey: armored });
  await openpgp.decryptKey({ privateKey: key, passphrase: PASSPHRASE });

  // Kept: the box is off, and the key is there after the next sign-in
  await openMenuAndSignOut(page);
  const question = page.getByRole('dialog', { name: 'Выйти', exact: true });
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
  await expect(keys.getByRole('button', { name: 'Создать ключ' })).toBeVisible();
  await openMenuAndSignOut(page);
  await expect(page).toHaveURL(/\/login$/);
});
