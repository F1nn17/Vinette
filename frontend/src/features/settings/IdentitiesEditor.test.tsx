import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { apiGet, resetCsrfToken } from '@/shared/api/client';
import { SETTINGS_KEY, type Settings } from './api';
import { IdentitiesEditor } from './IdentitiesEditor';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let stored: { address: string; name: string }[];
let patches: Record<string, unknown>[];
let refuse: boolean;

const settings = () => ({
  density: 'comfortable',
  language: null,
  labelColors: {},
  trustedImageSenders: [],
  signatures: [],
  identities: stored,
});

beforeEach(() => {
  resetCsrfToken();
  stored = [{ address: 'sales@vinette.test', name: 'Отдел продаж' }];
  patches = [];
  refuse = false;
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/settings' && init?.method === 'PATCH') {
        patches.push(JSON.parse(String(init.body)) as Record<string, unknown>);
        if (refuse)
          return Promise.resolve(
            json({ code: 'identity_not_allowed', title: 'x' }, { status: 400 }),
          );
        stored = patches.at(-1)!.identities as typeof stored;
        return Promise.resolve(json(settings()));
      }
      if (input === '/api/v1/settings') return Promise.resolve(json(settings()));
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

// The editor copies the list once it is known, as on the settings screen, which shows it after the settings are read.
function Loaded() {
  const { data } = useQuery({
    queryKey: SETTINGS_KEY,
    queryFn: ({ signal }) => apiGet<Settings>('/api/v1/settings', signal),
  });
  return data ? <IdentitiesEditor /> : null;
}

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <Loaded />
    </QueryClientProvider>,
  );
}

describe('IdentitiesEditor', () => {
  it('shows the saved addresses with their names', async () => {
    open();

    expect(await screen.findByDisplayValue('sales@vinette.test')).toBeInTheDocument();
    expect(screen.getByDisplayValue('Отдел продаж')).toBeInTheDocument();
  });

  it('saves the whole list: a changed name, a new address, one removed', async () => {
    open();
    await screen.findByDisplayValue('sales@vinette.test');

    await userEvent.click(screen.getByRole('button', { name: 'Добавить адрес' }));
    const addresses = screen.getAllByLabelText('Адрес');
    await userEvent.type(addresses[1]!, ' info@vinette.test ');
    await userEvent.click(screen.getByRole('button', { name: 'Убрать адрес 1' }));
    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(patches).toHaveLength(1));
    expect(patches[0]!.identities).toEqual([{ address: 'info@vinette.test', name: '' }]);
    expect(await screen.findByText('Адреса сохранены.')).toBeInTheDocument();
  });

  it('does not save an address that is not one', async () => {
    stored = [];
    open();
    await screen.findByText(/Пока только основной адрес/);

    await userEvent.click(screen.getByRole('button', { name: 'Добавить адрес' }));
    await userEvent.type(screen.getByLabelText('Адрес'), 'not-an-address');

    expect(screen.getByRole('button', { name: 'Сохранить' })).toBeDisabled();
    expect(screen.getByText('Каждый адрес должен выглядеть как имя@домен.')).toBeInTheDocument();
  });

  it('tells in words when the server does not allow the address', async () => {
    refuse = true;
    open();
    await screen.findByDisplayValue('sales@vinette.test');

    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('С этого адреса отправлять нельзя');
  });
});
