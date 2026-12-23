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
    isPrivateKeyProtected: vi.fn(() => Promise.resolve(false)),
    unlock: vi.fn(() => Promise.resolve({})),
    publicFromPrivate: vi.fn(() => Promise.resolve('PUB-1')),
  };
});

import { PgpCard } from './PgpCard';
import { isPrivateKeyProtected } from './crypto';
import { lockAll } from './keyring';
import { memoryStore, setPgpStore } from './store';
import { unwrapSecret, wrapSecret } from '@/shared/lib/key-wrap';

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
    expect(saved?.privateKey).toBeUndefined();
    const opened = await unwrapSecret(
      saved!.wrapped!,
      'long enough phrase',
      'vinette:pgp:bob@vinette.test',
    );
    expect(new TextDecoder().decode(opened)).toBe('PRIV-1');
  });

  it('asks for 12 characters and says in words how the typed password stands', async () => {
    show();
    await userEvent.click(await screen.findByRole('button', { name: 'Создать ключ' }));
    const dialog = screen.getByRole('dialog', { name: 'Новый ключ' });
    const field = within(dialog).getByLabelText('Пароль к ключу');
    expect(field).toHaveAccessibleDescription(/Не короче 12 знаков/);

    await userEvent.type(field, 'eleven-char');
    expect(field).toHaveAccessibleDescription('Пока короче 12 знаков.');

    await userEvent.clear(field);
    await userEvent.type(field, 'aaaaaaaaaaaaaaa');
    expect(field).toHaveAccessibleDescription(/слабый/);

    await userEvent.clear(field);
    await userEvent.type(field, 'синий трактор пел громко');
    expect(field).toHaveAccessibleDescription('Пароль надёжный.');
  });

  it('refuses an 11-character password for a new key and accepts 12', async () => {
    show();
    await userEvent.click(await screen.findByRole('button', { name: 'Создать ключ' }));
    const dialog = screen.getByRole('dialog', { name: 'Новый ключ' });
    await userEvent.type(within(dialog).getByLabelText('Имя в ключе'), 'Bob');
    for (const label of ['Пароль к ключу', 'Пароль ещё раз']) {
      await userEvent.type(within(dialog).getByLabelText(label), 'abcdefghij1');
    }
    await userEvent.click(within(dialog).getByRole('button', { name: 'Создать ключ' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('хотя бы 12 знаков');

    for (const label of ['Пароль к ключу', 'Пароль ещё раз']) {
      await userEvent.type(within(dialog).getByLabelText(label), '2');
    }
    await userEvent.click(within(dialog).getByRole('button', { name: 'Создать ключ' }));
    expect(await screen.findByText(/Отпечаток: AAAA 1111/)).toBeInTheDocument();
  });

  it('lets an old key with a short password be imported, but locks a bare key only with a proper one', async () => {
    show();
    await userEvent.click(await screen.findByRole('button', { name: 'Добавить свой ключ' }));
    const dialog = screen.getByRole('dialog', { name: 'Добавить свой ключ' });
    await userEvent.type(within(dialog).getByLabelText('Закрытый ключ'), 'PRIV-OLD');

    // A bare key (no password yet) is locked with what is typed: 8 characters are not enough.
    await userEvent.type(within(dialog).getByLabelText('Пароль к ключу'), 'oldpass8');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('хотя бы 12 знаков');

    // A key that already has its password keeps it, however short.
    vi.mocked(isPrivateKeyProtected).mockResolvedValueOnce(true);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Сохранить' }));
    expect(await screen.findByText(/Отпечаток: AAAA 1111/)).toBeInTheDocument();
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

  it('asks for the password before giving out a sealed private key', async () => {
    const saved: Blob[] = [];
    URL.createObjectURL = vi.fn((blob: Blob) => (saved.push(blob), 'blob:x'));
    URL.revokeObjectURL = vi.fn();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    await memoryStoreOf().setOwn({
      address: 'bob@vinette.test',
      wrapped: await wrapSecret(
        new TextEncoder().encode('PRIV-9'),
        'right password',
        'vinette:pgp:bob@vinette.test',
      ),
      publicKey: 'PUB-1',
      fingerprint: 'AAAA1111',
    });
    show();
    await userEvent.click(await screen.findByRole('button', { name: 'Скачать копию ключа' }));
    const dialog = screen.getByRole('dialog', { name: 'Скачать копию ключа' });
    const field = within(dialog).getByLabelText('Пароль к ключу');

    await userEvent.type(field, 'wrong');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Скачать копию ключа' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Пароль не подошёл');
    expect(saved).toHaveLength(0);

    await userEvent.clear(field);
    await userEvent.type(field, 'right password');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Скачать копию ключа' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(await saved[0]!.text()).toBe('PRIV-9');
    vi.restoreAllMocks();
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
