import { expect, test } from '@playwright/test';
import { accounts, signIn, signOutViaApi } from './helpers';
import { doveadm } from './mail-helpers';

// Shared folders (VIN-228, ADR-0028), end to end: alice gives bob access to one folder with the IMAP ACL of the dev mail server (the way an administrator
// does: `doveadm acl set`), and bob sees it next to his own folders under its name and the owner's address, opens it and reads a message. What bob was not
// given is not there. The scenario takes the folder away in the end, also when it fails halfway. The backend of the e2e runs with `SharedMailboxes:Enabled`;
// the dev mail server has the ACL and the "shared" namespace (deploy/docker/dev-mail/dovecot-acl.cf).

const stamp = Date.now();
const FOLDER = `SharedE2E${stamp}`;
const PRIVATE = `PrivateE2E${stamp}`;
const SUBJECT = `Shared mail ${stamp}`;
const BODY = `Text of the shared mail ${stamp}.`;
const alice = accounts.alice.address;
const bob = accounts.bob.address;

function message(subject: string, text: string): string {
  return (
    `From: Alice <${alice}>\r\nTo: Team <team@vinette.test>\r\nSubject: ${subject}\r\n` +
    `Message-ID: <${stamp}.${Math.random().toString(36).slice(2)}@vinette.test>\r\n` +
    `Date: ${new Date().toUTCString()}\r\n\r\n${text}\r\n`
  );
}

/** Takes the folders away, with the rights that were given on them (the sharing is also forgotten by the server). */
function cleanUp(): void {
  for (const folder of [FOLDER, PRIVATE]) {
    try {
      doveadm(['acl', 'delete', '-u', alice, folder, `user=${bob}`]);
    } catch {
      // nothing was given, or the folder is not there
    }
    try {
      doveadm(['mailbox', 'delete', '-u', alice, folder]);
    } catch {
      // it was not made
    }
  }
}

test.describe('shared folders', () => {
  test.beforeEach(() => {
    cleanUp();
    doveadm(['mailbox', 'create', '-u', alice, FOLDER]);
    doveadm(['mailbox', 'create', '-u', alice, PRIVATE]);
    doveadm(['save', '-u', alice, '-m', FOLDER], message(SUBJECT, BODY));
    doveadm(['save', '-u', alice, '-m', PRIVATE], message(`Private ${stamp}`, 'Not for bob.'));
    doveadm(['acl', 'set', '-u', alice, FOLDER, `user=${bob}`, 'lookup', 'read']);
  });

  test.afterEach(async ({ page }) => {
    await signOutViaApi(page);
    cleanUp();
  });

  test('a folder another mailbox gave access to is listed with its owner, and its messages are read', async ({
    page,
  }) => {
    await signIn(page, accounts.bob);
    const sidebar = page.getByRole('navigation', { name: 'Папки' });

    const shared = sidebar.getByRole('link', { name: `${FOLDER} (${alice})` });
    await expect(shared).toBeVisible({ timeout: 30_000 });
    // what was not given is not there
    await expect(sidebar.getByRole('link', { name: new RegExp(PRIVATE) })).toHaveCount(0);
    // the own folders are still the own ones
    await expect(sidebar.getByRole('link', { name: /Входящие/ })).toBeVisible();

    await shared.click();
    await page.getByRole('link', { name: new RegExp(SUBJECT) }).click();
    await expect(page.getByRole('heading', { level: 1, name: SUBJECT })).toBeVisible();
    await expect(page.frameLocator(`iframe[title="${SUBJECT}"]`).getByText(BODY)).toBeVisible();
  });
});
