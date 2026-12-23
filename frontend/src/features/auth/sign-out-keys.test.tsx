import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { memoryStore, setPgpStore, type PgpStore } from '@/features/pgp/store';
import { memoryStore as smimeMemory, setSmimeStore, type SmimeStore } from '@/features/smime/store';
import '@/shared/i18n';
import * as accountsApi from '@/features/accounts/api';
import * as api from './api';
import { SessionProvider } from './SessionProvider';
import { useSession } from './session-context';

const ADDRESS = 'bob@vinette.test';
const unauthorized = vi.hoisted(() => ({ handler: (() => undefined) as (code: string) => void }));

vi.mock('@/shared/api/client', async (original) => ({
  ...(await original<typeof import('@/shared/api/client')>()),
  onUnauthorized: (handler: (code: string) => void) => {
    unauthorized.handler = handler;
    return () => undefined;
  },
}));

vi.mock('@/features/accounts/api', async (original) => ({
  ...(await original<typeof import('@/features/accounts/api')>()),
  fetchAccounts: vi.fn(),
}));

vi.mock('./api', () => ({
  fetchMe: vi.fn(),
  login: vi.fn(),
  logout: vi.fn(),
  logoutEverywhere: vi.fn(),
}));

function Screen() {
  const { status, signOut } = useSession();
  return (
    <>
      <p>{status}</p>
      <button onClick={() => void signOut()}>leave</button>
      <button onClick={() => void signOut(true)}>leave all</button>
    </>
  );
}

let pgp: PgpStore;
let smime: SmimeStore;

async function putKeys() {
  await pgp.setOwn({ address: ADDRESS, privateKey: 'x', publicKey: 'y', fingerprint: 'F' });
  await smime.set({
    address: ADDRESS,
    file: new Uint8Array(1),
    name: 'Bob',
    emails: [],
    notAfter: 0,
  });
  await pgp.putPublic({ owner: ADDRESS, fingerprint: 'P', armored: 'z', addresses: [], name: '' });
}

async function start() {
  const user = userEvent.setup();
  render(
    <QueryClientProvider client={new QueryClient()}>
      <SessionProvider>
        <Screen />
      </SessionProvider>
    </QueryClientProvider>,
  );
  await screen.findByText('signedIn');
  return user;
}

const hasKeys = async () => [await pgp.getOwn(ADDRESS), await smime.get(ADDRESS)].map(Boolean);

beforeEach(() => {
  pgp = memoryStore();
  smime = smimeMemory();
  setPgpStore(pgp);
  setSmimeStore(smime);
  vi.mocked(api.fetchMe).mockResolvedValue({ address: ADDRESS } as api.Me);
  vi.mocked(api.logout).mockResolvedValue(undefined);
  vi.mocked(api.logoutEverywhere).mockResolvedValue(undefined);
});

afterEach(() => {
  setPgpStore(undefined);
  setSmimeStore(undefined);
  vi.clearAllMocks();
});

describe('signing out of a browser with keys (VIN-352)', () => {
  it('signs out at once when there are no keys', async () => {
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));

    await screen.findByText('signedOut');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('asks first, with the box off, and keeps the keys', async () => {
    await putKeys();
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));

    const box = await screen.findByRole('checkbox', { name: 'Удалить ключи из этого браузера' });
    expect(box).not.toBeChecked();
    expect(box).toHaveAccessibleDescription(/прежние зашифрованные письма не прочитать/);
    expect(api.logout).not.toHaveBeenCalled();
    await user.click(screen.getByRole('button', { name: 'Выйти' }));

    await screen.findByText('signedOut');
    expect(await hasKeys()).toEqual([true, true]);
  });

  it('deletes the private keys when the box is ticked, and nothing of other people', async () => {
    await putKeys();
    await pgp.setOwn({
      address: 'alice@vinette.test',
      privateKey: 'a',
      publicKey: 'b',
      fingerprint: 'G',
    });
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));
    await user.click(await screen.findByRole('checkbox'));
    expect(screen.getByRole('checkbox')).toHaveFocus();
    await user.click(screen.getByRole('button', { name: 'Выйти' }));

    await screen.findByText('signedOut');
    expect(await hasKeys()).toEqual([false, false]);
    expect(await pgp.getOwn('alice@vinette.test')).toBeDefined();
    expect(await pgp.listPublic(ADDRESS)).toHaveLength(1);
  });

  it('deletes the keys of every mailbox of the sign-in, and says which', async () => {
    vi.mocked(api.fetchMe).mockResolvedValue({ address: ADDRESS, canUseAccounts: true } as api.Me);
    vi.mocked(accountsApi.fetchAccounts).mockResolvedValue({
      accounts: [{ handle: 'h', address: 'alice@vinette.test' }],
    } as accountsApi.AccountsInfo);
    // Only the connected mailbox holds a key: the question is asked all the same
    await pgp.setOwn({ address: 'alice@vinette.test', publicKey: 'b', fingerprint: 'G' });
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));
    expect(await screen.findByRole('dialog')).toHaveTextContent(
      'всех ящиков этого входа: bob@vinette.test, alice@vinette.test.',
    );
    await putKeys();
    await user.click(screen.getByRole('checkbox'));
    await user.click(screen.getByRole('button', { name: 'Выйти' }));

    await screen.findByText('signedOut');
    expect(await hasKeys()).toEqual([false, false]);
    expect(await pgp.getOwn('alice@vinette.test')).toBeUndefined();
  });

  it('stays signed in when the connected mailboxes cannot be listed for deleting', async () => {
    vi.mocked(api.fetchMe).mockResolvedValue({ address: ADDRESS, canUseAccounts: true } as api.Me);
    vi.mocked(accountsApi.fetchAccounts).mockRejectedValue(new Error('offline'));
    await putKeys();
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));
    await user.click(await screen.findByRole('checkbox'));
    await user.click(screen.getByRole('button', { name: 'Выйти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('вы ещё не вышли');
    expect(api.logout).not.toHaveBeenCalled();
    expect(await hasKeys()).toEqual([true, true]);
  });

  it('asks the same way before signing out on all devices', async () => {
    await putKeys();
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave all' }));

    await screen.findByRole('dialog', { name: 'Выйти на всех устройствах' });
    expect(api.logoutEverywhere).not.toHaveBeenCalled();
    await user.click(screen.getByRole('button', { name: 'Выйти' }));
    await screen.findByText('signedOut');
    expect(api.logoutEverywhere).toHaveBeenCalled();
    expect(await hasKeys()).toEqual([true, true]);
  });

  it('cancelling changes nothing', async () => {
    await putKeys();
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));
    await user.click(await screen.findByRole('checkbox'));
    await user.keyboard('{Escape}');

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(api.logout).not.toHaveBeenCalled();
    expect(await hasKeys()).toEqual([true, true]);
  });

  it('stays signed in and says so when the keys cannot be deleted', async () => {
    await putKeys();
    pgp.removeOwn = () => Promise.reject(new Error('no'));
    const user = await start();

    await user.click(screen.getByRole('button', { name: 'leave' }));
    await user.click(await screen.findByRole('checkbox'));
    await user.click(screen.getByRole('button', { name: 'Выйти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('вы ещё не вышли');
    expect(api.logout).not.toHaveBeenCalled();
    expect(screen.getByText('signedIn')).toBeInTheDocument();
  });

  it('a session that ends by itself keeps the keys and closes the question', async () => {
    await putKeys();
    const user = await start();
    await user.click(screen.getByRole('button', { name: 'leave' }));
    await user.click(await screen.findByRole('checkbox'));

    act(() => unauthorized.handler('session_revoked'));

    await screen.findByText('signedOut');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(await hasKeys()).toEqual([true, true]);
  });
});
