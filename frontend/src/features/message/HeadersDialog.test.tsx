import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import { HeadersDialog } from './HeadersDialog';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let asked: string[];

beforeEach(() => {
  asked = [];
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string) => {
      asked.push(String(input));
      return Promise.resolve(
        json({
          items: [
            { name: 'From', value: 'Anna <anna@example.org>' },
            { name: 'X-Test', value: '<img src=x onerror=alert(1)>' },
          ],
        }),
      );
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function show(open: boolean) {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <HeadersDialog messageId="SU5CT1g.1.7" open={open} onClose={() => undefined} />
    </QueryClientProvider>,
  );
}

describe('HeadersDialog', () => {
  it('asks for nothing while it is closed', () => {
    show(false);

    expect(asked).toEqual([]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('lists every line as plain text, markup in a value included', async () => {
    show(true);

    expect(await screen.findByText('Anna <anna@example.org>')).toBeInTheDocument();
    expect(asked).toEqual(['/api/v1/messages/SU5CT1g.1.7/headers']);
    expect(screen.getByRole('dialog', { name: 'Все заголовки' })).toBeInTheDocument();
    expect(screen.getByText('<img src=x onerror=alert(1)>')).toBeInTheDocument();
    expect(document.querySelector('img')).toBeNull(); // shown as text, never made into an element
  });
});
