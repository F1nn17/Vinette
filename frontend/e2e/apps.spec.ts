import { expect, test } from '@playwright/test';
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
    // keys left by a scenario that failed half way
    await page.evaluate(async () => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      const list = (await (await fetch('/api/v1/tokens')).json()) as { items: { id: string }[] };
      for (const { id } of list.items)
        await fetch(`/api/v1/tokens/${id}`, {
          method: 'DELETE',
          headers: { 'X-CSRF-Token': token },
        });
    });
    await signOutViaApi(page);
  });

  test('a file of mail is put into a folder and the same folder can be taken out again', async ({
    page,
  }) => {
    expect(await api(page, 'POST', '/api/v1/folders', { name: FOLDER })).toBeLessThan(300);
    await page.goto('/settings');
    await expect(page.getByRole('heading', { level: 2, name: 'Импорт и экспорт' })).toBeVisible();

    await page.getByLabel('Папка', { exact: true }).selectOption({ label: FOLDER });
    await page.locator('input[type=file]').setInputFiles({
      name: 'mail.eml',
      mimeType: 'message/rfc822',
      buffer: Buffer.from(MESSAGE, 'utf-8'),
    });
    await expect(page.getByText('Добавлено: 1, пропущено: 0')).toBeVisible();

    const download = page.waitForEvent('download');
    await page.getByRole('link', { name: 'Скачать одним файлом' }).click();
    const file = await download;
    expect(file.suggestedFilename()).toMatch(/\.mbox$/);
  });

  test('the user takes their own settings out as one file, without a password in it', async ({
    page,
  }) => {
    await page.goto('/settings');
    await expect(page.getByRole('heading', { level: 3, name: 'Ваши настройки' })).toBeVisible();

    const download = page.waitForEvent('download');
    await page.getByRole('link', { name: 'Скачать мои настройки' }).click();
    const file = await download;

    expect(file.suggestedFilename()).toBe('vinette-my-data.json');
    const path = await file.path();
    const text = (await import('node:fs')).readFileSync(path, 'utf-8');
    const data = JSON.parse(text) as { format: string; mailbox: string; settings: unknown };
    expect(data.format).toBe('vinette-user-data');
    expect(data.mailbox).toBe(accounts.alice.address);
    expect(text).not.toContain(accounts.alice.password);
  });

  test('a key reads the mailbox but cannot send, and stops when it is taken back', async ({
    page,
  }) => {
    await page.goto('/settings');
    await expect(
      page.getByRole('heading', { level: 2, name: 'Скрипты и программы' }),
    ).toBeVisible();

    await page.getByLabel('Название (для чего он)').fill('Проверка e2e');
    await page.getByLabel('Ваш пароль (для подтверждения)').fill(accounts.alice.password);
    await page.getByRole('button', { name: 'Создать ключ доступа' }).click();
    const key = await page.getByLabel('Новый ключ доступа').inputValue();
    expect(key).toMatch(/^vnt_/);

    // What a script does: no cookie (`credentials: 'omit'`), no anti-forgery token, only the key.
    const asScript = (method: string, url: string, body?: unknown) =>
      page.evaluate(
        async ({ method, url, body, key }) => {
          const response = await fetch(url, {
            method,
            credentials: 'omit',
            headers: {
              Authorization: `Bearer ${key}`,
              ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
            },
            body: body === undefined ? undefined : JSON.stringify(body),
          });
          return response.status;
        },
        { method, url, body, key },
      );

    expect(await asScript('GET', '/api/v1/folders')).toBe(200);
    expect(
      await asScript('POST', '/api/v1/messages', {
        fromName: 'A',
        to: [{ name: '', address: 'x@example.org' }],
        subject: 's',
        text: 't',
      }),
    ).toBe(403);

    await page.getByRole('button', { name: 'Отозвать ключ доступа Проверка e2e' }).click();
    await expect(page.getByText('Ключей пока нет.')).toBeVisible();
    expect(await asScript('GET', '/api/v1/folders')).toBe(401);
  });
});
