import { expect, test, type Locator, type Page } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';

// The address book (VIN-241, VIN-243): the real backend against a real CardDAV server, the Radicale of `make dev-mail` (the config of Playwright
// points `Contacts:Url` at it). Bob makes a contact, finds it, changes it, sees it among the suggestions of "To" in a new message and deletes it. The
// scenario removes its own contact in the end, also when it fails halfway (Radicale keeps its data between runs).

const PREFIX = 'Контакт e2e ';
const NAME = `${PREFIX}${Date.now()}`;
const RENAMED = `${NAME} (изменён)`;
const EMAIL = `e2e.${Date.now()}@example.org`;

/** Deletes the contacts of the signed-in mailbox that this scenario (or an earlier run of it that stopped halfway) made. */
async function removeOwn(page: Page): Promise<void> {
  await page.evaluate(async (prefix) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const list = (await (await fetch('/api/v1/contacts?limit=500')).json()) as {
      items: { id: string; name: string; eTag: string | null }[];
    };
    for (const c of list.items.filter((i) => i.name.startsWith(prefix))) {
      const etag = c.eTag ? `?etag=${encodeURIComponent(c.eTag)}` : '';
      await fetch(`/api/v1/contacts/${encodeURIComponent(c.id)}${etag}`, {
        method: 'DELETE',
        headers: { 'X-CSRF-Token': token },
      });
    }
  }, PREFIX);
}

test.use({ actionTimeout: 15_000 });

/**
 * Presses "Save" and, if the address book answers "not available now" instead of showing the saved contact (`saved`), presses it again (up to three times).
 * Radicale answers in HTTP/1.0 and closes every connection, but the backend's HTTP client sometimes reuses one for the next request, and a change sent
 * on it right after a read (the card is read, then written) is lost: "the response ended prematurely", the server never saw it. About one scenario in ten
 * failed on it on a developer machine. The user repeats the change here, as the message advises; it is repeated only when the server has not taken the
 * first one, so no contact is made twice. (The backend side is VIN-266.)
 */
async function save(page: Page, saved: Locator): Promise<void> {
  const unavailable = page.getByText('Адресная книга сейчас недоступна');
  for (let attempt = 1; attempt <= 3; attempt++) {
    await page.getByRole('button', { name: 'Сохранить' }).click();
    const failed = await Promise.race([
      saved.waitFor({ state: 'visible', timeout: 15_000 }).then(() => false),
      unavailable.waitFor({ state: 'visible', timeout: 15_000 }).then(() => true),
    ]).catch(() => false);
    if (!failed) return;
  }
}

test('a contact is made, found, changed, offered when writing, and deleted', async ({ page }) => {
  test.setTimeout(90_000);
  await signIn(page, accounts.bob);
  try {
    await page.goto('/contacts');
    await expect(page.getByRole('heading', { level: 1, name: 'Контакты' })).toBeVisible();

    // Make it
    await page.getByRole('button', { name: 'Новый контакт' }).click();
    await page.getByLabel('Имя', { exact: true }).fill(NAME);
    await page.getByRole('button', { name: 'Добавить адрес' }).click();
    await page.getByLabel('Адрес 1', { exact: true }).fill(EMAIL);
    await page.getByLabel('Группы', { exact: true }).fill('Проверка e2e');
    const list = page.getByRole('list', { name: 'Список контактов' });
    await save(page, list.getByText(NAME));
    await expect(list.getByText(NAME)).toBeVisible();
    await expect(list.getByText(EMAIL)).toBeVisible();

    // Find it: by a word of the name, and not by a word that is nowhere
    const search = page.getByRole('searchbox', { name: 'Найти контакт' });
    await search.fill('e2e');
    await expect(list.getByText(NAME)).toBeVisible();
    await search.fill('такого-слова-нет-нигде');
    await expect(page.getByText('Никого не нашли.')).toBeVisible();
    await search.fill('');

    // Change it
    await list.getByRole('button', { name: NAME }).click();
    await expect(page.getByLabel('Адрес 1', { exact: true })).toHaveValue(EMAIL);
    await page.getByLabel('Имя', { exact: true }).fill(RENAMED);
    await save(page, list.getByText(RENAMED));
    await expect(list.getByText(RENAMED)).toBeVisible();

    // Offered in "To" of a new message
    await page.goto('/compose');
    const to = page.getByRole('combobox', { name: 'Кому', exact: true });
    await to.fill(EMAIL.slice(0, 12));
    await expect(page.getByRole('option', { name: EMAIL })).toBeVisible();

    // Delete it, after the question
    await page.goto('/contacts');
    await page
      .getByRole('list', { name: 'Список контактов' })
      .getByRole('button', { name: RENAMED })
      .click();
    await page.getByRole('button', { name: 'Удалить контакт' }).click();
    await page.getByRole('dialog').getByRole('button', { name: 'Удалить', exact: true }).click();
    await expect(page.getByText(RENAMED)).toHaveCount(0);
  } finally {
    await page.goto('/contacts');
    await removeOwn(page);
    await signOutViaApi(page);
  }
});
