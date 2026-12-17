import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { SecondFactorForm } from './SecondFactorForm';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let answer: (body: Record<string, unknown>) => Response;
let posted: { path: string; body: Record<string, unknown> }[];

beforeEach(() => {
  resetCsrfToken();
  posted = [];
  answer = () => json({ address: 'alice@vinette.test', secondFactorRequired: false });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : {};
      posted.push({ path: input, body });
      return Promise.resolve(answer(body));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open(methods = ['authenticator', 'recovery']) {
  const onDone = vi.fn();
  const onBack = vi.fn();
  render(<SecondFactorForm methods={methods} onDone={onDone} onBack={onBack} />);
  return { onDone, onBack };
}

describe('SecondFactorForm', () => {
  it('sends the code and hands the signed-in mailbox on', async () => {
    const { onDone } = open();

    await userEvent.type(screen.getByLabelText('Код из приложения'), '123 456');
    await userEvent.click(screen.getByRole('button', { name: 'Подтвердить' }));

    await waitFor(() =>
      expect(onDone).toHaveBeenCalledWith(
        expect.objectContaining({ address: 'alice@vinette.test' }),
      ),
    );
    expect(posted).toContainEqual({ path: '/api/v1/auth/2fa/verify', body: { code: '123 456' } });
  });

  it('does not ask without a code', async () => {
    open();

    await userEvent.click(screen.getByRole('button', { name: 'Подтвердить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Введите код.');
    expect(posted).toEqual([]);
  });

  it('says a wrong code did not fit and stays on the step', async () => {
    answer = () =>
      json({ code: 'second_factor_invalid', title: 'x', status: 401 }, { status: 401 });
    const { onDone, onBack } = open();

    await userEvent.type(screen.getByLabelText('Код из приложения'), '000000');
    await userEvent.click(screen.getByRole('button', { name: 'Подтвердить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Код не подошёл');
    expect(onDone).not.toHaveBeenCalled();
    expect(onBack).not.toHaveBeenCalled();
  });

  it('goes back to the password, saying why, when the waiting sign-in has run out', async () => {
    answer = () => json({ code: 'unauthorized', title: 'x', status: 401 }, { status: 401 });
    const { onBack } = open();

    await userEvent.type(screen.getByLabelText('Код из приложения'), '123456');
    await userEvent.click(screen.getByRole('button', { name: 'Подтвердить' }));

    await waitFor(() =>
      expect(onBack).toHaveBeenCalledWith(expect.stringContaining('Войдите снова')),
    );
  });

  it('takes a recovery code in place of the code of the app', async () => {
    const { onDone } = open();

    await userEvent.click(screen.getByRole('button', { name: 'Использовать код восстановления' }));
    await userEvent.type(screen.getByLabelText('Код восстановления'), 'K7QF2-9XMPD');
    await userEvent.click(screen.getByRole('button', { name: 'Подтвердить' }));

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(posted).toContainEqual({
      path: '/api/v1/auth/2fa/verify',
      body: { code: 'K7QF2-9XMPD' },
    });
  });

  it('shows only the recovery code when no app is set up, and offers the passkey only where the browser can use it', async () => {
    open(['passkey', 'recovery']);

    expect(screen.getByLabelText('Код восстановления')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Использовать код восстановления' })).toBeNull();
    // jsdom has no PublicKeyCredential: the passkey button is not offered.
    expect(screen.queryByRole('button', { name: 'Войти с ключом доступа' })).toBeNull();
  });

  it('goes back on "Back"', async () => {
    const { onBack } = open();

    await userEvent.click(screen.getByRole('button', { name: 'Назад' }));

    expect(onBack).toHaveBeenCalledWith();
  });
});
