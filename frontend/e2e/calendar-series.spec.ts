import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn } from './helpers';

// One time of a series and reminders (VIN-262, VIN-263): the real backend against the Radicale of `make dev-mail`. Bob has a daily all-day series that began
// a week ago, so that every day of the week on the screen is one of its times. He changes one day, leaves one out, ends the series at another, and sets a
// reminder. The scenario removes its own events at the end, also when it fails halfway.

const PREFIX = 'Серия e2e ';
const TITLE = `${PREFIX}${Date.now()}`;
const MOVED = `${TITLE} (только этот)`;

async function removeOwn(page: Page): Promise<void> {
  await page.evaluate(async (prefix) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const from = new Date(Date.now() - 20 * 86_400_000).toISOString();
    const to = new Date(Date.now() + 20 * 86_400_000).toISOString();
    const res = await fetch(`/api/v1/calendar/events?from=${from}&to=${to}&timeZone=UTC`);
    if (!res.ok) return;
    const list = (await res.json()) as { items: { id: string; title: string }[] };
    for (const id of new Set(
      list.items.filter((i) => i.title.startsWith(prefix)).map((i) => i.id),
    )) {
      // Without a version: whatever is there goes.
      await fetch(`/api/v1/calendar/events/${encodeURIComponent(id)}`, {
        method: 'DELETE',
        headers: { 'X-CSRF-Token': token },
      });
    }
  }, PREFIX);
}

/** Makes the daily all-day series through the API, starting a week ago. */
async function makeSeries(page: Page): Promise<void> {
  await page.evaluate(async (title) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const day = (offset: number) => {
      const d = new Date();
      d.setDate(d.getDate() + offset);
      const pad = (n: number) => String(n).padStart(2, '0');
      return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
    };
    const res = await fetch('/api/v1/calendar/events', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
      body: JSON.stringify({
        title,
        start: day(-7),
        end: day(-6),
        allDay: true,
        repeat: 'daily',
        timeZone: 'UTC',
      }),
    });
    if (!res.ok) throw new Error(`could not make the series: ${res.status}`);
  }, TITLE);
}

test.use({ actionTimeout: 15_000 });

test('one time of a series is changed, left out and cut off, and a reminder is set', async ({
  page,
}) => {
  test.setTimeout(120_000);
  await signIn(page, accounts.bob);
  try {
    await page.goto('/calendar');
    await expect(page.getByRole('heading', { level: 1, name: 'Календарь' })).toBeVisible();
    await removeOwn(page);
    await makeSeries(page);
    await page.reload();

    const times = page.getByRole('button', { name: `${TITLE}, весь день`, exact: true });
    await expect(times).toHaveCount(7);

    // Change one day only: the others keep their title.
    await times.nth(2).click();
    const dialog = page.getByRole('dialog', { name: 'Событие' });
    await expect(dialog.getByRole('button', { name: 'Только это событие' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
    await dialog.getByLabel('Название', { exact: true }).fill(MOVED);
    await dialog.getByRole('button', { name: 'Сохранить' }).click();
    await expect(
      page.getByRole('button', { name: `${MOVED}, весь день`, exact: true }),
    ).toHaveCount(1);
    await expect(times).toHaveCount(6);

    // Leave one day out.
    await times.nth(4).click();
    await expect(dialog.getByRole('button', { name: 'Только это событие' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
    await dialog.getByRole('button', { name: 'Удалить', exact: true }).click();
    await page.getByRole('button', { name: 'Удалить событие' }).click();
    await expect(times).toHaveCount(5);

    // End the series from a day on: the days before it stay, the changed one too.
    await times.nth(2).click();
    await dialog.getByRole('button', { name: 'Это и следующие' }).click();
    await dialog.getByRole('button', { name: 'Удалить', exact: true }).click();
    await page.getByRole('button', { name: 'Удалить событие' }).click();
    await expect(times).toHaveCount(2);
    await expect(
      page.getByRole('button', { name: `${MOVED}, весь день`, exact: true }),
    ).toHaveCount(1);

    // The changes are on the server.
    await page.reload();
    await expect(times).toHaveCount(2);

    // A reminder is set on the series and read back.
    await times.first().click();
    await dialog.getByRole('button', { name: 'Все события серии' }).click();
    await dialog.getByLabel('Напомнить', { exact: true }).selectOption({ label: 'За 1 час' });
    await dialog.getByRole('button', { name: 'Сохранить' }).click();
    await expect(dialog).toHaveCount(0);
    await times.first().click();
    await expect(dialog.getByLabel('Напомнить', { exact: true })).toHaveValue('60');
  } finally {
    await removeOwn(page).catch(() => undefined);
  }
});
