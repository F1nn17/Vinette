import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { resetCsrfToken } from '@/shared/api/client';
import { FakeXhr } from '@/shared/api/fake-xhr';
import { ToastProvider } from '@/shared/toast';

const protectMime = vi.fn();
const protectContent = vi.fn();
const ring = {
  loading: false,
  address: 'user@example.com',
  own: { address: 'user@example.com', publicKey: 'OWN-PUBLIC' },
  isUnlocked: true,
  publicKeys: [{ addresses: ['anna@example.org'], armored: 'ANNA-PUBLIC' }],
  keysFor: () => [],
};

vi.mock('@/features/pgp/keyring', () => ({
  useKeyring: () => ring,
  unlockedKeyOf: () => ({ unlocked: true }),
  unlockOwn: () => Promise.resolve({ unlocked: true }),
}));
vi.mock('@/features/pgp/protect', async (original) => ({
  ...(await original<typeof import('@/features/pgp/protect')>()),
  protectMime: (...a: unknown[]) => protectMime(...a),
  protectContent: (...a: unknown[]) => protectContent(...a),
}));

import { ComposeScreen } from './ComposeScreen';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

interface Call {
  url: string;
  method: string;
  body?: Record<string, unknown>;
}
let calls: Call[];
let restore: () => void;

beforeEach(() => {
  resetCsrfToken();
  calls = [];
  protectMime.mockReset().mockResolvedValue('ENCRYPTED-BODY');
  protectContent.mockReset().mockImplementation((c: unknown) => Promise.resolve(c));
  restore = FakeXhr.install();
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      calls.push({
        url: String(input),
        method: init?.method ?? 'GET',
        body:
          typeof init?.body === 'string'
            ? (JSON.parse(init.body) as Record<string, unknown>)
            : undefined,
      });
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/attachments')
        return Promise.resolve(
          json({ items: [], limits: { maxFileBytes: 1e6, maxTotalBytes: 1e6, maxFiles: 5 } }),
        );
      if (input === '/api/v1/messages')
        return Promise.resolve(
          json({ messageId: 'm', copy: 'saved', copyId: 'c', draftRemoved: true }),
        );
      if (input === '/api/v1/settings')
        return Promise.resolve(
          json({
            density: 'comfortable',
            language: null,
            labelColors: {},
            trustedImageSenders: [],
            signatures: [],
          }),
        );
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});
afterEach(() => {
  restore();
  vi.unstubAllGlobals();
});

function open() {
  const router = createMemoryRouter(
    [
      { path: '/compose', element: <ComposeScreen address="user@example.com" /> },
      { path: '/mail/inbox', element: <p>inbox-screen</p> },
    ],
    { initialEntries: ['/compose'] },
  );
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <ToastProvider>
        <RouterProvider router={router} />
      </ToastProvider>
    </QueryClientProvider>,
  );
  return router;
}

const sends = () => calls.filter((c) => c.url === '/api/v1/messages' && c.method === 'POST');
const attach = (name: string) =>
  userEvent.upload(
    screen.getByTestId('attach-input'),
    new File([new Uint8Array([1, 2, 3])], name, { type: 'application/pdf' }),
  );

async function fill() {
  await userEvent.type(screen.getByLabelText('Кому'), 'anna@example.org{Enter}');
  await userEvent.type(screen.getByLabelText('Тема'), 'Plans');
  await userEvent.click(await screen.findByRole('textbox', { name: 'Текст письма' }));
  await userEvent.keyboard('Secret');
}

describe('an encrypted message with files (VIN-264, VIN-265)', () => {
  it('keeps the files in the browser, makes the whole body there and sends only that', async () => {
    const router = open();
    await userEvent.click(await screen.findByRole('checkbox', { name: 'Зашифровать' }));
    await attach('plan.pdf');
    await fill();

    // the file is on the card as any other, but nothing was sent to the server
    expect(screen.getByText('plan.pdf')).toBeInTheDocument();
    expect(FakeXhr.instances).toHaveLength(0);

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));

    const files = protectMime.mock.calls[0]![5] as {
      fileName: string;
      contentType: string;
      bytes: Uint8Array;
    }[];
    expect(files.map((f) => [f.fileName, f.contentType, Array.from(f.bytes)])).toEqual([
      ['plan.pdf', 'application/pdf', [1, 2, 3]],
    ]);
    expect(protectContent).not.toHaveBeenCalled();
    const [sent] = sends();
    expect(sent!.body).toMatchObject({
      to: [{ address: 'anna@example.org' }],
      subject: 'Plans',
      text: null,
      html: null,
      attachmentIds: [],
      pgpMime: 'ENCRYPTED-BODY',
    });
  });

  it('takes back a file that was already sent to the server when encryption is turned on', async () => {
    open();
    await attach('early.pdf');
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1));
    FakeXhr.instances[0]!.answer(201, {
      id: 'a1',
      fileName: 'early.pdf',
      contentType: 'application/pdf',
      size: 3,
    });
    await waitFor(() => expect(screen.getByText('early.pdf').closest('li')).toHaveTextContent('3'));

    await userEvent.click(screen.getByRole('checkbox', { name: 'Зашифровать' }));

    await waitFor(() =>
      expect(calls.some((c) => c.method === 'DELETE' && c.url === '/api/v1/attachments/a1')).toBe(
        true,
      ),
    );
    expect(screen.getAllByText('early.pdf')).toHaveLength(1);
  });

  it('uses the old inline form when asked: the files go the usual way', async () => {
    const router = open();
    await userEvent.click(await screen.findByRole('checkbox', { name: 'Зашифровать' }));
    await userEvent.click(screen.getByRole('checkbox', { name: /Встроенная форма/ }));
    await fill();

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));

    expect(protectMime).not.toHaveBeenCalled();
    expect(protectContent).toHaveBeenCalledTimes(1);
    expect(sends()[0]!.body).not.toHaveProperty('pgpMime');
  });
});
