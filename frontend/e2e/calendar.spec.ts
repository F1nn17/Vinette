import { expect, test, type Page } from './test';
import { expectAccessible, expectNamesMatchText } from './a11y-helpers';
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
    await expect(page.getByRole('button', { name: TITLE }).first()).toBeVisible();

    // The month
    await page.getByRole('button', { name: 'Месяц', exact: true }).click();
    await expect(page.getByText(TITLE).first()).toBeVisible();
    await page.getByRole('button', { name: 'Неделя', exact: true }).click();

    // Change it
    await page.getByRole('button', { name: TITLE }).first().click();
    await expect(page.getByLabel('Место', { exact: true })).toHaveValue('Переговорная');
    await page.getByLabel('Название', { exact: true }).fill(RENAMED);
    await page.getByRole('button', { name: 'Сохранить' }).click();
    await expect(page.getByRole('button', { name: RENAMED }).first()).toBeVisible();

    // It survives a reload (it is on the server)
    await page.reload();
    await expect(page.getByRole('button', { name: RENAMED }).first()).toBeVisible();

    // Delete it
    await page.getByRole('button', { name: RENAMED }).first().click();
    await page.getByRole('button', { name: 'Удалить', exact: true }).click();
    await page.getByRole('button', { name: 'Удалить событие' }).click();
    await expect(page.getByRole('button', { name: PREFIX })).toHaveCount(0);
  } finally {
    await removeOwn(page).catch(() => undefined);
  }
});

test('the blocks of the week grid are named by what they show, with a place and without (WCAG 2.5.3)', async ({
  page,
}) => {
  await signIn(page, accounts.bob);
  try {
    await page.goto('/calendar');
    await expect(page.getByRole('heading', { level: 1, name: 'Календарь' })).toBeVisible();
    await removeOwn(page);

    // Timed events (the default of the form): only those are drawn as blocks of the grid.
    const titles = [`${PREFIX}блок ${Date.now()}`, `${PREFIX}блок с местом ${Date.now()}`];
    for (const [index, title] of titles.entries()) {
      await page.getByRole('button', { name: 'Создать событие' }).first().click();
      await page.getByLabel('Название', { exact: true }).fill(title);
      if (index === 1) await page.getByLabel('Место', { exact: true }).fill('Переговорная');
      await page.getByRole('button', { name: 'Сохранить' }).click();
      await expect(page.getByRole('button', { name: title })).toBeVisible();
    }

    await expectNamesMatchText(page, 'the week with events');
    await expectAccessible(page, 'the week with events');
  } finally {
    await removeOwn(page).catch(() => undefined);
  }
});

test('the arrows move between the days of the month and Page Down goes to the next month', async ({
  page,
}) => {
  await signIn(page, accounts.bob);
  await page.goto('/calendar?view=month&date=2026-12-16');
  await expect(page.getByRole('heading', { level: 1, name: 'Календарь' })).toBeVisible();

  const day = (key: string) => page.locator(`[data-day="${key}"]`);
  await day('2026-12-16').focus();
  await page.keyboard.press('ArrowRight');
  await expect(day('2026-12-17')).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(day('2026-12-24')).toBeFocused();
  await page.keyboard.press('Home');
  await expect(day('2026-12-21')).toBeFocused();
  await page.keyboard.press('End');
  await expect(day('2026-12-27')).toBeFocused();
  await page.keyboard.press('PageDown');
  await expect(day('2027-01-27')).toBeFocused();
  await page.keyboard.press('PageUp');
  await expect(day('2026-12-27')).toBeFocused();
});
