import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { TwoFactorCard } from './TwoFactorCard';

vi.mock('@/shared/lib/webauthn', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/lib/webauthn')>()),
  passkeysSupported: () => true,
  createPasskey: vi.fn(() => Promise.resolve({ id: 'made' })),
}));

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

interface Status {
  authenticatorEnabled: boolean;
  passkeys: { id: string; name: string; createdAt: string; lastUsedAt: string | null }[];
  recoveryCodesLeft: number;
  passkeysAvailable: boolean;
}

let status: Status;
let posted: { path: string; body: Record<string, unknown> }[];
let failWith: { code: string; status: number } | null;
let me: Record<string, unknown>;

beforeEach(() => {
  resetCsrfToken();
  posted = [];
  failWith = null;
  me = { canUseAppTokens: false };
  status = {
    authenticatorEnabled: false,
    passkeys: [],
    recoveryCodesLeft: 0,
    passkeysAvailable: true,
  };
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/auth/2fa' && (init?.method ?? 'GET') === 'GET')
        return Promise.resolve(json(status));
      // The notice about forwarding asks the filters; where they are not set up, it shows nothing.
      // So does the one about keys for scripts (it asks who may have them); here they are not switched on.
      if (input === '/api/v1/me') return Promise.resolve(json(me));
      if (input === '/api/v1/filters')
        return Promise.resolve(json({ code: 'filters_disabled', title: 'x' }, { status: 404 }));
      const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : {};
      posted.push({ path: input, body });
      if (failWith)
        return Promise.resolve(
          json({ code: failWith.code, title: 'x' }, { status: failWith.status }),
        );
      if (input.endsWith('/authenticator/begin')) {
        return Promise.resolve(
          json({ secret: 'ABCDEFGHIJKLMNOP', uri: 'otpauth://totp/x', ticket: 'T1' }),
        );
      }
      if (input.endsWith('/authenticator')) {
        status = { ...status, authenticatorEnabled: true, recoveryCodesLeft: 2 };
        return Promise.resolve(json({ recoveryCodes: ['AAAAA-BBBBB', 'CCCCC-DDDDD'], status }));
      }
      if (input.endsWith('/authenticator/remove')) {
        status = { ...status, authenticatorEnabled: false, recoveryCodesLeft: 0 };
        return Promise.resolve(json(status));
      }
      if (input.endsWith('/recovery-codes'))
        return Promise.resolve(json({ recoveryCodes: ['EEEEE-FFFFF'] }));
      if (input.endsWith('/passkeys/options'))
        return Promise.resolve(json({ options: { challenge: 'c' }, ticket: 'T2' }));
      if (input.endsWith('/passkeys')) {
        status = {
          ...status,
          passkeys: [
            { id: 'k1', name: 'Phone', createdAt: '2026-12-01T10:00:00Z', lastUsedAt: null },
          ],
          recoveryCodesLeft: 1,
        };
        return Promise.resolve(json({ recoveryCodes: ['GGGGG-HHHHH'], status }));
      }
      if (input.endsWith('/remove')) {
        status = { ...status, passkeys: [] };
        return Promise.resolve(json(status));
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
      <TwoFactorCard />
    </QueryClientProvider>,
  );
}

describe('TwoFactorCard', () => {
  it('connects the app: password, then the key and a code, then the recovery codes are shown once', async () => {
    open();

    await userEvent.click(await screen.findByRole('button', { name: 'Подключить приложение' }));
    const first = screen.getByRole('dialog');
    await userEvent.type(within(first).getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(within(first).getByRole('button', { name: 'Продолжить' }));

    expect(await screen.findByTestId('authenticator-key')).toHaveTextContent('ABCD EFGH IJKL MNOP');
    // the same address as a QR code, to point the camera of the app at
    expect(
      screen.getByRole('img', { name: 'QR-код для приложения-аутентификатора' }),
    ).toBeInTheDocument();
    await userEvent.type(screen.getByLabelText('Код из приложения'), '123456');
    await userEvent.click(screen.getByRole('button', { name: 'Включить' }));

    const codes = await screen.findByTestId('recovery-codes');
    expect(codes).toHaveTextContent('AAAAA-BBBBB');
    expect(posted).toEqual([
      { path: '/api/v1/auth/2fa/authenticator/begin', body: { currentPassword: 'pw' } },
      { path: '/api/v1/auth/2fa/authenticator', body: { ticket: 'T1', code: '123456' } },
    ]);
    // The codes can be put away only after the person says they are saved.
    expect(screen.getByRole('button', { name: 'Готово' })).toBeDisabled();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Я сохранил(а) коды' }));
    await userEvent.click(screen.getByRole('button', { name: 'Готово' }));
    expect(await screen.findByText('Подключено.')).toBeInTheDocument();
  });

  it('says a wrong password in words and goes no further', async () => {
    failWith = { code: 'wrong_password', status: 400 };
    open();

    await userEvent.click(await screen.findByRole('button', { name: 'Подключить приложение' }));
    await userEvent.type(screen.getByLabelText('Ваш пароль'), 'nope');
    await userEvent.click(screen.getByRole('button', { name: 'Продолжить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Пароль указан неверно.');
    expect(screen.queryByTestId('authenticator-key')).toBeNull();
  });

  it('turns the app off with the password', async () => {
    status = { ...status, authenticatorEnabled: true, recoveryCodesLeft: 10 };
    open();

    await userEvent.click(await screen.findByRole('button', { name: 'Отключить' }));
    await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Отключить' }),
    );

    expect(
      await screen.findByRole('button', { name: 'Подключить приложение' }),
    ).toBeInTheDocument();
    expect(posted).toEqual([
      { path: '/api/v1/auth/2fa/authenticator/remove', body: { currentPassword: 'pw' } },
    ]);
  });

  it('adds a passkey: asks the browser for it, and shows the recovery codes of the first factor', async () => {
    open();

    await userEvent.click(await screen.findByRole('button', { name: 'Добавить ключ доступа' }));
    await userEvent.type(screen.getByLabelText('Название'), 'Phone');
    await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Добавить ключ доступа' }),
    );

    expect(await screen.findByTestId('recovery-codes')).toHaveTextContent('GGGGG-HHHHH');
    expect(posted).toEqual([
      { path: '/api/v1/auth/2fa/passkeys/options', body: { currentPassword: 'pw' } },
      {
        path: '/api/v1/auth/2fa/passkeys',
        body: { ticket: 'T2', name: 'Phone', response: { id: 'made' } },
      },
    ]);
  });

  it('lists the passkeys and removes one with the password', async () => {
    status = {
      ...status,
      passkeys: [{ id: 'k1', name: 'Phone', createdAt: '2026-12-01T10:00:00Z', lastUsedAt: null }],
      recoveryCodesLeft: 10,
    };
    open();

    await userEvent.click(
      await screen.findByRole('button', { name: 'Удалить ключ доступа «Phone»' }),
    );
    await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Удалить' }),
    );

    await screen.findByRole('button', { name: 'Добавить ключ доступа' });
    expect(posted).toEqual([
      { path: '/api/v1/auth/2fa/passkeys/k1/remove', body: { currentPassword: 'pw' } },
    ]);
    expect(screen.queryByText('Phone')).toBeNull();
  });

  it('shows how many recovery codes are left and makes new ones', async () => {
    status = { ...status, authenticatorEnabled: true, recoveryCodesLeft: 3 };
    open();

    expect(await screen.findByText(/Осталось 3 кода/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Создать новые коды' }));
    await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Создать новые коды' }),
    );

    expect(await screen.findByTestId('recovery-codes')).toHaveTextContent('EEEEE-FFFFF');
  });

  it('offers no recovery codes while there is no second factor', async () => {
    open();

    await screen.findByRole('button', { name: 'Подключить приложение' });
    expect(screen.queryByText('Коды восстановления')).toBeNull();
  });

  it('keeps the last way of taking the step where the administrator asks for one', async () => {
    me = { canUseAppTokens: false, secondFactorRequired: true };
    status = { ...status, authenticatorEnabled: true, recoveryCodesLeft: 3 };
    open();

    expect(await screen.findByText(/Администратор требует второй шаг/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Отключить' })).toBeDisabled();
  });

  it('lets the app go when a passkey stays, even where the step is required', async () => {
    me = { canUseAppTokens: false, secondFactorRequired: true };
    status = {
      ...status,
      authenticatorEnabled: true,
      recoveryCodesLeft: 3,
      passkeys: [{ id: 'k1', name: 'Phone', createdAt: '2026-12-01T10:00:00Z', lastUsedAt: null }],
    };
    open();

    expect(await screen.findByRole('button', { name: 'Отключить' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Удалить ключ доступа «Phone»' })).toBeEnabled();
  });

  describe('after a change of the second step (the other devices)', () => {
    async function turnAppOff() {
      status = { ...status, authenticatorEnabled: true, recoveryCodesLeft: 10 };
      open();
      await userEvent.click(await screen.findByRole('button', { name: 'Отключить' }));
      await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
      await userEvent.click(
        within(screen.getByRole('dialog')).getByRole('button', { name: 'Отключить' }),
      );
      return screen.findByRole('dialog', { name: 'Завершить вход на других устройствах?' });
    }

    it('offers to end them after the app is turned off, and ends them on "Завершить"', async () => {
      const dialog = await turnAppOff();

      await userEvent.click(within(dialog).getByRole('button', { name: 'Завершить' }));

      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      expect(posted.at(-1)).toEqual({
        path: '/api/v1/auth/other-sessions',
        body: { end: true, after: 'authenticatorOff' },
      });
    });

    it('records "Оставить" as a choice and ends nothing', async () => {
      const dialog = await turnAppOff();

      await userEvent.click(within(dialog).getByRole('button', { name: 'Оставить' }));

      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      expect(posted.at(-1)).toEqual({
        path: '/api/v1/auth/other-sessions',
        body: { end: false, after: 'authenticatorOff' },
      });
    });

    it('treats Escape as "Оставить"', async () => {
      await turnAppOff();

      await userEvent.keyboard('{Escape}');

      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      expect(posted.at(-1)?.body).toEqual({ end: false, after: 'authenticatorOff' });
    });

    it('says in words when ending them failed, and stays open', async () => {
      const dialog = await turnAppOff();
      failWith = { code: 'internal_error', status: 500 };

      await userEvent.click(within(dialog).getByRole('button', { name: 'Завершить' }));

      expect(await within(dialog).findByRole('alert')).toBeInTheDocument();
      expect(screen.getByRole('dialog')).toBeInTheDocument();
    });

    it('comes after the recovery codes are put away, for new codes too', async () => {
      status = { ...status, authenticatorEnabled: true, recoveryCodesLeft: 3 };
      open();
      await userEvent.click(await screen.findByRole('button', { name: 'Создать новые коды' }));
      await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
      await userEvent.click(
        within(screen.getByRole('dialog')).getByRole('button', { name: 'Создать новые коды' }),
      );
      await screen.findByTestId('recovery-codes');
      expect(
        screen.queryByRole('dialog', { name: 'Завершить вход на других устройствах?' }),
      ).toBeNull();
      await userEvent.click(screen.getByRole('checkbox', { name: 'Я сохранил(а) коды' }));
      await userEvent.click(screen.getByRole('button', { name: 'Готово' }));

      await userEvent.click(await screen.findByRole('button', { name: 'Завершить' }));

      await waitFor(() =>
        expect(posted.at(-1)?.body).toEqual({ end: true, after: 'recoveryCodes' }),
      );
    });

    it('comes after a passkey is removed', async () => {
      status = {
        ...status,
        passkeys: [
          { id: 'k1', name: 'Phone', createdAt: '2026-12-01T10:00:00Z', lastUsedAt: null },
        ],
        recoveryCodesLeft: 10,
      };
      open();
      await userEvent.click(
        await screen.findByRole('button', { name: 'Удалить ключ доступа «Phone»' }),
      );
      await userEvent.type(screen.getByLabelText('Ваш пароль'), 'pw');
      await userEvent.click(
        within(screen.getByRole('dialog')).getByRole('button', { name: 'Удалить' }),
      );

      await userEvent.click(await screen.findByRole('button', { name: 'Оставить' }));

      await waitFor(() =>
        expect(posted.at(-1)?.body).toEqual({ end: false, after: 'passkeyRemoved' }),
      );
    });
  });
});
