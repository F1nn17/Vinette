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

beforeEach(() => {
  localStorage.clear();
  resetNotificationPreferencesForTests();
  FakeNotification.permission = 'default';
  FakeNotification.requestPermission.mockClear();
  vi.stubGlobal('Notification', FakeNotification);
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Response.json({ enabled: false, publicKey: null, devices: [] }, { status: 200 }),
    ),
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

  it('says so where the browser cannot show notifications', () => {
    vi.stubGlobal('Notification', undefined);
    render(<NotificationsCard />);

    expect(screen.getByText('Этот браузер не умеет показывать уведомления.')).toBeInTheDocument();
  });
});
