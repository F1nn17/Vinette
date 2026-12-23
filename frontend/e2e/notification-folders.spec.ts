import { expect, test, type Page } from './test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi } from './helpers';
import { doveadm, saveMail } from './mail-helpers';

// New mail in a folder other than the inbox is announced once the user ticks the folder in the settings (VIN-337). The backend of the e2e
// run looks at the chosen folders every few seconds (playwright.config.ts). The folder and the choice are removed at the end.

const folder = `E2E уведомления ${Date.now()}`;

async function chooseInboxOnly(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    await fetch('/api/v1/settings', {
      method: 'PATCH',
      headers: { 'X-CSRF-Token': token, 'Content-Type': 'application/json' },
      body: JSON.stringify({ notificationFolders: ['INBOX'] }),
    });
  });
}

test.beforeEach(async ({ page }) => {
  doveadm(['mailbox', 'create', '-u', accounts.alice.address, folder]);
  // A stand-in for the notifications of the browser, which records what would be shown; the page is "in the background".
  await page.addInitScript(() => {
    const shown: string[] = [];
    (window as unknown as { __shown: string[] }).__shown = shown;
    class FakeNotification {
      static permission: NotificationPermission = 'granted';
      static requestPermission = async () => 'granted' as const;
      onclick: (() => void) | null = null;
      constructor(title: string) {
        shown.push(title);
      }
      close() {}
    }
    Object.defineProperty(window, 'Notification', { value: FakeNotification, configurable: true });
    localStorage.setItem('vinette.notifications', '1');
    document.hasFocus = () => false;
  });
  await signIn(page, accounts.alice);
});

test.afterEach(async ({ page }) => {
  await chooseInboxOnly(page);
  await signOutViaApi(page);
  doveadm(['mailbox', 'delete', '-u', accounts.alice.address, folder]);
});

test('mail in a ticked folder is announced, and the inbox is ticked from the start', async ({
  page,
}) => {
  await page.goto('/settings');
  const choice = page.getByRole('group', { name: 'Сообщать о письмах в папках' });
  await expect(choice.getByRole('checkbox', { name: 'Входящие' })).toBeChecked();
  // A click and not `check()`: the box is redrawn from the saved choice a moment after the click.
  const saved = page.waitForResponse(
    (response) =>
      response.url().endsWith('/api/v1/settings') && response.request().method() === 'PATCH',
  );
  await choice.getByRole('checkbox', { name: folder }).click();
  expect((await saved).ok()).toBe(true);
  await expect(choice.getByRole('checkbox', { name: folder })).toBeChecked();
  await expectAccessible(page, 'settings with the folders for notifications');

  await page.goto('/mail/inbox');
  await expect(page.getByRole('navigation', { name: 'Папки' })).toBeVisible();
  await page.waitForTimeout(8000); // the first look at the folder is the starting point: what is there is not news
  saveMail(
    accounts.alice.address,
    folder,
    `From: Sender <sender@vinette.test>
To: ${accounts.alice.address}
Subject: In a folder
Message-ID: <${Date.now()}@vinette.test>
Date: ${new Date().toUTCString()}

Hello.
`,
  );

  await expect
    .poll(() => page.evaluate(() => (window as unknown as { __shown: string[] }).__shown), {
      timeout: 30_000,
    })
    .toContain('Новое письмо');
});
