import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn } from './helpers';

// The calendar (VIN-225): the real backend against a real CalDAV server, the Radicale of `make dev-mail` (the config of Playwright points
// `Calendar:Url` at it). Bob makes an event, sees it in the week and in the month, changes it and deletes it. The scenario removes its own events
// in the end, also when it fails halfway (Radicale keeps its data between runs).

const PREFIX = 'Событие e2e ';
const TITLE = `${PREFIX}${Date.now()}`;
const RENAMED = `${TITLE} (изменено)`;

/** Deletes the events of the signed-in mailbox that this scenario (or an earlier run of it that stopped halfway) made. */
async function removeOwn(page: Page): Promise<void> {
  await page.evaluate(async (prefix) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const from = new Date(Date.now() - 20 * 86_400_000).toISOString();
    const to = new Date(Date.now() + 20 * 86_400_000).toISOString();
    const res = await fetch(`/api/v1/calendar/events?from=${from}&to=${to}&timeZone=UTC`);
    if (!res.ok) return;
    const list = (await res.json()) as {
      items: { id: string; title: string; eTag: string | null }[];
    };
    for (const e of list.items.filter((i) => i.title.startsWith(prefix))) {
      const etag = e.eTag ? `?etag=${encodeURIComponent(e.eTag)}` : '';
      await fetch(`/api/v1/calendar/events/${encodeURIComponent(e.id)}${etag}`, {
        method: 'DELETE',
        headers: { 'X-CSRF-Token': token },
      });
    }
  }, PREFIX);
}

test.use({ actionTimeout: 15_000 });

test('an event is made, seen in the week and the month, changed and deleted', async ({ page }) => {
  test.setTimeout(90_000);
  await signIn(page, accounts.bob);
  try {
    await page.goto('/calendar');
    await expect(page.getByRole('heading', { level: 1, name: 'Календарь' })).toBeVisible();
    await removeOwn(page);

    // Make it (all day, today: it is in the week and in the month whatever the hour is)
    await page.getByRole('button', { name: 'Создать событие' }).first().click();
    await page.getByLabel('Название', { exact: true }).fill(TITLE);
    await page.getByLabel('Весь день', { exact: true }).check();
    await page.getByLabel('Место', { exact: true }).fill('Переговорная');
    await page.getByRole('button', { name: 'Сохранить' }).click();
    await expect(page.getByRole('button', { name: new RegExp(TITLE) }).first()).toBeVisible();

    // The month
    await page.getByRole('button', { name: 'Месяц' }).click();
    await expect(page.getByText(TITLE).first()).toBeVisible();
    await page.getByRole('button', { name: 'Неделя' }).click();

    // Change it
    await page
      .getByRole('button', { name: new RegExp(TITLE) })
      .first()
      .click();
    await expect(page.getByLabel('Место', { exact: true })).toHaveValue('Переговорная');
    await page.getByLabel('Название', { exact: true }).fill(RENAMED);
    await page.getByRole('button', { name: 'Сохранить' }).click();
    await expect(page.getByRole('button', { name: new RegExp(RENAMED) }).first()).toBeVisible();

    // It survives a reload (it is on the server)
    await page.reload();
    await expect(page.getByRole('button', { name: new RegExp(RENAMED) }).first()).toBeVisible();

    // Delete it
    await page
      .getByRole('button', { name: new RegExp(RENAMED) })
      .first()
      .click();
    await page.getByRole('button', { name: 'Удалить', exact: true }).click();
    await page.getByRole('button', { name: 'Удалить событие' }).click();
    await expect(page.getByRole('button', { name: new RegExp(PREFIX) })).toHaveCount(0);
  } finally {
    await removeOwn(page).catch(() => undefined);
  }
});
