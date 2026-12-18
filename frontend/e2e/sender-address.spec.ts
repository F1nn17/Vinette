import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';
import { deleteBySubject, listFolder, setUndoSend } from './compose-helpers';

// The address «From» (VIN-209, VIN-238): the real backend and the dev mail server with SPOOF_PROTECTION (`make dev-mail`), where Postfix lets a mailbox send
// only as itself and as the aliases that point to it (`deploy/docker/dev-mail/postfix-virtual.cf`: team@ is Alice's, desk@ is Bob's). Vinette accepts both
// addresses (the domain of the mailbox is allowed); the answer of Postfix is what tells them apart.

const OWN_ALIAS = 'team@vinette.test';
const FOREIGN_ALIAS = 'desk@vinette.test';
const SUBJECT = `От алиаса e2e ${Date.now()}`;
const REFUSED = `Чужой адрес e2e ${Date.now()}`;

async function addIdentity(page: Page, address: string, name: string): Promise<void> {
  await page.goto('/settings');
  await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();
  const section = page.getByRole('region', { name: 'Адреса «От»' });
  await section.getByRole('button', { name: 'Добавить адрес' }).click();
  await section.getByLabel('Адрес', { exact: true }).last().fill(address);
  await section.getByLabel('Имя рядом с адресом').last().fill(name);
  await section.getByRole('button', { name: 'Сохранить' }).click();
  await expect(section.getByText('Адреса сохранены.')).toBeVisible();
}

async function writeTo(page: Page, from: string, subject: string): Promise<void> {
  await page.goto('/compose');
  await page.getByLabel('От', { exact: true }).selectOption(from);
  await page.getByRole('combobox', { name: 'Кому', exact: true }).fill(accounts.alice.address);
  await page.keyboard.press('Enter');
  await page.getByLabel('Тема', { exact: true }).fill(subject);
  await page.getByRole('textbox', { name: 'Текст письма' }).click();
  await page.keyboard.type('Проверка адреса «От».');
  await page.getByRole('button', { name: 'Отправить', exact: true }).click();
}

test.describe('the address «From»', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.alice);
    await setUndoSend(page, 0);
  });

  test.afterEach(async ({ page }) => {
    await setUndoSend(page, 10);
    for (const subject of [SUBJECT, REFUSED]) await deleteBySubject(page, subject);
    await page.evaluate(async () => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      await fetch('/api/v1/settings', {
        method: 'PATCH',
        headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
        body: JSON.stringify({ identities: [] }),
      });
    });
    await signOutViaApi(page);
  });

  test('a message sent from an alias of the mailbox arrives from that alias', async ({ page }) => {
    await addIdentity(page, OWN_ALIAS, 'Команда');
    await writeTo(page, OWN_ALIAS, SUBJECT);

    await expect(page).toHaveURL(/\/mail\/inbox/);
    await expect(page.getByText('Письмо отправлено')).toBeVisible();
    await expect
      .poll(async () => (await listFolder(page, 'inbox')).some((i) => i.subject === SUBJECT), {
        timeout: 60_000,
      })
      .toBe(true);

    const item = (await listFolder(page, 'inbox')).find((i) => i.subject === SUBJECT)!;
    await page.goto(`/mail/inbox/${item.id}`);
    await expect(page.getByRole('heading', { level: 1, name: SUBJECT })).toBeVisible();
    await expect(page.getByText(OWN_ALIAS).first()).toBeVisible();
  });

  test('an address that belongs to another mailbox is refused by the mail server, in words, and nothing is sent', async ({
    page,
  }) => {
    await addIdentity(page, FOREIGN_ALIAS, 'Чужой');
    await writeTo(page, FOREIGN_ALIAS, REFUSED);

    await expect(page.getByRole('alert')).toContainText('Почта не разрешает писать с этого адреса');
    await expect(page).toHaveURL(/\/compose/);
    expect((await listFolder(page, 'sent')).some((i) => i.subject === REFUSED)).toBe(false);
    expect((await listFolder(page, 'inbox')).some((i) => i.subject === REFUSED)).toBe(false);
  });
});
