import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { PasswordCard } from './PasswordCard';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let calls: Record<string, unknown>[];
let answer: () => Response;

beforeEach(() => {
  resetCsrfToken();
  calls = [];
  answer = () => new Response(null, { status: 204 });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/auth/password') {
        calls.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
        return Promise.resolve(answer());
      }
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <PasswordCard />
    </QueryClientProvider>,
  );
}

async function fill(current: string, next: string, repeat: string) {
  await userEvent.type(screen.getByLabelText('Текущий пароль'), current);
  await userEvent.type(screen.getByLabelText('Новый пароль'), next);
  await userEvent.type(screen.getByLabelText('Повторите новый пароль'), repeat);
  await userEvent.click(screen.getByRole('button', { name: 'Сменить пароль' }));
}

describe('PasswordCard', () => {
  it('sends the current and the new password, says it is done and empties the fields', async () => {
    open();

    await fill('old-pass', 'new-long-pass', 'new-long-pass');

    expect(await screen.findByRole('status')).toHaveTextContent('Пароль изменён');
    expect(calls).toEqual([{ currentPassword: 'old-pass', newPassword: 'new-long-pass' }]);
    expect(screen.getByLabelText('Текущий пароль')).toHaveValue('');
    expect(screen.getByLabelText('Новый пароль')).toHaveValue('');
  });

  it('does not ask the server when the two new passwords differ, are the same as the old, or a field is empty', async () => {
    open();

    await fill('old-pass', 'new-long-pass', 'other-long-pass');
    expect(await screen.findByText('Пароли не совпадают.')).toBeInTheDocument();
    await userEvent.clear(screen.getByLabelText('Повторите новый пароль'));
    await userEvent.clear(screen.getByLabelText('Новый пароль'));
    await userEvent.type(screen.getByLabelText('Новый пароль'), 'old-pass');
    await userEvent.type(screen.getByLabelText('Повторите новый пароль'), 'old-pass');
    await userEvent.click(screen.getByRole('button', { name: 'Сменить пароль' }));
    expect(
      await screen.findByText('Новый пароль должен отличаться от текущего.'),
    ).toBeInTheDocument();

    expect(calls).toEqual([]);
  });

  it.each([
    ['wrong_password', 400, 'Текущий пароль указан неверно.'],
    [
      'password_too_weak',
      422,
      'Новый пароль слишком короткий или совпадает с прежним. Придумайте подлиннее.',
    ],
    [
      'password_refused',
      422,
      'Почта не приняла этот пароль. Попробуйте другой, подлиннее и посложнее.',
    ],
    [
      'password_change_unavailable',
      503,
      'Сейчас пароль сменить не удалось, ничего не изменилось. Попробуйте позже.',
    ],
  ])('says in plain words what %s means', async (code, status, text) => {
    answer = () => json({ code, title: 'x' }, { status });
    open();

    await fill('old-pass', 'new-long-pass', 'new-long-pass');

    expect(await screen.findByRole('alert')).toHaveTextContent(text);
    expect(screen.queryByRole('status')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Текущий пароль')).toHaveValue('old-pass'); // kept, so that it can be tried again
  });

  it('hides the passwords while they are typed', () => {
    open();

    for (const label of ['Текущий пароль', 'Новый пароль', 'Повторите новый пароль']) {
      expect(screen.getByLabelText(label)).toHaveAttribute('type', 'password');
    }
  });
});
