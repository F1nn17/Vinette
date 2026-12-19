import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { vi } from 'vitest';
import { FindKeys } from './FindKeys';
import type { Keyring } from './keyring';
import { WkdError } from './wkd';

const findKey = vi.hoisted(() => vi.fn());
vi.mock('./wkd', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./wkd')>()),
  findKey,
}));

const FINGERPRINT = '0123456789ABCDEF0123456789ABCDEF01234567';

function show() {
  const addPublic = vi.fn().mockResolvedValue({});
  render(
    <FindKeys ring={{ addPublic } as unknown as Keyring} addresses={['carol@vinette.test']} />,
  );
  return addPublic;
}

beforeEach(() => findKey.mockReset());

describe('FindKeys', () => {
  it('shows the fingerprint and keeps nothing until the user says so', async () => {
    findKey.mockResolvedValue({ armored: 'ARMORED', fingerprint: FINGERPRINT, name: 'Carol' });
    const addPublic = show();

    await userEvent.click(
      screen.getByRole('button', { name: 'Найти ключ для carol@vinette.test' }),
    );

    expect(await screen.findByText(/Нашли ключ для carol@vinette.test/)).toHaveTextContent(
      '0123 4567 89AB CDEF',
    );
    expect(addPublic).not.toHaveBeenCalled();

    await userEvent.click(screen.getByRole('button', { name: 'Добавить ключ' }));

    expect(addPublic).toHaveBeenCalledWith('ARMORED');
    expect(await screen.findByRole('status')).toHaveTextContent(
      'Ключ для carol@vinette.test добавлен',
    );
  });

  it('forgets the key when the user does not add it', async () => {
    findKey.mockResolvedValue({ armored: 'ARMORED', fingerprint: FINGERPRINT, name: 'Carol' });
    const addPublic = show();

    await userEvent.click(screen.getByRole('button', { name: /Найти ключ/ }));
    await userEvent.click(await screen.findByRole('button', { name: 'Не добавлять' }));

    expect(addPublic).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: 'Добавить ключ' })).not.toBeInTheDocument();
  });

  it.each([
    ['notFound', /Открытого ключа для carol@vinette.test не нашли/],
    ['off', /Поиск ключей здесь отключён/],
    ['tooMany', /Слишком много поисков/],
    ['mismatch', /не принадлежит carol@vinette.test/],
    ['failed', /Не удалось найти ключ/],
  ] as const)('says in plain words what happened: %s', async (kind, text) => {
    findKey.mockRejectedValueOnce(new WkdError(kind));
    show();

    await userEvent.click(screen.getByRole('button', { name: /Найти ключ/ }));

    expect(await screen.findByRole('status')).toHaveTextContent(text);
  });
});
