import { expect, test } from '@playwright/test';
import * as openpgp from 'openpgp';
import { accounts, signIn } from './helpers';
import { remove, saveMail } from './mail-helpers';

// PGP in the browser (VIN-226): the real backend and a real Dovecot. The key pair is made here, in the test; the message encrypted for it is put into bob's inbox
// the way a delivery does it. Bob adds his key in Settings (it is kept in this browser only), opens the message, gives the key password and reads the text, which
// is shown in the sandboxed frame. The scenario removes the message and the key in the end.

const SUBJECT = `Шифр e2e ${Date.now()}`;
const SECRET = `Секретный текст ${Date.now()}`;
const PASSPHRASE = 'e2e passphrase 12345';

test.use({ actionTimeout: 15_000 });

test('an encrypted message is decrypted in the browser with a key that is kept there', async ({
  page,
}) => {
  test.setTimeout(120_000);
  const { privateKey, publicKey } = await openpgp.generateKey({
    type: 'ecc',
    curve: 'curve25519Legacy',
    userIDs: [{ name: 'Bob', email: accounts.bob.address }],
    passphrase: PASSPHRASE,
    format: 'armored',
  });
  const armored = (await openpgp.encrypt({
    message: await openpgp.createMessage({ text: SECRET }),
    encryptionKeys: await openpgp.readKey({ armoredKey: publicKey }),
  })) as string;
  saveMail(
    accounts.bob.address,
    'INBOX',
    [
      'From: Alice <alice@vinette.test>',
      'To: Bob <bob@vinette.test>',
      `Subject: ${SUBJECT}`,
      `Message-ID: <pgp-${Date.now()}@vinette.test>`,
      `Date: ${new Date().toUTCString()}`,
      'MIME-Version: 1.0',
      'Content-Type: text/plain; charset=utf-8',
      '',
      armored,
      '',
    ].join('\r\n'),
  );

  await signIn(page, accounts.bob);
  try {
    // The key goes in through Settings
    await page.goto('/settings');
    await page.getByRole('button', { name: 'Добавить свой ключ' }).click();
    const dialog = page.getByRole('dialog', { name: 'Добавить свой ключ' });
    await dialog.getByLabel('Закрытый ключ').fill(privateKey);
    await dialog.getByLabel('Пароль к ключу').fill(PASSPHRASE);
    await dialog.getByRole('button', { name: 'Сохранить' }).click();
    await expect(page.getByText(/Отпечаток:/)).toBeVisible();

    // The message: the notice, the passphrase, the text in the frame
    await page.goto('/mail/inbox');
    await page
      .getByRole('link', { name: new RegExp(SUBJECT) })
      .first()
      .click();
    await expect(page.getByText('Это зашифрованное письмо')).toBeVisible();
    await expect(page.getByText(/Поиск не видит текст зашифрованных писем/)).toBeVisible();
    await page.getByLabel('Пароль к вашему ключу').fill('wrong password');
    await page.getByRole('button', { name: 'Расшифровать' }).click();
    await expect(page.getByRole('alert').filter({ hasText: 'Пароль не подошёл.' })).toBeVisible();
    await page.getByLabel('Пароль к вашему ключу').fill(PASSPHRASE);
    await page.getByRole('button', { name: 'Расшифровать' }).click();
    await expect(page.frameLocator(`iframe[title="${SUBJECT}"]`).getByText(SECRET)).toBeVisible();
    await expect(page.getByText('Расшифрованный текст')).toBeVisible();
  } finally {
    await remove(page, SUBJECT).catch(() => undefined);
    await page.goto('/settings').catch(() => undefined);
    const del = page.getByRole('button', { name: 'Удалить ключ', exact: true });
    if (await del.isVisible().catch(() => false)) {
      await del.click();
      await page
        .getByRole('dialog', { name: 'Удалить ключ?' })
        .getByRole('button', { name: 'Удалить ключ' })
        .click()
        .catch(() => undefined);
    }
  }
});
