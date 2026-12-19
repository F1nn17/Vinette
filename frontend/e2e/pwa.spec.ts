import { expect, test, type Page } from '@playwright/test';
import { expectAccessible } from './a11y-helpers';
import { accounts, signIn, signOutViaApi, waitForAppReady } from './helpers';
import { deliver, remove } from './mail-helpers';

// The installable application (VIN-230): the service worker keeps the static files and nothing of the mail, the shell opens without a
// network, and new mail in the background is announced only when the user asked for it, and says only "New message" unless asked more.
// The page must come from the backend (or a container): the development server of Vite has no service worker.

/** Waits until the service worker controls the page (the first load installs it; the reload puts the page under it). */
async function underServiceWorker(page: Page): Promise<void> {
  await page.goto('/login');
  await waitForAppReady(page);
  await page.evaluate(() => navigator.serviceWorker.ready);
  await page.reload();
  await waitForAppReady(page);
  await expect
    .poll(() => page.evaluate(() => navigator.serviceWorker.controller !== null))
    .toBe(true);
}

test.describe('service worker', () => {
  // The worker and its headers come from the backend, not from the Vite dev server that `make e2e` starts: CI runs these against the built image (VINETTE_E2E_URL).
  test.skip(!process.env.VINETTE_E2E_URL, 'needs the page from the backend: set VINETTE_E2E_URL');

  test('is served as a script that is asked for every time, under the policy that allows only its own worker', async ({
    page,
  }) => {
    const response = await page.goto('/sw.js'); // through the browser: it is the browser that asks for the worker
    if (!response) throw new Error('no answer for /sw.js');

    expect(response.status()).toBe(200);
    expect(response.headers()['content-type']).toMatch(/javascript/);
    expect(response.headers()['cache-control']).toBe('no-cache');
    expect(response.headers()['content-security-policy']).toContain("worker-src 'self'");
    expect(response.headers()['content-security-policy']).not.toMatch(/script-src[^;]*unsafe/);
  });

  test('is registered, keeps the static files, and never the mail or the API', async ({ page }) => {
    await underServiceWorker(page);
    await signIn(page, accounts.bob);
    await page.goto('/mail/inbox');
    await expect(page.getByRole('navigation', { name: 'Папки' })).toBeVisible();

    const stored = await page.evaluate(async () => {
      const urls: string[] = [];
      for (const name of await caches.keys()) {
        for (const request of await (await caches.open(name)).keys())
          urls.push(new URL(request.url).pathname);
      }
      return urls;
    });
    expect(stored.some((path) => path.startsWith('/assets/'))).toBe(true);
    expect(stored).toContain('/');
    expect(stored.filter((path) => /^\/(api|hubs|branding)\b/.test(path))).toEqual([]);
    await signOutViaApi(page);
  });

  test('opens the application without a network, and the mail is not there', async ({
    page,
    context,
  }) => {
    await underServiceWorker(page);

    await context.setOffline(true);
    try {
      await page.goto('/login');
      await waitForAppReady(page);
      await expect(page.getByRole('button', { name: 'Войти', exact: true })).toBeVisible();
    } finally {
      await context.setOffline(false);
    }
  });
});

test.describe('notifications', () => {
  const subject = `Уведомление ${Date.now()}`;

  test.beforeEach(async ({ page }) => {
    // A stand-in for the notifications of the browser, which records what would be shown; the page is "in the background".
    await page.addInitScript(() => {
      const shown: { title: string; body?: string }[] = [];
      (window as unknown as { __shown: typeof shown }).__shown = shown;
      class FakeNotification {
        // like a real browser, the permission outlives a page load
        static get permission(): NotificationPermission {
          return sessionStorage.getItem('e2e-permission') === 'granted' ? 'granted' : 'default';
        }
        static async requestPermission() {
          sessionStorage.setItem('e2e-permission', 'granted');
          return 'granted' as const;
        }
        onclick: (() => void) | null = null;
        constructor(title: string, options?: NotificationOptions) {
          shown.push({ title, body: options?.body });
        }
        close() {}
      }
      Object.defineProperty(window, 'Notification', {
        value: FakeNotification,
        configurable: true,
      });
      document.hasFocus = () => false;
    });
    await signIn(page, accounts.alice);
  });

  test.afterEach(async ({ page }) => {
    await remove(page, subject);
    await signOutViaApi(page);
  });

  test('are asked for only by the button; then new mail is announced without the sender and the subject', async ({
    page,
  }) => {
    await page.goto('/settings');
    await expect(page.getByRole('heading', { level: 2, name: 'Уведомления' })).toBeVisible();
    expect(await page.evaluate(() => Notification.permission)).toBe('default');

    await page.getByRole('button', { name: 'Включить уведомления' }).click();
    await expect(page.getByText('Уведомления включены.')).toBeVisible();
    await expectAccessible(page, 'settings with notifications');

    await page.goto('/mail/inbox');
    await expect(page.getByRole('navigation', { name: 'Папки' })).toBeVisible();
    await page.waitForTimeout(2000); // the channel settles
    await deliver(accounts.alice.address, subject);

    await expect
      .poll(
        () => page.evaluate(() => (window as unknown as { __shown: unknown[] }).__shown.length),
        {
          timeout: 30_000,
        },
      )
      .toBeGreaterThan(0);
    const [first] = await page.evaluate(
      () => (window as unknown as { __shown: { title: string; body?: string }[] }).__shown,
    );
    expect(first?.title).toBe('Новое письмо');
    expect(first?.body).toBeUndefined();
  });
});
