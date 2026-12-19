import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import { resetCsrfToken } from '@/shared/api/client';
import {
  resetNotificationPreferencesForTests,
  setNotificationPreferences,
} from '@/features/notifications/preferences';
import { CalendarRemindersHost } from './CalendarRemindersHost';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

class FakeNotification {
  static permission: NotificationPermission = 'granted';
}

let calls: string[];
let canUseCalendar: boolean;

beforeEach(() => {
  calls = [];
  canUseCalendar = true;
  localStorage.clear();
  resetCsrfToken();
  resetNotificationPreferencesForTests();
  FakeNotification.permission = 'granted';
  vi.stubGlobal('Notification', FakeNotification);
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string) => {
      calls.push(input);
      if (input === '/api/v1/me')
        return Promise.resolve(json({ address: 'a@x.test', canUseCalendar }));
      return Promise.resolve(json({ items: [], truncated: false }));
    }),
  );
});
afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
  resetNotificationPreferencesForTests();
});

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <CalendarRemindersHost />
    </QueryClientProvider>,
  );
}

const rangeAsked = () => calls.some((c) => c.startsWith('/api/v1/calendar/events?'));

describe('CalendarRemindersHost', () => {
  it('asks the calendar for reminders where there is a calendar and notifications are on and allowed', async () => {
    setNotificationPreferences({ enabled: true });
    mount();

    await vi.waitFor(() => expect(rangeAsked()).toBe(true));
  });

  it.each([
    ['notifications are off', () => setNotificationPreferences({ enabled: false })],
    [
      'the browser does not allow them',
      () => {
        setNotificationPreferences({ enabled: true });
        FakeNotification.permission = 'denied';
      },
    ],
    [
      'there is no calendar',
      () => {
        setNotificationPreferences({ enabled: true });
        canUseCalendar = false;
      },
    ],
  ])('does not ask the calendar when %s', async (_name, arrange) => {
    arrange();
    mount();

    await vi.waitFor(() => expect(calls).toContain('/api/v1/me'));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(rangeAsked()).toBe(false);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});
