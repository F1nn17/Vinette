import assert from 'node:assert/strict';
import { test } from 'node:test';
import { cookieHeader, readSetCookies } from './upgrade-check.mjs';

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
