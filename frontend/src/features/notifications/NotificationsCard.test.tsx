import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render as plainRender, screen } from '@testing-library/react';
import type { ReactElement } from 'react';
import userEvent from '@testing-library/user-event';
import { NotificationsCard } from './NotificationsCard';
import { DETAILS_KEY, ENABLED_KEY, resetNotificationPreferencesForTests } from './preferences';

function render(ui: ReactElement) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return plainRender(<QueryClientProvider client={client}>{ui}</QueryClientProvider>);
}

class FakeNotification {
  static permission: NotificationPermission = 'default';
  static requestPermission = vi.fn(async () => FakeNotification.permission);
}

const folder = (path: string, role: string) => ({
  path,
  name: path,
  parentPath: null,
  role,
  canContainMessages: true,
  total: 0,
  unread: 0,
  subscribed: true,
  scope: 'personal',
  rights: null,
  canWrite: true,
});

let FOLDERS = [folder('INBOX', 'inbox'), folder('Sent', 'sent'), folder('Работа', 'other')];
let chosen: string[] = ['INBOX'];
const patches: string[][] = [];

beforeEach(() => {
  FOLDERS = [folder('INBOX', 'inbox'), folder('Sent', 'sent'), folder('Работа', 'other')];
  localStorage.clear();
  resetNotificationPreferencesForTests();
  FakeNotification.permission = 'default';
  FakeNotification.requestPermission.mockClear();
  vi.stubGlobal('Notification', FakeNotification);
  patches.length = 0;
  chosen = ['INBOX'];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
      const path = String(url instanceof Request ? url.url : url);
      if (path.includes('/api/v1/folders')) return Response.json({ folders: FOLDERS });
      if (path.includes('/api/v1/csrf')) return Response.json({ token: 'x' });
      if (path.includes('/api/v1/settings')) {
        if (init?.method === 'PATCH') {
          const body = JSON.parse(String(init.body)) as { notificationFolders: string[] };
          patches.push(body.notificationFolders);
          chosen = body.notificationFolders;
        }
        return Response.json({ notificationFolders: chosen });
      }
      return Response.json({ enabled: false, publicKey: null, devices: [] });
    }),
  );
});
afterEach(() => vi.unstubAllGlobals());

describe('NotificationsCard', () => {
  it('does not ask the browser for anything until the button is pressed', async () => {
    render(<NotificationsCard />);

    expect(FakeNotification.requestPermission).not.toHaveBeenCalled();
    expect(screen.getByText('Уведомления выключены.')).toBeInTheDocument();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();

    FakeNotification.permission = 'granted';
    await userEvent.click(screen.getByRole('button', { name: 'Включить уведомления' }));

    expect(FakeNotification.requestPermission).toHaveBeenCalledOnce();
    expect(localStorage.getItem(ENABLED_KEY)).toBe('1');
    expect(screen.getByText('Уведомления включены.')).toBeInTheDocument();
  });

  it('stays off when the user refuses in the browser, and says what to do when it is blocked', async () => {
    FakeNotification.permission = 'denied';
    render(<NotificationsCard />);

    expect(screen.getByRole('status')).toHaveTextContent('Браузер запретил уведомления');
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
    expect(localStorage.getItem(ENABLED_KEY)).toBeNull();
  });

  it('keeps the sender and the subject out of the notification until the box is checked, and can be turned off', async () => {
    FakeNotification.permission = 'granted';
    localStorage.setItem(ENABLED_KEY, '1');
    render(<NotificationsCard />);
    const user = userEvent.setup();

    const box = screen.getByRole('checkbox', { name: 'Показывать отправителя и тему' });
    expect(box).not.toBeChecked();
    await user.click(box);
    expect(localStorage.getItem(DETAILS_KEY)).toBe('1');

    await user.click(screen.getByRole('button', { name: 'Выключить уведомления' }));
    expect(localStorage.getItem(ENABLED_KEY)).toBe('0');
    expect(screen.getByRole('button', { name: 'Включить уведомления' })).toBeInTheDocument();
  });

  it('offers the folders for notifications with the inbox ticked, and saves another one', async () => {
    FakeNotification.permission = 'granted';
    render(<NotificationsCard />);
    const user = userEvent.setup();

    expect(await screen.findByRole('checkbox', { name: 'Входящие' })).toBeChecked();
    expect(screen.queryByRole('checkbox', { name: 'Отправленные' })).not.toBeInTheDocument();
    const work = screen.getByRole('checkbox', { name: 'Работа' });
    expect(work).not.toBeChecked();
    await user.click(work);

    await vi.waitFor(() => expect(patches).toEqual([['INBOX', 'Работа']]));
  });

  it('lets no more than ten folders be ticked, and says why', async () => {
    FakeNotification.permission = 'granted';
    const many = Array.from({ length: 11 }, (_, i) => folder(`F${i}`, 'other'));
    FOLDERS = many;
    chosen = many.slice(0, 10).map((f) => f.path);
    render(<NotificationsCard />);

    expect(await screen.findByRole('checkbox', { name: 'F10' })).toBeDisabled();
    expect(screen.getByRole('checkbox', { name: 'F0' })).toBeEnabled();
    expect(screen.getByText('Можно отметить не больше 10 папок.')).toBeInTheDocument();
  });

  it('says so where the browser cannot show notifications', () => {
    vi.stubGlobal('Notification', undefined);
    render(<NotificationsCard />);

    expect(screen.getByText('Этот браузер не умеет показывать уведомления.')).toBeInTheDocument();
  });
});
