import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { AddAccountDialog } from './AddAccountDialog';

const servers = [
  { id: 'one', name: 'Рабочая почта' },
  { id: 'two', name: 'Домашняя почта' },
];

function show(onAdded = vi.fn()) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <QueryClientProvider client={queryClient}>
      <AddAccountDialog servers={servers} onClose={() => undefined} onAdded={onAdded} />
    </QueryClientProvider>,
  );
  return onAdded;
}

const reply = (status: number, body: unknown) =>
  vi.fn<typeof fetch>((input) =>
    Promise.resolve(
      String(input) === '/api/v1/csrf'
        ? new Response(JSON.stringify({ token: 't' }), {
            headers: { 'Content-Type': 'application/json' },
          })
        : new Response(JSON.stringify(body), {
            status,
            headers: { 'Content-Type': 'application/json' },
          }),
    ),
  );

describe('AddAccountDialog', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('asks for the service, the address and the password; the button waits for the last two', async () => {
    const user = userEvent.setup();
    show();

    expect(screen.getByRole('combobox', { name: 'Почтовая служба' })).toHaveValue('one');
    const add = screen.getByRole('button', { name: 'Добавить' });
    expect(add).toBeDisabled();

    await user.type(screen.getByLabelText('Адрес ящика или логин'), 'bob');
    await user.type(screen.getByLabelText('Пароль'), 'secret');

    expect(add).toBeEnabled();
  });

  it('sends the choice to the application and reports the added mailbox', async () => {
    const mock = reply(201, {
      handle: 'h1',
      serverId: 'two',
      serverName: 'Домашняя почта',
      address: 'bob',
      connectedAt: '2026-12-19T00:00:00Z',
    });
    vi.stubGlobal('fetch', mock);
    const user = userEvent.setup();
    const onAdded = show();

    await user.selectOptions(screen.getByRole('combobox'), 'two');
    await user.type(screen.getByLabelText('Адрес ящика или логин'), 'bob');
    await user.type(screen.getByLabelText('Пароль'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Добавить' }));

    await waitFor(() => expect(onAdded).toHaveBeenCalled());
    const post = mock.mock.calls.find(([url]) => String(url) === '/api/v1/accounts');
    expect(JSON.parse(String(post?.[1]?.body))).toEqual({
      serverId: 'two',
      login: 'bob',
      password: 'secret',
    });
  });

  it('says in plain words that the mailbox refused, empties the password and does not sign the user out', async () => {
    vi.stubGlobal('fetch', reply(401, { code: 'account_rejected', title: 'x' }));
    const user = userEvent.setup();
    const onAdded = show();

    await user.type(screen.getByLabelText('Адрес ящика или логин'), 'bob');
    await user.type(screen.getByLabelText('Пароль'), 'wrong');
    await user.click(screen.getByRole('button', { name: 'Добавить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('не принял адрес или пароль');
    expect(screen.getByLabelText('Пароль')).toHaveValue('');
    expect(onAdded).not.toHaveBeenCalled();
  });

  it('tells that a mailbox with a second sign-in step is not added here, and what to do', async () => {
    vi.stubGlobal('fetch', reply(403, { code: 'account_two_factor', title: 'x' }));
    const user = userEvent.setup();
    const onAdded = show();

    await user.type(screen.getByLabelText('Адрес ящика или логин'), 'bob');
    await user.type(screen.getByLabelText('Пароль'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Добавить' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Войдите в него отдельно');
    expect(onAdded).not.toHaveBeenCalled();
  });
});
