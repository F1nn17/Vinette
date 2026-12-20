import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { FakeXhr } from '@/shared/api/fake-xhr';
import { resetCsrfToken } from '@/shared/api/client';
import { TransferCard } from './TransferCard';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

const folder = (path: string, role: string, canWrite = true) => ({
  path,
  name: path,
  parentPath: null,
  role,
  canContainMessages: true,
  total: 1,
  unread: 0,
  subscribed: true,
  scope: 'personal',
  rights: null,
  canWrite,
});

let restore: () => void;

beforeEach(() => {
  resetCsrfToken();
  restore = FakeXhr.install();
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/folders')
        return Promise.resolve(
          json({ folders: [folder('INBOX', 'inbox'), folder('Old mail', 'none')] }),
        );
      return Promise.resolve(json({}));
    }),
  );
});
afterEach(() => restore());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <TransferCard />
    </QueryClientProvider>,
  );
}

describe('TransferCard', () => {
  it('offers the chosen folder as one file and as a zip', async () => {
    open();
    await screen.findByRole('option', { name: 'Old mail' });

    await userEvent.selectOptions(screen.getByLabelText('Папка'), 'Old mail');

    expect(screen.getByRole('link', { name: 'Скачать одним файлом' })).toHaveAttribute(
      'href',
      '/api/v1/folders/Old%20mail/export?format=mbox',
    );
    expect(screen.getByRole('link', { name: 'Скачать zip с письмами' })).toHaveAttribute(
      'href',
      '/api/v1/folders/Old%20mail/export?format=zip',
    );
  });

  it('sends the chosen file into the folder and tells how many messages went in', async () => {
    open();
    await screen.findByRole('option', { name: 'Old mail' });
    await userEvent.selectOptions(screen.getByLabelText('Папка'), 'Old mail');

    const file = new File(['From a'], 'mail.mbox');
    await userEvent.upload(document.querySelector('input[type=file]')!, file);
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1));
    const xhr = FakeXhr.instances[0]!;

    expect(xhr.url).toBe('/api/v1/folders/Old%20mail/import');
    expect((xhr.rawBody as File).name).toBe('mail.mbox');
    xhr.answer(200, { imported: 3, skipped: 1, failed: 0 });

    expect(await screen.findByRole('status')).toHaveTextContent(
      'Добавлено: 3, пропущено: 1, не удалось прочитать: 0.',
    );
  });

  it('says in plain words why a file was refused', async () => {
    open();
    await screen.findByRole('option', { name: 'Old mail' });

    await userEvent.upload(
      document.querySelector('input[type=file]')!,
      new File(['hello'], 'notes.mbox'),
    );
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1));
    FakeXhr.instances[0]!.answer(400, {
      type: 'about:blank',
      title: 'No',
      status: 400,
      code: 'import_invalid',
    });

    expect(await screen.findByRole('alert')).toHaveTextContent('не похоже на файл с письмами');
  });

  it('says how many were already there and why an import stopped, and that it can be repeated', async () => {
    open();
    await screen.findByRole('option', { name: 'Old mail' });

    await userEvent.upload(
      document.querySelector('input[type=file]')!,
      new File(['From a'], 'mail.zip'),
    );
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1));
    FakeXhr.instances[0]!.answer(200, {
      imported: 2,
      skipped: 3,
      failed: 0,
      duplicates: 3,
      stopped: 'timeout',
    });

    const status = await screen.findByRole('status');
    expect(status).toHaveTextContent('Добавлено: 2, пропущено: 3, не удалось прочитать: 0.');
    expect(status).toHaveTextContent('Уже были в папке: 3.');
    expect(status).toHaveTextContent('загрузите тот же файл ещё раз');
  });

  it('asks to wait when the server is full', async () => {
    open();
    await screen.findByRole('option', { name: 'Old mail' });

    await userEvent.upload(
      document.querySelector('input[type=file]')!,
      new File(['From a'], 'mail.mbox'),
    );
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1));
    FakeXhr.instances[0]!.answer(503, {
      type: 'about:blank',
      title: 'Busy',
      status: 503,
      code: 'transfer_capacity',
    });

    expect(await screen.findByRole('alert')).toHaveTextContent('Подождите немного');
  });
});
