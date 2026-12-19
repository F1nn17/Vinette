import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { AppTokensCard } from './AppTokensCard';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

const item = (over: Record<string, unknown> = {}) => ({
  id: 'a1b2c3d4',
  name: 'Резервная копия',
  scope: 'read',
  createdAt: '2026-12-01T10:00:00Z',
  expiresAt: '2027-03-01T10:00:00Z',
  lastUsedAt: null,
  webhook: null,
  ...over,
});

let items: unknown[];
let webhooksEnabled: boolean;
let calls: { method: string; url: string; body: unknown }[];
let createAnswer: () => Response;

beforeEach(() => {
  resetCsrfToken();
  items = [];
  webhooksEnabled = false;
  calls = [];
  createAnswer = () => json({ token: 'vnt_secret_value', item: item() }, { status: 201 });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET';
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (method !== 'GET')
        calls.push({
          method,
          url: input,
          body: init?.body ? (JSON.parse(String(init.body)) as unknown) : null,
        });
      if (input === '/api/v1/tokens' && method === 'GET')
        return Promise.resolve(json({ items, webhooksEnabled, maxLifetimeDays: 365 }));
      if (input === '/api/v1/tokens' && method === 'POST') return Promise.resolve(createAnswer());
      if (input.endsWith('/webhook') && method === 'PUT')
        return Promise.resolve(json({ secret: 'hook-secret-value', item: item() }));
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
      <AppTokensCard />
    </QueryClientProvider>,
  );
}

describe('AppTokensCard', () => {
  it('makes a key after the password is given again, and shows it once', async () => {
    open();

    await userEvent.type(screen.getByLabelText('Название (для чего он)'), 'Скрипт');
    await userEvent.selectOptions(screen.getByLabelText('Что можно'), 'send');
    await userEvent.type(screen.getByLabelText('Ваш пароль (для подтверждения)'), 'my-pass');
    await userEvent.click(screen.getByRole('button', { name: 'Создать ключ доступа' }));

    expect(await screen.findByLabelText('Новый ключ доступа')).toHaveValue('vnt_secret_value');
    expect(screen.getByText(/показывается только один раз/)).toBeInTheDocument();
    expect(calls[0]).toEqual({
      method: 'POST',
      url: '/api/v1/tokens',
      body: { name: 'Скрипт', scope: 'send', expiresInDays: 90, password: 'my-pass' },
    });
  });

  it('does not ask the server without a name and a password', async () => {
    open();

    await userEvent.click(screen.getByRole('button', { name: 'Создать ключ доступа' }));

    expect(await screen.findByText('Назовите ключ.')).toBeInTheDocument();
    expect(screen.getByText('Введите пароль.')).toBeInTheDocument();
    expect(calls).toEqual([]);
  });

  it('says that the password is wrong without ending the session', async () => {
    createAnswer = () =>
      json(
        { type: 'about:blank', title: 'No', status: 400, code: 'wrong_password' },
        { status: 400 },
      );
    open();

    await userEvent.type(screen.getByLabelText('Название (для чего он)'), 'Скрипт');
    await userEvent.type(screen.getByLabelText('Ваш пароль (для подтверждения)'), 'bad');
    await userEvent.click(screen.getByRole('button', { name: 'Создать ключ доступа' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Пароль неверный.');
  });

  it('lists the keys and takes one back', async () => {
    items = [item(), item({ id: 'ffffffff', name: 'Другой', lastUsedAt: '2026-12-10T10:00:00Z' })];
    open();

    expect(await screen.findByText('Резервная копия')).toBeInTheDocument();
    expect(screen.getByText(/ещё не использовался/)).toBeInTheDocument();
    await userEvent.click(
      screen.getByRole('button', { name: 'Отозвать ключ доступа Резервная копия' }),
    );

    expect(calls).toContainEqual({ method: 'DELETE', url: '/api/v1/tokens/a1b2c3d4', body: null });
  });

  it('sets a notification address and shows the signing word once, when this is switched on', async () => {
    items = [item()];
    webhooksEnabled = true;
    open();

    await userEvent.type(
      await screen.findByLabelText('Веб-адрес (защищённый, с замком)'),
      'https://hooks.example.org/in',
    );
    await userEvent.click(screen.getByLabelText('Указывать тему'));
    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    expect(await screen.findByLabelText('Подпись')).toHaveValue('hook-secret-value');
    expect(calls[0]).toEqual({
      method: 'PUT',
      url: '/api/v1/tokens/a1b2c3d4/webhook',
      body: { url: 'https://hooks.example.org/in', includeSender: false, includeSubject: true },
    });
  });

  it('has no notification part when it is switched off', async () => {
    items = [item()];
    open();

    await screen.findByText('Резервная копия');

    expect(screen.queryByText('Сообщать о новых письмах')).not.toBeInTheDocument();
  });
});
