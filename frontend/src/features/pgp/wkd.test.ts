// @vitest-environment node
import { beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import * as openpgp from 'openpgp';
import { ApiError } from '@/shared/api/client';
import { WkdError, findKey } from './wkd';

const apiGet = vi.hoisted(() => vi.fn());
vi.mock('@/shared/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/api/client')>()),
  apiGet,
}));

let carolBinary: string; // base64 of the binary public key of carol@vinette.test
let carolPrivate: string;

async function binaryOf(address: string, secret = false): Promise<string> {
  const { publicKey, privateKey } = await openpgp.generateKey({
    type: 'ecc',
    curve: 'curve25519Legacy',
    userIDs: [{ name: 'Someone', email: address }],
    format: 'binary',
  });
  return btoa(String.fromCharCode(...(secret ? privateKey : publicKey)));
}

beforeAll(async () => {
  carolBinary = await binaryOf('carol@vinette.test');
  carolPrivate = await binaryOf('carol@vinette.test', true);
}, 60_000);
beforeEach(() => apiGet.mockReset());

describe('findKey', () => {
  it('reads what the directory published and gives the fingerprint to be compared', async () => {
    apiGet.mockResolvedValue({ key: carolBinary, method: 'direct' });

    const found = await findKey('Carol@vinette.test');

    expect(apiGet).toHaveBeenCalledWith('/api/v1/pgp/wkd?address=Carol%40vinette.test', undefined);
    expect(found.armored).toContain('BEGIN PGP PUBLIC KEY BLOCK');
    expect(found.fingerprint).toMatch(/^[0-9A-F]{40}$/);
    expect(found.name).toBe('Someone');
  });

  it('refuses a key that does not name the address it was asked for', async () => {
    apiGet.mockResolvedValue({ key: carolBinary, method: 'direct' });

    await expect(findKey('dave@vinette.test')).rejects.toMatchObject({ kind: 'mismatch' });
  });

  it('refuses a private key and anything that is not a key', async () => {
    apiGet.mockResolvedValue({ key: carolPrivate, method: 'direct' });
    await expect(findKey('carol@vinette.test')).rejects.toBeInstanceOf(WkdError);

    apiGet.mockResolvedValue({ key: btoa('this is not a key at all'), method: 'direct' });
    await expect(findKey('carol@vinette.test')).rejects.toMatchObject({ kind: 'failed' });
  });

  it.each([
    [() => new ApiError(404, 'wkd_not_found', undefined, 'x'), 'notFound'],
    [() => new ApiError(404, 'wkd_disabled', undefined, 'x'), 'off'],
    [() => new ApiError(429, 'wkd_rate_limited', undefined, 'x'), 'tooMany'],
    [() => new ApiError(500, undefined, undefined, 'x'), 'failed'],
    [() => new TypeError('offline'), 'failed'],
  ])('tells the answer %# apart', async (make, kind) => {
    apiGet.mockRejectedValueOnce(make());

    await expect(findKey('carol@vinette.test')).rejects.toMatchObject({ kind });
  });
});
