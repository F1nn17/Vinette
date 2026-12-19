import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { vi } from 'vitest';
import { SmimeError } from './errors';

const ring = {
  loading: false,
  address: 'bob@vinette.test',
  own: undefined as object | undefined,
  isUnlocked: false,
  add: vi.fn(),
  remove: vi.fn(),
};
const lockSmime = vi.fn();
vi.mock('./identity', () => ({ useSmime: () => ring, lockSmime: () => lockSmime() }));

import { SmimeCard } from './SmimeCard';

const file = () => new File([new Uint8Array([1, 2, 3])], 'me.p12');

beforeEach(() => {
  vi.clearAllMocks();
  ring.own = undefined;
  ring.isUnlocked = false;
  ring.add.mockResolvedValue(undefined);
  ring.remove.mockResolvedValue(undefined);
});

describe('SmimeCard', () => {
  it('invites to add an identity when there is none', () => {
    render(<SmimeCard />);
    expect(screen.getByText('У вас пока нет удостоверения для писем.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Добавить удостоверение' })).toBeInTheDocument();
  });

  it('adds the file with its password and closes', async () => {
    render(<SmimeCard />);
    await userEvent.click(screen.getByRole('button', { name: 'Добавить удостоверение' }));
    await userEvent.upload(screen.getByLabelText(/Файл удостоверения/), file());
    await userEvent.type(screen.getByLabelText('Пароль к файлу'), 'secret');
    await userEvent.click(screen.getByRole('button', { name: 'Добавить' }));
    await waitFor(() => expect(ring.add).toHaveBeenCalled());
    expect(ring.add.mock.calls[0]?.[1]).toBe('secret');
    await waitFor(() => expect(screen.queryByLabelText('Пароль к файлу')).not.toBeInTheDocument());
  });

  it.each([
    ['badPassword', 'Пароль не подошёл.'],
    ['legacy', /устаревшим способом/],
    ['notRsa', /ключом RSA/],
  ] as const)('says what is wrong: %s', async (kind, text) => {
    ring.add.mockRejectedValueOnce(new SmimeError(kind));
    render(<SmimeCard />);
    await userEvent.click(screen.getByRole('button', { name: 'Добавить удостоверение' }));
    await userEvent.upload(screen.getByLabelText(/Файл удостоверения/), file());
    await userEvent.type(screen.getByLabelText('Пароль к файлу'), 'x');
    await userEvent.click(screen.getByRole('button', { name: 'Добавить' }));
    expect(await screen.findByRole('alert')).toHaveTextContent(text);
  });

  it('shows the identity, locks it and removes it after a confirmation', async () => {
    ring.own = {
      address: ring.address,
      name: 'Bob',
      emails: ['bob@vinette.test'],
      notAfter: Date.now() + 1e10,
    };
    ring.isUnlocked = true;
    render(<SmimeCard />);
    expect(screen.getByText(/Bob, bob@vinette.test/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Закрыть удостоверение' }));
    expect(lockSmime).toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Удалить удостоверение' }));
    expect(ring.remove).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Удалить' }));
    await waitFor(() => expect(ring.remove).toHaveBeenCalled());
  });

  it('warns about an expired identity', () => {
    ring.own = { address: ring.address, name: 'Bob', emails: [], notAfter: Date.now() - 1000 };
    render(<SmimeCard />);
    expect(screen.getByText('Срок действия удостоверения истёк.')).toBeInTheDocument();
  });
});
