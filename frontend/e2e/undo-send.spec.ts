import { expect, test, type Page } from '@playwright/test';
import { expectAccessible } from './a11y-helpers';
import { deleteBySubject, listFolder, setUndoSend } from './compose-helpers';
import { accounts, signIn, signOutViaApi } from './helpers';

// Helping the writer (VIN-220), end to end: a sent message waits a few seconds and can be taken back; a text that speaks of an attachment
// without one is asked about; ready answers are made in the settings and put into a message. Alice writes to herself and removes the
// messages again.

const SUBJECT = `Отмена e2e ${Date.now()}`;

async function startMessage(page: Page, text: string): Promise<void> {
  await page.goto('/compose');
  await page.getByRole('combobox', { name: 'Кому', exact: true }).fill(accounts.alice.address);
  await page.keyboard.press('Enter');
  await page.getByLabel('Тема', { exact: true }).fill(SUBJECT);
  await page.getByRole('textbox', { name: 'Текст письма' }).click();
  await page.keyboard.type(text);
  await expect(page.getByText(/Черновик сохранён в \d/)).toBeVisible({ timeout: 15_000 });
}

test.describe('help for the writer', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.alice);
    await setUndoSend(page, 5);
  });

  test.afterEach(async ({ page }) => {
    await setUndoSend(page, 10);
    await page.evaluate(async () => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      await fetch('/api/v1/settings', {
        method: 'PATCH',
        headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
        body: JSON.stringify({ replyTemplates: [] }),
      });
    });
    await deleteBySubject(page, SUBJECT);
    await signOutViaApi(page);
  });

  test('"Undo" brings the message back; left alone it goes after the time', async ({ page }) => {
    await startMessage(page, 'Увидимся в пятницу.');

    await page.getByRole('button', { name: 'Отправить', exact: true }).click();
    const cancel = page.getByRole('button', { name: 'Отменить', exact: true });
    await expect(cancel).toBeVisible();
    await expect(cancel).toBeFocused();
    await expectAccessible(page, 'the countdown before sending');

    await cancel.click();
    await expect(page).toHaveURL(/\/compose/);
    await expect(page.getByText('Отправка отменена. Письмо можно править дальше.')).toBeVisible();
    await expect(page.getByLabel('Тема', { exact: true })).toHaveValue(SUBJECT);
    expect((await listFolder(page, 'sent')).some((i) => i.subject === SUBJECT)).toBe(false);

    await page.getByRole('button', { name: 'Отправить', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Отменить', exact: true })).toBeVisible();
    await expect(page).toHaveURL(/\/mail\/inbox/, { timeout: 20_000 });
    await expect(page.getByText('Письмо отправлено')).toBeVisible();
    await expect
      .poll(async () => (await listFolder(page, 'sent')).some((i) => i.subject === SUBJECT), {
        timeout: 30_000,
      })
      .toBe(true);
  });

  test('a text about an attachment without a file is asked about before it goes', async ({
    page,
  }) => {
    await startMessage(page, 'Отправляю вложение с отчётом.');

    await page.getByRole('button', { name: 'Отправить', exact: true }).click();
    const dialog = page.getByRole('dialog', { name: 'Забыли вложение?' });
    await expect(dialog).toContainText('В письме упомянуто вложение, но файла нет.');
    await expectAccessible(page, 'the question about a forgotten attachment');

    await dialog.getByRole('button', { name: 'Вернуться' }).click();
    await expect(dialog).toBeHidden();
    await expect(page).toHaveURL(/\/compose/);
    expect((await listFolder(page, 'sent')).some((i) => i.subject === SUBJECT)).toBe(false);
  });

  test('a ready answer made in the settings is put into the message', async ({ page }) => {
    await page.goto('/settings');
    const section = page.getByRole('region', { name: 'Шаблоны ответов' });
    await section.getByRole('button', { name: 'Новый шаблон' }).click();
    await section.getByLabel('Название', { exact: true }).fill('Спасибо');
    await section.getByLabel('Текст шаблона').fill('Спасибо за письмо!\nС уважением, Алиса');
    await section.getByRole('button', { name: 'Сохранить' }).click();
    await expect(section.getByText('Шаблоны сохранены.')).toBeVisible();

    await page.goto('/compose');
    await page.getByRole('textbox', { name: 'Текст письма' }).click();
    await page.keyboard.type('Здравствуйте. ');
    await page.getByRole('button', { name: 'Шаблон', exact: true }).click();
    await expectAccessible(page, 'the list of templates');
    await page.getByRole('button', { name: 'Спасибо', exact: true }).click();

    const body = page.getByRole('textbox', { name: 'Текст письма' });
    await expect(body).toContainText('Здравствуйте. Спасибо за письмо!');
    await expect(body).toContainText('С уважением, Алиса');
  });
});
