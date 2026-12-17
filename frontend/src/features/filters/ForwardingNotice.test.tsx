import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { ForwardingNotice } from './ForwardingNotice';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let forwarding: { enabled: boolean; address: string; keepCopy: boolean };
let filtersOff: boolean;
let puts: Record<string, unknown>[];

const state = () => ({
  rules: [],
  vacation: { enabled: false, subject: '', text: '', days: 7, startsAt: null, endsAt: null },
  forwarding,
  foreign: null,
  allowForwarding: true,
});

beforeEach(() => {
  resetCsrfToken();
  puts = [];
  filtersOff = false;
  forwarding = { enabled: true, address: 'me@example.org', keepCopy: true };
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (filtersOff)
        return Promise.resolve(json({ code: 'filters_disabled', title: 'x' }, { status: 404 }));
      if (input === '/api/v1/filters/forwarding' && init?.method === 'PUT') {
        const body = JSON.parse(String(init.body)) as typeof forwarding;
        puts.push(body);
        forwarding = body;
        return Promise.resolve(json(state()));
      }
      return Promise.resolve(json(state()));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <ForwardingNotice />
    </QueryClientProvider>,
  );
}

describe('ForwardingNotice', () => {
  it('names the address mail goes to and turns the forwarding off on a click, without a password', async () => {
    open();

    expect(await screen.findByText(/me@example.org/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Выключить пересылку' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toMatchObject({ enabled: false, address: 'me@example.org' });
    expect(puts[0]).not.toHaveProperty('currentPassword');
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull());
  });

  it('shows nothing when the forwarding is off', async () => {
    forwarding = { enabled: false, address: '', keepCopy: true };
    open();

    await waitFor(() => expect(fetch).toHaveBeenCalledWith('/api/v1/filters', expect.anything()));
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('shows nothing where filters are not set up', async () => {
    filtersOff = true;
    open();

    await waitFor(() => expect(fetch).toHaveBeenCalledWith('/api/v1/filters', expect.anything()));
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
