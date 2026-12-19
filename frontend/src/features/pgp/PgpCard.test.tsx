import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { vi } from 'vitest';
import { SessionContext, type SessionValue } from '@/features/auth/session-context';

vi.mock('./crypto', async (original) => {
  const real = await original<typeof import('./crypto')>();
  return {
    ...real,
    generateKeyPair: vi.fn(() => Promise.resolve({ publicKey: 'PUB-1', privateKey: 'PRIV-1' })),
    publicKeyInfo: vi.fn((armored: string) =>
      armored.startsWith('BAD')
        ? Promise.reject(new real.PgpError('badKey'))
        : Promise.resolve({
            fingerprint: armored === 'PUB-1' ? 'AAAA1111' : 'BBBB2222',
            addresses: armored === 'PUB-1' ? ['bob@vinette.test'] : ['carol@vinette.test'],
            name: armored === 'PUB-1' ? 'Bob' : 'Carol',
          }),
    ),
    protectPrivate: vi.fn((a: string) => Promise.resolve(a)),
    unlock: vi.fn(() => Promise.resolve({})),
    publicFromPrivate: vi.fn(() => Promise.resolve('PUB-1')),
  };
});

import { PgpCard } from './PgpCard';
import { lockAll } from './keyring';
import { memoryStore, setPgpStore } from './store';

const session = { address: 'bob@vinette.test', status: 'signedIn' } as SessionValue;

function show() {
  return render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <SessionContext.Provider value={session}>
        <MemoryRouter>
          <PgpCard />
        </MemoryRouter>
      </SessionContext.Provider>
    </QueryClientProvider>,
  );
}

beforeEach(() => {
  setPgpStore(memoryStore());
  lockAll();
});
afterEach(() => setPgpStore(undefined));

describe('PgpCard', () => {
  it('offers to make a key when there is none, and makes one that is kept in this browser', async () => {
    show();
    expect(await screen.findByText('У вас пока нет ключа для этого ящика.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Создать ключ' }));
    const dialog = screen.getByRole('dialog', { name: 'Новый ключ' });
    await userEvent.type(within(dialog).getByLabelText('Имя в ключе'), 'Bob');
    await userEvent.type(within(dialog).getByLabelText('Пароль к ключу'), 'short');
    await userEvent.type(within(dialog).getByLabelText('Пароль ещё раз'), 'short');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Создать ключ' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Пароль слишком короткий');

    await userEvent.clear(within(dialog).getByLabelText('Пароль к ключу'));
    await userEvent.type(within(dialog).getByLabelText('Пароль к ключу'), 'long enough phrase');
    await userEvent.clear(within(dialog).getByLabelText('Пароль ещё раз'));
    await userEvent.type(within(dialog).getByLabelText('Пароль ещё раз'), 'another phrase');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Создать ключ' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Пароли не совпадают');

    await userEvent.clear(within(dialog).getByLabelText('Пароль ещё раз'));
    await userEvent.type(within(dialog).getByLabelText('Пароль ещё раз'), 'long enough phrase');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Создать ключ' }));

    expect(await screen.findByText(/Отпечаток: AAAA 1111/)).toBeInTheDocument();
    const saved = await memoryStoreOf().getOwn('bob@vinette.test');
    expect(saved?.privateKey).toBe('PRIV-1');
  });

  it('adds and removes the public key of a correspondent, and refuses nonsense', async () => {
    show();
    await screen.findByText('Ключей собеседников пока нет.');
    await userEvent.click(screen.getByRole('button', { name: 'Добавить открытый ключ' }));
    const dialog = screen.getByRole('dialog', { name: 'Добавить открытый ключ' });
    await userEvent.type(within(dialog).getByLabelText('Открытый ключ'), 'BAD key');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'Не получилось прочитать ключ',
    );

    await userEvent.clear(within(dialog).getByLabelText('Открытый ключ'));
    await userEvent.type(within(dialog).getByLabelText('Открытый ключ'), 'PUB-2');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
    expect(await screen.findByText('carol@vinette.test')).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Удалить ключ: Carol' }));
    await waitFor(() => expect(screen.queryByText('carol@vinette.test')).not.toBeInTheDocument());
  });

  it('asks before deleting the own key', async () => {
    await memoryStoreOf().setOwn({
      address: 'bob@vinette.test',
      privateKey: 'P',
      publicKey: 'PUB-1',
      fingerprint: 'AAAA1111',
    });
    show();
    await userEvent.click(await screen.findByRole('button', { name: 'Удалить ключ' }));
    const dialog = screen.getByRole('dialog', { name: 'Удалить ключ?' });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Удалить ключ' }));
    expect(await screen.findByText('У вас пока нет ключа для этого ящика.')).toBeInTheDocument();
    expect(await memoryStoreOf().getOwn('bob@vinette.test')).toBeUndefined();
  });
});

// The store set for the test (the card uses the same one).
import { pgpStore } from './store';
const memoryStoreOf = () => pgpStore();
