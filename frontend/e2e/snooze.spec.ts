import { expect, test, type Page } from '@playwright/test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi } from './helpers';
import { deleteBySubject, listFolder } from './compose-helpers';
import { inbox, saveMail } from './mail-helpers';

// Spam and postponed mail (VIN-219, VIN-221): the real backend and a real Dovecot (`make dev-mail`); mails are put into bob's mailbox
// inside the mail server's container and removed again, and the mail rules are put back as they were.

const STAMP = Date.now();
const mail = (id: string, subject: string, from = 'Анна <anna@vinette.test>') =>
  `From: ${from}\nTo: ${accounts.bob.address}\nSubject: ${subject}\nDate: ${new Date().toUTCString()}\nMessage-ID: <${id}@vinette.test>\nMIME-Version: 1.0\nContent-Type: text/plain; charset=utf-8\n\nПривет.\n`;

async function csrfFetch(page: Page, method: string, url: string, body?: unknown) {
  return page.evaluate(
    async ([m, u, b]) => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      const response = await fetch(u as string, {
        method: m as string,
        headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
        body: b === undefined ? undefined : JSON.stringify(b),
      });
      return {
        status: response.status,
        body: (await response.json().catch(() => null)) as unknown,
      };
    },
    [method, url, body] as const,
  );
}

async function cleanup(page: Page, subject: string) {
  await deleteBySubject(page, subject, ['inbox']);
  for (const folder of ['Snoozed', 'Junk']) {
    const items = await page.evaluate(async (f) => {
      const r = await fetch(`/api/v1/folders/${f}/messages?limit=100&preview=false`);
      return r.ok ? ((await r.json()) as { items: { id: string; subject: string }[] }).items : [];
    }, folder);
    for (const item of items.filter((i) => i.subject === subject)) {
      await csrfFetch(page, 'POST', `/api/v1/messages/${item.id}/trash`);
    }
  }
  await deleteBySubject(page, subject, ['trash']);
}

test.describe('postponed mail and spam', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  test('"Snooze until…" takes a message out of the inbox into "Snoozed", and it comes back unread when its time has come', async ({
    page,
  }) => {
    const subject = `Отложить e2e ${STAMP}`;
    saveMail(accounts.bob.address, 'INBOX', mail(`snz${STAMP}`, subject));
    try {
      await page.goto('/mail/inbox');
      const item = (await inbox(page)).find((i) => i.subject === subject);
      expect(item).toBeTruthy();
      await page.goto(`/mail/inbox/${item!.id}`);
      await expect(page.getByRole('heading', { level: 1, name: subject })).toBeVisible();

      await page.getByRole('button', { name: 'Ещё' }).click();
      await page.getByRole('button', { name: 'Отложить…' }).click();
      const dialog = page.getByRole('dialog', { name: 'Отложить до…' });
      await expect(dialog).toBeVisible();
      await expectAccessible(page, 'the snooze window');
      await dialog.getByRole('button', { name: /Завтра утром/ }).click();

      await expect(page.getByText(/Письмо вернётся во «Входящие»/)).toBeVisible();
      await expect(page).toHaveURL(/\/mail\/inbox$/);
      expect((await inbox(page)).some((i) => i.subject === subject)).toBe(false);

      // it waits in the folder "Snoozed", and postponing it again is refused
      const snoozed = await page.evaluate(async () => {
        const r = await fetch('/api/v1/folders/Snoozed/messages?limit=50&preview=false');
        return ((await r.json()) as { items: { id: string; subject: string }[] }).items;
      });
      const waitingItem = snoozed.find((i) => i.subject === subject);
      expect(waitingItem).toBeTruthy();
      const again = await csrfFetch(page, 'POST', '/api/v1/messages/snooze', {
        ids: [waitingItem!.id],
        until: new Date(Date.now() + 2000).toISOString(),
      });
      expect(again.status).toBe(409); // it is already postponed: that is said, not done twice

      await page.goto('/mail/Snoozed');
      await expect(page.getByRole('link', { name: new RegExp(subject) })).toBeVisible();
    } finally {
      await cleanup(page, subject);
    }
  });

  test('a message that is due comes back to the inbox unread when the mailbox asks', async ({
    page,
  }) => {
    const subject = `Вернуть e2e ${STAMP}`;
    saveMail(accounts.bob.address, 'INBOX', mail(`wake${STAMP}`, subject));
    try {
      await page.goto('/mail/inbox');
      const item = (await inbox(page)).find((i) => i.subject === subject);
      const snooze = await csrfFetch(page, 'POST', '/api/v1/messages/snooze', {
        ids: [item!.id],
        until: new Date(Date.now() + 3000).toISOString(),
      });
      expect(snooze.status).toBe(200);
      await expect
        .poll(async () => (await inbox(page)).some((i) => i.subject === subject))
        .toBe(false);

      await page.waitForTimeout(3500);
      const wake = await csrfFetch(page, 'POST', '/api/v1/snooze/wake');
      expect(wake.status).toBe(200);
      expect((wake.body as { woken: number }).woken).toBeGreaterThanOrEqual(1);

      const back = (await inbox(page)).find((i) => i.subject === subject);
      expect(back).toBeTruthy();
      await page.goto('/mail/inbox');
      await expect(
        page.getByRole('link', { name: new RegExp(`Не прочитано.*${subject}`) }),
      ).toBeVisible();
    } finally {
      await cleanup(page, subject);
    }
  });

  test('"Not spam" brings a message from the spam folder back to the inbox', async ({ page }) => {
    const subject = `Не спам e2e ${STAMP}`;
    saveMail(accounts.bob.address, 'Junk', mail(`ns${STAMP}`, subject));
    try {
      const item = (await listFolder(page, 'junk')).find((i) => i.subject === subject);
      expect(item).toBeTruthy();
      await page.goto(`/mail/junk/${item!.id}`);
      await expect(page.getByRole('heading', { level: 1, name: subject })).toBeVisible();

      await page.getByRole('button', { name: 'Не спам', exact: true }).click();

      await expect
        .poll(async () => (await inbox(page)).some((i) => i.subject === subject))
        .toBe(true);
      expect((await listFolder(page, 'junk')).some((i) => i.subject === subject)).toBe(false);
    } finally {
      await cleanup(page, subject);
    }
  });

  test('"Always to spam from this sender" adds a rule that moves the sender to the spam folder', async ({
    page,
  }) => {
    const subject = `Правило e2e ${STAMP}`;
    saveMail(
      accounts.bob.address,
      'INBOX',
      mail(`rule${STAMP}`, subject, 'Рассылка <promo@vinette.test>'),
    );
    const before = await csrfFetch(page, 'GET', '/api/v1/filters');
    try {
      await page.goto('/mail/inbox');
      const item = (await inbox(page)).find((i) => i.subject === subject);
      await page.goto(`/mail/inbox/${item!.id}`);
      await expect(page.getByRole('heading', { level: 1, name: subject })).toBeVisible();

      await page.getByRole('button', { name: 'Ещё' }).click();
      await page.getByRole('button', { name: 'Всегда в спам от этого отправителя' }).click();
      await expect(
        page.getByText(/письма от этого отправителя будут попадать в «Спам»/),
      ).toBeVisible();

      const after = await csrfFetch(page, 'GET', '/api/v1/filters');
      const rules = (after.body as { rules: { name: string; actions: { value: string }[] }[] })
        .rules;
      expect(rules[0]?.name).toContain('promo@vinette.test');
    } finally {
      const rules = (before.body as { rules?: unknown[] } | null)?.rules ?? [];
      await csrfFetch(page, 'PUT', '/api/v1/filters/rules', { rules });
      await cleanup(page, subject);
    }
  });
});
