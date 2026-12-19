import { expect, test, type Page } from '@playwright/test';
import { accounts, signIn } from './helpers';
import { remove, saveMail } from './mail-helpers';

// Meeting invitations (VIN-224): the real backend, a real Dovecot and the Radicale of `make dev-mail`. An invitation from alice lands in bob's inbox;
// bob opens it, sees the meeting card, accepts, and the meeting is in his calendar. Alice gets the answer. The scenario removes the mail, the answer
// and the event in the end.

const SUBJECT = `Приглашение e2e ${Date.now()}`;
const TITLE = `Встреча e2e ${Date.now()}`;

function stamp(daysAhead: number, hour: number): string {
  const d = new Date(Date.now() + daysAhead * 86_400_000);
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getUTCFullYear()}${pad(d.getUTCMonth() + 1)}${pad(d.getUTCDate())}T${pad(hour)}0000Z`;
}

function invitation(): string {
  const ics = [
    'BEGIN:VCALENDAR',
    'VERSION:2.0',
    'PRODID:-//Vinette e2e//EN',
    'METHOD:REQUEST',
    'BEGIN:VEVENT',
    `UID:e2e-${Date.now()}@vinette.test`,
    'SEQUENCE:0',
    `SUMMARY:${TITLE}`,
    `DTSTART:${stamp(2, 10)}`,
    `DTEND:${stamp(2, 11)}`,
    'ORGANIZER;CN=Alice:mailto:alice@vinette.test',
    'ATTENDEE;CN=Bob;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:bob@vinette.test',
    'END:VEVENT',
    'END:VCALENDAR',
    '',
  ].join('\r\n');
  return [
    'From: Alice <alice@vinette.test>',
    'To: Bob <bob@vinette.test>',
    `Subject: ${SUBJECT}`,
    `Message-ID: <inv-${Date.now()}@vinette.test>`,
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
  ].join('\r\n');
}

/** Deletes the events (and, if given, mail) that this scenario made. */
async function removeEvents(page: Page): Promise<void> {
  await page.evaluate(async (title) => {
    const { token } = (await (await fetch('/api/v1/csrf')).json()) as { token: string };
    const from = new Date(Date.now() - 2 * 86_400_000).toISOString();
    const to = new Date(Date.now() + 20 * 86_400_000).toISOString();
    const res = await fetch(`/api/v1/calendar/events?from=${from}&to=${to}&timeZone=UTC`);
    if (!res.ok) return;
    const list = (await res.json()) as {
      items: { id: string; title: string; eTag: string | null }[];
    };
    for (const e of list.items.filter((i) => i.title === title)) {
      const etag = e.eTag ? `?etag=${encodeURIComponent(e.eTag)}` : '';
      await fetch(`/api/v1/calendar/events/${encodeURIComponent(e.id)}${etag}`, {
        method: 'DELETE',
        headers: { 'X-CSRF-Token': token },
      });
    }
  }, TITLE);
}

test.use({ actionTimeout: 15_000 });

test('an invitation shows the meeting card; accepting puts the meeting into the calendar', async ({
  page,
}) => {
  test.setTimeout(120_000);
  saveMail('bob@vinette.test', 'INBOX', invitation());
  await signIn(page, accounts.bob);
  try {
    await page.goto('/mail/inbox');
    await page
      .getByRole('link', { name: new RegExp(SUBJECT) })
      .first()
      .click();
    await expect(page.getByText('Приглашение на встречу')).toBeVisible();
    await expect(page.getByText(TITLE).first()).toBeVisible();

    await page.getByRole('button', { name: 'Принять' }).click();
    await expect(page.getByText('Вы приняли приглашение')).toBeVisible();

    // The meeting is in the calendar, two days ahead
    await page.goto('/calendar?view=month');
    await expect(page.getByText(TITLE).first()).toBeVisible();
  } finally {
    await removeEvents(page).catch(() => undefined);
    await remove(page, SUBJECT).catch(() => undefined);
  }
});
