import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { PushSection } from './PushSection';

const subscription = {
  endpoint: 'https://push.example.org/abc',
  toJSON: () => ({ endpoint: 'https://push.example.org/abc', keys: { p256dh: 'pk', auth: 'au' } }),
  unsubscribe: vi.fn(async () => true),
};
const subscribe = vi.fn(async () => subscription);
let existing: typeof subscription | null = null;

function stubBrowser() {
  vi.stubGlobal('PushManager', class {});
  vi.stubGlobal('Notification', class {});
  Object.defineProperty(navigator, 'serviceWorker', {
    configurable: true,
    value: {
      ready: Promise.resolve({
        active: { postMessage: vi.fn() },
        pushManager: { getSubscription: async () => existing, subscribe },
      }),
    },
  });
}

function stubServer(state: unknown) {
  const calls: { method: string; url: string; body?: string }[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ method, url, body: init?.body as string | undefined });
      if (url.includes('csrf')) return Response.json({ token: 't' });
      if (method === 'POST')
        return Response.json(
          { id: 'dev1', label: 'x', created: '2026-12-19T00:00:00Z' },
          { status: 201 },
        );
      if (method === 'DELETE') return new Response(null, { status: 204 });
      return Response.json(state);
    }),
  );
  return calls;
}

function renderSection() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <PushSection />
    </QueryClientProvider>,
  );
}

beforeEach(() => {
  localStorage.clear();
  existing = null;
  subscribe.mockClear();
  subscription.unsubscribe.mockClear();
  stubBrowser();
});
afterEach(() => vi.unstubAllGlobals());

describe('PushSection', () => {
  it('shows nothing when the server has push switched off', async () => {
    const calls = stubServer({ enabled: false, publicKey: null, devices: [] });
    const { container } = renderSection();
    await vi.waitFor(() => expect(calls.length).toBeGreaterThan(0));
    expect(container).toBeEmptyDOMElement();
  });

  it('subscribes this browser only when the button is pressed, and sends the keys to the server', async () => {
    const calls = stubServer({
      enabled: true,
      publicKey:
        'BAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA',
      devices: [],
    });
    renderSection();

    const button = await screen.findByRole('button', { name: 'Получать, когда закрыто' });
    expect(subscribe).not.toHaveBeenCalled();
    await userEvent.click(button);

    await vi.waitFor(() => expect(subscribe).toHaveBeenCalledOnce());
    const post = calls.find(
      (call) => call.method === 'POST' && call.url.endsWith('/api/v1/push/subscriptions'),
    );
    expect(JSON.parse(post!.body!)).toMatchObject({
      endpoint: subscription.endpoint,
      p256dh: 'pk',
      auth: 'au',
    });
    await vi.waitFor(() => expect(localStorage.getItem('vinette.push.device')).toBe('dev1'));
  });

  it('removes this device on the server and in the browser', async () => {
    localStorage.setItem('vinette.push.device', 'dev1');
    existing = subscription;
    const calls = stubServer({
      enabled: true,
      publicKey: 'k',
      devices: [{ id: 'dev1', label: 'Chrome · Windows', created: '2026-12-19T00:00:00Z' }],
    });
    renderSection();

    expect(
      screen.queryByRole('button', { name: 'Получать, когда закрыто' }),
    ).not.toBeInTheDocument();
    expect(await screen.findByText(/Chrome · Windows · Это устройство/)).toBeInTheDocument();
    await userEvent.click(
      screen.getByRole('button', { name: 'Убрать устройство Chrome · Windows' }),
    );

    await vi.waitFor(() => expect(subscription.unsubscribe).toHaveBeenCalledOnce());
    expect(
      calls.some(
        (call) => call.method === 'DELETE' && call.url.endsWith('/api/v1/push/subscriptions/dev1'),
      ),
    ).toBe(true);
    expect(localStorage.getItem('vinette.push.device')).toBeNull();
  });
});
