import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { SessionsCard } from './SessionsCard';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

const session = (over: Record<string, unknown>) => ({
  id: 'here',
  browser: 'Firefox',
  system: 'Windows',
  signedInAt: '2026-12-01T10:00:00Z',
  lastActiveAt: '2026-12-02T11:00:00Z',
  current: true,
  ...over,
});

let items: unknown[];
let ended: string[];

beforeEach(() => {
  resetCsrfToken();
  ended = [];
  items = [
    session({}),
    session({ id: 'phone', browser: 'Safari', system: 'iOS', current: false }),
    session({ id: 'old', browser: null, system: null, current: false }),
  ];
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (init?.method === 'DELETE') {
        ended.push(input);
        items = items.slice(0, 1);
        return Promise.resolve(new Response(null, { status: 204 }));
      }
      return Promise.resolve(json({ items }));
    }),
  );
});
afterEach(() => vi.unstubAllGlobals());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <SessionsCard />
    </QueryClientProvider>,
  );
}

describe('SessionsCard', () => {
  it('lists the devices and marks this one, which has no button', async () => {
    open();

    expect(await screen.findByText('Firefox, Windows')).toBeInTheDocument();
    expect(screen.getByText('Это устройство')).toBeInTheDocument();
    expect(screen.getByText('Safari, iOS')).toBeInTheDocument();
    expect(screen.getByText('Неизвестное устройство')).toBeInTheDocument();
    expect(screen.getAllByRole('button', { name: /^Завершить/ })).toHaveLength(2);
  });

  it('ends the sign-in of another device and reads the list again', async () => {
    open();

    await userEvent.click(await screen.findByRole('button', { name: /^Завершить: Safari, iOS/ }));

    expect(await screen.findByRole('status')).toHaveTextContent('Вход на устройстве завершён.');
    expect(screen.queryByText('Safari, iOS')).not.toBeInTheDocument();
    expect(ended).toEqual(['/api/v1/auth/sessions/phone']);
  });
});
