import { addDays, dateKey, parseDateKey, parseDateTime, timeKey, deviceTimeZone } from './dates';
import type { CalendarEvent, CalendarEventBody, Scope } from './api';

export type RepeatChoice = 'none' | 'daily' | 'weekly' | 'monthly' | 'yearly' | 'custom';

export const REPEATS: RepeatChoice[] = ['none', 'daily', 'weekly', 'monthly', 'yearly'];

/** The reminders the form offers, in minutes before the start (0 is the start itself). */
export const REMINDER_PRESETS = [0, 5, 10, 15, 30, 60, 120, 1440, 2880, 10080] as const;

/** `none`: no reminder; `keep`: the event has alarms of another kind, left as they are; otherwise the minutes before the start. */
export type ReminderChoice = string;

/** What the form holds: the fields as the user sees them (a day is the last day included, a time is the local time). */
export interface EventForm {
  title: string;
  allDay: boolean;
  startDate: string;
  startTime: string;
  endDate: string;
  endTime: string;
  location: string;
  description: string;
  repeat: RepeatChoice;
  reminder: ReminderChoice;
}

/** A new event starting at `start`, one hour long (or one day, if `allDay`). */
export function emptyForm(start: Date, allDay = false): EventForm {
  const end = new Date(start.getTime() + 3_600_000);
  return {
    title: '',
    allDay,
    startDate: dateKey(start),
    startTime: timeKey(start),
    endDate: dateKey(allDay ? start : end),
    endTime: timeKey(end),
    location: '',
    description: '',
    repeat: 'none',
    reminder: 'none',
  };
}

/** The form of an event that exists. */
export function formOf(event: CalendarEvent): EventForm {
  const repeat: RepeatChoice = REPEATS.find((r) => r === event.repeat) ?? 'custom';
  const base = {
    title: event.title,
    location: event.location,
    description: event.description,
    repeat: repeat ?? 'custom',
    reminder:
      event.reminderMinutes != null
        ? String(event.reminderMinutes)
        : event.reminderCustom
          ? 'keep'
          : 'none',
  };
  if (event.allDay) {
    const start = parseDateKey(event.start) ?? new Date();
    const end = parseDateKey(event.end);
    // The server's end is the day after the last one.
    const last = end && end > start ? addDays(end, -1) : start;
    return {
      ...base,
      allDay: true,
      startDate: dateKey(start),
      startTime: '09:00',
      endDate: dateKey(last),
      endTime: '10:00',
    };
  }
  const start = new Date(event.start);
  const end = new Date(event.end);
  return {
    ...base,
    allDay: false,
    startDate: dateKey(start),
    startTime: timeKey(start),
    endDate: dateKey(end),
    endTime: timeKey(end),
  };
}

export type FormProblem = 'title' | 'start' | 'end' | 'order';

/** What is wrong with the form, if anything. */
export function problemOf(form: EventForm): FormProblem | null {
  if (form.title.trim() === '') return 'title';
  if (form.allDay) {
    const start = parseDateKey(form.startDate);
    const end = parseDateKey(form.endDate);
    if (!start) return 'start';
    if (!end) return 'end';
    return end < start ? 'order' : null;
  }
  const start = parseDateTime(form.startDate, form.startTime);
  const end = parseDateTime(form.endDate, form.endTime);
  if (!start) return 'start';
  if (!end) return 'end';
  return end < start ? 'order' : null;
}

/**
 * The body for the server: an all-day event goes as dates with the end the day after the last one; a timed one as moments with an offset (the form's
 * local time made into UTC). Null if the form is not valid.
 */
export function bodyOf(
  form: EventForm,
  etag: string | null,
  occurrence?: { scope: Scope; occurrence: string },
): CalendarEventBody | null {
  if (problemOf(form) !== null) return null;
  let start: string;
  let end: string;
  if (form.allDay) {
    start = form.startDate;
    end = dateKey(addDays(parseDateKey(form.endDate)!, 1));
  } else {
    start = parseDateTime(form.startDate, form.startTime)!.toISOString();
    end = parseDateTime(form.endDate, form.endTime)!.toISOString();
  }
  return {
    title: form.title.trim(),
    description: form.description,
    location: form.location.trim(),
    start,
    end,
    allDay: form.allDay,
    timeZone: deviceTimeZone(),
    repeat: form.repeat,
    ...(form.reminder === 'keep'
      ? {}
      : { reminderMinutes: form.reminder === 'none' ? -1 : Number(form.reminder) }),
    ...(etag ? { eTag: etag } : {}),
    ...(occurrence && occurrence.scope !== 'all'
      ? { scope: occurrence.scope, occurrence: occurrence.occurrence }
      : {}),
  };
}
