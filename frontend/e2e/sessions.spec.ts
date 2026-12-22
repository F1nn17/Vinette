import { expect, test } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// The list of one's own sign-ins (VIN-331): two browsers of one mailbox, the first ends the second. The second says it is another device,
// so it can be told apart from the sessions the other scenarios may have left.

const PHONE =
  'Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) SamsungBrowser/27.0 Chrome/125.0 Mobile Safari/537.36';

test('the settings list the devices and end the sign-in of another one', async ({
  page,
  browser,
}) => {
  await signIn(page, accounts.bob);
  const other = await browser.newContext({ userAgent: PHONE, locale: 'ru-RU' });
  const phone = await other.newPage();
  await signIn(phone, accounts.bob);

  await page.goto('/settings');
  const list = page.getByRole('list', { name: 'Где вы вошли' });
  await expect(list.getByText('Это устройство')).toBeVisible();
  const row = list.getByRole('listitem').filter({ hasText: 'Samsung Internet, Android' });
  await expect(row).toHaveCount(1);
  await row.getByRole('button', { name: /^Завершить/ }).click();

  await expect(page.getByText('Вход на устройстве завершён.')).toBeVisible();
  await expect(row).toHaveCount(0);
  const answer = await phone.evaluate(async () => (await fetch('/api/v1/settings')).status);
  expect(answer).toBe(401);

  await other.close();
  await signOutViaApi(page);
});
