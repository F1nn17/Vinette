import { useQuery } from '@tanstack/react-query';
import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { apiGet } from '@/shared/api/client';
import { notificationAccess } from '@/features/notifications/notify';
import { notificationPreferences } from '@/features/notifications/preferences';
import { CALENDAR_KEY, type CalendarRange } from './api';
import { addDays, deviceTimeZone } from './dates';
import { formatDateTime } from './format';
import { dueReminders, LOOK_AHEAD_DAYS, readShown, rememberShown } from './reminders';

const CHECK_MS = 30_000;
const REFRESH_MS = 10 * 60_000;

/**
 * Shows the reminders of events (VIN-263) as system notifications, while the application is open. It asks for the next weeks of the calendar from time to
 * time and looks every half minute whether a reminder is due; each is shown once. It is not mounted unless notifications are on and allowed (see
 * `AppShell`), keeps nothing on the server, and sends nothing: an application that is closed shows no reminders (a closed one has no password to read the
 * calendar with).
 */
export default function CalendarReminders() {
  const { i18n, t } = useTranslation();
  const query = useQuery({
    queryKey: [...CALENDAR_KEY, 'reminders'],
    queryFn: ({ signal }) => {
      const from = new Date();
      const params = new URLSearchParams({
        from: from.toISOString(),
        to: addDays(from, LOOK_AHEAD_DAYS).toISOString(),
        timeZone: deviceTimeZone(),
      });
      return apiGet<CalendarRange>(`/api/v1/calendar/events?${params.toString()}`, signal);
    },
    retry: false,
    staleTime: REFRESH_MS / 2,
    refetchInterval: (q) => (q.state.status === 'error' ? false : REFRESH_MS),
  });
  const items = query.data?.items;

  useEffect(() => {
    if (!items) return;
    const check = () => {
      if (notificationAccess() !== 'granted' || !notificationPreferences().enabled) return;
      const now = new Date();
      const shown = readShown(now);
      const due = dueReminders(items, now, new Set(shown.keys()));
      for (const reminder of due) {
        shown.set(reminder.key, reminder.start.getTime());
        try {
          const notification = new Notification(reminder.title || t('calendar.noTitle'), {
            tag: `vinette-reminder-${reminder.key}`,
            body: formatDateTime(reminder.start, i18n.language, reminder.allDay),
            icon: '/icons/icon-192.png',
            lang: i18n.language,
          });
          notification.onclick = () => {
            window.focus();
            notification.close();
          };
        } catch {
          // a browser that refuses: the reminder is lost, as a notification would be
        }
      }
      if (due.length > 0) rememberShown(shown);
    };
    check();
    const timer = setInterval(check, CHECK_MS);
    return () => clearInterval(timer);
  }, [items, i18n.language, t]);

  return null;
}
