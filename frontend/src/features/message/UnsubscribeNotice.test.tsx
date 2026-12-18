import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { ToastProvider } from '@/shared/toast';
import type { MessageDetail } from './api';
import { UnsubscribeNotice } from './UnsubscribeNotice';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

const message = (
  unsubscribe: { method: string; target: string; link?: string } | null,
): MessageDetail => ({ id: 'SU5CT1g.1.7', unsubscribe }) as MessageDetail;

let posts: { url: string; body: unknown }[];
let answer: () => Response;

beforeEach(() => {
  resetCsrfToken();
  posts = [];
  answer = () => json({ method: 'one_click' });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      posts.push({ url: String(input), body: init?.body ?? null });
      return Promise.resolve(answer());
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function show(detail: MessageDetail) {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <ToastProvider>
        <UnsubscribeNotice message={detail} />
      </ToastProvider>
    </QueryClientProvider>,
  );
}

describe('UnsubscribeNotice', () => {
  it('shows nothing for a message that is not from a mailing list', () => {
    show(message(null));

    expect(screen.queryByRole('region')).not.toBeInTheDocument();
  });

  it('asks before it does anything, naming the site, and sends nothing by itself', async () => {
    show(message({ method: 'one_click', target: 'lists.example.org' }));

    expect(screen.getByRole('region', { name: 'Отписка от рассылки' })).toBeInTheDocument();
    expect(posts).toHaveLength(0);
    await userEvent.click(screen.getByRole('button', { name: 'Отписаться' }));

    const dialog = screen.getByRole('dialog', { name: 'Отписаться от рассылки?' });
    expect(dialog).toHaveTextContent('lists.example.org');
    expect(posts).toHaveLength(0);
  });

  it('leaves the list when the reader confirms, and says so', async () => {
    show(message({ method: 'one_click', target: 'lists.example.org' }));
    await userEvent.click(screen.getByRole('button', { name: 'Отписаться' }));

    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Отписаться' }),
    );

    await waitFor(() =>
      expect(posts).toEqual([{ url: '/api/v1/messages/SU5CT1g.1.7/unsubscribe', body: null }]),
    );
    expect(
      await screen.findByText('Просьба об отписке отправлена', {
        selector: '[role="status"] *, [role="status"]',
      }),
    ).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Отписаться' })).not.toBeInTheDocument();
  });

  it('says, in words, that the list did not accept it, and lets the reader try again', async () => {
    answer = () =>
      json(
        { title: 'x', status: 502, code: 'unsubscribe_failed' },
        { status: 502, headers: { 'Content-Type': 'application/problem+json' } },
      );
    show(message({ method: 'one_click', target: 'lists.example.org' }));
    await userEvent.click(screen.getByRole('button', { name: 'Отписаться' }));

    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Отписаться' }),
    );

    expect(await screen.findByRole('alert')).toHaveTextContent('Рассылка не приняла отписку');
    expect(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Отписаться' }),
    ).toBeEnabled();
  });

  it('names the address when it will write a message in the reader’s name', async () => {
    show(message({ method: 'mail', target: 'leave@lists.example.org' }));

    await userEvent.click(screen.getByRole('button', { name: 'Отписаться' }));

    expect(screen.getByRole('dialog')).toHaveTextContent('leave@lists.example.org');
    expect(screen.getByRole('dialog')).toHaveTextContent('от вашего имени');
    expect(screen.getByRole('dialog')).toHaveTextContent('«unsubscribe»');
    expect(screen.getByRole('dialog')).toHaveTextContent('«Отправленных»');
  });

  it('says so when the copy of the mail could not be kept in "Sent"', async () => {
    answer = () => json({ method: 'mail', copy: 'failed' });
    show(message({ method: 'mail', target: 'leave@lists.example.org' }));
    await userEvent.click(screen.getByRole('button', { name: 'Отписаться' }));

    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Отписаться' }),
    );

    expect(await screen.findByText(/сохранить копию письма/)).toBeInTheDocument();
  });

  it('offers only a plain link, opened in a new tab without ties, when that is all the sender gives', () => {
    show(
      message({
        method: 'link',
        target: 'lists.example.org',
        link: 'https://lists.example.org/u/1',
      }),
    );

    const link = screen.getByRole('link', { name: 'Открыть страницу отписки' });
    expect(link).toHaveAttribute('href', 'https://lists.example.org/u/1');
    expect(link).toHaveAttribute('target', '_blank');
    expect(link).toHaveAttribute('rel', 'noopener noreferrer');
    expect(screen.queryByRole('button', { name: 'Отписаться' })).not.toBeInTheDocument();
  });
});
