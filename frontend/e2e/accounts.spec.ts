import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// Several mailboxes in one session (VIN-247, VIN-248): bob signs in, adds alice's mailbox from the one service the administrator allows
// (`playwright.config.ts`, `VINETTE_Accounts__*`), switches to it and back, and disconnects it. The password of the added mailbox is
// typed in the window only; what the page shows names no server.

const menuButton = (page: Page) => page.getByRole('button', { name: /Меню аккаунта/ });

async function openAddWindow(page: Page): Promise<void> {
  await menuButton(page).click();
  await page.getByRole('menuitem', { name: 'Добавить ящик' }).click();
  await expect(page.getByRole('dialog', { name: 'Добавить ящик' })).toBeVisible();
}

async function fill(page: Page, login: string, password: string): Promise<void> {
  await page.getByLabel('Адрес ящика или логин').fill(login);
  await page.getByLabel('Пароль', { exact: true }).fill(password);
  await page.getByRole('button', { name: 'Добавить', exact: true }).click();
}

test.describe('several mailboxes', () => {
  test.setTimeout(180_000);

  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  test('add a mailbox, switch to it and back, disconnect it', async ({ page }) => {
    await expect(menuButton(page)).toHaveAttribute('title', accounts.bob.address);
    await openAddWindow(page);
    // One service only: nothing to choose, and the window names no technical thing.
    await expect(page.getByRole('combobox')).toHaveCount(0);
    await fill(page, accounts.alice.address, accounts.alice.password);

    // The screen is alice's now: her address on the button, the queue of the main mailbox gone.
    await expect(menuButton(page)).toHaveAttribute('title', accounts.alice.address);
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await expect(page.getByRole('link', { name: /Отложенные/ })).toHaveCount(0);
    await expect(page.getByRole('checkbox').first()).toBeVisible();

    await menuButton(page).click();
    const rows = page.getByRole('menuitemradio');
    await expect(rows).toHaveCount(2);
    await expect(rows.nth(1)).toHaveAttribute('aria-checked', 'true');
    await rows.nth(0).click();

    await expect(menuButton(page)).toHaveAttribute('title', accounts.bob.address);
    await expect(page.getByRole('link', { name: /Отложенные/ })).toBeVisible();

    await menuButton(page).click();
    await page.getByRole('menuitem', { name: `Отключить ящик ${accounts.alice.address}` }).click();
    await menuButton(page).click();
    await expect(page.getByRole('menuitemradio')).toHaveCount(1);
  });

  test('a wrong password is refused in plain words and the session stays', async ({ page }) => {
    await openAddWindow(page);
    await fill(page, accounts.alice.address, 'not-the-password');

    await expect(page.getByRole('dialog').getByRole('alert')).toContainText(
      'не принял адрес или пароль',
    );
    await expect(page.getByLabel('Пароль', { exact: true })).toHaveValue('');
    await page.getByRole('button', { name: 'Отмена' }).click();
    await expect(menuButton(page)).toHaveAttribute('title', accounts.bob.address);
    await expect(page.getByRole('checkbox').first()).toBeVisible();
  });
});
