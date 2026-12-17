import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { FoldersEditor } from './FoldersEditor';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

const f = (path: string, over: Record<string, unknown> = {}) => ({
  path,
  name: path.split('.').at(-1),
  parentPath: path.includes('.') ? path.split('.').slice(0, -1).join('.') : null,
  role: 'other',
  canContainMessages: true,
  total: 3,
  unread: 0,
  subscribed: true,
  ...over,
});

let calls: { method: string; url: string; body: unknown }[];
let reply: { status: number; body: unknown } | null;

beforeEach(() => {
  resetCsrfToken();
  calls = [];
  reply = null;
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/folders' && (init?.method ?? 'GET') === 'GET')
        return Promise.resolve(
          json({
            folders: [
              f('INBOX', { role: 'inbox', unread: 2, name: 'INBOX' }),
              f('Sent', { role: 'sent' }),
              f('Projects'),
              f('Projects.Old', { subscribed: false }),
            ],
          }),
        );
      calls.push({
        method: init?.method ?? 'GET',
        url: input,
        body: init?.body ? JSON.parse(String(init.body)) : undefined,
      });
      if (reply) return Promise.resolve(json(reply.body, { status: reply.status }));
      if (init?.method === 'DELETE') return Promise.resolve(new Response(null, { status: 204 }));
      return Promise.resolve(json({ path: 'X', marked: 2 }));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <FoldersEditor />
    </QueryClientProvider>,
  );
}

describe('FoldersEditor', () => {
  it('lists the tree, marks the hidden folder and offers changes only for own folders', async () => {
    open();

    const list = await screen.findByRole('list', { name: 'Папки' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(4);
    expect(within(list).getByText('скрыта')).toBeInTheDocument();
    expect(
      screen.getByRole('button', { name: /Переименовать или переместить «Projects»/ }),
    ).toBeVisible();
    expect(
      screen.queryByRole('button', { name: /Переименовать или переместить «Входящие»/ }),
    ).toBeNull();
    expect(screen.queryByRole('button', { name: /Удалить «Входящие»/ })).toBeNull();
    // A folder with folders inside cannot be deleted; the one inside it can.
    expect(screen.queryByRole('button', { name: 'Удалить «Projects»' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Удалить «Old»' })).toBeVisible();
  });

  it('creates a folder inside another', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Новая папка' }));

    const dialog = screen.getByRole('dialog');
    await userEvent.type(within(dialog).getByLabelText('Название'), '  Clients ');
    await userEvent.selectOptions(within(dialog).getByLabelText('Внутри'), 'Projects');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Создать' }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({
      method: 'POST',
      url: '/api/v1/folders',
      body: { name: 'Clients', parent: 'Projects' },
    });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('does not send a name the server would refuse', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Новая папка' }));

    await userEvent.type(screen.getByLabelText('Название'), 'a/b');
    await userEvent.click(screen.getByRole('button', { name: 'Создать' }));

    expect(await screen.findByText(/нельзя использовать/)).toBeInTheDocument();
    expect(calls).toHaveLength(0);
  });

  it('offers no parent inside the folder itself when moving it', async () => {
    open();
    await userEvent.click(
      await screen.findByRole('button', { name: /Переименовать или переместить «Projects»/ }),
    );

    const options = within(screen.getByLabelText('Внутри')).getAllByRole('option');
    expect(options.map((o) => o.textContent)).toEqual(['На верхнем уровне']);
  });

  it('renames a folder and sends only what changed', async () => {
    open();
    await userEvent.click(
      await screen.findByRole('button', { name: /Переименовать или переместить «Projects»/ }),
    );

    const name = screen.getByLabelText('Название');
    await userEvent.clear(name);
    await userEvent.type(name, 'Work');
    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: 'PATCH', url: '/api/v1/folders/Projects' });
    expect(calls[0]!.body).toEqual({ name: 'Work', parent: null, subscribed: null });
  });

  it('deletes only after a confirmation', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Удалить «Old»' }));

    expect(calls).toHaveLength(0);
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText(/навсегда/)).toBeInTheDocument();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Удалить папку' }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: 'DELETE', url: '/api/v1/folders/Projects.Old' });
  });

  it('hides a folder from the sidebar and shows a hidden one again', async () => {
    open();

    await userEvent.click(await screen.findByRole('button', { name: /Показать «Old»/ }));
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]!.body).toEqual({ name: null, parent: null, subscribed: true });
  });

  it('marks the unread mail of a folder as read', async () => {
    open();

    await userEvent.click(await screen.findByRole('button', { name: /Отметить всё в «Входящие»/ }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: 'POST', url: '/api/v1/folders/INBOX/read' });
  });

  it('says in words that the name is taken', async () => {
    reply = { status: 409, body: { code: 'folder_exists', title: 'x' } };
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Новая папка' }));

    await userEvent.type(screen.getByLabelText('Название'), 'Projects');
    await userEvent.click(screen.getByRole('button', { name: 'Создать' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Папка с таким названием уже есть');
  });
});
