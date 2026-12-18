import { expect, test, type Page } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { accounts, signIn, signOutViaApi } from './helpers';

// What a reader does with a message besides reading it (VIN-216, VIN-218), against the real backend and a real Dovecot: all headers, the mail as a
// file, all attachments in one zip, printing, and the offer to leave a mailing list. The message is the fixture "Weekly news" (make seed), in Bob's box.

async function openMessage(page: Page, subject: string): Promise<void> {
  const id = await page.evaluate(async (wanted) => {
    const response = await fetch('/api/v1/folders/INBOX/messages?limit=100&preview=false');
    const list = (await response.json()) as { items?: { id: string; subject: string }[] };
    return list.items?.find((item) => item.subject === wanted)?.id;
  }, subject);
  expect(id, `the mailbox has a message "${subject}" (run make seed)`).toBeTruthy();
  await page.goto(`/mail/inbox/${id}`);
  await expect(page.getByRole('heading', { level: 1, name: subject })).toBeVisible();
}

test.describe('message tools', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
    await openMessage(page, 'Weekly news');
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  test('all the headers are shown as text', async ({ page }) => {
    await page.getByRole('button', { name: 'Ещё' }).click();
    await page.getByRole('button', { name: 'Показать все заголовки' }).click();

    const dialog = page.getByRole('dialog', { name: 'Все заголовки' });
    await expect(dialog.getByText('List-Unsubscribe', { exact: true })).toBeVisible();
    await expect(dialog).toContainText('https://lists.example.org/u/abc123');
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
  });

  test('the mail is downloaded as a file and so are all the attachments, in one zip', async ({
    page,
  }) => {
    await page.getByRole('button', { name: 'Ещё' }).click();
    const mail = page.waitForEvent('download');
    await page.getByRole('button', { name: 'Скачать письмо' }).click();
    const eml = await mail;
    expect(eml.suggestedFilename()).toBe('Weekly news.eml');
    expect(readFileSync((await eml.path())!, 'utf8')).toContain('This week in brief.');

    const archive = page.waitForEvent('download');
    await page.getByRole('link', { name: 'Скачать все вложения' }).click();
    const zip = await archive;
    expect(zip.suggestedFilename()).toBe('Weekly news.zip');
    // A zip starts with "PK" and names its files in plain text: the names are flat and the repeated one has a number.
    const bytes = readFileSync((await zip.path())!);
    expect(bytes.subarray(0, 2).toString('latin1')).toBe('PK');
    const text = bytes.toString('latin1');
    expect(text).toContain('notes (2).txt');
    expect(text).toContain('evil.txt');
    expect(text).not.toContain('../');
  });

  test('printing opens the print window on a page made of text, then the screens come back', async ({
    page,
  }) => {
    await page.evaluate(() => {
      const w = window as unknown as { printed?: string };
      window.print = () => {
        w.printed = document.querySelector('[data-print-root]')?.textContent ?? '';
        window.dispatchEvent(new Event('afterprint'));
      };
    });

    await page.getByRole('button', { name: 'Ещё' }).click();
    await page.getByRole('button', { name: 'Печать' }).click();

    await expect
      .poll(() => page.evaluate(() => (window as unknown as { printed?: string }).printed))
      .toContain('This week in brief.');
    await expect(page.locator('[data-print-root]')).toHaveCount(0);
    await expect(page.getByRole('heading', { level: 1, name: 'Weekly news' })).toBeVisible();
  });

  test('the offer to unsubscribe names the site, asks first, and sends nothing by itself', async ({
    page,
  }) => {
    const posted: string[] = [];
    page.on('request', (request) => {
      if (request.url().endsWith('/unsubscribe')) posted.push(request.url());
    });

    const notice = page.getByRole('region', { name: 'Отписка от рассылки' });
    await expect(notice).toContainText('Это рассылка');
    await notice.getByRole('button', { name: 'Отписаться' }).click();

    const dialog = page.getByRole('dialog', { name: 'Отписаться от рассылки?' });
    await expect(dialog).toContainText('lists.example.org');
    await dialog.getByRole('button', { name: 'Отмена' }).click();
    await expect(dialog).toBeHidden();
    expect(posted).toEqual([]);
  });
});
