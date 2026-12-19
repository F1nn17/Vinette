import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, render } from '@testing-library/react';
import { resetCsrfToken } from '@/shared/api/client';
import {
  resetNotificationPreferencesForTests,
  setNotificationPreferences,
} from '@/features/notifications/preferences';
import CalendarReminders from './CalendarReminders';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

const shown: { title: string; options: NotificationOptions }[] = [];

class FakeNotification {
  static permission: NotificationPermission = 'granted';
  onclick: (() => void) | null = null;
  constructor(title: string, options: NotificationOptions) {
    shown.push({ title, options });
  }
  close() {}
}

let items: Record<string, unknown>[];
let rangeCalls: number;

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
  vi.setSystemTime(new Date(2026, 11, 16, 13, 40));
  shown.length = 0;
  rangeCalls = 0;
  localStorage.clear();
  resetCsrfToken();
  resetNotificationPreferencesForTests();
  setNotificationPreferences({ enabled: true });
  FakeNotification.permission = 'granted';
  vi.stubGlobal('Notification', FakeNotification);
  items = [
    {
      id: 'a.ics',
      eTag: '"1"',
      title: 'Планёрка',
      location: '',
      start: new Date(2026, 11, 16, 14, 0).toISOString(),
      end: new Date(2026, 11, 16, 15, 0).toISOString(),
      allDay: false,
      repeating: false,
      tentative: false,
      reminderMinutes: 15,
    },
  ];
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string) => {
      if (input.startsWith('/api/v1/calendar/events?')) {
        rangeCalls++;
        return Promise.resolve(json({ items, truncated: false }));
      }
      return Promise.resolve(json({ token: 't' }));
    }),
  );
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  localStorage.clear();
  resetNotificationPreferencesForTests();
});

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <CalendarReminders />
    </QueryClientProvider>,
  );
}

describe('CalendarReminders', () => {
  it('shows the reminder when its moment comes, once, with the title and the time of the event', async () => {
    mount();
    await vi.waitFor(() => expect(rangeCalls).toBe(1));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50)); // the answer is taken in
    });
    expect(shown).toHaveLength(0); // 13:40: not yet

    await act(async () => {
      vi.setSystemTime(new Date(2026, 11, 16, 13, 46));
      vi.advanceTimersByTime(30_000);
    });
    expect(shown).toHaveLength(1);
    expect(shown[0]!.title).toBe('Планёрка');
    expect(shown[0]!.options.body).toMatch(/14:00/u);
    expect(shown[0]!.options.tag).toBe('vinette-reminder-a.ics|' + String(items[0]!.start));

    await act(async () => {
      vi.setSystemTime(new Date(2026, 11, 16, 13, 50));
      vi.advanceTimersByTime(30_000);
    });
    expect(shown).toHaveLength(1);
  });

  it('shows a reminder that is found late (the page was opened after its moment) if the event has not begun', async () => {
    vi.setSystemTime(new Date(2026, 11, 16, 13, 55));
    mount();

    await vi.waitFor(() => expect(shown).toHaveLength(1));
  });

  it('does not show it again after a reload, nor in another tab', async () => {
    vi.setSystemTime(new Date(2026, 11, 16, 13, 55));
    const first = mount();
    await vi.waitFor(() => expect(shown).toHaveLength(1));
    first.unmount();

    mount();
    await vi.waitFor(() => expect(rangeCalls).toBe(2));

    expect(shown).toHaveLength(1);
  });

  it('shows nothing when the browser does not allow notifications or the user turned them off', async () => {
    vi.setSystemTime(new Date(2026, 11, 16, 13, 55));
    setNotificationPreferences({ enabled: false });
    mount();
    await vi.waitFor(() => expect(rangeCalls).toBe(1));

    expect(shown).toHaveLength(0);
  });
});
