import { createHash, createHmac } from 'node:crypto';
import { existsSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from './test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi, submitLogin, waitForAppReady } from './helpers';

// The second step of signing in, end to end (VIN-213): the authenticator app and a passkey (a virtual authenticator of the browser), the recovery codes,
// against the real backend and Dovecot. Alice's second factor is turned off again at the end (and, if a scenario broke half way, her document is removed),
// as the other scenarios share her mailbox.

/** The six-digit code of RFC 6238 for the key the page shows (Base32), at `offset` periods from now. */
function totp(base32: string, offset = 0): string {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const c of base32.replace(/\s/g, ''))
    bits += alphabet.indexOf(c).toString(2).padStart(5, '0');
  const key = Buffer.from(bits.match(/.{8}/g)!.map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000) + offset));
  const hash = createHmac('sha1', key).update(counter).digest();
  const at = hash[hash.length - 1] & 0x0f;
  const binary =
    ((hash[at] & 0x7f) << 24) | (hash[at + 1] << 16) | (hash[at + 2] << 8) | hash[at + 3];
  return String(binary % 1_000_000).padStart(6, '0');
}

/** Where the backend of the scenarios keeps the second-factor document of a mailbox (the default settings directory). */
function documentOf(address: string): string {
  const base =
    process.platform === 'win32'
      ? (process.env.LOCALAPPDATA ?? '')
      : (process.env.XDG_DATA_HOME ?? join(process.env.HOME ?? '', '.local', 'share'));
  const name = createHash('sha256').update(address.toLowerCase()).digest('hex');
  return join(base, 'vinette', 'settings', 'two-factor', `${name}.json`);
}

async function openSettings(page: Page) {
  await page.goto('/settings');
  await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();
  await expect(page.getByRole('heading', { level: 2, name: 'Второй шаг при входе' })).toBeVisible();
}

/** After a change of the second step the window about the other devices comes (VIN-312): put it away, keeping them. */
async function keepOtherSessions(page: Page) {
  const dialog = page.getByRole('dialog', { name: 'Завершить вход на других устройствах?' });
  await dialog.getByRole('button', { name: 'Оставить' }).click();
  await expect(dialog).toHaveCount(0);
}

async function connectApp(page: Page): Promise<{ key: string; codes: string[] }> {
  await page.getByRole('button', { name: 'Подключить приложение' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Ваш пароль').fill(accounts.alice.password);
  await dialog.getByRole('button', { name: 'Продолжить' }).click();
  await expect(
    page.getByRole('img', { name: 'QR-код для приложения-аутентификатора' }),
  ).toBeVisible();
  const key = (await page.getByTestId('authenticator-key').innerText()).replace(/\s/g, '');
  await dialog.getByLabel('Код из приложения').fill(totp(key));
  await dialog.getByRole('button', { name: 'Включить' }).click();
  await expect(page.getByTestId('recovery-codes')).toBeVisible();
  const codes = (await page.getByTestId('recovery-codes').locator('li').allInnerTexts()).map((c) =>
    c.trim(),
  );
  expect(codes).toHaveLength(10);
  await page.getByRole('checkbox', { name: 'Я сохранил(а) коды' }).check();
  await page.getByRole('button', { name: 'Готово' }).click();
  await keepOtherSessions(page);
  await expect(page.getByText('Подключено.')).toBeVisible();
  return { key, codes };
}

test.describe('second step of sign-in', () => {
  test.afterEach(async ({ page }) => {
    await signOutViaApi(page).catch(() => undefined);
    // If a scenario stopped half way, the next one must not meet a second step.
    rmSync(documentOf(accounts.alice.address), { force: true });
  });

  test('the authenticator app: turn it on, sign in with a code, with a recovery code once, turn it off', async ({
    page,
  }) => {
    await signIn(page, accounts.alice);
    await openSettings(page);
    expect(existsSync(documentOf(accounts.alice.address))).toBe(false);

    const { key, codes } = await connectApp(page);
    await signOutViaApi(page);

    // The password alone opens nothing: the second step comes next, and a wrong code is refused in words.
    await page.goto('/login');
    await waitForAppReady(page);
    await submitLogin(page, accounts.alice.address, accounts.alice.password);
    await expect(page.getByText('Пароль верный. Осталось подтвердить, что это вы.')).toBeVisible();
    await page.getByLabel('Код из приложения').fill('000000');
    await page.getByRole('button', { name: 'Подтвердить' }).click();
    await expect(page.getByRole('alert')).toContainText('Код не подошёл');
    await expect(page).toHaveURL(/\/login/);

    await page.getByLabel('Код из приложения').fill(totp(key, 1));
    await page.getByRole('button', { name: 'Подтвердить' }).click();
    await expect(page).toHaveURL(/\/mail\//);
    await signOutViaApi(page);

    // A recovery code opens the mailbox once.
    await page.goto('/login');
    await waitForAppReady(page);
    await submitLogin(page, accounts.alice.address, accounts.alice.password);
    await page.getByRole('button', { name: 'Использовать код восстановления' }).click();
    await page.getByLabel('Код восстановления').fill(codes[0]);
    await page.getByRole('button', { name: 'Подтвердить' }).click();
    await expect(page).toHaveURL(/\/mail\//);

    await openSettings(page);
    await expect(page.getByText(/Осталось 9 кодов/)).toBeVisible();

    // Turn it off: the password is enough again.
    await page.getByRole('button', { name: 'Отключить', exact: true }).click();
    await page.getByRole('dialog').getByLabel('Ваш пароль').fill(accounts.alice.password);
    await page.getByRole('dialog').getByRole('button', { name: 'Отключить' }).click();
    await keepOtherSessions(page);
    await expect(page.getByRole('button', { name: 'Подключить приложение' })).toBeVisible();
    await signOutViaApi(page);
    await signIn(page, accounts.alice);
  });

  test('the second step, the setup window and the recovery codes pass the accessibility audit', async ({
    page,
  }) => {
    await signIn(page, accounts.alice);
    await openSettings(page);
    await expectAccessible(page, 'the settings with the second step');
    await page.getByRole('button', { name: 'Подключить приложение' }).click();
    await expectAccessible(page, 'the window to connect an app');
    await page.getByRole('dialog').getByLabel('Ваш пароль').fill(accounts.alice.password);
    await page.getByRole('dialog').getByRole('button', { name: 'Продолжить' }).click();
    const key = (await page.getByTestId('authenticator-key').innerText()).replace(/\s/g, '');
    await expectAccessible(page, 'the window with the key of the app');
    await page.getByRole('dialog').getByLabel('Код из приложения').fill(totp(key));
    await page.getByRole('dialog').getByRole('button', { name: 'Включить' }).click();
    await expect(page.getByTestId('recovery-codes')).toBeVisible();
    await expectAccessible(page, 'the recovery codes');
    await page.getByRole('checkbox', { name: 'Я сохранил(а) коды' }).check();
    await page.getByRole('button', { name: 'Готово' }).click();
    await expect(
      page.getByRole('dialog', { name: 'Завершить вход на других устройствах?' }),
    ).toBeVisible();
    await expectAccessible(page, 'the window about the other devices');
    await keepOtherSessions(page);
    await signOutViaApi(page);

    await page.goto('/login');
    await waitForAppReady(page);
    await submitLogin(page, accounts.alice.address, accounts.alice.password);
    await expect(page.getByLabel('Код из приложения')).toBeVisible();
    await expectAccessible(page, 'the second step of signing in');
  });

  test('"Back" returns to the password', async ({ page }) => {
    await signIn(page, accounts.alice);
    await openSettings(page);
    await connectApp(page);
    await signOutViaApi(page);

    await page.goto('/login');
    await waitForAppReady(page);
    await submitLogin(page, accounts.alice.address, accounts.alice.password);
    await page.getByRole('button', { name: 'Назад' }).click();

    await expect(page.getByLabel('Адрес почты')).toBeVisible();
    await expect(page.getByLabel('Пароль', { exact: true })).toHaveValue('');
  });

  test('"Завершить" ends the sign-in on the other devices and keeps this one', async ({
    page,
    browser,
  }) => {
    // Another device: a second browser, signed in as the same mailbox before the change.
    const other = await browser.newContext();
    const otherPage = await other.newPage();
    try {
      await signIn(otherPage, accounts.alice);
      await signIn(page, accounts.alice);
      await openSettings(page);

      await page.getByRole('button', { name: 'Подключить приложение' }).click();
      const dialog = page.getByRole('dialog');
      await dialog.getByLabel('Ваш пароль').fill(accounts.alice.password);
      await dialog.getByRole('button', { name: 'Продолжить' }).click();
      const key = (await page.getByTestId('authenticator-key').innerText()).replace(/\s/g, '');
      await dialog.getByLabel('Код из приложения').fill(totp(key));
      await dialog.getByRole('button', { name: 'Включить' }).click();
      await page.getByRole('checkbox', { name: 'Я сохранил(а) коды' }).check();
      await page.getByRole('button', { name: 'Готово' }).click();
      const others = page.getByRole('dialog', { name: 'Завершить вход на других устройствах?' });
      await others.getByRole('button', { name: 'Завершить' }).click();
      // The window closes when the server has answered. The card behind it says "Подключено." before that.
      await expect(others).toHaveCount(0);
      await expect(page.getByText('Подключено.')).toBeVisible();
      expect((await page.request.get('/api/v1/me')).status()).toBe(200); // this device stays
      expect((await otherPage.request.get('/api/v1/me')).status()).toBe(401); // the other one is out
    } finally {
      await other.close();
    }

    // Leave the mailbox as the other scenarios expect it: the app off again.
    await page.getByRole('button', { name: 'Отключить', exact: true }).click();
    await page.getByRole('dialog').getByLabel('Ваш пароль').fill(accounts.alice.password);
    await page.getByRole('dialog').getByRole('button', { name: 'Отключить' }).click();
    await keepOtherSessions(page);
  });

  test('a passkey: add it, sign in with it, remove it', async ({ page, context }) => {
    // A virtual authenticator of the browser stands in for the key or the phone.
    const cdp = await context.newCDPSession(page);
    await cdp.send('WebAuthn.enable');
    await cdp.send('WebAuthn.addVirtualAuthenticator', {
      options: {
        protocol: 'ctap2',
        transport: 'internal',
        hasResidentKey: false,
        hasUserVerification: true,
        isUserVerified: true,
        automaticPresenceSimulation: true,
      },
    });

    await signIn(page, accounts.alice);
    await openSettings(page);
    await page.getByRole('button', { name: 'Добавить ключ доступа' }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByLabel('Название').fill('Тестовый ключ');
    await dialog.getByLabel('Ваш пароль').fill(accounts.alice.password);
    await dialog.getByRole('button', { name: 'Добавить ключ доступа' }).click();
    await expect(page.getByTestId('recovery-codes')).toBeVisible();
    await page.getByRole('checkbox', { name: 'Я сохранил(а) коды' }).check();
    await page.getByRole('button', { name: 'Готово' }).click();
    await keepOtherSessions(page);
    await expect(page.getByText('Тестовый ключ')).toBeVisible();
    await signOutViaApi(page);

    await page.goto('/login');
    await waitForAppReady(page);
    await submitLogin(page, accounts.alice.address, accounts.alice.password);
    await page.getByRole('button', { name: 'Войти с ключом доступа' }).click();
    await expect(page).toHaveURL(/\/mail\//);

    await openSettings(page);
    await page.getByRole('button', { name: 'Удалить ключ доступа «Тестовый ключ»' }).click();
    await page.getByRole('dialog').getByLabel('Ваш пароль').fill(accounts.alice.password);
    await page.getByRole('dialog').getByRole('button', { name: 'Удалить' }).click();
    await keepOtherSessions(page);
    await expect(page.getByText('Тестовый ключ')).toHaveCount(0);
  });
});
