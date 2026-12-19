import { expect, request as playwrightRequest, test } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// Taking a folder out and putting mail in (VIN-232), and keys for scripts (VIN-234), end to end: the real backend and a real Dovecot.
// The folder made for the import is removed at the end; the keys are taken back by the scenario itself.

const FOLDER = 'Импорт e2e';

const MESSAGE = [
  'From: Anna <anna@example.org>',
  'To: alice@vinette.test',
  'Subject: Письмо для переноса',
  'Date: Mon, 01 Dec 2025 10:00:00 +0000',
  'Message-ID: <e2e-import-1@example.org>',
  'Content-Type: text/plain; charset=utf-8',
  '',
  'Текст письма.',
  '',
].join('\r\n');

async function api(
  page: import('@playwright/test').Page,
  method: string,
  url: string,
  body?: unknown,
) {
  return page.evaluate(
    async ({ method, url, body }) => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      const response = await fetch(url, {
        method,
        headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
      return response.status;
    },
    { method, url, body },
  );
}

test.describe('import, export and keys for scripts', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.alice);
  });

  test.afterEach(async ({ page }) => {
    await api(page, 'DELETE', `/api/v1/folders/${encodeURIComponent(FOLDER)}`);
    await signOutViaApi(page);
  });

  test('a file of mail is put into a folder and the same folder can be taken out again', async ({
    page,
  }) => {
    expect(await api(page, 'POST', '/api/v1/folders', { name: FOLDER })).toBeLessThan(300);
    await page.goto('/settings');
    await expect(page.getByRole('heading', { level: 2, name: 'Импорт и экспорт' })).toBeVisible();

    await page.getByLabel('Папка').selectOption({ label: FOLDER });
    await page.locator('input[type=file]').setInputFiles({
      name: 'mail.eml',
      mimeType: 'message/rfc822',
      buffer: Buffer.from(MESSAGE, 'utf-8'),
    });
    await expect(page.getByRole('status')).toContainText('Добавлено: 1, пропущено: 0');

    const download = page.waitForEvent('download');
    await page.getByRole('link', { name: 'Скачать одним файлом' }).click();
    const file = await download;
    expect(file.suggestedFilename()).toMatch(/\.mbox$/);
  });

  test('a key reads the mailbox but cannot send, and stops when it is taken back', async ({
    page,
    baseURL,
  }) => {
    await page.goto('/settings');
    await expect(
      page.getByRole('heading', { level: 2, name: 'Скрипты и программы' }),
    ).toBeVisible();

    await page.getByLabel('Название (для чего он)').fill('Проверка e2e');
    await page.getByLabel('Ваш пароль (для подтверждения)').fill(accounts.alice.password);
    await page.getByRole('button', { name: 'Создать ключ' }).click();
    const key = await page.getByLabel('Ваш ключ').inputValue();
    expect(key).toMatch(/^vnt_/);

    const script = await playwrightRequest.newContext({
      baseURL,
      extraHTTPHeaders: { Authorization: `Bearer ${key}` },
    });
    try {
      expect((await script.get('/api/v1/folders')).status()).toBe(200);
      const send = await script.post('/api/v1/messages', {
        data: {
          fromName: 'A',
          to: [{ name: '', address: 'x@example.org' }],
          subject: 's',
          text: 't',
        },
      });
      expect(send.status()).toBe(403);

      await page.getByRole('button', { name: 'Отозвать ключ Проверка e2e' }).click();
      await expect(page.getByText('Ключей пока нет.')).toBeVisible();
      expect((await script.get('/api/v1/folders')).status()).toBe(401);
    } finally {
      await script.dispose();
    }
  });
});
