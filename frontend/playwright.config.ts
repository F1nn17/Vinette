import { readFileSync } from 'node:fs';
import { defineConfig, devices } from '@playwright/test';

/**
 * e2e runs against the real app: the backend (Development, talks to the dev mail server) and the Vite dev server,
 * which proxies /api and /hubs to the backend. Set VINETTE_E2E_URL to test an already running instance instead
 * (e.g. a container); no servers are started in that case.
 */
const external = process.env.VINETTE_E2E_URL;
const backendUrl = 'http://localhost:5080';
const frontendUrl = 'http://localhost:5173';

// Scenarios in quarantine (e2e/quarantine.json, checked by scripts/check-quarantine.mjs): skipped, each with an owner and an expiry date.
const quarantined = (
  JSON.parse(readFileSync(new URL('./e2e/quarantine.json', import.meta.url), 'utf8')) as {
    entries: { test: string }[];
  }
).entries.map((entry) => entry.test.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'));

// The scenarios every engine runs when `VINETTE_E2E_BROWSERS=all`: signing in and out, reading, writing and sending, the settings and the calendar.
const crossBrowser = /(smoke|auth|reading|compose|settings|calendar)\.spec\.ts$/;

export default defineConfig({
  testDir: './e2e',
  // One worker: the scenarios share one backend and one mail server, and Dovecot delays logins per address.
  workers: 1,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  forbidOnly: !!process.env.CI,
  grepInvert: quarantined.length > 0 ? new RegExp(quarantined.join('|')) : undefined,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI
    ? [['list'], ['html', { open: 'never' }], ['json', { outputFile: 'test-results/report.json' }]]
    : [['list']],
  use: {
    baseURL: external ?? frontendUrl,
    // The application follows the browser's language until the user chooses one; the scenarios read Russian texts.
    locale: 'ru-RU',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [
    { name: 'chromium', use: { ...devices['Desktop Chrome'] } },
    // The other engines (VIN-304, docs/support-matrix.md): only on request (`make e2e-browsers`, the weekly job), and only the key scenarios in
    // `crossBrowser`. The rest of the scenarios stay on Chromium: the mail server and the backend are shared, so every engine repeats the whole wait.
    // WebKit only against an address with `https://` (VINETTE_E2E_URL): it does not send the `__Host-` cookies (Secure) back over plain http://localhost,
    // so no sign-in can succeed there. Firefox treats localhost as secure, like Chromium.
    ...(process.env.VINETTE_E2E_BROWSERS === 'all'
      ? [
          { name: 'firefox', use: { ...devices['Desktop Firefox'] }, testMatch: crossBrowser },
          {
            name: 'webkit',
            use: { ...devices['Desktop Safari'] },
            testMatch: crossBrowser,
            // `e2e:browsers` names this project, so it has to exist; over http it just has no scenarios.
            testIgnore: external?.startsWith('https://') ? [] : /.*/,
          },
        ]
      : []),
  ],
  webServer: external
    ? undefined
    : [
        {
          command:
            'dotnet run --project ../backend/src/Vinette.Api --no-launch-profile --urls http://localhost:5080',
          url: `${backendUrl}/api/v1/health`,
          env: {
            ASPNETCORE_ENVIRONMENT: 'Development',
            Logging__LogLevel__Default: 'Warning',
            // The scenarios sign in from one address and fail on purpose; lift the per-address limits.
            VINETTE_Security__LoginRateLimit__MaxFailuresPerIp: '1000',
            VINETTE_Security__LoginRateLimit__MaxAttemptsPerMinutePerIp: '1000',
            // Dovecot delays failed logins (2 s growing to ~15 s per address): fewer attempts to lock, a patient timeout.
            VINETTE_Security__LoginRateLimit__MaxFailuresPerAccount: '3',
            VINETTE_Imap__Timeout: '00:00:40',
            // The folders chosen for notifications are looked at often, so that a scenario does not wait a minute.
            VINETTE_Imap__FolderCheckInterval: '00:00:05',
            // Every sign-in of a scenario is a session with its own mail connection, and a scenario that does not sign out leaves it open: with the default
            // (five places a mailbox, five minutes of idleness) a late scenario waits for a place for minutes and is answered "busy". Places are given back
            // soon, and there are more of them (Dovecot of the dev mail allows ten from one address, the mailbox watcher takes one).
            VINETTE_Imap__MaxConnectionsPerUser: '8',
            VINETTE_Imap__ConnectionIdleTimeout: '00:00:20',
            // Sending goes through the dev mail server's submission service (self-signed certificate).
            VINETTE_Smtp__Port: '3587',
            VINETTE_Smtp__Security: 'StartTls',
            VINETTE_Smtp__AllowInvalidCertificate: 'true',
            // Filters go to the dev mail server's ManageSieve service (self-signed certificate).
            VINETTE_Filters__Enabled: 'true',
            VINETTE_Filters__Host: 'localhost',
            VINETTE_Filters__Port: '4190',
            VINETTE_Filters__AllowInvalidCertificate: 'true',
            // The address book is the Radicale of the dev mail setup (any login is accepted there). By the address, not by "localhost": Docker publishes the
            // port on 127.0.0.1 only, and trying ::1 first made every request of a local run slow.
            VINETTE_Contacts__Enabled: 'true',
            VINETTE_Contacts__Url: 'http://127.0.0.1:5232/{user}/',
            // The calendar is the same Radicale (CalDAV).
            VINETTE_Calendar__Enabled: 'true',
            VINETTE_Calendar__Url: 'http://127.0.0.1:5232/{user}/',
            // Several mailboxes (VIN-248): the one server users may add a mailbox on is the dev mail itself (unencrypted, localhost only).
            VINETTE_Accounts__Enabled: 'true',
            VINETTE_Accounts__AllowPrimaryServer: 'true',
            VINETTE_Accounts__Servers__0__Id: 'dev',
            VINETTE_Accounts__Servers__0__Name: 'Тестовая почта',
            VINETTE_Accounts__Servers__0__ImapHost: 'localhost',
            VINETTE_Accounts__Servers__0__ImapPort: '3143',
            VINETTE_Accounts__Servers__0__ImapSecurity: 'None',
            VINETTE_Accounts__Servers__0__SmtpHost: 'localhost',
            VINETTE_Accounts__Servers__0__SmtpPort: '3587',
            VINETTE_Accounts__Servers__0__SmtpSecurity: 'StartTls',
            // Folders other mailboxes shared (VIN-259): the dev mail server has the ACL and the "shared" namespace (deploy/docker/dev-mail/dovecot-acl.cf).
            VINETTE_SharedMailboxes__Enabled: 'true',
            // Taking mail out and in, keys for scripts and notices of new mail (VIN-232, VIN-234).
            VINETTE_AppTokens__Enabled: 'true',
            VINETTE_Webhooks__Enabled: 'true',
            // Passkeys: the page is opened at the Vite address (the proxy changes the Host) or at the backend's own.
            VINETTE_TwoFactor__Origins__0: frontendUrl,
            VINETTE_TwoFactor__Origins__1: backendUrl,
          },
          reuseExistingServer: !process.env.CI,
          // On CI the backend's warnings and errors go into the job log, so a failure that cannot be seen here can be read.
          stdout: process.env.CI ? 'pipe' : 'ignore',
          timeout: 120_000,
        },
        {
          command: 'pnpm dev',
          url: frontendUrl,
          env: { VINETTE_BACKEND_URL: backendUrl },
          reuseExistingServer: !process.env.CI,
          timeout: 60_000,
        },
      ],
});
