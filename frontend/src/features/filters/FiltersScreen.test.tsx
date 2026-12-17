import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { resetCsrfToken } from '@/shared/api/client';
import { FiltersScreen } from './FiltersScreen';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

const rule = {
  name: 'Рассылка',
  enabled: true,
  matchAll: true,
  conditions: [{ field: 'from', header: null, operator: 'contains', value: 'news@example.org' }],
  actions: [{ type: 'moveTo', value: 'News' }],
  stop: false,
};

let state: Record<string, unknown>;
let puts: { url: string; body: Record<string, unknown> }[];
let refuse: { status: number; code: string } | null;

const base = () => ({
  rules: [rule],
  vacation: { enabled: false, subject: '', text: '', days: 7, startsAt: null, endsAt: null },
  forwarding: { enabled: false, address: '', keepCopy: true },
  foreign: null,
  allowForwarding: true,
});

beforeEach(() => {
  resetCsrfToken();
  state = base();
  puts = [];
  refuse = null;
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string, init?: RequestInit) => {
      if (input === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (input === '/api/v1/folders')
        return Promise.resolve(
          json({
            folders: [
              {
                path: 'News',
                name: 'News',
                role: 'other',
                canContainMessages: true,
                total: 0,
                unread: 0,
                subscribed: true,
                parentPath: null,
              },
            ],
          }),
        );
      if (input === '/api/v1/filters' && (init?.method ?? 'GET') === 'GET')
        return Promise.resolve(json(state));
      if (input.startsWith('/api/v1/filters/') && init?.method === 'PUT') {
        const body = JSON.parse(String(init.body)) as Record<string, unknown>;
        puts.push({ url: input, body });
        if (refuse)
          return Promise.resolve(
            json({ code: refuse.code, title: 'x' }, { status: refuse.status }),
          );
        if (input.endsWith('/rules')) state = { ...state, rules: body.rules };
        if (input.endsWith('/vacation')) state = { ...state, vacation: body };
        if (input.endsWith('/forwarding'))
          state = {
            ...state,
            forwarding: { enabled: body.enabled, address: body.address, keepCopy: body.keepCopy },
          };
        return Promise.resolve(json(state));
      }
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
      <FiltersScreen />
    </QueryClientProvider>,
  );
}

describe('FiltersScreen: rules', () => {
  it('lists the rules with what each does', async () => {
    open();

    const list = await screen.findByRole('list', { name: 'Правила' });
    expect(within(list).getByText(/news@example.org/)).toBeInTheDocument();
    expect(screen.getByRole('checkbox', { name: 'Рассылка' })).toBeChecked();
  });

  it('adds a rule through the window and sends the whole list', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Добавить правило' }));

    const dialog = screen.getByRole('dialog');
    await userEvent.type(within(dialog).getByLabelText('Название правила'), 'Счета');
    await userEvent.type(within(dialog).getByLabelText('Текст'), 'invoice');
    await userEvent.selectOptions(within(dialog).getByLabelText('Папка'), 'News');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Сохранить правило' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    const rules = puts[0]!.body.rules as {
      name: string;
      conditions: { value: string }[];
      actions: { value: string }[];
    }[];
    expect(puts[0]!.url).toBe('/api/v1/filters/rules');
    expect(rules.map((r) => r.name)).toEqual(['Рассылка', 'Счета']);
    expect(rules[1]!.conditions[0]!.value).toBe('invoice');
    expect(rules[1]!.actions[0]!.value).toBe('News');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('does not send a rule that is not complete', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Добавить правило' }));

    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Сохранить правило' }),
    );

    expect(await screen.findByText('Назовите правило.')).toBeInTheDocument();
    expect(puts).toHaveLength(0);
  });

  it('switches a rule off at once', async () => {
    open();

    await userEvent.click(await screen.findByRole('checkbox', { name: 'Рассылка' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    expect((puts[0]!.body.rules as { enabled: boolean }[])[0]!.enabled).toBe(false);
  });

  it('deletes a rule only after a confirmation', async () => {
    open();
    await userEvent.click(
      await screen.findByRole('button', { name: 'Удалить правило «Рассылка»' }),
    );

    expect(puts).toHaveLength(0);
    await userEvent.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Удалить правило' }),
    );

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]!.body.rules).toEqual([]);
  });

  it('says in words that the mail system did not accept the rules', async () => {
    refuse = { status: 400, code: 'filters_invalid' };
    open();

    await userEvent.click(await screen.findByRole('checkbox', { name: 'Рассылка' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'Почтовая система не приняла эти настройки',
    );
  });
});

describe('FiltersScreen: automatic reply', () => {
  it('saves the text, the days and the period as instants of the user’s days', async () => {
    open();
    const card = (await screen.findByRole('heading', { name: 'Автоответ' })).closest('section')!;

    await userEvent.click(within(card).getByRole('checkbox', { name: 'Отвечать автоматически' }));
    await userEvent.type(within(card).getByLabelText('Текст ответа'), 'Я в отпуске.');
    await userEvent.type(within(card).getByLabelText('С даты (весь день)'), '2026-12-20');
    await userEvent.type(within(card).getByLabelText('По дату включительно'), '2026-12-31');
    await userEvent.click(within(card).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    const body = puts[0]!.body as {
      enabled: boolean;
      text: string;
      days: number;
      startsAt: string;
      endsAt: string;
    };
    expect(puts[0]!.url).toBe('/api/v1/filters/vacation');
    expect(body).toMatchObject({ enabled: true, text: 'Я в отпуске.', days: 7 });
    expect(new Date(body.startsAt)).toEqual(new Date(2026, 11, 20));
    expect(new Date(body.endsAt)).toEqual(new Date(2027, 0, 1));
    expect(await within(card).findByText('Автоответ сохранён.')).toBeInTheDocument();
  });

  it('wants a text when it is on, and a period that does not end before it begins', async () => {
    open();
    const card = (await screen.findByRole('heading', { name: 'Автоответ' })).closest('section')!;

    await userEvent.click(within(card).getByRole('checkbox', { name: 'Отвечать автоматически' }));
    expect(within(card).getByRole('button', { name: 'Сохранить' })).toBeDisabled();
    expect(within(card).getByText('Напишите текст ответа.')).toBeInTheDocument();

    await userEvent.type(within(card).getByLabelText('Текст ответа'), 'x');
    await userEvent.type(within(card).getByLabelText('С даты (весь день)'), '2026-12-20');
    await userEvent.type(within(card).getByLabelText('По дату включительно'), '2026-12-10');
    expect(within(card).getByRole('button', { name: 'Сохранить' })).toBeDisabled();
    expect(within(card).getByText('Конец не может быть раньше начала.')).toBeInTheDocument();
  });
});

describe('FiltersScreen: forwarding', () => {
  it('asks for a confirmation that names the address, and only then saves', async () => {
    open();
    const card = (await screen.findByRole('heading', { name: 'Пересылка' })).closest('section')!;

    await userEvent.click(
      within(card).getByRole('checkbox', { name: 'Пересылать входящую почту' }),
    );
    await userEvent.type(within(card).getByLabelText('Отправлять на'), 'me@example.org');
    await userEvent.click(within(card).getByRole('button', { name: 'Сохранить' }));

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText(/me@example.org/)).toBeInTheDocument();
    expect(puts).toHaveLength(0);
    const confirm = within(dialog).getByRole('button', { name: 'Да, пересылать мою почту' });
    // Without the password there is nothing to send.
    expect(confirm).toBeDisabled();
    await userEvent.type(within(dialog).getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(confirm);

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]!.body).toEqual({
      enabled: true,
      address: 'me@example.org',
      keepCopy: true,
      confirmed: true,
      currentPassword: 'pw',
    });
  });

  it('says a wrong password in words and keeps the question open', async () => {
    refuse = { status: 400, code: 'wrong_password' };
    open();
    const card = (await screen.findByRole('heading', { name: 'Пересылка' })).closest('section')!;
    await userEvent.click(
      within(card).getByRole('checkbox', { name: 'Пересылать входящую почту' }),
    );
    await userEvent.type(within(card).getByLabelText('Отправлять на'), 'me@example.org');
    await userEvent.click(within(card).getByRole('button', { name: 'Сохранить' }));
    const dialog = screen.getByRole('dialog');
    await userEvent.type(within(dialog).getByLabelText('Ваш пароль'), 'bad');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Да, пересылать мою почту' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Пароль указан неверно.');
  });

  it('asks for the password when a rule sends mail on to a new address', async () => {
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Добавить правило' }));
    const dialog = screen.getByRole('dialog');
    await userEvent.type(within(dialog).getByLabelText('Название правила'), 'Копия');
    await userEvent.type(within(dialog).getByLabelText('Текст'), 'invoice');
    await userEvent.selectOptions(within(dialog).getByLabelText('Действие'), 'forwardCopy');
    await userEvent.type(within(dialog).getByLabelText('Адрес'), 'me@example.org');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Сохранить правило' }));

    // Nothing is sent until the password is given.
    const ask = await screen.findByRole('dialog', { name: 'Подтвердите паролем' });
    expect(puts).toHaveLength(0);
    await userEvent.type(within(ask).getByLabelText('Ваш пароль'), 'pw');
    await userEvent.click(within(ask).getByRole('button', { name: 'Сохранить правило' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]!.body.currentPassword).toBe('pw');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('does not ask for the password when no new address is sent to', async () => {
    state = {
      ...base(),
      rules: [
        rule,
        { ...rule, name: 'Копия', actions: [{ type: 'forwardCopy', value: 'old@example.org' }] },
      ],
    };
    open();

    await userEvent.click(await screen.findByRole('checkbox', { name: 'Рассылка' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]!.body).not.toHaveProperty('currentPassword');
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('turns forwarding off without a question', async () => {
    state = { ...base(), forwarding: { enabled: true, address: 'me@example.org', keepCopy: true } };
    open();
    const card = (await screen.findByRole('heading', { name: 'Пересылка' })).closest('section')!;

    await userEvent.click(
      within(card).getByRole('checkbox', { name: 'Пересылать входящую почту' }),
    );
    await userEvent.click(within(card).getByRole('button', { name: 'Сохранить' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(puts[0]!.body).toMatchObject({ enabled: false, confirmed: false });
  });

  it('says it is switched off when the administrator forbids it', async () => {
    state = { ...base(), allowForwarding: false };
    open();

    expect(await screen.findByText(/отключена вашим администратором/)).toBeInTheDocument();
    expect(screen.queryByLabelText('Отправлять на')).toBeNull();
  });
});

describe('FiltersScreen: a script made elsewhere', () => {
  it('shows it and offers nothing to change', async () => {
    state = {
      ...base(),
      rules: [],
      foreign: { name: 'hand', text: 'require ["fileinto"];\nfileinto "X";' },
    };
    open();

    expect(
      await screen.findByRole('heading', { name: 'Фильтры настроены не здесь' }),
    ).toBeInTheDocument();
    expect(screen.getByLabelText('Фильтры этого ящика')).toHaveTextContent('fileinto "X"');
    expect(screen.queryByRole('button', { name: 'Добавить правило' })).toBeNull();
  });
});
