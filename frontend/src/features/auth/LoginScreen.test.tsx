import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { appRoutes } from '@/app/routes';
import { ToastProvider } from '@/shared/toast';
import { apiGet, resetCsrfToken } from '@/shared/api/client';
import { SessionProvider as SessionProviderForTests } from './SessionProvider';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

interface Server {
  signedIn: boolean;
  loginResponse: () => Response;
  logins: unknown[];
}

function mockServer(loginResponse?: () => Response): Server {
  const server: Server = {
    signedIn: false,
    logins: [],
    loginResponse: loginResponse ?? (() => json({ address: 'alice@vinette.test' })),
  };
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>((input, init) => {
      const url = String(input);
      if (url === '/api/v1/csrf') return Promise.resolve(json({ token: 'csrf' }));
      if (url === '/api/v1/me') {
        return Promise.resolve(
          server.signedIn
            ? json({ address: 'alice@vinette.test' })
            : json({ code: 'unauthorized', title: 'x' }, { status: 401 }),
        );
      }
      if (url === '/api/v1/auth/login') {
        server.logins.push(JSON.parse(String(init?.body)));
        const response = server.loginResponse();
        if (response.ok) server.signedIn = true;
        return Promise.resolve(response);
      }
      if (url === '/api/v1/revoked') {
        server.signedIn = false;
        return Promise.resolve(json({ code: 'session_revoked', title: 'x' }, { status: 401 }));
      }
      return Promise.resolve(json({}, { status: 404 }));
    }),
  );
  return server;
}

function renderLogin(entry = '/login') {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createMemoryRouter(appRoutes, { initialEntries: [entry] });
  render(
    <ToastProvider>
      <QueryClientProvider client={queryClient}>
        <SessionProviderForTests>
          <RouterProvider router={router} />
        </SessionProviderForTests>
      </QueryClientProvider>
    </ToastProvider>,
  );
  return router;
}

const problem =
  (code: string, status: number, headers: Record<string, string> = {}) =>
  () =>
    json({ code, title: 'technical title' }, { status, headers });

async function fill(address: string, password: string) {
  await userEvent.type(await screen.findByLabelText('Адрес почты'), address);
  await userEvent.type(screen.getByLabelText('Пароль'), password);
}

describe('login screen', () => {
  beforeEach(() => {
    resetCsrfToken();
    document.getElementById('vinette-config')?.remove();
  });
  afterEach(() => vi.unstubAllGlobals());

  it('has the page heading, labelled fields, the remember option and the submit button', async () => {
    mockServer();

    renderLogin();

    expect(await screen.findByRole('heading', { level: 1, name: 'Вход' })).toBeInTheDocument();
    // Which form to show is asked of the server; the fields appear when the answer is in.
    expect(await screen.findByLabelText('Адрес почты')).toHaveAttribute('type', 'email');
    expect(screen.getByLabelText('Адрес почты')).toHaveAttribute('autocomplete', 'username');
    expect(screen.getByLabelText('Пароль')).toHaveAttribute('autocomplete', 'current-password');
    expect(
      screen.getByRole('checkbox', { name: 'Оставаться в системе 30 дней' }),
    ).not.toBeChecked();
    expect(screen.getByRole('button', { name: 'Войти' })).toHaveAttribute('type', 'submit');
    expect(screen.queryByText(/не сохраняется в браузере/)).not.toBeInTheDocument();
  });

  it('explains on the login screen that the mailbox password changed when the session was ended for that', async () => {
    const server = mockServer();
    server.signedIn = true;
    const router = renderLogin('/mail/inbox');
    await screen.findByText('Выберите письмо, чтобы прочитать');

    await act(async () => {
      await apiGet('/api/v1/revoked').catch(() => undefined);
    });

    await waitFor(() => expect(router.state.location.pathname).toBe('/login'));
    expect(await screen.findByRole('status')).toHaveTextContent(
      'Пароль от почты изменился или доступ закрыт. Войдите снова.',
    );
  });

  it('shows no such notice on a plain visit to the login screen', async () => {
    mockServer();

    renderLogin();
    await screen.findByLabelText('Адрес почты');

    expect(screen.queryByRole('status')).not.toBeInTheDocument();
  });

  it('does not offer signing in with a work account when none is configured', async () => {
    mockServer();

    renderLogin();
    await screen.findByRole('heading', { level: 1 });

    expect(screen.queryByText(/рабочий аккаунт/i)).not.toBeInTheDocument();
  });

  it('shows the brand panel with the headline, the configured tagline and the name', async () => {
    const config = document.createElement('script');
    config.id = 'vinette-config';
    config.type = 'application/json';
    config.textContent = JSON.stringify({
      branding: { name: 'Acme Mail', tagline: 'Почта Acme для всех' },
    });
    document.head.appendChild(config);
    mockServer();

    renderLogin();

    await screen.findByRole('heading', { level: 1 });
    expect(screen.getByText(/Почта,\s*которая принадлежит вам/)).toBeInTheDocument();
    expect(screen.getByText('Почта Acme для всех')).toBeInTheDocument();
    expect(screen.getByText('© Acme Mail')).toBeInTheDocument();
  });

  function configure(branding: Record<string, unknown>) {
    const config = document.createElement('script');
    config.id = 'vinette-config';
    config.type = 'application/json';
    config.textContent = JSON.stringify({ branding });
    document.head.appendChild(config);
  }

  it('credits Vinette under the card, with a link to the project that opens in a new tab', async () => {
    mockServer();

    renderLogin();

    const link = await screen.findByRole('link', { name: 'Работает на Vinette' });
    expect(link).toHaveAttribute('href', 'https://github.com/F1nn17/Vinette');
    expect(link).toHaveAttribute('target', '_blank');
    expect(link).toHaveAttribute('rel', expect.stringContaining('noopener'));
  });

  it('leaves the credit out when Branding:PoweredBy is off, and keeps the tagline and the name', async () => {
    configure({ name: 'Acme Mail', tagline: 'Почта Acme для всех', poweredBy: false });
    mockServer();

    renderLogin();

    await screen.findByRole('heading', { level: 1 });
    expect(screen.queryByText('Работает на Vinette')).not.toBeInTheDocument();
    expect(screen.getByText('Почта Acme для всех')).toBeInTheDocument();
    expect(screen.getByText('© Acme Mail')).toBeInTheDocument();
  });

  it('shows the headline of the organization, keeping its line break', async () => {
    configure({ name: 'Acme Mail', headline: 'Почта Acme\nдля своих' });
    mockServer();

    renderLogin();

    const heading = await screen.findByText(/Почта Acme/);
    expect(heading.textContent).toBe('Почта Acme\nдля своих');
    expect(heading).toHaveClass('whitespace-pre-line');
    expect(screen.queryByText(/которая принадлежит вам/)).not.toBeInTheDocument();
  });

  it('falls back to the built-in tagline when the configured one is blank', async () => {
    configure({ name: 'Acme Mail', tagline: '   ' });
    mockServer();

    renderLogin();

    expect(await screen.findByText(/Письма хранятся у вас/)).toBeInTheDocument();
  });

  it('shows and hides the password with a button that names its action', async () => {
    mockServer();
    renderLogin();
    const field = await screen.findByLabelText('Пароль');

    await userEvent.click(screen.getByRole('button', { name: 'Показать пароль' }));
    expect(field).toHaveAttribute('type', 'text');

    await userEvent.click(screen.getByRole('button', { name: 'Скрыть пароль' }));
    expect(field).toHaveAttribute('type', 'password');
  });

  it('lets the password be pasted and tells the password manager what the fields are', async () => {
    mockServer();
    renderLogin();
    const field = await screen.findByLabelText('Пароль');

    field.focus();
    await userEvent.paste('a-long-pasted-password-0123456789');

    expect(field).toHaveValue('a-long-pasted-password-0123456789');
    expect(field).toHaveAttribute('autocomplete', 'current-password');
    expect(screen.getByLabelText('Адрес почты')).toHaveAttribute('autocomplete', 'username');
  });

  it('asks for missing fields without calling the server', async () => {
    const server = mockServer();
    renderLogin();

    await userEvent.click(await screen.findByRole('button', { name: 'Войти' }));

    expect(screen.getByText('Введите адрес почты.')).toBeInTheDocument();
    expect(screen.getByText('Введите пароль.')).toBeInTheDocument();
    expect(screen.getByLabelText('Адрес почты')).toBeInvalid();
    expect(server.logins).toHaveLength(0);
  });

  it('signs in with Enter and leaves for the mailbox', async () => {
    const server = mockServer();
    const router = renderLogin();

    await fill('  alice@vinette.test ', 'right{enter}');

    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));
    expect(server.logins).toEqual([
      { address: 'alice@vinette.test', password: 'right', rememberMe: false },
    ]);
  });

  it('sends the remember option', async () => {
    const server = mockServer();
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('checkbox', { name: 'Оставаться в системе 30 дней' }));
    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    await waitFor(() => expect(server.logins).toHaveLength(1));
    expect(server.logins[0]).toMatchObject({ rememberMe: true });
  });

  it('says so in plain words when the address or password is wrong and stays on the screen', async () => {
    mockServer(problem('invalid_credentials', 401));
    const router = renderLogin();
    await fill('alice@vinette.test', 'wrong');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Неверный адрес или пароль.');
    expect(router.state.location.pathname).toBe('/login');
    expect(screen.getByRole('button', { name: 'Войти' })).toBeEnabled();
  });

  it('says that mail is unavailable without technical details', async () => {
    mockServer(problem('mail_unavailable', 503));
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Почта временно недоступна.');
  });

  it('says that sign-in is closed and whom to tell when the data that protects it was lost', async () => {
    mockServer(problem('shared_state_reset', 503));
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'Вход временно закрыт: часть данных о защите входа пропала. Сообщите администратору.',
    );
  });

  it('tells how long to wait after too many attempts, rounded up to whole minutes', async () => {
    mockServer(problem('too_many_requests', 429, { 'Retry-After': '90' }));
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('через 2 мин');
  });

  it('shows a general message for anything unexpected', async () => {
    mockServer(problem('internal_error', 500));
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Не удалось войти.');
  });

  it('blocks a second submit while the first one is in progress', async () => {
    let release: () => void = () => undefined;
    const server = mockServer(() => json({ address: 'alice@vinette.test' }));
    const original = server.loginResponse;
    server.loginResponse = original;
    // Hold the sign-in answer back to observe the busy state.
    const fetchMock = vi.mocked(fetch);
    const base = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation((input, init) =>
      String(input) === '/api/v1/auth/login'
        ? new Promise<Response>((resolve) => {
            release = () => resolve(json({ address: 'alice@vinette.test' }));
          })
        : base(input, init),
    );
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    const busy = await screen.findByRole('button', { name: 'Входим…' });
    expect(busy).toBeDisabled();
    expect(busy).toHaveAttribute('aria-busy', 'true');
    release();
  });

  it('says that the connection is missing when the application cannot be reached', async () => {
    mockServer();
    const fetchMock = vi.mocked(fetch);
    const base = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation((input, init) =>
      String(input) === '/api/v1/auth/login'
        ? Promise.reject(new TypeError('Failed to fetch'))
        : base(input, init),
    );
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Нет связи.');
    expect(screen.getByRole('button', { name: 'Войти' })).toBeEnabled();
  });

  it('asks to check the entered data when the server rejects its format', async () => {
    mockServer(problem('validation_failed', 400));
    renderLogin();
    await fill('alice@vinette.test', 'right');

    await userEvent.click(screen.getByRole('button', { name: 'Войти' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('введены полностью');
  });
});

describe('login screen of an installation that signs in through the organization', () => {
  const assign = vi.fn();

  /** The server's answer to "how do people sign in here", given in the page (as the real server does) or asked for. */
  function organizationSignIn(displayName: string | null, embedded: boolean) {
    const config = { mode: 'oidc', displayName };
    if (embedded) {
      const element = document.createElement('script');
      element.id = 'vinette-config';
      element.type = 'application/json';
      element.textContent = JSON.stringify({ auth: config });
      document.head.append(element);
    }
    const server = mockServer();
    const base = globalThis.fetch;
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>((input, init) =>
        String(input) === '/api/v1/auth/config' ? Promise.resolve(json(config)) : base(input, init),
      ),
    );
    return server;
  }

  beforeEach(() => {
    resetCsrfToken();
    document.getElementById('vinette-config')?.remove();
    assign.mockReset();
    vi.stubGlobal('location', { ...window.location, assign });
  });
  afterEach(() => {
    document.getElementById('vinette-config')?.remove();
    vi.unstubAllGlobals();
  });

  it('shows one button in place of the fields, with no moment of the password form, when the page says so', async () => {
    organizationSignIn(null, true);

    renderLogin();

    const button = await screen.findByRole('button', { name: 'Войти через организацию' });
    expect(button).toBeInTheDocument();
    expect(screen.queryByLabelText('Адрес почты')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Пароль')).not.toBeInTheDocument();
    expect(screen.getByText('Войдите через аккаунт вашей организации.')).toBeInTheDocument();
  });

  it('names the organization on the button when it has a name', async () => {
    organizationSignIn('Example Org', true);

    renderLogin();

    expect(
      await screen.findByRole('button', { name: 'Войти через «Example Org»' }),
    ).toBeInTheDocument();
  });

  it('asks the server which form to show when the page does not say (dev server) and shows nothing until then', async () => {
    organizationSignIn(null, false);

    renderLogin();

    expect(
      await screen.findByRole('button', { name: 'Войти через организацию' }),
    ).toBeInTheDocument();
    expect(screen.queryByLabelText('Адрес почты')).not.toBeInTheDocument();
  });

  it('leaves for the identity provider through the backend, and says so while it goes', async () => {
    organizationSignIn(null, true);
    renderLogin();

    await userEvent.click(await screen.findByRole('button', { name: 'Войти через организацию' }));

    expect(assign).toHaveBeenCalledExactlyOnceWith('/api/v1/auth/oidc/start');
    expect(screen.getByRole('button', { name: 'Переходим…' })).toBeDisabled();
  });

  it.each([
    ['failed', 'Не удалось войти. Попробуйте ещё раз.'],
    ['denied', 'Ваш аккаунт принят, но почтовый ящик не открылся. Обратитесь к администратору.'],
    ['unavailable', 'Почта временно недоступна. Попробуйте через несколько минут.'],
    ['unverified', 'Организация не подтвердила адрес вашей почты. Обратитесь к администратору.'],
    [
      'subjectMismatch',
      'Вход под этим именем не подходит к ящику: за ним закреплён другой человек в вашей организации. Обратитесь к администратору.',
    ],
    [
      'assurance',
      'Организация не подтвердила достаточно надёжный способ входа. Войдите способом с дополнительной проверкой или обратитесь к администратору.',
    ],
    [
      'reset',
      'Вход временно закрыт: часть данных о защите входа пропала. Сообщите администратору.',
    ],
    [
      'stale',
      'Вы давно входили в вашей организации. Войдите там заново и повторите. Если не помогло, обратитесь к администратору.',
    ],
  ])('explains why the person is back (%s)', async (reason, text) => {
    organizationSignIn(null, true);

    renderLogin(`/login?sso=${reason}`);

    expect(await screen.findByRole('alert')).toHaveTextContent(text);
  });

  it('shows nothing for a reason it does not know', async () => {
    organizationSignIn(null, true);

    renderLogin('/login?sso=<script>');

    await screen.findByRole('button', { name: 'Войти через организацию' });
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('does not offer the fields even when the answer cannot be read', async () => {
    // A server that answers with something else than the two known modes is treated as the password form: what cannot be told is not guessed to be SSO.
    document.getElementById('vinette-config')?.remove();
    mockServer();

    renderLogin();

    expect(await screen.findByLabelText('Адрес почты')).toBeInTheDocument();
    expect(
      screen.queryByRole('button', { name: 'Войти через организацию' }),
    ).not.toBeInTheDocument();
  });
});
