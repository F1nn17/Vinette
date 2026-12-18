import { expect, test } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';
import { expectAccessible } from './a11y-helpers';
import { deleteBySubject } from './compose-helpers';
import { inbox, remove, saveMail } from './mail-helpers';

// Conversations (VIN-215): a chain of three messages, the answer in "Sent" and the others in the inbox. The real backend and a real Dovecot
// (`make dev-mail`); the mails are put into bob's mailbox inside the mail server's container and removed again.

const STAMP = Date.now();
const SUBJECT = `Беседа e2e ${STAMP}`;
const ROOT = `root${STAMP}@vinette.test`;
const ANSWER = `answer${STAMP}@vinette.test`;

const mail = (id: string, subject: string, from: string, to: string, date: string, refs?: string) =>
  `From: ${from}\nTo: ${to}\nSubject: ${subject}\nDate: ${date}\nMessage-ID: <${id}>\n` +
  (refs
    ? `In-Reply-To: <${refs.split(' ').at(-1)}>\nReferences: ${refs
        .split(' ')
        .map((r) => `<${r}>`)
        .join(' ')}\n`
    : '') +
  'MIME-Version: 1.0\nContent-Type: text/plain; charset=utf-8\n\nПривет.\n';

test.describe('conversations', () => {
  test.beforeEach(() => {
    const bob = accounts.bob.address;
    saveMail(
      bob,
      'INBOX',
      mail(ROOT, SUBJECT, 'Анна <anna@vinette.test>', bob, 'Mon, 01 Jun 2026 10:00:00 +0000'),
    );
    saveMail(
      bob,
      'Sent',
      mail(
        ANSWER,
        `Re: ${SUBJECT}`,
        bob,
        'anna@vinette.test',
        'Mon, 01 Jun 2026 11:00:00 +0000',
        ROOT,
      ),
    );
    saveMail(
      bob,
      'INBOX',
      mail(
        `last${STAMP}@vinette.test`,
        `Re: Re: ${SUBJECT}`,
        'Анна <anna@vinette.test>',
        bob,
        'Mon, 01 Jun 2026 12:00:00 +0000',
        `${ROOT} ${ANSWER}`,
      ),
    );
  });

  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
  });

  test.afterEach(async ({ page }) => {
    await page.evaluate(async () => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      await fetch('/api/v1/settings', {
        method: 'PATCH',
        headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
        body: JSON.stringify({ groupConversations: false }),
      });
    });
    await remove(page, SUBJECT);
    await remove(page, `Re: Re: ${SUBJECT}`);
    await deleteBySubject(page, `Re: ${SUBJECT}`, ['sent']);
    await signOutViaApi(page);
  });

  test('an open message shows its whole conversation, from the other folder too, and a link opens another message', async ({
    page,
  }) => {
    const last = (await inbox(page)).find((i) => i.subject === `Re: Re: ${SUBJECT}`);
    expect(last).toBeTruthy();
    await page.goto(`/mail/inbox/${last!.id}`);

    const strip = page.getByRole('region', { name: 'Беседа' });
    await expect(strip.getByRole('button', { name: /Беседа: 3 письма/ })).toBeVisible();
    await expect(strip.getByRole('link', { name: /Вы/ })).toBeVisible(); // the answer sits in "Sent"
    await expectAccessible(page, 'a message with its conversation');
    await strip.getByRole('link', { name: /Вы/ }).click();
    await expect(page).toHaveURL(/\/mail\/sent\//);
    await expect(page.getByRole('heading', { level: 1, name: `Re: ${SUBJECT}` })).toBeVisible();
  });

  test('by conversation the messages of one exchange are one row with their count', async ({
    page,
  }) => {
    await page.goto('/settings');
    const saved = page.waitForResponse(
      (r) => r.url().endsWith('/api/v1/settings') && r.request().method() === 'PATCH',
    );
    await page.getByRole('button', { name: 'По беседам' }).click();
    await saved;
    await page.goto('/mail/inbox');

    const row = page.getByRole('link', { name: new RegExp(`Re: Re: ${SUBJECT}`) });
    await expect(row).toBeVisible();
    await expect(row).toContainText('2 письма в беседе');
    await expect(page.getByRole('link', { name: new RegExp(SUBJECT) })).toHaveCount(1);
  });
});
