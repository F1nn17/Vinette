// The two halves of the backup-and-restore check (VIN-289; run by scripts/backup-restore-test.sh, no dependencies):
//   seed   <url> <state-file>   makes what a backup has to keep, through the API of a running Vinette: a second factor with recovery codes,
//                               a label with a colour, a key for scripts, a mail scheduled for later. Writes what it needs to check them to <state-file>
//                               (outside the data that is backed up: it holds the secret of the authenticator and the key).
//   verify <url> <state-file>   after the restore, with a NEW process: signs in with a recovery code (the second factor and the recovery codes came
//                               back, and a code is used once), then with the authenticator, finds the label and its colour and the scheduled mail,
//                               and reads the mailbox with the key for scripts (the keys of Data Protection came back: the key holds the encrypted password).
// The account is the dev mail's alice. Exit code 1 on the first thing that did not come back.
// CHECK_SEND_IN_SECONDS (the drill of disaster recovery, VIN-321): the mail is scheduled that soon instead of in three hours, and verify waits for the restored
// instance to deliver it: the queue came back, and so did the keys that open the password saved with it.
import { createHmac } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';

const [, , phase, url, stateFile] = process.argv;
if (!['seed', 'verify'].includes(phase) || !url || !stateFile) {
  console.error('usage: backup-restore-check.mjs seed|verify URL STATE-FILE');
  process.exit(2);
}
const ADDRESS = process.env.CHECK_ADDRESS ?? 'alice@vinette.test';
const PASSWORD = process.env.CHECK_PASSWORD ?? 'alice-pass';
const LABEL = 'Резерв e2e';
const SUBJECT = 'Письмо из копии';
const SEND_IN = Number(process.env.CHECK_SEND_IN_SECONDS ?? 0);

// ---- TOTP (RFC 6238, SHA-1, 6 digits, 30 s: what the application issues) ----
function base32Decode(text) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const ch of text.replace(/=+$/, '').toUpperCase()) bits += alphabet.indexOf(ch).toString(2).padStart(5, '0');
  const bytes = [];
  for (let i = 0; i + 8 <= bits.length; i += 8) bytes.push(parseInt(bits.slice(i, i + 8), 2));
  return Buffer.from(bytes);
}
const step = (ms = Date.now()) => Math.floor(ms / 30000);
function totp(secret, at = step()) {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(at));
  const mac = createHmac('sha1', base32Decode(secret)).update(counter).digest();
  const offset = mac[mac.length - 1] & 0x0f;
  const value = ((mac[offset] & 0x7f) << 24) | (mac[offset + 1] << 16) | (mac[offset + 2] << 8) | mac[offset + 3];
  return String(value % 1_000_000).padStart(6, '0');
}

// ---- a session by hand: the application's cookies are "Secure", and this runs over plain http ----
class Session {
  cookies = new Map();
  csrf = '';
  async request(method, path, body, headers = {}) {
    const init = { method, headers: { ...headers } };
    if (this.cookies.size > 0) init.headers.Cookie = [...this.cookies].map(([k, v]) => `${k}=${v}`).join('; ');
    if (method !== 'GET') {
      init.headers['X-CSRF-Token'] = this.csrf;
      init.headers.Origin = new URL(url).origin;
    }
    if (body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(body);
    }
    const response = await fetch(new URL(path, url), init);
    for (const line of response.headers.getSetCookie()) {
      const [pair] = line.split(';');
      const at = pair.indexOf('=');
      if (at > 0) {
        const value = pair.slice(at + 1);
        if (value === '') this.cookies.delete(pair.slice(0, at));
        else this.cookies.set(pair.slice(0, at), value);
      }
    }
    const text = await response.text();
    return { status: response.status, json: text ? JSON.parse(text) : null };
  }
  async refreshCsrf() {
    this.csrf = (await this.request('GET', '/api/v1/csrf')).json.token;
  }
  async login() {
    await this.refreshCsrf();
    const response = await this.request('POST', '/api/v1/auth/login', { address: ADDRESS, password: PASSWORD, rememberMe: false });
    expect(response.status === 200, `sign-in answered ${response.status}`);
    await this.refreshCsrf();
    return response.json;
  }
}

function expect(condition, message) {
  if (!condition) {
    console.error(`FAILED: ${message}`);
    process.exit(1);
  }
}

if (phase === 'seed') {
  const session = new Session();
  const first = await session.login();
  expect(first.secondFactorRequired !== true, 'the account already has a second factor: use a fresh data volume');

  // The second factor: the secret is shown once, the code proves it, the recovery codes come with it.
  const begin = await session.request('POST', '/api/v1/auth/2fa/authenticator/begin', { currentPassword: PASSWORD });
  expect(begin.status === 200, `begin of the authenticator answered ${begin.status}`);
  const enable = await session.request('POST', '/api/v1/auth/2fa/authenticator', { ticket: begin.json.ticket, code: totp(begin.json.secret) });
  expect(enable.status === 200, `enabling the authenticator answered ${enable.status}`);
  const recoveryCodes = enable.json.recoveryCodes;
  expect(recoveryCodes.length > 1, 'no recovery codes');

  const label = await session.request('POST', '/api/v1/labels', { name: LABEL, color: 'work' });
  expect(label.status === 201, `creating the label answered ${label.status}`);
  const colour = await session.request('PATCH', '/api/v1/settings', { labelColors: { [LABEL]: 'bills' } });
  expect(colour.status === 200, `setting the colour answered ${colour.status}`);

  const token = await session.request('POST', '/api/v1/tokens', { name: 'Копия', scope: 'read', expiresInDays: 30, password: PASSWORD });
  expect(token.status === 201, `creating the key answered ${token.status}`);

  const sendAt = new Date(Date.now() + (SEND_IN || 3 * 3600) * 1000).toISOString();
  const subject = SEND_IN ? `${SUBJECT} ${Date.now()}` : SUBJECT;
  const scheduled = await session.request('POST', '/api/v1/scheduled', {
    sendAt,
    fromName: null,
    to: [{ name: '', address: ADDRESS }],
    cc: [],
    bcc: [],
    subject,
    text: 'Это письмо ждёт своего часа.',
    html: null,
    attachmentIds: [],
    inReplyTo: null,
    references: [],
    draftId: null,
  });
  expect(scheduled.status === 201, `scheduling answered ${scheduled.status}`);

  writeFileSync(
    stateFile,
    JSON.stringify({ secret: begin.json.secret, recoveryCodes, key: token.json.token, scheduledId: scheduled.json.item.id, seededStep: step(), sendAt, subject }),
  );
  console.log(`seeded: second factor (${recoveryCodes.length} recovery codes), label, key for scripts, scheduled mail ${scheduled.json.item.id}`);
} else {
  const state = JSON.parse(readFileSync(stateFile, 'utf8'));

  // 1. The second factor and the recovery codes came back: the sign-in asks for it, and a recovery code lets in (once).
  const session = new Session();
  const login = await session.login();
  expect(login.secondFactorRequired === true, 'after the restore the sign-in does not ask for the second factor (the factor was lost)');
  const byCode = await session.request('POST', '/api/v1/auth/2fa/verify', { code: state.recoveryCodes[0] });
  expect(byCode.status === 200, `a recovery code was not accepted after the restore (${byCode.status})`);
  await session.refreshCsrf();

  // 2. The same code is spent: it does not let in a second time.
  const again = new Session();
  expect((await again.login()).secondFactorRequired === true, 'the second sign-in did not ask for the second factor');
  const reused = await again.request('POST', '/api/v1/auth/2fa/verify', { code: state.recoveryCodes[0] });
  expect(reused.status === 401, `a used recovery code was accepted again (${reused.status})`);

  // 3. The authenticator itself (a code of a later step than the one that enabled it: a code is not accepted twice).
  while (step() <= state.seededStep) await new Promise((resolve) => setTimeout(resolve, 1000));
  const third = new Session();
  expect((await third.login()).secondFactorRequired === true, 'the third sign-in did not ask for the second factor');
  const byApp = await third.request('POST', '/api/v1/auth/2fa/verify', { code: totp(state.secret) });
  expect(byApp.status === 200, `the code of the authenticator was not accepted after the restore (${byApp.status})`);
  await third.refreshCsrf();

  // 4. The label, its colour, the scheduled mail.
  const labels = await third.request('GET', '/api/v1/labels');
  expect(labels.json.labels.some((l) => l.name === LABEL), 'the label did not come back');
  const settings = await third.request('GET', '/api/v1/settings');
  expect(settings.json.labelColors[LABEL] === 'bills', 'the colour of the label did not come back');
  const queued = await third.request('GET', '/api/v1/scheduled');
  const inQueue = queued.json.items.some((m) => m.id === state.scheduledId);
  if (!SEND_IN) expect(inQueue, 'the scheduled mail did not come back');
  else {
    const deadline = Math.max(Date.parse(state.sendAt), Date.now()) + 180_000;
    let delivered = false;
    while (!delivered && Date.now() < deadline) {
      const list = await third.request('GET', '/api/v1/folders/INBOX/messages?limit=50&preview=false');
      delivered = list.json?.items?.some((m) => m.subject === state.subject) === true;
      if (!delivered) await new Promise((resolve) => setTimeout(resolve, 3000));
    }
    expect(delivered, 'the restored instance did not send the scheduled mail');
    console.log('the scheduled mail was delivered by the restored instance');
  }

  // 5. The key for scripts works: no cookies, the key only. It holds the password encrypted with the keys of Data Protection, so this also
  // proves the keys are the same ones.
  const folders = await fetch(new URL('/api/v1/folders', url), { headers: { Authorization: `Bearer ${state.key}` } });
  expect(folders.status === 200, `the key for scripts did not work after the restore (${folders.status})`);
  const tokens = await third.request('GET', '/api/v1/tokens');
  expect(tokens.json.items?.some((t) => t.name === 'Копия') ?? JSON.stringify(tokens.json).includes('Копия'), 'the key is not in the list of keys');

  console.log('verified: second factor, recovery codes (spent one stays spent), label and colour, scheduled mail, key for scripts');
}
