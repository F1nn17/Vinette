import type { CalendarItem } from './api';
import { readWire } from './dates';

/** A reminder that is due: the event's time, the title, and the key that says it has been shown. */
export interface DueReminder {
  key: string;
  title: string;
  start: Date;
  allDay: boolean;
}

/** How far ahead the reminders are looked for: the longest lead the server takes is four weeks. */
export const LOOK_AHEAD_DAYS = 30;

/** The key of one time of an event: the same time of the same event is reminded once. */
export const reminderKey = (item: Pick<CalendarItem, 'id' | 'start'>) => `${item.id}|${item.start}`;

/**
 * The reminders that are due at `now`: an event with a reminder whose moment (the start minus the lead) has come and whose start has not, that has not been
 * shown yet. One that is found late (the application was closed at the moment) is still shown while the event has not begun.
 */
export function dueReminders(
  items: readonly CalendarItem[],
  now: Date,
  shown: ReadonlySet<string>,
): DueReminder[] {
  const due: DueReminder[] = [];
  for (const item of items) {
    if (item.reminderMinutes == null) continue;
    const start = readWire(item.start, item.allDay);
    if (Number.isNaN(start.getTime())) continue;
    const moment = start.getTime() - Number(item.reminderMinutes) * 60_000;
    const key = reminderKey(item);
    if (moment <= now.getTime() && now.getTime() < start.getTime() && !shown.has(key)) {
      due.push({ key, title: item.title, start, allDay: item.allDay });
    }
  }
  return due.sort((a, b) => a.start.getTime() - b.start.getTime());
}

const STORE_KEY = 'vinette.calendar.reminded';

/** What has been shown, with the start of each (so that old entries can go). Kept in this browser, shared by its tabs. */
export function readShown(now: Date): Map<string, number> {
  const kept = new Map<string, number>();
  try {
    const raw = JSON.parse(localStorage.getItem(STORE_KEY) ?? '{}') as Record<string, unknown>;
    for (const [key, start] of Object.entries(raw)) {
      // A day after its start an entry means nothing more.
      if (typeof start === 'number' && start > now.getTime() - 86_400_000) kept.set(key, start);
    }
  } catch {
    // unreadable: start afresh
  }
  return kept;
}

export function rememberShown(shown: Map<string, number>): void {
  try {
    const entries = [...shown.entries()].slice(-500);
    localStorage.setItem(STORE_KEY, JSON.stringify(Object.fromEntries(entries)));
  } catch {
    // no storage: the reminder may come again after a reload
  }
}
