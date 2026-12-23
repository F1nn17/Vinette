import type { MailEvent } from '@/features/realtime/events';
import i18n from '@/shared/i18n';
import {
  GATHER_MS,
  NOTIFICATION_TAG,
  notifyNewMail,
  resetNotificationsForTests,
  requestNotificationAccess,
} from './notify';
import { resetNotificationPreferencesForTests, setNotificationPreferences } from './preferences';

const shown: { title: string; options: NotificationOptions }[] = [];

class FakeNotification {
  static permission: NotificationPermission = 'granted';
  static requestPermission = vi.fn(async () => FakeNotification.permission);
  onclick: (() => void) | null = null;
  constructor(title: string, options: NotificationOptions) {
    shown.push({ title, options });
  }
  close() {}
}

function arrived(over: { folder?: string; seen?: boolean; subject?: string } = {}): MailEvent {
  return {
    type: 'arrived',
    folder: over.folder ?? 'INBOX',
    message: {
      id: 'm1',
      from: { name: 'Алиса', address: 'alice@vinette.test' },
      to: [],
      subject: over.subject ?? 'Секретная тема',
      seen: over.seen ?? false,
    },
  } as unknown as MailEvent;
}

function inBackground(background: boolean) {
  Object.defineProperty(document, 'hidden', { value: background, configurable: true });
  vi.spyOn(document, 'hasFocus').mockReturnValue(!background);
}

beforeEach(() => {
  vi.useFakeTimers();
  shown.length = 0;
  localStorage.clear();
  resetNotificationPreferencesForTests();
  resetNotificationsForTests();
  FakeNotification.permission = 'granted';
  vi.stubGlobal('Notification', FakeNotification);
  inBackground(true);
  setNotificationPreferences({ enabled: true, details: false });
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  Object.defineProperty(document, 'hidden', { value: false, configurable: true });
});

describe('notifyNewMail', () => {
  it('announces mail of the folders the user chose, and of no other (VIN-337)', () => {
    notifyNewMail(arrived({ folder: 'Работа' }), ['Работа']);
    notifyNewMail(arrived({ folder: 'INBOX' }), ['Работа']);
    notifyNewMail(arrived({ folder: 'работа' }), ['Работа']);
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown.map((n) => n.title)).toEqual(['Новое письмо']);
  });

  it('says only that there is a new message, without the sender or the subject, unless the user asked for them', () => {
    notifyNewMail(arrived());
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown).toHaveLength(1);
    expect(shown[0]!.title).toBe('Новое письмо');
    expect(shown[0]!.options.body).toBeUndefined();
    expect(shown[0]!.options.tag).toBe(NOTIFICATION_TAG);
  });

  it('stays silent when this browser has a push subscription, because the server already notifies it', () => {
    localStorage.setItem('vinette.push.device', 'device-1');

    notifyNewMail(arrived());
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown).toHaveLength(0);
  });

  it('names the sender and the subject when the user chose to see them', () => {
    setNotificationPreferences({ details: true });

    notifyNewMail(arrived());
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown[0]!.options.body).toBe('Алиса: Секретная тема');
  });

  it('gathers a burst into one notification with the count, and never names anyone then', () => {
    setNotificationPreferences({ details: true });

    notifyNewMail(arrived());
    notifyNewMail(arrived());
    notifyNewMail(arrived());
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown).toHaveLength(1);
    expect(shown[0]!.title).toBe('Новые письма: 3');
    expect(shown[0]!.options.body).toBeUndefined();
  });

  it('speaks the language of the interface', async () => {
    await i18n.changeLanguage('de');
    try {
      notifyNewMail(arrived());
      vi.advanceTimersByTime(GATHER_MS);
      expect(shown[0]!.title).toBe('Neue Nachricht');
    } finally {
      await i18n.changeLanguage('ru');
    }
  });

  it.each([
    ['the user did not turn them on', () => setNotificationPreferences({ enabled: false })],
    ['the browser did not allow them', () => void (FakeNotification.permission = 'denied')],
    ['the application is in front of the user', () => inBackground(false)],
  ])('stays silent when %s', (_why, arrange) => {
    arrange();

    notifyNewMail(arrived());
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown).toEqual([]);
  });

  it('is only for unread mail that arrives in the inbox', () => {
    notifyNewMail(arrived({ folder: 'Trash' }));
    notifyNewMail(arrived({ seen: true }));
    notifyNewMail({ type: 'stale', folder: 'INBOX' } as unknown as MailEvent);
    vi.advanceTimersByTime(GATHER_MS);

    expect(shown).toEqual([]);
  });
});

describe('requestNotificationAccess', () => {
  it('asks the browser and returns its answer', async () => {
    FakeNotification.permission = 'default';
    FakeNotification.requestPermission.mockImplementationOnce(async () => 'granted');

    await expect(requestNotificationAccess()).resolves.toBe('granted');
  });

  it('says so where the browser has no notifications', async () => {
    vi.stubGlobal('Notification', undefined);

    await expect(requestNotificationAccess()).resolves.toBe('unsupported');
  });
});
