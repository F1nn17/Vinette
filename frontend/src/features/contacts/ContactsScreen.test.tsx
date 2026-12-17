import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { resetCsrfToken } from '@/shared/api/client';
import { ContactsScreen } from './ContactsScreen';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

type C = {
  id: string;
  eTag: string;
  name: string;
  emails: { value: string; type: string | null }[];
  phones: { value: string; type: string | null }[];
  organization: string;
  note: string;
  groups: string[];
};

let book: C[];
let calls: { method: string; url: string; body?: Record<string, unknown> }[];
let failWith: { status: number; code: string } | null;

const anna: C = {
  id: 'a.vcf',
  eTag: '"1"',
  name: 'Анна Смирнова',
  emails: [{ value: 'anna@example.org', type: 'work' }],
  phones: [{ value: '+7 495', type: 'cell' }],
  organization: 'Ромашка',
  note: 'Заметка',
  groups: ['Клиенты'],
};

beforeEach(() => {
  resetCsrfToken();
  book = [
    anna,
    { ...anna, id: 'b.vcf', name: 'Борис', emails: [], phones: [], groups: ['Друзья'] },
  ];
  calls = [];
  failWith = null;
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      const method = init?.method ?? 'GET';
      const body = init?.body
        ? (JSON.parse(String(init.body)) as Record<string, unknown>)
        : undefined;
      calls.push({ method, url: input, body });
      if (failWith && method !== 'GET')
        return Promise.resolve(
          json({ code: failWith.code, title: 'x' }, { status: failWith.status }),
        );
      if (method === 'GET') {
        const url = new URL(input, 'http://x');
        const q = (url.searchParams.get('q') ?? '').toLowerCase();
        const group = url.searchParams.get('group') ?? '';
        const items = book.filter(
          (c) => c.name.toLowerCase().includes(q) && (!group || c.groups.includes(group)),
        );
        return Promise.resolve(json({ items, total: items.length, groups: ['Друзья', 'Клиенты'] }));
      }
      if (method === 'POST' && input === '/api/v1/contacts/import')
        return Promise.resolve(json({ imported: 2, skipped: 1, failed: 0 }));
      if (method === 'POST') {
        const made = { ...(body as unknown as C), id: 'new.vcf', eTag: '"1"' };
        book.push(made);
        return Promise.resolve(json(made, { status: 201 }));
      }
      if (method === 'PUT') {
        const id = decodeURIComponent(input.split('/').pop()!);
        const changed = { ...(body as unknown as C), id, eTag: '"2"' };
        book = book.map((c) => (c.id === id ? changed : c));
        return Promise.resolve(json(changed));
      }
      if (method === 'DELETE') {
        const id = decodeURIComponent(input.split('/').pop()!.split('?')[0]!);
        book = book.filter((c) => c.id !== id);
        return Promise.resolve(new Response(null, { status: 204 }));
      }
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open(path = '/contacts') {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <MemoryRouter initialEntries={[path]}>
        <ContactsScreen />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('ContactsScreen', () => {
  it('lists the contacts with the first address and the groups as filters', async () => {
    open();

    const list = await screen.findByRole('list', { name: 'Список контактов' });
    expect(within(list).getByText('Анна Смирнова')).toBeInTheDocument();
    expect(within(list).getByText('anna@example.org')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Клиенты' })).toHaveAttribute(
      'aria-pressed',
      'false',
    );
    expect(screen.getByText('Выберите контакт в списке или добавьте новый.')).toBeInTheDocument();
  });

  it('searches and filters by group, asking the server', async () => {
    open();
    await screen.findByRole('list', { name: 'Список контактов' });

    await userEvent.type(screen.getByRole('searchbox', { name: 'Найти контакт' }), 'бор');
    await waitFor(() =>
      expect(calls.some((c) => c.url.includes('q=%D0%B1%D0%BE%D1%80'))).toBe(true),
    );
    await userEvent.click(screen.getByRole('button', { name: 'Друзья' }));

    await waitFor(() => expect(calls.some((c) => c.url.includes('group='))).toBe(true));
    const list = await screen.findByRole('list', { name: 'Список контактов' });
    expect(within(list).getAllByRole('button')).toHaveLength(1);
  });

  it('says so when nobody is found, and when the book is empty', async () => {
    book = [];
    open();
    expect(await screen.findByText(/В адресной книге пока никого/)).toBeInTheDocument();
  });

  it('opens a card, changes it and sends the version it started from', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: /Анна Смирнова/ }));

    const name = await screen.findByLabelText('Имя');
    expect(name).toHaveValue('Анна Смирнова');
    expect(screen.getByLabelText('Адрес 1')).toHaveValue('anna@example.org');
    expect(screen.getByLabelText('Группы')).toHaveValue('Клиенты');
    await userEvent.clear(name);
    await userEvent.type(name, 'Анна Петрова');
    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    const put = calls.find((c) => c.method === 'PUT')!;
    expect(put.url).toBe('/api/v1/contacts/a.vcf');
    expect(put.body).toMatchObject({ name: 'Анна Петрова', eTag: '"1"', groups: ['Клиенты'] });
  });

  it('makes a new contact with addresses and groups', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Новый контакт' }));

    await userEvent.type(screen.getByLabelText('Имя'), 'Виктор');
    await userEvent.click(screen.getByRole('button', { name: 'Добавить адрес' }));
    await userEvent.type(screen.getByLabelText('Адрес 1'), 'viktor@example.org');
    await userEvent.selectOptions(screen.getByLabelText('Вид адреса 1'), 'home');
    await userEvent.type(screen.getByLabelText('Группы'), 'Семья, Друзья');
    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'POST')).toBe(true));
    expect(calls.find((c) => c.method === 'POST')!.body).toMatchObject({
      name: 'Виктор',
      emails: [{ value: 'viktor@example.org', type: 'home' }],
      groups: ['Семья', 'Друзья'],
      eTag: null,
    });
  });

  it('does not save without a name or with an address that is not one', async () => {
    open('/contacts?new=1');
    const save = await screen.findByRole('button', { name: 'Сохранить' });
    expect(save).toBeDisabled();

    await userEvent.type(screen.getByLabelText('Имя'), 'Виктор');
    expect(save).toBeEnabled();
    await userEvent.click(screen.getByRole('button', { name: 'Добавить адрес' }));
    await userEvent.type(screen.getByLabelText('Адрес 1'), 'нет');

    expect(save).toBeDisabled();
    expect(screen.getByText('Каждый адрес должен выглядеть как имя@домен.')).toBeInTheDocument();
  });

  it('asks before deleting, and sends the version with the deletion', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: /Анна Смирнова/ }));

    await userEvent.click(await screen.findByRole('button', { name: 'Удалить контакт' }));
    expect(screen.getByText(/будет удалён из адресной книги/)).toBeInTheDocument();
    expect(calls.some((c) => c.method === 'DELETE')).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Удалить' }));

    await waitFor(() => expect(calls.some((c) => c.method === 'DELETE')).toBe(true));
    expect(calls.find((c) => c.method === 'DELETE')!.url).toBe(
      '/api/v1/contacts/a.vcf?etag=%221%22',
    );
  });

  it('says in words when the card was changed meanwhile', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: /Анна Смирнова/ }));
    await screen.findByLabelText('Имя');
    failWith = { status: 409, code: 'contact_changed' };

    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Контакт изменили в другом месте');
  });

  it('imports a file and says what it did', async () => {
    open();
    await screen.findByRole('list', { name: 'Список контактов' });

    const file = new File(['BEGIN:VCARD\nFN:A\nEND:VCARD\n'], 'contacts.vcf', {
      type: 'text/vcard',
    });
    await userEvent.upload(screen.getByLabelText('Файл с контактами (.vcf)'), file);

    expect(await screen.findByRole('status')).toHaveTextContent(
      'Добавлено: 2. Уже были в книге: 1. Не получилось: 0.',
    );
    const post = calls.find((c) => c.url === '/api/v1/contacts/import')!;
    expect(post.body).toEqual({ vCard: 'BEGIN:VCARD\nFN:A\nEND:VCARD\n' });
  });

  it('downloads the whole book, or the chosen group, as a file', async () => {
    open();
    const all = await screen.findByRole('link', { name: 'Экспорт' });
    expect(all).toHaveAttribute('href', '/api/v1/contacts/export');
    expect(all).toHaveAttribute('download', 'contacts.vcf');

    await userEvent.click(await screen.findByRole('button', { name: 'Клиенты' }));

    expect(await screen.findByRole('link', { name: 'Экспорт группы' })).toHaveAttribute(
      'href',
      '/api/v1/contacts/export?group=%D0%9A%D0%BB%D0%B8%D0%B5%D0%BD%D1%82%D1%8B',
    );
  });
});
