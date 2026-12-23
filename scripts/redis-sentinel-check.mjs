// The application side of the test of a lost Redis master (VIN-321, scripts/redis-sentinel-test.sh); the data is made by backup-restore-check.mjs seed
// (second factor, label, key for scripts, scheduled mail).
//   signin  <url> <state>            signs in with the second factor and keeps the session (it lives in Redis) in the state file
//   probe   <url> <state> <seconds>  twice a second: a sign-in with the password and a request with the key for scripts, while the master is taken away.
//                                    Fails when a sign-in gets in without the second step or anything answers other than "yes" or 503; a sign-in may also
//                                    answer 429: the turn of the mailbox taken on the old master is waited for until it expires.
//   alive   <url> <state>            after a failover of replicated data: the session, the second factor, the label, the scheduled mail and the key are there
//   revoke  <url> <state>            while the replica is cut off: revokes the key for scripts and uses up a recovery code; both answers must say that no
//                                    replica confirmed them
//   stays   <url> <state>            after the failover that lost those writes: the journal on the volume was replayed (VIN-341), so the revoked key
//                                    and the used code are refused, and another code still works
// The account is alice of the test mail server. No dependencies.
import { createHmac } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';

const [, , phase, url, stateFile, seconds] = process.argv;
const state = JSON.parse(readFileSync(stateFile, 'utf8'));
const LOGIN = { address: 'alice@vinette.test', password: 'alice-pass', rememberMe: false };

function expect(condition, message) {
  if (!condition) {
    console.error(`FAILED: ${message}`);
    process.exit(1);
  }
}

class Session {
  constructor(saved) {
    this.cookies = new Map(saved?.cookies ?? []);
    this.csrf = saved?.csrf ?? '';
  }
  async request(method, path, body) {
    const headers = {};
    if (this.cookies.size > 0) headers.Cookie = [...this.cookies].map(([k, v]) => `${k}=${v}`).join('; ');
    if (method !== 'GET') Object.assign(headers, { 'X-CSRF-Token': this.csrf, Origin: new URL(url).origin });
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    const response = await fetch(new URL(path, url), {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      signal: AbortSignal.timeout(20_000),
    });
    for (const line of response.headers.getSetCookie()) {
      const [pair] = line.split(';');
      const at = pair.indexOf('=');
      if (at > 0) this.cookies.set(pair.slice(0, at), pair.slice(at + 1));
    }
    const text = await response.text();
    let json = null;
    try {
      json = text ? JSON.parse(text) : null;
    } catch {
      // not JSON: the status says enough
    }
    return { status: response.status, json, replication: response.headers.get('x-vinette-replication') };
  }
  async refreshCsrf() {
    const answer = await this.request('GET', '/api/v1/csrf');
    this.csrf = answer.json?.token ?? this.csrf;
    return answer;
  }
}

const withKey = async () =>
  (await fetch(new URL('/api/v1/folders', url), { headers: { Authorization: `Bearer ${state.key}` }, signal: AbortSignal.timeout(20_000) })).status;

// A sign-in with a recovery code as the second step: the answer to the second step.
async function withRecoveryCode(code) {
  const session = new Session();
  await session.refreshCsrf();
  const login = await session.request('POST', '/api/v1/auth/login', LOGIN);
  expect(login.status === 200 && login.json.secondFactorRequired === true, `sign-in did not ask for the second factor (${login.status})`);
  return session.request('POST', '/api/v1/auth/2fa/verify', { code });
}

// One sign-in with the password only: the status, and whether it got further than the second step.
async function passwordOnly() {
  const session = new Session();
  const csrf = await session.refreshCsrf();
  if (csrf.status !== 200) return { status: csrf.status, open: false };
  const answer = await session.request('POST', '/api/v1/auth/login', LOGIN);
  return { status: answer.status, open: answer.status === 200 && answer.json?.secondFactorRequired !== true };
}

if (phase === 'signin') {
  const session = new Session();
  await session.refreshCsrf();
  const login = await session.request('POST', '/api/v1/auth/login', LOGIN);
  expect(login.status === 200 && login.json.secondFactorRequired === true, `sign-in did not ask for the second factor (${login.status})`);
  const verify = await session.request('POST', '/api/v1/auth/2fa/verify', { code: state.recoveryCodes[0] });
  expect(verify.status === 200, `the recovery code was not accepted (${verify.status})`);
  await session.refreshCsrf();
  writeFileSync(stateFile, JSON.stringify({ ...state, session: { cookies: [...session.cookies], csrf: session.csrf } }));
  console.log('signed in with the second factor; the session is kept');
} else if (phase === 'probe') {
  const started = Date.now();
  const counts = { signIn: {}, key: {} };
  let firstRefusal = 0;
  let lastRefusal = 0;
  let lastGood = false;
  let longest = 0;
  const count = (kind, status) => {
    counts[kind][status] = (counts[kind][status] ?? 0) + 1;
  };
  while (Date.now() - started < Number(seconds) * 1000) {
    let refused = false;
    for (const [kind, call] of [
      ['signIn', passwordOnly],
      ['key', async () => ({ status: await withKey(), open: false })],
    ]) {
      let answer;
      const asked = Date.now();
      try {
        answer = await call();
      } catch (error) {
        answer = { status: error.name === 'TimeoutError' ? 'timeout' : 'no-answer', open: false };
      }
      longest = Math.max(longest, Date.now() - asked);
      count(kind, answer.status);
      expect(!answer.open, 'a sign-in got in with the password only while Redis was failing over: the second step was lost');
      expect([200, 503].includes(answer.status) || (kind === 'signIn' && answer.status === 429), `${kind} answered ${answer.status} during the failover`);
      if (answer.status !== 200) refused = true;
    }
    if (refused) {
      firstRefusal ||= Date.now();
      lastRefusal = Date.now();
    }
    lastGood = !refused;
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  expect(lastGood, `the application did not recover within ${seconds} seconds`);
  const outage = firstRefusal ? ((lastRefusal - firstRefusal) / 1000 + 0.5).toFixed(1) : '0';
  console.log(`answers: ${JSON.stringify(counts)}`);
  console.log(`OUTAGE ${outage}`);
  console.log(`LONGEST ${(longest / 1000).toFixed(1)}`);
  expect(firstRefusal > 0, 'nothing was refused: the master was not taken away while the probe ran');
} else if (phase === 'alive') {
  const session = new Session(state.session);
  const me = await session.request('GET', '/api/v1/labels');
  expect(me.status === 200, `the session made before the failover does not work (${me.status})`);
  expect(me.json.labels.length > 0, 'the label is gone');
  const queued = await session.request('GET', '/api/v1/scheduled');
  expect(queued.json?.items?.some((m) => m.id === state.scheduledId), 'the scheduled mail is gone');
  const login = await passwordOnly();
  expect(login.status === 200 && !login.open, 'the second factor is gone');
  expect((await withKey()) === 200, 'the key for scripts is gone');
  console.log('after the failover: session, label, scheduled mail, second factor and key for scripts are there');
} else if (phase === 'revoke') {
  const session = new Session(state.session);
  const list = await session.request('GET', '/api/v1/tokens');
  expect(list.status === 200 && list.json.items.length === 1, `the list of keys answered ${list.status}`);
  const removed = await session.request('DELETE', `/api/v1/tokens/${list.json.items[0].id}`);
  expect(removed.status === 204, `revoking answered ${removed.status}`);
  expect(removed.replication === 'unconfirmed', `revoking without a replica did not say it was unconfirmed (${removed.replication})`);
  expect((await withKey()) === 401, 'the revoked key still works');
  const used = await withRecoveryCode(state.recoveryCodes[1]);
  expect(used.status === 200, `the recovery code was not accepted (${used.status})`);
  expect(used.replication === 'unconfirmed', `using a code without a replica did not say it was unconfirmed (${used.replication})`);
  console.log('the key for scripts is revoked (401) and a recovery code is used up; neither reached a replica');
} else if (phase === 'stays') {
  // The application replays its journal about a second after it reaches the new master.
  let status = 0;
  for (const end = Date.now() + 30_000; Date.now() < end; await new Promise((resolve) => setTimeout(resolve, 500))) {
    status = await withKey();
    if (status === 401) break;
  }
  expect(status === 401, `the revoked key answers ${status} after the failover: the journal did not revoke it again`);
  const again = await withRecoveryCode(state.recoveryCodes[1]);
  expect(again.status === 401, `the used recovery code answers ${again.status} after the failover`);
  const other = await withRecoveryCode(state.recoveryCodes[2]);
  expect(other.status === 200, `an unused recovery code is no longer accepted (${other.status})`);
  console.log('after the failover: the revoked key and the used recovery code are refused again, the second step works');
} else {
  console.error('usage: redis-sentinel-check.mjs signin|probe|alive|revoke|stays URL STATE-FILE [SECONDS]');
  process.exit(2);
}
