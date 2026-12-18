import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { TemplatesEditor } from './TemplatesEditor';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

type Item = { id: string; name: string; text: string };

let stored: Item[];
let patches: Record<string, unknown>[];
let refuse: boolean;

const settings = () => ({
  density: 'comfortable',
  language: null,
  labelColors: {},
  trustedImageSenders: [],
  signatures: [],
  replyTemplates: stored,
});

beforeEach(() => {
  resetCsrfToken();
  stored = [
    { id: 'r1', name: 'Thanks', text: 'Thank you!' },
    { id: 'r2', name: 'Later', text: 'I will answer soon.' },
  ];
  patches = [];
  refuse = false;
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/settings' && init?.method === 'PATCH') {
        patches.push(JSON.parse(String(init.body)) as Record<string, unknown>);
        if (refuse)
          return Promise.resolve(json({ code: 'bad_request', title: 'x' }, { status: 400 }));
        stored = (patches.at(-1)!.replyTemplates as Item[]).map((r, i) => ({
          ...r,
          id: r.id ?? `new${i}`,
        }));
        return Promise.resolve(json(settings()));
      }
      if (input === '/api/v1/settings') return Promise.resolve(json(settings()));
      return Promise.resolve(new Response(null, { status: 204 }));
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

function open() {
  render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <TemplatesEditor />
    </QueryClientProvider>,
  );
}

const names = () =>
  within(screen.getByRole('list', { name: 'Список шаблонов' }))
    .getAllByRole('button')
    .map((b) => b.textContent);

describe('TemplatesEditor', () => {
  it('lists the templates and shows the chosen one', async () => {
    open();

    expect(await screen.findByRole('list', { name: 'Список шаблонов' })).toBeInTheDocument();
    expect(names()).toEqual(['Thanks', 'Later']);
    expect(screen.getByLabelText('Название')).toHaveValue('Thanks');
    expect(screen.getByLabelText('Текст шаблона')).toHaveValue('Thank you!');
  });

  it('saves the whole list: kept ones with their ids, a new one without, a deleted one gone', async () => {
    open();
    await screen.findByRole('list', { name: 'Список шаблонов' });

    await userEvent.click(screen.getByRole('button', { name: 'Новый шаблон' }));
    await userEvent.type(screen.getByLabelText('Название'), 'Meeting');
    await userEvent.type(screen.getByLabelText('Текст шаблона'), 'See you at 10.');
    await userEvent.click(screen.getByRole('button', { name: 'Later' }));
    await userEvent.click(screen.getByRole('button', { name: 'Удалить шаблон' }));
    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(patches).toHaveLength(1));
    expect(patches[0]!.replyTemplates).toEqual([
      { id: 'r1', name: 'Thanks', text: 'Thank you!' },
      { id: null, name: 'Meeting', text: 'See you at 10.' },
    ]);
    expect(await screen.findByText('Шаблоны сохранены.')).toBeInTheDocument();
  });

  it('will not save a template without a name', async () => {
    open();
    await screen.findByRole('list', { name: 'Список шаблонов' });

    await userEvent.click(screen.getByRole('button', { name: 'Новый шаблон' }));

    expect(screen.getByText('У каждого шаблона должно быть название.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Сохранить' })).toBeDisabled();
  });

  it('says what went wrong when the save is refused', async () => {
    refuse = true;
    open();
    await screen.findByRole('list', { name: 'Список шаблонов' });

    await userEvent.click(screen.getByRole('button', { name: 'Сохранить' }));

    expect(await screen.findByRole('alert')).toBeInTheDocument();
  });

  it('invites to make the first template when there are none', async () => {
    stored = [];
    open();

    expect(await screen.findByText('Шаблонов пока нет. Создайте первый.')).toBeInTheDocument();
  });
});
