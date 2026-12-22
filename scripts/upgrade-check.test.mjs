import assert from 'node:assert/strict';
import { test } from 'node:test';
import { cookieHeader, readSetCookies, totp } from './upgrade-check.mjs';

test('the cookies of an answer are kept by name and sent back as one header', () => {
  const jar = new Map();
  readSetCookies(jar, ['.Vinette.Session=abc=; path=/; secure; httponly; samesite=strict', 'XSRF=1; path=/']);
  readSetCookies(jar, ['XSRF=2; path=/']);
  assert.equal(cookieHeader(jar), '.Vinette.Session=abc=; XSRF=2');
});

test('a line without a name is ignored', () => {
  const jar = new Map();
  readSetCookies(jar, ['=x; path=/', 'novalue']);
  assert.equal(jar.size, 0);
});

test('the code of the authenticator is that of RFC 6238', () => {
  // Appendix B of the RFC: the key "12345678901234567890" at 59 seconds, the last six of its eight digits.
  assert.equal(totp('GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ', 59_000), '287082');
});
