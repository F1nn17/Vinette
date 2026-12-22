import { expect, test, type Page } from '@playwright/test';
import * as openpgp from 'openpgp';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi } from './helpers';
import { doveadm, remove, saveMail } from './mail-helpers';

// The accessibility audit, second part (VIN-304, docs/accessibility.md): the screens and states that came after the first audit (VIN-130) go through
// axe-core with the rules of WCAG 2.2 A and AA: the windows of the settings (the keys of PGP and S/MIME, the second step, keys for scripts and the notices
// of new mail), the cards in a message (encrypted, an invitation), a shared folder, the form of an event (guests, a reminder, a repetition), and the
// reflow at 320 pixels of the screens the first audit did not reach. Bob's mailbox is used; whatever a scenario makes it takes away at the end.

test.use({ actionTimeout: 15_000 });

const stamp = Date.now();

async function openSettings(page: Page): Promise<void> {
  await page.goto('/settings');
  await expect(page.getByRole('heading', { level: 1, name: 'Настройки' })).toBeVisible();
}

test.describe('accessibility: the windows of the settings', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
    await openSettings(page);
  });

  test.afterEach(async ({ page }) => {
    // keys for scripts a scenario made (and left when it failed half way)
    await page.evaluate(async () => {
      const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
      const list = (await (await fetch('/api/v1/tokens')).json()) as { items?: { id: string }[] };
      for (const { id } of list.items ?? [])
        await fetch(`/api/v1/tokens/${id}`, {
          method: 'DELETE',
          headers: { 'X-CSRF-Token': token },
        });
    });
    await signOutViaApi(page);
  });

  test('adding a key for encrypted mail (PGP)', async ({ page }) => {
    await page.getByRole('button', { name: 'Добавить свой ключ' }).click();
    await expect(page.getByRole('dialog', { name: 'Добавить свой ключ' })).toBeVisible();
    await expectAccessible(page, 'the window of adding a PGP key');
  });

  test('adding an identity for encrypted and signed mail (S/MIME)', async ({ page }) => {
    await page.getByRole('button', { name: 'Добавить удостоверение' }).click();
    await expect(page.getByRole('dialog', { name: 'Добавить удостоверение' })).toBeVisible();
    await expectAccessible(page, 'the window of adding an S/MIME identity');
  });

  test('the second step of signing in: asking for the password, then the QR code', async ({
    page,
  }) => {
    await page.getByRole('button', { name: 'Подключить приложение' }).click();
    const dialog = page.getByRole('dialog', { name: 'Подключить приложение' });
    await expect(dialog).toBeVisible();
    await expectAccessible(page, 'the second step, the password');
    await dialog.getByLabel('Ваш пароль').fill(accounts.bob.password);
    await dialog.getByRole('button', { name: 'Продолжить' }).click();
    await expect(
      page.getByRole('img', { name: 'QR-код для приложения-аутентификатора' }),
    ).toBeVisible();
    await expectAccessible(page, 'the second step, the QR code');
    // nothing is turned on until the code is given: the window is just closed
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
  });

  test('a new key for scripts is shown once, and the form of the notices of new mail', async ({
    page,
  }) => {
    await expect(
      page.getByRole('heading', { level: 2, name: 'Скрипты и программы' }),
    ).toBeVisible();
    await expectAccessible(page, 'the keys for scripts, before a key');
    await page.getByLabel('Название (для чего он)').fill(`Проверка доступности ${stamp}`);
    await page.getByLabel('Ваш пароль (для подтверждения)').fill(accounts.bob.password);
    await page.getByRole('button', { name: 'Создать ключ доступа' }).click();
    await expect(page.getByLabel('Новый ключ доступа')).toBeVisible();
    await expectAccessible(page, 'the keys for scripts, with a new key shown');
    // the form of the notices of new mail belongs to a key (not saved: the address is only typed)
    await page
      .getByLabel('Веб-адрес (защищённый, с замком)')
      .first()
      .fill('https://example.org/hook');
    await expectAccessible(page, 'the notices of new mail, the form');
  });

  test('the notices of the browser and the settings on a phone', async ({ page }) => {
    await page.setViewportSize({ width: 375, height: 667 });
    await expect(page.getByRole('heading', { level: 2, name: 'Уведомления' })).toBeVisible();
    await expectAccessible(page, 'the settings on a phone');
  });
});

test.describe('accessibility: cards in a message', () => {
  const PGP_SUBJECT = `Шифр доступность ${stamp}`;
  const INVITE_SUBJECT = `Приглашение доступность ${stamp}`;

  test.afterEach(async ({ page }) => {
    await remove(page, PGP_SUBJECT).catch(() => undefined);
    await remove(page, INVITE_SUBJECT).catch(() => undefined);
    await signOutViaApi(page);
  });

  test('an encrypted message: the notice, the password field and the offer of the key', async ({
    page,
  }) => {
    test.setTimeout(120_000);
    const { publicKey } = await openpgp.generateKey({
      type: 'ecc',
      curve: 'curve25519Legacy',
      userIDs: [{ name: 'Someone', email: 'someone@vinette.test' }],
      format: 'armored',
    });
    const armored = (await openpgp.encrypt({
      message: await openpgp.createMessage({ text: 'Секретный текст' }),
      encryptionKeys: await openpgp.readKey({ armoredKey: publicKey }),
    })) as string;
    saveMail(
      accounts.bob.address,
      'INBOX',
      [
        'From: Alice <alice@vinette.test>',
        'To: Bob <bob@vinette.test>',
        `Subject: ${PGP_SUBJECT}`,
        `Message-ID: <a11y-pgp-${stamp}@vinette.test>`,
        `Date: ${new Date().toUTCString()}`,
        'MIME-Version: 1.0',
        'Content-Type: text/plain; charset=utf-8',
        '',
        armored,
        '',
      ].join('\r\n'),
    );
    await signIn(page, accounts.bob);
    await page
      .getByRole('link', { name: new RegExp(PGP_SUBJECT) })
      .first()
      .click();
    await expect(page.getByText('Это зашифрованное письмо')).toBeVisible();
    await expectAccessible(page, 'an encrypted message');
  });

  test('an invitation: the card of the meeting with its buttons', async ({ page }) => {
    const day = new Date(Date.now() + 3 * 86_400_000);
    const pad = (n: number) => String(n).padStart(2, '0');
    const at = (hour: number) =>
      `${day.getUTCFullYear()}${pad(day.getUTCMonth() + 1)}${pad(day.getUTCDate())}T${pad(hour)}0000Z`;
    const ics = [
      'BEGIN:VCALENDAR',
      'VERSION:2.0',
      'PRODID:-//Vinette e2e//EN',
      'METHOD:REQUEST',
      'BEGIN:VEVENT',
      `UID:a11y-${stamp}@vinette.test`,
      'SEQUENCE:0',
      `SUMMARY:Встреча ${stamp}`,
      `DTSTART:${at(10)}`,
      `DTEND:${at(11)}`,
      'ORGANIZER;CN=Alice:mailto:alice@vinette.test',
      'ATTENDEE;CN=Bob;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:bob@vinette.test',
      'END:VEVENT',
      'END:VCALENDAR',
      '',
    ].join('\r\n');
    saveMail(
      accounts.bob.address,
      'INBOX',
      [
        'From: Alice <alice@vinette.test>',
        'To: Bob <bob@vinette.test>',
        `Subject: ${INVITE_SUBJECT}`,
        `Message-ID: <a11y-inv-${stamp}@vinette.test>`,
        `Date: ${new Date().toUTCString()}`,
        'MIME-Version: 1.0',
        'Content-Type: multipart/alternative; boundary="b1"',
        '',
        '--b1',
        'Content-Type: text/plain; charset=utf-8',
        '',
        'Alice invites you.',
        '--b1',
        'Content-Type: text/calendar; charset=utf-8; method=REQUEST',
        '',
        ics,
        '--b1--',
        '',
      ].join('\r\n'),
    );
    await signIn(page, accounts.bob);
    await page
      .getByRole('link', { name: new RegExp(INVITE_SUBJECT) })
      .first()
      .click();
    await expect(page.getByText('Приглашение на встречу')).toBeVisible();
    await expectAccessible(page, 'an invitation');
  });
});

test.describe('accessibility: a shared folder', () => {
  const FOLDER = `A11yShared${stamp}`;
  const alice = accounts.alice.address;
  const bob = accounts.bob.address;

  function cleanUp(): void {
    try {
      doveadm(['acl', 'delete', '-u', alice, FOLDER, `user=${bob}`]);
    } catch {
      // nothing was given
    }
    try {
      doveadm(['mailbox', 'delete', '-u', alice, FOLDER]);
    } catch {
      // it was not made
    }
  }

  test.beforeEach(() => {
    cleanUp();
    doveadm(['mailbox', 'create', '-u', alice, FOLDER]);
    doveadm(
      ['save', '-u', alice, '-m', FOLDER],
      `From: Alice <${alice}>\r\nTo: Team <team@vinette.test>\r\nSubject: Shared ${stamp}\r\n` +
        `Message-ID: <a11y-${stamp}@vinette.test>\r\nDate: ${new Date().toUTCString()}\r\n\r\nText.\r\n`,
    );
    doveadm(['acl', 'set', '-u', alice, FOLDER, `user=${bob}`, 'lookup', 'read']);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
    cleanUp();
  });

  test('the list of folders with a shared one, and the shared folder opened', async ({ page }) => {
    await signIn(page, accounts.bob);
    const sidebar = page.getByRole('navigation', { name: 'Папки' });
    const shared = sidebar.getByRole('link', { name: `${FOLDER} (${alice})` });
    await expect(shared).toBeVisible({ timeout: 30_000 });
    await expectAccessible(page, 'the folders with a shared one');
    await shared.click();
    await expect(page.getByRole('link', { name: /Shared / })).toBeVisible();
    await expectAccessible(page, 'a shared folder');
  });
});

test.describe('accessibility: the form of an event', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
    await page.goto('/calendar');
    await expect(page.getByRole('heading', { level: 1, name: 'Календарь' })).toBeVisible();
    await page.getByRole('button', { name: 'Создать событие' }).first().click();
    await expect(page.getByLabel('Название', { exact: true })).toBeVisible();
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  test('guests, a reminder and a repetition', async ({ page }) => {
    await page.getByLabel('Участники', { exact: true }).fill(accounts.alice.address);
    await page.getByLabel('Напомнить', { exact: true }).selectOption({ label: 'За 15 минут' });
    await page.getByLabel('Повторять', { exact: true }).selectOption({ label: 'Каждую неделю' });
    await expectAccessible(page, 'the form of an event with guests, a reminder and a repetition');
  });

  test('the question "send the invitations?"', async ({ page }) => {
    await page.getByLabel('Название', { exact: true }).fill(`Доступность ${stamp}`);
    await page.getByLabel('Весь день', { exact: true }).check();
    await page.getByLabel('Участники', { exact: true }).fill(accounts.alice.address);
    await page.getByRole('button', { name: 'Сохранить' }).click();
    await expect(page.getByRole('heading', { name: 'Отправить приглашения?' })).toBeVisible();
    await expectAccessible(page, 'the question about the invitations');
    // nothing is saved: the question is closed
    await page.keyboard.press('Escape');
  });

  test('the form on a phone does not scroll sideways', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 568 });
    await expect(page.getByLabel('Название', { exact: true })).toBeVisible();
    const overflow = await page.evaluate(
      () => document.documentElement.scrollWidth - document.documentElement.clientWidth,
    );
    expect(overflow, 'how many pixels wider than the window').toBeLessThanOrEqual(0);
  });
});

test.describe('accessibility: zoom and motion on the later screens', () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page, accounts.bob);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
  });

  // WCAG 1.4.10 (reflow): at 320 CSS pixels wide nothing needs a sideways scroll of the page.
  for (const [name, path, heading] of [
    ['the calendar', '/calendar', 'Календарь'],
    ['the month of the calendar', '/calendar?view=month', 'Календарь'],
    ['the contacts', '/contacts', 'Контакты'],
    ['the filters', '/filters', 'Фильтры'],
  ] as const) {
    test(`${name} does not scroll sideways at 320 pixels`, async ({ page }) => {
      await page.setViewportSize({ width: 320, height: 568 });
      await page.goto(path);
      await expect(page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
      const overflow = await page.evaluate(
        () => document.documentElement.scrollWidth - document.documentElement.clientWidth,
      );
      expect(overflow, `${name}: how many pixels wider than the window`).toBeLessThanOrEqual(0);
    });
  }

  // WCAG 2.3.3: with the system asking for less motion, the later screens do not animate either.
  for (const [name, path, heading] of [
    ['the calendar', '/calendar', 'Календарь'],
    ['the settings', '/settings', 'Настройки'],
    ['the contacts', '/contacts', 'Контакты'],
  ] as const) {
    test(`with reduced motion ${name} does not animate`, async ({ page }) => {
      await page.emulateMedia({ reducedMotion: 'reduce' });
      await page.goto(path);
      await expect(page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
      const longest = await page.evaluate(() => {
        const seconds = (value: string) =>
          Math.max(
            0,
            ...value
              .split(',')
              .map((part) => Number.parseFloat(part) * (part.includes('ms') ? 0.001 : 1)),
          );
        return Math.max(
          0,
          ...[...document.querySelectorAll('*')].map((element) => {
            const style = getComputedStyle(element);
            return Math.max(seconds(style.animationDuration), seconds(style.transitionDuration));
          }),
        );
      });
      expect(
        longest,
        `${name}: the longest animation or transition, in seconds`,
      ).toBeLessThanOrEqual(0.001);
    });
  }
});
