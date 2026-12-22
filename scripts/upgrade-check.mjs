// The data side of the upgrade test (VIN-290, scripts/upgrade-test.sh): it signs in to a running Vinette as the test mailbox and
//   seed   <url>               puts something of every kind a user has into the old version: settings, a label, a scheduled message; the last line it prints is
//                              "STATE {json}", what verify needs to know
//   verify <url> <state.json>  asks the new version for the same things and fails when one is missing or changed.
// The script runs in a pod of the cluster (scripts/upgrade-test.sh), so the address is the one of the service and nothing is forwarded to the computer.
// Plain Node (fetch), no dependencies. Nothing here is a secret: the mailbox belongs to the GreenMail of the test (deploy/helm/ci/greenmail.yaml).
import { readFileSync, realpathSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const login = { address: 'alice@vinette.test', password: 'alice-pass' };
const label = { name: 'upgrade-check', color: 'work' };
const settings = { density: 'compact', language: 'en' };
// The test GreenMail signs in by the full address (greenmail.users.login=email), as Dovecot does: the queue sends from the address of the session.
const sender = login.address;

export function cookieHeader(jar) {
  return [...jar].map(([name, value]) => `${name}=${value}`).join('; ');
}

export function readSetCookies(jar, setCookies) {
  for (const line of setCookies) {
    const [pair] = line.split(';');
    const index = pair.indexOf('=');
    if (index > 0) jar.set(pair.slice(0, index).trim(), pair.slice(index + 1).trim());
  }
}

class Session {
  constructor(base) {
    this.base = base.replace(/\/$/, '');
    this.jar = new Map();
    this.csrf = '';
  }

  async request(method, path, body) {
    const headers = { Origin: this.base, Accept: 'application/json' };
    if (this.jar.size > 0) headers.Cookie = cookieHeader(this.jar);
    if (this.csrf) headers['X-CSRF-Token'] = this.csrf;
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    const response = await fetch(this.base + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), redirect: 'manual' });
    readSetCookies(this.jar, response.headers.getSetCookie());
    const text = await response.text();
    let json = null;
    try {
      json = text ? JSON.parse(text) : null;
    } catch {
      // not JSON: leave it to the caller to look at the status
    }
    return { status: response.status, json, text };
  }

  async expect(method, path, body, ok = [200, 201, 202, 204]) {
    const answer = await this.request(method, path, body);
    if (!ok.includes(answer.status)) throw new Error(`${method} ${path} answered ${answer.status}: ${answer.text.slice(0, 300)}`);
    return answer.json;
  }

  async signIn() {
    this.csrf = (await this.expect('GET', '/api/v1/csrf'))?.token ?? '';
    await this.expect('POST', '/api/v1/auth/login', { ...login, rememberMe: false });
    // The session changes the CSRF token (it is bound to the user): ask again.
    this.csrf = (await this.expect('GET', '/api/v1/csrf'))?.token ?? this.csrf;
  }
}

async function seed(base) {
  const session = new Session(base);
  console.log(`the old version answers: ${JSON.stringify(await session.expect('GET', '/api/v1/health'))}`);
  await session.signIn();
  await session.expect('PATCH', '/api/v1/settings', { ...settings, labelColors: {} });
  await session.expect('POST', '/api/v1/labels', label);

  // A message that leaves in a few minutes (SCHEDULE_DELAY_SECONDS, default 300): the new version must still hold it, and must be able to send it,
  // which needs the encrypted password in the queue and the keys that decrypt it.
  const delay = Number(process.env.SCHEDULE_DELAY_SECONDS ?? 300);
  const sendAt = new Date(Date.now() + delay * 1000).toISOString();
  const subject = `Scheduled before the upgrade ${Date.now()}`;
  const scheduled = await session.expect('POST', '/api/v1/scheduled', {
    sendAt,
    fromName: null,
    fromAddress: sender,
    to: [{ name: '', address: sender }],
    cc: [],
    bcc: [],
    subject,
    text: 'This message was queued by the old version.',
    html: null,
    attachmentIds: [],
    inReplyTo: null,
    references: [],
    draftId: null,
  });
  const state = { subject, sendAt, scheduledId: scheduled?.id ?? null };
  console.log(`seeded: settings (${settings.density}, ${settings.language}), label ${label.name}, scheduled message "${subject}" for ${sendAt}`);
  console.log(`STATE ${JSON.stringify(state)}`);
}

async function verify(base, stateFile) {
  const state = JSON.parse(readFileSync(stateFile, 'utf8'));
  const problems = [];
  const session = new Session(base);
  console.log(`the new version answers: ${JSON.stringify(await session.expect('GET', '/api/v1/health'))}`);
  await session.signIn();
  console.log('sign-in works after the upgrade');

  const current = await session.expect('GET', '/api/v1/settings');
  if (current?.density !== settings.density) problems.push(`density is "${current?.density}", expected "${settings.density}"`);
  if (current?.language !== settings.language) problems.push(`language is "${current?.language}", expected "${settings.language}"`);

  const labels = await session.expect('GET', '/api/v1/labels');
  const found = (labels?.labels ?? []).find((l) => l.name === label.name);
  if (!found) problems.push(`the label "${label.name}" is gone`);

  const queued = await session.expect('GET', '/api/v1/scheduled');
  const entry = (queued?.items ?? []).find((m) => m.subject === state.subject);
  const sendAt = new Date(state.sendAt).getTime();
  if (!entry && Date.now() < sendAt) problems.push('the scheduled message is not in the queue of the new version');
  if (entry) console.log(`the scheduled message is in the queue (${entry.state})`);

  // The new version must be able to send what the old one queued: wait for it to arrive in the inbox.
  const deadline = Math.max(sendAt, Date.now()) + Number(process.env.DELIVERY_WAIT_SECONDS ?? 240) * 1000;
  let delivered = false;
  while (Date.now() < deadline && !delivered) {
    const list = await session.expect('GET', '/api/v1/folders/INBOX/messages?limit=50&preview=false');
    delivered = (list?.items ?? []).some((m) => m.subject === state.subject);
    if (!delivered) await new Promise((resolve) => setTimeout(resolve, 5000));
  }
  if (delivered) console.log('the message queued by the old version was sent by the new one');
  else problems.push('the scheduled message did not arrive in the inbox: the queue or the keys that open the saved password did not survive the upgrade');

  if (problems.length > 0) {
    for (const problem of problems) console.error(`FAILED: ${problem}`);
    process.exit(1);
  }
  console.log('settings, label and the scheduled message survived the upgrade');
}

const [command, base, stateFile] = process.argv.slice(2);
// A mounted ConfigMap is a symbolic link: compare real paths.
if (process.argv[1] && realpathSync(resolve(process.argv[1])) === realpathSync(fileURLToPath(import.meta.url))) {
  if (!base || !['seed', 'verify'].includes(command) || (command === 'verify' && !stateFile)) {
    console.error('usage: node scripts/upgrade-check.mjs seed <url> | verify <url> <state.json>');
    process.exit(2);
  }
  (command === 'seed' ? seed : verify)(base, stateFile).catch((error) => {
    console.error(`FAILED: ${error.message}${error.cause ? ` (${error.cause.code ?? error.cause.message})` : ''}`);
    process.exit(1);
  });
}
