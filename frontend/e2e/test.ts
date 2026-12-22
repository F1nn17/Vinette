import { test as base } from '@playwright/test';
import { expectAccessible } from './a11y-helpers';

export * from '@playwright/test';

/**
 * The `test` every scenario uses (VIN-316): when a scenario passes, the screen it ends on goes through axe-core as well (the rules of WCAG 2.2 A and AA,
 * a11y-helpers.ts). The states that need their own look are in a11y.spec.ts and a11y-screens.spec.ts; this catches the screens nobody listed there.
 * Only the scenario's own `page` is looked at, not the pages of other contexts it opens. Lint keeps scenarios from importing Playwright's `test` directly.
 */
export const test = base.extend<{ auditLastScreen: void }>({
  auditLastScreen: [
    async ({ page }, use, testInfo) => {
      await use();
      // A scenario that failed already says why; a closed or never opened page has no screen.
      if (testInfo.status !== testInfo.expectedStatus || testInfo.status === 'skipped') return;
      if (page.isClosed() || page.url() === 'about:blank') return;
      // Some scenarios end on a file of the application (the service worker's script), which is not a screen.
      if ((await page.evaluate(() => document.contentType)) !== 'text/html') return;
      await expectAccessible(page, `the last screen of "${testInfo.title}"`);
    },
    { auto: true },
  ],
});
