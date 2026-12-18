import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { resetCsrfToken } from '@/shared/api/client';
import { ToastProvider } from '@/shared/toast';
import { ComposeScreen } from './ComposeScreen';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

let urls: string[];
let undoSendSeconds: number;
let templates: { id: string; name: string; text: string }[];

beforeEach(() => {
  resetCsrfToken();
  urls = [];
  undoSendSeconds = 5;
  templates = [];
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      urls.push(`${init?.method ?? 'GET'} ${String(input)}`);
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/attachments')
        return Promise.resolve(
          json({ items: [], limits: { maxFileBytes: 1e6, maxTotalBytes: 1e6, maxFiles: 5 } }),
        );
      if (input === '/api/v1/drafts')
        return Promise.resolve(
          json({
            id: 'd1',
            messageId: 'm1',
            savedAt: '2026-11-18T14:41:00Z',
            previousRemoved: true,
          }),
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
            undoSendSeconds,
            replyTemplates: templates,
          }),
        );
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function open() {
  const router = createMemoryRouter(
    [
      { path: '/compose', element: <ComposeScreen address="user@example.com" /> },
      { path: '/mail/inbox', element: <p>inbox-screen</p> },
      { path: '/settings', element: <p>settings-screen</p> },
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

const sends = () => urls.filter((u) => u === 'POST /api/v1/messages');

async function fill(text = 'Body text', subject = 'Hello') {
  await userEvent.type(screen.getByLabelText('Кому'), 'anna@example.org{Enter}');
  await userEvent.type(screen.getByLabelText('Тема'), subject);
  await userEvent.click(await screen.findByRole('textbox', { name: 'Текст письма' }));
  await userEvent.keyboard(text);
}

describe('taking a sent message back', () => {
  it('holds the message for the chosen time, then sends it', async () => {
    const router = open();
    await fill();
    await waitFor(() => expect(urls).toContain('GET /api/v1/settings'));
    await screen.findByText(/Черновик сохранён в \d/, {}, { timeout: 4000 });

    vi.useFakeTimers();
    fireEvent.click(screen.getByRole('button', { name: 'Отправить' }));
    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });

    expect(
      screen.getByRole('button', { name: 'Отменить' }).closest('[role="status"]'),
    ).toHaveTextContent('Письмо отправится через 5 с');
    expect(sends()).toHaveLength(0);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000);
    });
    vi.useRealTimers();

    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));
    expect(sends()).toHaveLength(1);
  });

  it('gives the editor back on "Undo" and sends nothing', async () => {
    open();
    await fill();
    await screen.findByText(/Черновик сохранён в \d/, {}, { timeout: 4000 });

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Отменить' }));

    expect(
      await screen.findByText('Отправка отменена. Письмо можно править дальше.'),
    ).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Отменить' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Отправить' })).toBeEnabled();
    expect(screen.getByLabelText('Тема')).toHaveValue('Hello');
    expect(sends()).toHaveLength(0);
  });

  it('sends at once when the time to undo is zero', async () => {
    undoSendSeconds = 0;
    const router = open();
    await fill();
    await waitFor(() => expect(urls).toContain('GET /api/v1/settings'));

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));

    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));
    expect(sends()).toHaveLength(1);
  });
});

describe('a forgotten attachment', () => {
  beforeEach(() => {
    undoSendSeconds = 0;
  });

  it('asks before sending a text that speaks of an attachment when there is no file', async () => {
    open();
    await fill('Отправляю вложение с отчётом');
    await waitFor(() => expect(urls).toContain('GET /api/v1/settings'));

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));

    expect(await screen.findByText(/упомянуто вложение, но файла нет/)).toBeInTheDocument();
    expect(sends()).toHaveLength(0);
  });

  it('goes back to the editor on "Go back" and sends on "Send"', async () => {
    const router = open();
    await fill('Прикрепил файл');
    await waitFor(() => expect(urls).toContain('GET /api/v1/settings'));

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Вернуться' }));
    expect(screen.queryByText(/упомянуто вложение/)).not.toBeInTheDocument();
    expect(sends()).toHaveLength(0);

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(
      Array.from(dialog.querySelectorAll('button')).find((b) => b.textContent === 'Отправить')!,
    );

    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));
    expect(sends()).toHaveLength(1);
  });

  it('says nothing about a text that does not speak of a file', async () => {
    const router = open();
    await fill('Увидимся в пятницу');
    await waitFor(() => expect(urls).toContain('GET /api/v1/settings'));

    await userEvent.click(screen.getByRole('button', { name: 'Отправить' }));

    await waitFor(() => expect(router.state.location.pathname).toBe('/mail/inbox'));
  });
});

describe('reply templates in the editor', () => {
  it('puts the chosen template into the text', async () => {
    templates = [{ id: 'r1', name: 'Спасибо', text: 'Спасибо!\nС уважением' }];
    open();
    await userEvent.click(await screen.findByRole('textbox', { name: 'Текст письма' }));
    await userEvent.keyboard('Привет. ');
    await waitFor(() => expect(urls).toContain('GET /api/v1/settings'));
    await screen.findByRole('button', { name: 'Шаблон' });
    await waitFor(() => expect(screen.getByRole('button', { name: 'Шаблон' })).toBeEnabled());

    await userEvent.click(screen.getByRole('button', { name: 'Шаблон' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Спасибо' }));

    const editor = screen.getByRole('textbox', { name: 'Текст письма' });
    expect(editor).toHaveTextContent('Привет. Спасибо!С уважением');
  });

  it('points to the settings when there are no templates yet', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Шаблон' }));

    expect(screen.getByText('Шаблонов пока нет.')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Добавить шаблоны' })).toHaveAttribute(
      'href',
      '/settings',
    );
  });
});
