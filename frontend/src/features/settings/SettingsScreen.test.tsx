import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import i18n from '@/shared/i18n';
import { LanguageSync } from './LanguageSync';
import { SettingsScreen } from './SettingsScreen';

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' }, ...init });

interface State {
  settings: {
    density: string;
    language: string | null;
    labelColors: Record<string, string>;
    trustedImageSenders: string[];
    signatures: unknown[];
    undoSendSeconds?: number;
    replyTemplates?: unknown[];
  };
  patches: Record<string, unknown>[];
  fail?: boolean;
}

let canChangePassword = false;

function mockApi(overrides: Partial<State['settings']> = {}): State {
  const state: State = {
    settings: {
      density: 'comfortable',
      language: null,
      labelColors: {},
      trustedImageSenders: ['anna@example.org', 'bob@example.org'],
      signatures: [],
      ...overrides,
    },
    patches: [],
  };
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>((input, init) => {
      const url = String(input);
      if (url === '/api/v1/csrf') return Promise.resolve(json({ token: 't' }));
      if (url === '/api/v1/folders') return Promise.resolve(json({ folders: [] }));
      if (url === '/api/v1/auth/sessions') return Promise.resolve(json({ items: [] }));
      if (url === '/api/v1/me')
        return Promise.resolve(json({ address: 'alice@example.org', canChangePassword }));
      if (url === '/api/v1/settings') {
        if (init?.method === 'PATCH') {
          const body = JSON.parse(String(init.body)) as Record<string, string | number | null>;
          state.patches.push(body);
          if (state.fail)
            return Promise.resolve(json({ code: 'internal_error', title: 'x' }, { status: 500 }));
          if (body.density) state.settings.density = String(body.density);
          if (typeof body.undoSendSeconds === 'number')
            state.settings.undoSendSeconds = body.undoSendSeconds;
          if (body.language !== null && body.language !== undefined)
            state.settings.language = String(body.language) || null;
          if (body.untrustImagesFrom)
            state.settings.trustedImageSenders = state.settings.trustedImageSenders.filter(
              (a) => a !== body.untrustImagesFrom,
            );
        }
        return Promise.resolve(json(state.settings));
      }
      return Promise.resolve(json({ code: 'not_found' }, { status: 404 }));
    }),
  );
  return state;
}

function show() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <LanguageSync />
      <SettingsScreen />
    </QueryClientProvider>,
  );
}

afterEach(async () => {
  canChangePassword = false;
  localStorage.clear();
  vi.unstubAllGlobals();
  await i18n.changeLanguage('ru');
});

describe('SettingsScreen', () => {
  afterEach(() => {
    localStorage.clear();
    document.documentElement.removeAttribute('data-theme');
  });

  it('offers the password only where the installation lets the user change it', async () => {
    mockApi();
    const { unmount } = show();
    await screen.findByRole('heading', { name: 'Внешний вид' });
    expect(screen.queryByRole('heading', { name: 'Пароль' })).not.toBeInTheDocument();
    unmount();

    canChangePassword = true;
    mockApi();
    show();
    expect(await screen.findByRole('heading', { name: 'Пароль' })).toBeInTheDocument();
  });

  it('shows what is chosen now (and speaks the chosen language)', async () => {
    mockApi({ density: 'compact', language: 'en' });
    show();

    expect(await screen.findByRole('button', { name: 'Compact' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
    expect(screen.getByRole('button', { name: 'Comfortable' })).toHaveAttribute(
      'aria-pressed',
      'false',
    );
    expect(screen.getByRole('combobox', { name: 'Language' })).toHaveValue('en-US');
    expect(screen.getByRole('heading', { level: 2, name: 'Signatures' })).toBeInTheDocument();
  });

  it('switches the theme at once and keeps it in this browser', async () => {
    mockApi();
    show();
    await screen.findByRole('heading', { name: 'Внешний вид' });

    await userEvent.click(screen.getByRole('button', { name: 'Тёмная' }));

    expect(document.documentElement).toHaveAttribute('data-theme', 'dark');
    expect(localStorage.getItem('vinette-theme')).toBe('dark');
    expect(screen.getByRole('button', { name: 'Тёмная' })).toHaveAttribute('aria-pressed', 'true');

    await userEvent.click(screen.getByRole('button', { name: 'Как в системе' }));

    expect(document.documentElement).not.toHaveAttribute('data-theme');
    expect(localStorage.getItem('vinette-theme')).toBeNull();
  });

  it('saves the density at once and shows it at once', async () => {
    const state = mockApi();
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: 'Компактная' }));

    expect(screen.getByRole('button', { name: 'Компактная' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
    await waitFor(() =>
      expect(state.patches).toEqual([{ density: 'compact', language: null, labelColors: null }]),
    );
  });

  it('chooses how long a sent message can be taken back and saves it at once', async () => {
    const state = mockApi({ undoSendSeconds: 10 });
    const user = userEvent.setup();
    show();

    const group = within(await screen.findByRole('group', { name: 'Время на отмену отправки' }));
    expect(group.getByRole('button', { name: '10 с' })).toHaveAttribute('aria-pressed', 'true');
    await user.click(group.getByRole('button', { name: '30 с' }));

    expect(group.getByRole('button', { name: '30 с' })).toHaveAttribute('aria-pressed', 'true');
    await waitFor(() => expect(state.patches.at(-1)).toMatchObject({ undoSendSeconds: 30 }));
    await user.click(group.getByRole('button', { name: 'Сразу' }));
    await waitFor(() => expect(state.patches.at(-1)).toMatchObject({ undoSendSeconds: 0 }));
  });

  it('changes the language at once, saves it, and "same as the browser" saves an empty one', async () => {
    const state = mockApi();
    const user = userEvent.setup();
    show();

    await user.selectOptions(await screen.findByRole('combobox', { name: 'Язык' }), 'en-US');

    expect(i18n.language).toBe('en-US');
    await waitFor(() =>
      expect(state.patches.at(-1)).toMatchObject({ language: 'en-US', density: null }),
    );
    expect(await screen.findByRole('combobox', { name: 'Language' })).toHaveValue('en-US');

    await user.selectOptions(screen.getByRole('combobox', { name: 'Language' }), '');

    await waitFor(() => expect(state.patches.at(-1)).toMatchObject({ language: '' }));
  });

  it('puts the choice back and says so when the server refuses', async () => {
    const state = mockApi();
    state.fail = true;
    const user = userEvent.setup();
    show();

    await user.click(await screen.findByRole('button', { name: 'Компактная' }));

    await waitFor(() =>
      expect(screen.getByRole('button', { name: 'Обычная' })).toHaveAttribute(
        'aria-pressed',
        'true',
      ),
    );
    expect(await screen.findByRole('alert')).toBeInTheDocument();
  });

  it('lists the senders whose pictures are shown and takes one off', async () => {
    const state = mockApi();
    const user = userEvent.setup();
    show();

    const list = await screen.findByRole('list', { name: 'Картинки в письмах' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);

    await user.click(
      within(list).getByRole('button', {
        name: 'Больше не показывать картинки от anna@example.org',
      }),
    );

    await waitFor(() =>
      expect(state.patches.at(-1)).toMatchObject({ untrustImagesFrom: 'anna@example.org' }),
    );
    await waitFor(() =>
      expect(
        within(screen.getByRole('list', { name: 'Картинки в письмах' })).getAllByRole('listitem'),
      ).toHaveLength(1),
    );
  });

  it('says so when no sender is trusted', async () => {
    mockApi({ trustedImageSenders: [] });
    show();

    expect(await screen.findByText(/Пока таких отправителей нет/)).toBeInTheDocument();
  });
});
