import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn } from './helpers';
import { remove } from './mail-helpers';

// Guests of an event (VIN-266): alice makes an event with bob as a guest, confirms "Отправить приглашения?", and the invitation is in bob's inbox
// (the real backend, a real Dovecot and the Radicale of `make dev-mail`). The scenario removes the event, the invitation and alice's copy in the end.

const TITLE = `Событие e2e гости ${Date.now()}`;
const SUBJECT = `Invitation: ${TITLE}`;

async function removeEvent(page: Page): Promise<void> {
  await page.evaluate(async (title) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const from = new Date(Date.now() - 20 * 86_400_000).toISOString();
    const to = new Date(Date.now() + 20 * 86_400_000).toISOString();
    const res = await fetch(`/api/v1/calendar/events?from=${from}&to=${to}&timeZone=UTC`);
    if (!res.ok) return;
    const list = (await res.json()) as {
      items: { id: string; title: string; eTag: string | null }[];
    };
    for (const e of list.items.filter((i) => i.title === title)) {
      const etag = e.eTag ? `?etag=${encodeURIComponent(e.eTag)}` : '';
      await fetch(`/api/v1/calendar/events/${encodeURIComponent(e.id)}${etag}`, {
        method: 'DELETE',
        headers: { 'X-CSRF-Token': token },
      });
    }
  }, TITLE);
}

async function removeSentCopy(page: Page): Promise<void> {
  await page.evaluate(async (subject) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const headers = { 'X-CSRF-Token': token, 'Content-Type': 'application/json' };
    const res = await fetch('/api/v1/folders/Sent/messages?limit=100&preview=false');
    if (!res.ok) return;
    const ids = ((await res.json()) as { items: { id: string; subject: string }[] }).items
      .filter((i) => i.subject === subject)
      .map((i) => i.id);
    if (ids.length > 0) {
      await fetch('/api/v1/messages/batch', {
        method: 'POST',
        headers,
        body: JSON.stringify({ ids, action: 'delete' }),
      });
    }
  }, SUBJECT);
}

test.use({ actionTimeout: 15_000 });

test('an event with a guest sends the invitation to the guest', async ({ page, browser }) => {
  test.setTimeout(120_000);
  await signIn(page, accounts.alice);
  try {
    await page.goto('/calendar');
    await expect(page.getByRole('heading', { level: 1, name: 'Календарь' })).toBeVisible();

    await page.getByRole('button', { name: 'Создать событие' }).first().click();
    await page.getByLabel('Название', { exact: true }).fill(TITLE);
    await page.getByLabel('Весь день', { exact: true }).check();
    await page.getByLabel('Участники', { exact: true }).fill(accounts.bob.address);
    await page.getByRole('button', { name: 'Сохранить' }).click();
    await expect(page.getByRole('heading', { name: 'Отправить приглашения?' })).toBeVisible();
    await page.getByRole('button', { name: 'Отправить', exact: true }).click();
    await expect(page.getByRole('button', { name: TITLE }).first()).toBeVisible();

    // The invitation is in bob's inbox
    const context = await browser.newContext();
    const bob = await context.newPage();
    try {
      await signIn(bob, accounts.bob);
      await expect
        .poll(
          async () =>
            bob.evaluate(async (subject) => {
              const res = await fetch('/api/v1/folders/INBOX/messages?limit=100&preview=false');
              const list = (await res.json()) as { items: { subject: string }[] };
              return list.items.some((i) => i.subject === subject);
            }, SUBJECT),
          { timeout: 30_000 },
        )
        .toBe(true);
      await remove(bob, SUBJECT);
    } finally {
      await context.close();
    }
  } finally {
    await removeEvent(page).catch(() => undefined);
    await removeSentCopy(page).catch(() => undefined);
  }
});
