import { lazy, Suspense } from 'react';
import { useCanUseCalendar } from '@/features/auth';
import { notificationAccess } from '@/features/notifications/notify';
import { useNotificationPreferences } from '@/features/notifications/preferences';

// The reminders of the calendar (VIN-263) are loaded only where there is a calendar and the user turned notifications on.
const CalendarReminders = lazy(() => import('@/features/calendar/CalendarReminders'));

/** Mounts the reminders of the calendar for the signed-in screens when they can be shown; draws nothing itself. */
export function CalendarRemindersHost() {
  const canUseCalendar = useCanUseCalendar();
  const notifications = useNotificationPreferences();
  if (!canUseCalendar || !notifications.enabled || notificationAccess() !== 'granted') return null;
  return (
    <Suspense fallback={null}>
      <CalendarReminders />
    </Suspense>
  );
}
