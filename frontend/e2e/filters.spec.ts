import { expect, test } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// Filters (VIN-211, VIN-212): a rule is made, switched off and deleted; the automatic reply and the forwarding are saved (the forwarding only after the
// confirmation and the password of the mailbox, VNT-15) and switched off again. Bob's script on the dev mail server is left as it was found (empty).

test('rules, automatic reply and forwarding are made and taken back', async ({ page }) => {
  const name = `Рассылка ${Date.now()}`;
  await signIn(page, accounts.bob);
  await page.getByRole('link', { name: 'Фильтры' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Фильтры' })).toBeVisible();
  await expect(page).toHaveTitle(/Фильтры/);

  // A rule
  await page.getByRole('button', { name: 'Добавить правило' }).click();
  const rule = page.getByRole('dialog');
  await rule.getByLabel('Название правила').fill(name);
  await rule.getByLabel('Текст').fill('news@example.org');
  await rule.getByLabel('Папка').selectOption('INBOX');
  await rule.getByRole('button', { name: 'Добавить действие' }).click();
  await rule.getByRole('button', { name: 'Сохранить правило' }).click();
  await expect(page.getByRole('dialog')).toBeHidden();
  const list = page.getByRole('list', { name: 'Правила' });
  await expect(list.getByText(/news@example.org/)).toBeVisible();

  await page.reload();
  await expect(
    page.getByRole('list', { name: 'Правила' }).getByText(/news@example.org/),
  ).toBeVisible();

  await page.getByRole('checkbox', { name }).click();
  await expect(page.getByRole('checkbox', { name })).not.toBeChecked();

  // The automatic reply
  const vacation = page
    .getByRole('heading', { name: 'Автоответ' })
    .locator('xpath=ancestor::section');
  await vacation.getByRole('checkbox', { name: 'Отвечать автоматически' }).check();
  await vacation.getByLabel('Текст ответа').fill('Я в отпуске.');
  await vacation.getByRole('button', { name: 'Сохранить' }).click();
  await expect(vacation.getByText('Автоответ сохранён.')).toBeVisible();
  await vacation.getByRole('checkbox', { name: 'Отвечать автоматически' }).uncheck();
  await vacation.getByRole('button', { name: 'Сохранить' }).click();
  await expect(vacation.getByText('Автоответ сохранён.')).toBeVisible();

  // The forwarding, after the confirmation
  const forwarding = page
    .getByRole('heading', { name: 'Пересылка' })
    .locator('xpath=ancestor::section');
  await forwarding.getByRole('checkbox', { name: 'Пересылать входящую почту' }).check();
  await forwarding.getByLabel('Отправлять на').fill('someone@example.org');
  await forwarding.getByRole('button', { name: 'Сохранить' }).click();
  const confirm = page.getByRole('dialog');
  await expect(confirm.getByText(/someone@example.org/)).toBeVisible();
  // A wrong password does not turn it on; the right one does
  await confirm.getByLabel('Ваш пароль').fill('not-the-password');
  await confirm.getByRole('button', { name: 'Да, пересылать мою почту' }).click();
  await expect(confirm.getByText('Пароль указан неверно.')).toBeVisible();
  await confirm.getByLabel('Ваш пароль').fill(accounts.bob.password);
  await confirm.getByRole('button', { name: 'Да, пересылать мою почту' }).click();
  await expect(forwarding.getByText('Пересылка сохранена.')).toBeVisible();
  await forwarding.getByRole('checkbox', { name: 'Пересылать входящую почту' }).uncheck();
  await forwarding.getByRole('button', { name: 'Сохранить' }).click();
  await expect(forwarding.getByText('Пересылка сохранена.')).toBeVisible();

  // Taking the rule back
  await page.getByRole('button', { name: `Удалить правило «${name}»` }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Удалить правило' }).click();
  await expect(page.getByText('Правил пока нет.')).toBeVisible();

  await signOutViaApi(page);
});
