import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { resetCsrfToken } from '@/shared/api/client';
import { ForwardingNotice } from './ForwardingNotice';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let forwarding: { enabled: boolean; address: string; keepCopy: boolean };
let filtersOff: boolean;
let rules: unknown[];
let puts: Record<string, unknown>[];

const state = () => ({
  rules,
  vacation: { enabled: false, subject: '', text: '', days: 7, startsAt: null, endsAt: null },
  forwarding,
  foreign: null,
  allowForwarding: true,
});

beforeEach(() => {
  resetCsrfToken();
  puts = [];
  rules = [];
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
      <MemoryRouter>
        <ForwardingNotice />
      </MemoryRouter>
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

const copyRule = (address: string, enabled = true) => ({
  name: 'Копия',
  enabled,
  matchAll: true,
  conditions: [{ field: 'from', header: null, operator: 'is', value: 'a@b.c' }],
  actions: [{ type: 'forwardCopy', value: address }],
  stop: false,
});

describe('ForwardingNotice: rules that send a copy', () => {
  it('names the address of a rule and links to the rules, with no button, when the forwarding is off', async () => {
    forwarding = { enabled: false, address: '', keepCopy: true };
    rules = [copyRule('Spy@Example.net')];
    open();

    expect(await screen.findByText(/Spy@Example.net/)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Посмотреть правила' })).toHaveAttribute(
      'href',
      '/filters',
    );
    expect(screen.queryByRole('button', { name: 'Выключить пересылку' })).toBeNull();
  });

  it('shows nothing for a rule that is switched off', async () => {
    forwarding = { enabled: false, address: '', keepCopy: true };
    rules = [copyRule('spy@example.net', false)];
    open();

    await waitFor(() => expect(fetch).toHaveBeenCalledWith('/api/v1/filters', expect.anything()));
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('names an address once when the forwarding and a rule go to the same one', async () => {
    forwarding = { enabled: true, address: 'me@example.org', keepCopy: true };
    rules = [
      copyRule('ME@example.org'),
      copyRule('other@example.org'),
      copyRule('other@example.org'),
    ];
    open();

    expect(await screen.findByText(/other@example.org/)).toBeInTheDocument();
    expect(screen.getAllByText(/me@example.org/i)).toHaveLength(1);
    expect(screen.getByText(/rules|правил/i, { selector: 'p' })).toHaveTextContent(
      /^Часть писем копируется на other@example.org по/,
    );
    expect(screen.getByRole('button', { name: 'Выключить пересылку' })).toBeInTheDocument();
  });
});
