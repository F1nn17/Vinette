import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { ConversationStrip } from './ConversationStrip';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

// ids carry their folder: base64url("INBOX") and base64url("Sent")
const INBOX = 'SU5CT1g';
const SENT = 'U2VudA';

const item = (id: string, name: string, address: string, date: string) => ({
  id,
  from: { name, address },
  to: [],
  subject: 'Plan',
  date,
  seen: true,
  flagged: false,
  answered: false,
  draft: false,
  hasAttachments: false,
  labels: [],
  size: 1,
  preview: '',
  threadKey: 'k',
});

function renderStrip(items: unknown[], truncated = false) {
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>((input) => {
      const url = new URL(String(input), 'http://localhost');
      if (url.pathname.endsWith('/conversation'))
        return Promise.resolve(json({ items, truncated }));
      if (url.pathname === '/api/v1/folders')
        return Promise.resolve(
          json({
            folders: [
              { path: 'INBOX', name: 'INBOX', role: 'inbox' },
              { path: 'Sent', name: 'Sent', role: 'sent' },
            ],
          }),
        );
      return Promise.resolve(json({}));
    }),
  );
  const router = createMemoryRouter(
    [
      {
        path: '*',
        element: <ConversationStrip messageId={`${INBOX}.1.2`} address="me@vinette.test" />,
      },
    ],
    { initialEntries: ['/'] },
  );
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <RouterProvider router={router} />
    </QueryClientProvider>,
  );
}

afterEach(() => vi.unstubAllGlobals());

describe('ConversationStrip', () => {
  it('lists the messages of the conversation with their folders, marks the open one and says "You" for own mail', async () => {
    renderStrip([
      item(`${SENT}.1.1`, 'Me', 'me@vinette.test', '2026-06-01T10:00:00Z'),
      item(`${INBOX}.1.2`, 'Bob', 'bob@vinette.test', '2026-06-01T11:00:00Z'),
    ]);

    expect(await screen.findByRole('button', { name: /Беседа: 2 письма/ })).toBeInTheDocument();
    const own = await screen.findByRole('link', { name: /Вы/ });
    expect(own).toHaveAttribute('href', `/mail/sent/${SENT}.1.1`);
    const open = screen.getByRole('link', { name: /Bob/ });
    expect(open).toHaveAttribute('aria-current', 'true');
    expect(open).toHaveAttribute('href', `/mail/inbox/${INBOX}.1.2`);
  });

  it('shows nothing for a message that is alone', async () => {
    renderStrip([item(`${INBOX}.1.2`, 'Bob', 'bob@vinette.test', '2026-06-01T11:00:00Z')]);

    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });
});
