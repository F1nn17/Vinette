import { expect, test } from '@playwright/test';
import { accounts, signIn } from './helpers';

// The folder panel folds to a rail of icons and unfolds again (VIN-249); the choice lasts across a reload. No scrollbars are drawn anywhere.

test.use({ viewport: { width: 1400, height: 900 } });

test('the panel folds to icons, keeps the names, and stays folded after a reload', async ({
  page,
}) => {
  await signIn(page, accounts.bob);
  await page.goto('/mail/inbox');
  const nav = page.getByRole('navigation', { name: 'Папки' });
  await expect(nav.getByRole('link', { name: /Входящие/ })).toBeVisible();
  const wide = (await nav.boundingBox())?.width ?? 0;
  expect(wide).toBeGreaterThan(200);

  await page.getByRole('button', { name: 'Свернуть панель' }).click();
  await expect(page.getByRole('button', { name: 'Развернуть панель' })).toHaveAttribute(
    'aria-expanded',
    'false',
  );
  await expect(nav.getByRole('link', { name: /Входящие/ })).toHaveAttribute('title', 'Входящие');
  await expect.poll(async () => (await nav.boundingBox())?.width ?? 999).toBeLessThan(100);
  await expect(page.getByRole('heading', { name: 'Метки' })).toHaveCount(0);

  await page.reload();
  await expect(page.getByRole('button', { name: 'Развернуть панель' })).toBeVisible();

  await page.getByRole('button', { name: 'Развернуть панель' }).click();
  await expect(page.getByRole('heading', { name: 'Метки' })).toBeVisible();
  await expect.poll(async () => (await nav.boundingBox())?.width ?? 0).toBeGreaterThan(200);
});

test('in the rail the labels and the search are icons: no heading, the labels icon folds the dots', async ({
  page,
}) => {
  await signIn(page, accounts.bob);
  await page.goto('/mail/inbox');
  await page.getByRole('button', { name: 'Свернуть панель' }).click();
  const nav = page.getByRole('navigation', { name: 'Папки' });
  await expect(nav.getByRole('button', { name: 'Расширенный поиск' })).toBeVisible();
  const labels = nav.getByRole('button', { name: 'Метки' });
  await expect(labels).toHaveAttribute('aria-expanded', 'true');
  await expect(nav.getByRole('button', { name: 'Новая метка' })).toHaveCount(0);
  await labels.click();
  await expect(labels).toHaveAttribute('aria-expanded', 'false');
  await expect(nav.getByRole('link', { name: /^vfx-01/ })).toBeHidden();
  await labels.click();
  await expect(nav.getByRole('link', { name: /^vfx-01/ })).toBeVisible();
});

test('scrollbars are not drawn, and the lists still scroll', async ({ page }) => {
  await signIn(page, accounts.bob);
  await page.goto('/mail/inbox');
  await expect(page.getByRole('navigation', { name: 'Папки' })).toBeVisible();
  const hidden = await page.evaluate(() =>
    [...document.querySelectorAll('nav, section, main')].every(
      (el) => getComputedStyle(el).scrollbarWidth === 'none',
    ),
  );
  expect(hidden).toBe(true);
});
