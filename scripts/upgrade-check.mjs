// The data side of the upgrade test (VIN-290, scripts/upgrade-test.sh): it signs in to a running Vinette as the test mailbox and
//   seed   <url>               puts something of every kind a user has into the old version: settings, a label, a scheduled message; the last line it prints is
//                              "STATE {json}", what verify needs to know
//                              Where the old version has a second step of sign-in, the second mailbox (bob) turns it on;
//   verify <url> <state.json>  asks the new version for the same things and fails when one is missing or changed, then queues one more message for later and
//                              prints "STATE {json}" again;
//   rollback <url> <state.json>  asks the version that was rolled back to (VIN-323): settings, label and the message queued by the new version are there; the
//                              mailbox with a second step is never let in without it. Whether its code is still accepted is printed, not demanded: an older
//                              version does not read every newer document (docs/upgrade.md). The last line is "RESULT {json}".
// The script runs in a pod of the cluster (scripts/upgrade-test.sh), so the address is the one of the service and nothing is forwarded to the computer.
// Plain Node (fetch), no dependencies. Nothing here is a secret: the mailbox belongs to the GreenMail of the test (deploy/helm/ci/greenmail.yaml).
import { createHmac } from 'node:crypto';
import { readFileSync, realpathSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const login = { address: 'alice@vinette.test', password: 'alice-pass' };
const label = { name: 'upgrade-check', color: 'work' };
const settings = { density: 'compact', language: 'en' };
// The test GreenMail signs in by the full address (greenmail.users.login=email), as Dovecot does: the queue sends from the address of the session.
const sender = login.address;
// A mailbox of its own for the second step: the other checks must not depend on it (after a rollback it may be refused).
const second = { address: 'bob@vinette.test', password: 'bob-pass' };
const laterSubject = 'Queued by the new version';

/** The code of an authenticator app (RFC 6238: SHA-1, 6 digits, 30 seconds). */
export function totp(secret, at = Date.now()) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const ch of secret.replace(/=+$/, '').toUpperCase()) bits += alphabet.indexOf(ch).toString(2).padStart(5, '0');
  const key = Buffer.from(Array.from({ length: Math.floor(bits.length / 8) }, (_, i) => parseInt(bits.slice(i * 8, i * 8 + 8), 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 30000)));
  const mac = createHmac('sha1', key).update(counter).digest();
  const offset = mac[mac.length - 1] & 0x0f;
  return String((mac.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, '0');
}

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

  async signIn(account = login) {
    this.csrf = (await this.expect('GET', '/api/v1/csrf'))?.token ?? '';
    const answer = await this.expect('POST', '/api/v1/auth/login', { ...account, rememberMe: false });
    // The session changes the CSRF token (it is bound to the user): ask again.
    this.csrf = (await this.expect('GET', '/api/v1/csrf'))?.token ?? this.csrf;
    return answer;
  }
}

const message = (subject, sendAt, text, address = sender) => ({
  sendAt,
  fromName: null,
  fromAddress: address,
  to: [{ name: '', address }],
  cc: [],
  bcc: [],
  subject,
  text,
  html: null,
  attachmentIds: [],
  inReplyTo: null,
  references: [],
  draftId: null,
});

/** Turns the second step on for the second mailbox. null: the version has none. */
async function enableSecondStep(base) {
  const session = new Session(base);
  await session.signIn(second);
  const begin = await session.request('POST', '/api/v1/auth/2fa/authenticator/begin', { currentPassword: second.password });
  if (begin.status === 404) return null;
  if (begin.status !== 200) throw new Error(`begin of the authenticator answered ${begin.status}: ${begin.text.slice(0, 300)}`);
  const enabled = await session.expect('POST', '/api/v1/auth/2fa/authenticator', { ticket: begin.json.ticket, code: totp(begin.json.secret) });
  return { secret: begin.json.secret, recoveryCodes: enabled.recoveryCodes };
}

/** Signs in to the second mailbox: whether the second step was asked for, and what the code (a recovery code or one of the authenticator) got. */
async function secondStep(base, code) {
  const session = new Session(base);
  session.csrf = (await session.expect('GET', '/api/v1/csrf'))?.token ?? '';
  const answer = await session.request('POST', '/api/v1/auth/login', { ...second, rememberMe: false });
  if (answer.status !== 200) return { open: false, login: answer.status };
  if (answer.json?.secondFactorRequired !== true) return { open: true, login: 200 };
  session.csrf = (await session.expect('GET', '/api/v1/csrf'))?.token ?? session.csrf;
  const verified = await session.request('POST', '/api/v1/auth/2fa/verify', { code });
  return { open: false, login: 200, code: verified.status };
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
  const scheduled = await session.expect('POST', '/api/v1/scheduled', message(subject, sendAt, 'This message was queued by the old version.'));
  const secondFactor = await enableSecondStep(base);
  console.log(secondFactor ? 'the second step of sign-in is on for bob' : 'the old version has no second step of sign-in');
  const state = { subject, sendAt, scheduledId: scheduled?.id ?? null, secondFactor };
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

  if (state.secondFactor) {
    const result = await secondStep(base, state.secondFactor.recoveryCodes[0]);
    if (result.open) problems.push('the second step was lost: bob signs in with the password only');
    else if (result.code !== 200) problems.push(`a recovery code made by the old version was not accepted (login ${result.login}, code ${result.code})`);
    else console.log('the second step survived: it is asked for and a recovery code of the old version is accepted');
  }

  report(problems);
  console.log('settings, label, the scheduled message and the second step (where there was one) survived the upgrade');
  await session.expect('POST', '/api/v1/scheduled', message(laterSubject, new Date(Date.now() + 3 * 3600 * 1000).toISOString(), 'For the rollback.'));
  console.log(`STATE ${JSON.stringify(state)}`);
}

function report(problems) {
  if (problems.length === 0) return;
  for (const problem of problems) console.error(`FAILED: ${problem}`);
  process.exit(1);
}

async function rollback(base, stateFile) {
  const state = JSON.parse(readFileSync(stateFile, 'utf8'));
  const problems = [];
  const session = new Session(base);
  console.log(`the version rolled back to answers: ${JSON.stringify(await session.expect('GET', '/api/v1/health'))}`);
  await session.signIn();
  const current = await session.expect('GET', '/api/v1/settings');
  if (current?.density !== settings.density || current?.language !== settings.language) problems.push('the settings are not there after the rollback');
  const labels = await session.expect('GET', '/api/v1/labels');
  if (!(labels?.labels ?? []).some((l) => l.name === label.name)) problems.push('the label is gone after the rollback');
  const queued = await session.expect('GET', '/api/v1/scheduled');
  if (!(queued?.items ?? []).some((m) => m.subject === laterSubject)) problems.push('the message queued by the new version is not in the queue');

  let secondFactor = 'none';
  if (state.secondFactor) {
    const result = await secondStep(base, state.secondFactor.recoveryCodes[1]);
    if (result.open) problems.push('after the rollback bob signs in with the password only: the second step is off');
    const answer = (r) => (r.code === 200 ? 'accepted' : `refused (${r.code ?? r.login})`);
    // A code of the authenticator is taken once per 30 seconds; the seed used one minutes ago.
    const byApp = await secondStep(base, totp(state.secondFactor.secret));
    if (byApp.open) problems.push('after the rollback bob signs in with the password only: the second step is off');
    secondFactor = `asked for; recovery code ${answer(result)}, authenticator ${answer(byApp)}`;
    console.log(`the second step after the rollback: ${secondFactor}`);
  }
  report(problems);
  console.log('settings, label and the queue are there after the rollback');
  console.log(`RESULT ${JSON.stringify({ secondFactor })}`);
}

const [command, base, stateFile] = process.argv.slice(2);
// A mounted ConfigMap is a symbolic link: compare real paths.
if (process.argv[1] && realpathSync(resolve(process.argv[1])) === realpathSync(fileURLToPath(import.meta.url))) {
  const commands = { seed, verify, rollback };
  if (!base || !Object.hasOwn(commands, command) || (command !== 'seed' && !stateFile)) {
    console.error('usage: node scripts/upgrade-check.mjs seed <url> | verify <url> <state.json> | rollback <url> <state.json>');
    process.exit(2);
  }
  commands[command](base, stateFile).catch((error) => {
    console.error(`FAILED: ${error.message}${error.cause ? ` (${error.cause.code ?? error.cause.message})` : ''}`);
    process.exit(1);
  });
}
